namespace PerfCapture;

/// <summary>
/// Runtime settings that make a .NET process describe its JIT-compiled code to perf.
/// </summary>
/// <remarks>
/// Verified with .NET 10 and Intel PT:
/// <list type="bullet">
/// <item><c>DOTNET_PerfMapEnabled=1</c> writes both <c>perf-&lt;pid&gt;.map</c> and the jitdump that
/// <c>perf inject --jit</c> turns into ELF images, which Intel PT decoding needs to walk JIT code.</item>
/// <item><c>DOTNET_PerfMapStubGranularity=2</c> is required: with the default the jitdump stops after the
/// first stubs and almost no managed method gets injected.</item>
/// <item><c>JITDUMP_USE_ARCH_TIMESTAMP=1</c> stamps jitdump records with TSC. perf rejects <c>-k</c>
/// (clockid) with Intel PT, so without it the jitdump timestamps cannot be matched to the trace.</item>
/// </list>
/// </remarks>
public sealed record DotNetPerfMapOptions
{
    public bool PerfMapEnabled { get; init; } = true;

    /// <summary>
    /// Write only the jitdump (<c>DOTNET_PerfMapEnabled=2</c>), not the text perf-&lt;pid&gt;.map. perf inject
    /// only needs the jitdump, and formatting the text map for every method shows up in the trace.
    /// </summary>
    public bool JitDumpOnly { get; init; }

    /// <summary>Startup hook assembly to load into the traced process (appended to DOTNET_STARTUP_HOOKS).</summary>
    public string? StartupHook { get; init; }

    /// <summary>Where the PerfConverter code snapshot hook writes; "{pid}" is replaced by the process id.</summary>
    public string? CodeSnapshotPath { get; init; }

    public DotNetPerfMapStubGranularity StubGranularity { get; init; } = new(2);

    public bool EnableWriteXorExecute { get; init; }

    /// <summary>Stamp jitdump records with the CPU timestamp counter (required for Intel PT).</summary>
    public bool UseArchTimestamp { get; init; } = true;

    /// <summary>Directory where the runtime writes <c>jit-&lt;pid&gt;.dump</c>; the runtime default is /tmp.</summary>
    public string? JitDumpDirectory { get; init; }

    /// <summary>
    /// Run everything through the JIT (<c>DOTNET_ReadyToRun=0</c>). ReadyToRun code calls runtime
    /// delay-load helper stubs that the runtime logs shorter than their real code, which makes Intel PT
    /// decoding lose the trace after each call into them.
    /// </summary>
    public bool DisableReadyToRun { get; init; }

    public IReadOnlyDictionary<string, string?> ToEnvironment()
    {
        var environment = new Dictionary<string, string?>
        {
            ["DOTNET_PerfMapEnabled"] = !PerfMapEnabled ? "0" : JitDumpOnly ? "2" : "1",
            ["DOTNET_PerfMapStubGranularity"] = StubGranularity.Value.ToString(),
            ["DOTNET_EnableWriteXorExecute"] = EnableWriteXorExecute ? "1" : "0"
        };

        if (UseArchTimestamp)
            environment["JITDUMP_USE_ARCH_TIMESTAMP"] = "1";

        if (DisableReadyToRun)
            environment["DOTNET_ReadyToRun"] = "0";

        if (JitDumpDirectory is not null)
            environment["DOTNET_PerfMapJitDumpPath"] = JitDumpDirectory;

        if (StartupHook is not null)
        {
            var existing = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            environment["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(existing)
                ? StartupHook
                : existing + Path.PathSeparator + StartupHook;
        }

        if (CodeSnapshotPath is not null)
            environment["PERFCONVERTER_CODE_SNAPSHOT"] = CodeSnapshotPath;

        return environment;
    }
}
