using System.CommandLine;
using System.Diagnostics;
using PerfCapture;

namespace CLI;

/// <summary>
/// <c>record -- &lt;command...&gt;</c>: traces a command with Intel PT, injects .NET JIT code, then converts.
/// </summary>
/// <remarks>
/// Output layout:
/// <code>
/// &lt;output&gt;/perf.data        raw Intel PT recording
/// &lt;output&gt;/jit/             jitdump + one ELF image per JIT-compiled method (perf inject --jit)
/// &lt;output&gt;/perf.jit.data    recording with the JIT images injected (what gets converted)
/// &lt;output&gt;/parquet/         Parquet tables, views.sql and README.md
/// </code>
/// </remarks>
static class RecordCommand
{
    public static Command Create()
    {
        var command = new Command(
            "record",
            "Trace a command with Intel PT (user space by default), add .NET JIT symbols, and convert to Parquet.\n" +
            "Example: record -o mytrace -- dotnet bin/Release/net10.0/App.dll --arg");

        var output = new Option<DirectoryInfo?>(
            ["--output", "-o"],
            "Output directory (default: ./trace-<timestamp>)");
        var kernel = new Option<bool>(
            "--kernel",
            "Also trace kernel code (needs root or perf_event_paranoid <= 0 and kptr access)");
        var cycleAccurate = new Option<bool>(
            "--cycle-accurate",
            "Enable cycle-accurate timing packets (cyc=1,mtc=1): finer timestamps, bigger trace");
        var auxBuffer = new Option<int>(
            "--aux-buffer-mb",
            getDefaultValue: () => 64,
            "Intel PT AUX buffer per CPU in MiB. Too small loses trace data (see aux_loss.parquet); " +
            "large values need root or a raised 'ulimit -l' / kernel.perf_event_mlock_kb");
        var noConvert = new Option<bool>(
            "--no-convert",
            "Only record (and inject JIT code); do not convert to Parquet");
        var noDotnet = new Option<bool>(
            "--no-dotnet",
            "Do not set the .NET perf-map/jitdump environment variables");
        var disableR2r = new Option<bool>(
            "--disable-r2r",
            "Run all managed code through the JIT (DOTNET_ReadyToRun=0). Only useful with --no-code-snapshot: " +
            "ReadyToRun helper stubs are logged too short by the runtime, which the code snapshot repairs");
        var noCodeSnapshot = new Option<bool>(
            "--no-code-snapshot",
            "Do not load the startup hook that snapshots JIT/stub code at exit to repair the jitdump " +
            "(without it, Intel PT loses the trace after interface dispatch stubs and the GC write barrier)");
        var targetCommand = new Argument<string[]>(
            "command",
            "Command to trace, after '--'")
        {
            Arity = ArgumentArity.OneOrMore
        };

        var convertOptions = ConvertOptions.Create(includeOutput: false);
        command.AddOption(output);
        command.AddOption(kernel);
        command.AddOption(cycleAccurate);
        command.AddOption(auxBuffer);
        command.AddOption(noConvert);
        command.AddOption(noDotnet);
        command.AddOption(disableR2r);
        command.AddOption(noCodeSnapshot);
        convertOptions.AddTo(command);
        command.AddArgument(targetCommand);

        command.SetHandler(async context =>
        {
            var result = context.ParseResult;
            var outputDirectory = result.GetValueForOption(output)
                ?? new DirectoryInfo($"trace-{DateTime.Now:yyyyMMdd-HHmmss}");
            var settings = new RecordSettings(
                outputDirectory,
                result.GetValueForArgument(targetCommand),
                result.GetValueForOption(kernel),
                result.GetValueForOption(cycleAccurate),
                result.GetValueForOption(auxBuffer),
                result.GetValueForOption(noConvert),
                !result.GetValueForOption(noDotnet),
                result.GetValueForOption(disableR2r),
                !result.GetValueForOption(noCodeSnapshot));

            var convertSettings = convertOptions.Read(context, new DirectoryInfo(Path.Combine(outputDirectory.FullName, "parquet")));
            context.ExitCode = await RunAsync(settings, convertSettings);
        });

        return command;
    }

