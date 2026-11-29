using System.CommandLine;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Temp.Schema;
using CLI.Display;

namespace CLI;

internal class Program
{
    const int SigInt = 2;

    [DllImport("libc", SetLastError = true)]
    static extern int kill(int pid, int sig);

    internal const string DefaultPerfScriptArgs = "-f --itrace=be --no-inline";

    static async Task<int> Main(string[] args)
    {
        try
        {
            var rootCommand = new RootCommand(
                "PerfConverter - record Intel PT traces (with .NET JIT code), convert them to Parquet for SQL, and explore them in a web viewer.\n" +
                "  record -- <command...>   trace a command, convert it and rebuild call stacks\n" +
                "  convert <perf.data>      convert an existing recording ('<perf.data>' alone works too)\n" +
                "  report <parquet-dir>     build the web report (timeline down to single instructions)\n" +
                "  view <dir>               serve the viewer + live agent channel + MCP endpoint\n" +
                "  mcp [dir]                MCP server on stdio for your agent (open_trace, sql, show_frame, …)");

            // Legacy form 'CLI <perf.data>'; hidden so it does not clutter the subcommands' usage.
            var legacyInput = new Argument<string?>("input-file", () => null, "Path to the perf data file or directory (same as 'convert').")
            {
                IsHidden = true
            };
            var legacyOptions = ConvertOptions.Create();
            rootCommand.AddArgument(legacyInput);
            legacyOptions.AddTo(rootCommand);
            rootCommand.SetHandler(async context =>
            {
                var input = context.ParseResult.GetValueForArgument(legacyInput);
                if (input is null)
                {
                    context.Console.Error.Write("Missing input file. Use 'record -- <command>' or 'convert <perf.data>'. See --help.\n");
                    context.ExitCode = 1;
                    return;
                }

                context.ExitCode = await ConvertAsync(input, legacyOptions.Read(context));
            });

            var convertCommand = new Command("convert", "Convert a perf.data recording (Intel PT) to Parquet, then reconstruct call stacks.");
            var convertInput = new Argument<string>("input-file", "Path to the perf data file or directory.");
            var convertOptions = ConvertOptions.Create();
            convertCommand.AddArgument(convertInput);
            convertOptions.AddTo(convertCommand);
            convertCommand.SetHandler(async context =>
            {
                context.ExitCode = await ConvertAsync(
                    context.ParseResult.GetValueForArgument(convertInput),
                    convertOptions.Read(context));
            });
            rootCommand.AddCommand(convertCommand);
            rootCommand.AddCommand(RecordCommand.Create());
            rootCommand.AddCommand(ReportCommand.Create());
            rootCommand.AddCommand(Viewer.ViewCommand.CreateView());
            rootCommand.AddCommand(Viewer.ViewCommand.CreateMcp());

            return await rootCommand.InvokeAsync(args);
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            return 1;
        }
    }

    internal static async Task<int> ConvertAsync(string inputPath, ConvertSettings settings)
    {
        var exitCode = await RunPerfCommand(inputPath, settings.Output, settings.DryRun, settings.PerfArgs, settings.Ui);
        if (exitCode != 0 || settings.DryRun)
            return exitCode;

        try
        {
            var switches = SwitchEventWriter.Write(Path.GetFullPath(inputPath), settings.Output.FullName);
            Console.Error.WriteLine(switches > 0
                ? $"Context switches: {switches:N0} ({SwitchEventWriter.FileName})"
                : "No context switch events in this recording (record with --switch-events to see off-CPU time).");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warning: could not extract context switches: {ex.Message}");
        }

        if (settings.ReconstructStacks)
        {
            Console.Error.WriteLine("Reconstructing call stacks...");
            try
            {
                var summary = StackFixer.StackFrameReconstruction.Run(settings.Output.FullName, log: TextWriter.Null);
                Console.Error.WriteLine(summary);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Stack reconstruction failed: {ex.Message}");
                return 1;
            }
        }

        QueryKit.Write(settings.Output.FullName, Path.GetFullPath(inputPath));
        Console.Error.WriteLine($"Parquet output: {settings.Output.FullName}");
        Console.Error.WriteLine($"Query it:      cd {settings.Output.FullName} && duckdb -init {QueryKit.ViewsFileName}   (schema: {QueryKit.ReadmeFileName})");
        Console.Error.WriteLine($"View it:       perfconverter view {settings.Output.FullName}");
        return 0;
    }

