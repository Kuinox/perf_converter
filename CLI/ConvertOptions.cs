using System.CommandLine;
using System.CommandLine.Invocation;

namespace CLI;

sealed record ConvertSettings(
    DirectoryInfo Output,
    string PerfArgs,
    bool DryRun,
    bool ReconstructStacks,
    bool Ui);

/// <summary>Options shared by <c>convert</c>, <c>record</c> and the legacy root command.</summary>
sealed class ConvertOptions
{
    public Option<DirectoryInfo> Output { get; private init; } = null!;
    public Option<string> PerfArgs { get; private init; } = null!;
    public Option<bool> Instructions { get; private init; } = null!;
    public Option<bool> DryRun { get; private init; } = null!;
    public Option<bool> NoStacks { get; private init; } = null!;
    public Option<bool> NoUi { get; private init; } = null!;

    public static ConvertOptions Create(bool includeOutput = true) => new()
    {
        Output = includeOutput
            ? new Option<DirectoryInfo>(
                ["--output", "-o"],
                getDefaultValue: () => new DirectoryInfo("parquet_output"),
                "Output directory for Parquet files")
            : null!,
        PerfArgs = new Option<string>(
            ["--perf-args", "-p"],
            getDefaultValue: () => Program.DefaultPerfScriptArgs,
            "Arguments passed to 'perf script' (the --itrace options decide which events become rows)"),
        Instructions = new Option<bool>(
            "--instructions",
            "Also emit one row per traced instruction (adds --itrace=i0ns). Very large: ~10x the branch rows."),
        DryRun = new Option<bool>(
            ["--dry-run", "-n"],
            "Show the command that would be executed without running it"),
        NoStacks = new Option<bool>(
            "--no-stacks",
            "Skip call stack reconstruction (stack_frames.parquet)"),
        NoUi = new Option<bool>(
            "--no-ui",
            "Disable the live terminal UI (automatic when output is redirected)")
    };

    public void AddTo(Command command)
    {
        if (Output is not null)
            command.AddOption(Output);
        command.AddOption(PerfArgs);
        command.AddOption(Instructions);
        command.AddOption(DryRun);
        command.AddOption(NoStacks);
        command.AddOption(NoUi);
    }

    public ConvertSettings Read(InvocationContext context, DirectoryInfo? output = null)
    {
        var result = context.ParseResult;
        var perfArgs = result.GetValueForOption(PerfArgs)!;
        if (result.GetValueForOption(Instructions))
            perfArgs = AddInstructions(perfArgs);

        var ui = !result.GetValueForOption(NoUi) &&
                 !Console.IsOutputRedirected &&
                 !Console.IsErrorRedirected &&
                 !Console.IsInputRedirected;

        return new ConvertSettings(
            output ?? result.GetValueForOption(Output)!,
            perfArgs,
            result.GetValueForOption(DryRun),
            !result.GetValueForOption(NoStacks),
            ui);
    }

    static string AddInstructions(string perfArgs)
    {
        var parts = perfArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].StartsWith("--itrace=", StringComparison.Ordinal) && !parts[i].Contains('i', 9))
            {
                parts[i] += "i0ns";
                return string.Join(' ', parts);
            }
        }

        return perfArgs;
    }
}

file static class StringExtensions
{
    public static bool Contains(this string value, char c, int startIndex)
        => value.IndexOf(c, startIndex) >= 0;
}