    sealed record RecordSettings(
        DirectoryInfo Output,
        string[] Command,
        bool Kernel,
        bool CycleAccurate,
        int AuxBufferMb,
        bool NoConvert,
        bool DotNet,
        bool DisableReadyToRun,
        bool CodeSnapshot);

    static async Task<int> RunAsync(RecordSettings settings, ConvertSettings convertSettings)
    {
        if (settings.AuxBufferMb <= 0)
        {
            Console.Error.WriteLine("--aux-buffer-mb must be positive.");
            return 1;
        }

        var output = settings.Output.FullName;
        var jitDirectory = Path.Combine(output, "jit");
        var perfData = Path.Combine(output, "perf.data");
        var injectedPerfData = Path.Combine(output, "perf.jit.data");

        var environment = settings.DotNet
            ? new DotNetPerfMapOptions
            {
                JitDumpOnly = true,
                JitDumpDirectory = jitDirectory,
                DisableReadyToRun = settings.DisableReadyToRun,
                StartupHook = settings.CodeSnapshot ? FindCodeSnapshotHook() : null,
                CodeSnapshotPath = settings.CodeSnapshot ? JitDumpAugmenter.SnapshotPathPattern(jitDirectory) : null
            }.ToEnvironment()
            : new Dictionary<string, string?>();

        var spec = new CommandCaptureSpec
        {
            OutputPath = perfData,
            OverwriteOutput = true,
            Event = new IntelPtEventSpec
            {
                PrivilegeLevel = settings.Kernel ? IntelPtPrivilegeLevel.UserAndKernel : IntelPtPrivilegeLevel.User,
                Terms = settings.CycleAccurate ? ["cyc=1", "cyc_thresh=4", "mtc=1"] : []
            },
            Buffer = PerfCaptureBufferPolicy.Growing(
                PerfBufferSize.Mebibytes(1),
                PerfBufferSize.Mebibytes(settings.AuxBufferMb)),
            UseKernelCore = settings.Kernel,
            // When the thread was off the CPU (preempted or blocked): shown in the viewer's CPU lane.
            ExtraPerfRecordArguments = ["--switch-events"],
            Target = new CommandTarget(
                settings.Command[0],
                settings.Command[1..],
                Environment.CurrentDirectory,
                environment)
        };

        var plan = PerfCapturePlanBuilder.Build(spec);
        Console.Error.WriteLine($"$ {PerfCommandLineFormatter.Format(plan.RecordCommand)}");
        foreach (var warning in plan.Warnings)
            Console.Error.WriteLine($"warning: {warning}");

        if (convertSettings.DryRun)
        {
            Console.Error.WriteLine($"$ perf inject -i {perfData} --jit -o {injectedPerfData} -f");
            Console.Error.WriteLine($"then convert {injectedPerfData} into {convertSettings.Output.FullName}");
            return 0;
        }

        Directory.CreateDirectory(output);
        if (settings.DotNet)
        {
            // Stale jit-<pid>.dump files from an earlier run in the same directory would be injected again.
            if (Directory.Exists(jitDirectory))
                Directory.Delete(jitDirectory, recursive: true);
            Directory.CreateDirectory(jitDirectory);
        }

        foreach (var stale in new[] { perfData, injectedPerfData })
        {
            if (File.Exists(stale))
                File.Delete(stale);
            else if (Directory.Exists(stale))
                Directory.Delete(stale, recursive: true);
        }

        var recordExitCode = await RunInheritingConsoleAsync(plan.RecordCommand);
        // With --kernel (--kcore) perf writes perf.data as a directory (data + a copy of kernel code).
        var wroteData = File.Exists(perfData) ? new FileInfo(perfData).Length > 0 : Directory.Exists(perfData);
        if (!wroteData)
        {
            Console.Error.WriteLine($"perf record failed (exit {recordExitCode}) and wrote no data.");
            PrintPermissionHint(settings);
            return recordExitCode == 0 ? 1 : recordExitCode;
        }

        if (recordExitCode != 0)
            Console.Error.WriteLine($"warning: perf record exited with {recordExitCode}; converting what was recorded.");

        var inputForConversion = perfData;
        var hasJitDump = settings.DotNet && Directory.EnumerateFiles(jitDirectory, "jit-*.dump").Any();
        if (hasJitDump)
        {
            foreach (var (jitDump, augmentation) in JitDumpAugmenter.AugmentDirectory(jitDirectory))
            {
                Console.Error.WriteLine(
                    $"Repaired {Path.GetFileName(jitDump)} from the exit code snapshot: {augmentation.RecordsAdded:N0} unlogged code ranges " +
                    $"({augmentation.BytesAdded:N0} bytes) added, {augmentation.StubsRefreshed:N0} patched stubs refreshed.");
            }

            Console.Error.WriteLine("Injecting .NET JIT code (perf inject --jit)...");
            var injectExitCode = await RunInheritingConsoleAsync(new PerfCommandPlan
            {
                FileName = "perf",
                Arguments = ["inject", "-i", perfData, "--jit", "-o", injectedPerfData, "-f"]
            });

            if (injectExitCode != 0)
            {
                Console.Error.WriteLine($"perf inject --jit failed (exit {injectExitCode}).");
                return injectExitCode;
            }

            var images = Directory.EnumerateFiles(jitDirectory, "jitted-*.so").Count();
            Console.Error.WriteLine($"Injected {images:N0} JIT code images.");
            inputForConversion = injectedPerfData;
        }
        else if (settings.DotNet)
        {
            Console.Error.WriteLine("No jitdump was written (not a .NET process?); converting without JIT symbols.");
        }

        if (settings.NoConvert)
        {
            Console.Error.WriteLine($"Recorded {inputForConversion}");
            return 0;
        }

        return await Program.ConvertAsync(inputForConversion, convertSettings);
    }