    private static async Task<int> RunPerfCommand(string inputPath, DirectoryInfo outputDir, bool dryRun, string perfArgs, bool ui)
    {
        var fullInputPath = Path.GetFullPath(inputPath);
        var inputExists = File.Exists(fullInputPath) || Directory.Exists(fullInputPath);

        if (!inputExists)
        {
            Console.Error.WriteLine($"Error: Input path '{fullInputPath}' does not exist.");
            return 1;
        }

        var dlFilterPath = Path.Combine(AppContext.BaseDirectory, "PerfConverter.so");

        if (!File.Exists(dlFilterPath))
        {
            Console.Error.WriteLine($"Error: PerfConverter.so not found at '{dlFilterPath}'.");
            return 1;
        }

        var perfCommand = $"perf script {perfArgs} -i {QuoteArgument(fullInputPath)} --dlfilter {QuoteArgument(dlFilterPath)}";
        var auxLossPath = Path.Combine(outputDir.FullName, "aux_loss.parquet");

        if (dryRun)
        {
            Console.WriteLine("Would execute:");
            Console.WriteLine($"write AUX losses to {QuoteArgument(auxLossPath)}");
            Console.WriteLine($"export OUTPUT_DIRECTORY=\"{outputDir.FullName}\"");
            Console.WriteLine(perfCommand);
            return 0;
        }

        if (!outputDir.Exists)
            outputDir.Create();

        Console.Error.WriteLine("Extracting auxiliary data loss events...");
        AuxDataLossWriter.Write(fullInputPath, auxLossPath);

        Environment.SetEnvironmentVariable("OUTPUT_DIRECTORY", outputDir.FullName);

        var processInfo = new ProcessStartInfo
        {
            FileName = "perf",
            Arguments = $"script {perfArgs} -i {QuoteArgument(fullInputPath)} --dlfilter {QuoteArgument(dlFilterPath)}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        processInfo.Environment["OUTPUT_DIRECTORY"] = outputDir.FullName;
        try
        {
            using var decodeErrors = new DecodeErrorWriter(outputDir.FullName);
            var exitCode = ui
                ? await RunPerfWithMonitor(processInfo, decodeErrors)
                : await RunPerfPlain(processInfo, decodeErrors);
            decodeErrors.Complete();
            if (decodeErrors.Count > 0)
                Console.Error.WriteLine($"Intel PT decode errors: {decodeErrors.Count:N0} (trace is missing after each one until the decoder resyncs; see {DecodeErrorWriter.FileName})");
            return exitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
    private static async Task<int> RunPerfWithMonitor(ProcessStartInfo processInfo, DecodeErrorWriter decodeErrors)
    {
        var viewModel = new PerfMonitorViewModel();
        using var metricsPipeServer = PerfMetricsPipeServer.Create(processInfo, viewModel);

        using var process = Process.Start(processInfo);
        if (process == null)
        {
            Console.Error.WriteLine("Failed to start perf process.");
            return 1;
        }

        viewModel.ProcessStartTime = DateTime.UtcNow;
        using var diagnosticsListener = TryStartDiagnosticsListener(process.Id, viewModel);
        var chrono = Stopwatch.StartNew();
        var commandProcessor = new CommandProcessor(viewModel);
        var messageHandler = new MessageHandler(viewModel, commandProcessor);
        var exitTimeoutCts = new CancellationTokenSource();
        var stdoutDrained = 0;
        var stderrDrained = 0;
        var shutdownRequested = 0;

        void RequestShutdown()
        {
            if (Interlocked.Exchange(ref shutdownRequested, 1) != 0)
                return;

            viewModel.ShutdownRequested = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    viewModel.StatusMessage = "Ctrl+C received, requesting graceful shutdown...";

                    if (process.HasExited)
                        return;

                    if (!TryRequestGracefulShutdown(process))
                    {
                        viewModel.StatusMessage = "Could not signal perf cleanly, forcing termination...";
                        process.Kill(true);
                        return;
                    }

                    using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try
                    {
                        await process.WaitForExitAsync(shutdownTimeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!process.HasExited)
                        {
                            viewModel.StatusMessage = "Graceful shutdown timed out, forcing termination...";
                            process.Kill(true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Error killing process: {ex.Message}");
                }
            });
        }

        var display = new PerfMonitorDisplay(viewModel, RequestShutdown);

        // Set up Ctrl+C handler
        ConsoleCancelEventHandler cancelHandler = (sender, e) =>
        {
            e.Cancel = true;
            RequestShutdown();
        };
        Console.CancelKeyPress += cancelHandler;

        // Set up process event handlers
        process.OutputDataReceived += (sender, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                if (!decodeErrors.TryAdd(e.Data))
                    messageHandler.ProcessOutputMessage(e.Data);
            }
            else
            {
                // e.Data is null when stdout is closed
                Interlocked.Exchange(ref stdoutDrained, 1);
                if (Volatile.Read(ref stdoutDrained) == 1 && Volatile.Read(ref stderrDrained) == 1 && process.HasExited)
                {
                    viewModel.PipesDrained = true;
                }
            }
        };

        process.ErrorDataReceived += (sender, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                messageHandler.ProcessErrorMessage(e.Data);
            }
            else
            {
                // e.Data is null when stderr is closed
                Interlocked.Exchange(ref stderrDrained, 1);
                if (Volatile.Read(ref stdoutDrained) == 1 && Volatile.Read(ref stderrDrained) == 1 && process.HasExited)
                {
                    viewModel.PipesDrained = true;
                }
            }
        };

        viewModel.IsComplete = process.HasExited;

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var completionTask = Task.Run(async () =>
        {
            await process.WaitForExitAsync();

            viewModel.ProcessHasExited = true;
            viewModel.StatusMessage = viewModel.ExitMessageReceived
                ? "PerfConverter finished cleanup, waiting for pipes to drain..."
                : "Process completed, waiting for pipes to drain...";

            if (Volatile.Read(ref stdoutDrained) == 1 && Volatile.Read(ref stderrDrained) == 1)
            {
                viewModel.PipesDrained = true;
            }

            var maxWait = TimeSpan.FromSeconds(5);
            var start = DateTime.UtcNow;
            while (!viewModel.PipesDrained && (DateTime.UtcNow - start) < maxWait)
            {
                await Task.Delay(100);
            }

            viewModel.PipesDrained = true;
            viewModel.StatusMessage = "Done.";
            viewModel.IsComplete = true;
        });

        var displayTask = display.StartLiveDisplayAsync(exitTimeoutCts.Token);
        var updateTask = Task.Run(async () =>
        {
            while (!viewModel.IsComplete)
            {
                viewModel.Elapsed = chrono.Elapsed;

                if (viewModel.LastCurrentRateUpdateUtc == DateTime.MinValue)
                {
                    viewModel.CurrentRate = viewModel.OverallRate;
                }
                else if ((DateTime.UtcNow - viewModel.LastCurrentRateUpdateUtc) > TimeSpan.FromSeconds(1))
                {
                    viewModel.CurrentRate = 0;
                    viewModel.RecordTotalRate(0);
                }

                await Task.Delay(100, exitTimeoutCts.Token);
            }
        }, exitTimeoutCts.Token);

        await completionTask;

        exitTimeoutCts.Cancel();
        Console.CancelKeyPress -= cancelHandler;

        try
        {
            await displayTask;
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            await updateTask;
        }
        catch (OperationCanceledException)
        {
        }

        exitTimeoutCts.Dispose();

        // Ensure process has exited before accessing ExitCode
        if (!process.HasExited)
        {
            await process.WaitForExitAsync();
        }

        var exitCode = process.ExitCode;

        if (exitCode != 0 && !viewModel.RawErrorLines.IsEmpty)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("===== FULL PERF STDERR =====");
            foreach (var line in viewModel.RawErrorLines)
            {
                Console.Error.WriteLine(line);
            }
            Console.Error.WriteLine("===== END PERF STDERR =====");
        }

        return exitCode;
    }