    static string? FindCodeSnapshotHook()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "PerfConverter.CodeSnapshotHook.dll");
        if (File.Exists(path))
            return path;

        Console.Error.WriteLine($"warning: {path} not found; recording without the code snapshot hook.");
        return null;
    }

    static async Task<int> RunInheritingConsoleAsync(PerfCommandPlan command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName.Value,
            UseShellExecute = false
        };

        if (command.WorkingDirectory is not null)
            startInfo.WorkingDirectory = command.WorkingDirectory;

        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);

        foreach (var (key, value) in command.Environment)
        {
            if (value is null)
                startInfo.Environment.Remove(key);
            else
                startInfo.Environment[key] = value;
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start {command.FileName.Value}.");

        // Ctrl+C reaches perf and the target through the terminal's process group; let perf finish writing.
        ConsoleCancelEventHandler cancelHandler = static (_, e) => e.Cancel = true;
        Console.CancelKeyPress += cancelHandler;
        try
        {
            await process.WaitForExitAsync();
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        return process.ExitCode;
    }

    static void PrintPermissionHint(RecordSettings settings)
    {
        Console.Error.WriteLine("""
            Hints:
              - 'Permission error mapping pages': the Intel PT AUX buffer exceeds the locked-memory limit.
                Run as root, raise 'ulimit -l', raise kernel.perf_event_mlock_kb, or lower --aux-buffer-mb.
              - 'intel_pt' unknown: this CPU/VM has no Intel PT (check /sys/bus/event_source/devices/intel_pt).
              - Access denied: lower kernel.perf_event_paranoid (user-space tracing needs <= 2, --kernel needs <= 0).
            """);
        if (settings.Kernel)
            Console.Error.WriteLine("  - --kernel uses --kcore, which needs root.");
    }
}