    /// <summary>
    /// Non-interactive runner (stdout redirected, CI, agents): no terminal UI, periodic one-line progress on stderr.
    /// </summary>
    private static async Task<int> RunPerfPlain(ProcessStartInfo processInfo, DecodeErrorWriter decodeErrors)
    {
        var viewModel = new PerfMonitorViewModel();
        using var metricsPipeServer = PerfMetricsPipeServer.Create(processInfo, viewModel);
        using var process = Process.Start(processInfo);
        if (process == null)
        {
            Console.Error.WriteLine("Failed to start perf process.");
            return 1;
        }

        var commandProcessor = new CommandProcessor(viewModel);
        var messageHandler = new MessageHandler(viewModel, commandProcessor);
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data) && !decodeErrors.TryAdd(e.Data))
                messageHandler.ProcessOutputMessage(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                messageHandler.ProcessErrorMessage(e.Data);
        };

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            if (!TryRequestGracefulShutdown(process))
                process.Kill(true);
        };
        Console.CancelKeyPress += cancelHandler;

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var chrono = Stopwatch.StartNew();
        while (!process.WaitForExit(TimeSpan.FromSeconds(15)))
            Console.Error.WriteLine($"[{chrono.Elapsed:hh\\:mm\\:ss}] converting: {viewModel.EventCount:N0} events");

        process.WaitForExit();
        Console.CancelKeyPress -= cancelHandler;
        Console.Error.WriteLine($"[{chrono.Elapsed:hh\\:mm\\:ss}] perf script exited with {process.ExitCode} ({viewModel.EventCount:N0} events)");

        if (process.ExitCode != 0)
        {
            foreach (var line in viewModel.RawErrorLines)
                Console.Error.WriteLine(line);
        }

        return process.ExitCode;
    }

    static PerfDiagnosticsListener? TryStartDiagnosticsListener(int processId, PerfMonitorViewModel viewModel)
    {
        try
        {
            return new PerfDiagnosticsListener(processId, viewModel);
        }
        catch (Exception ex)
        {
            viewModel.StatusMessage = $"Diagnostics unavailable: {ex.Message}";
            return null;
        }
    }

    static bool TryRequestGracefulShutdown(Process process)
    {
        if (process.HasExited)
            return true;

        if (OperatingSystem.IsWindows())
        {
            return process.CloseMainWindow();
        }

        return kill(process.Id, SigInt) == 0;
    }

    static string QuoteArgument(string value)
    {
        return $"\"{value.Replace("\"", "\\\"")}\"";
    }
}
