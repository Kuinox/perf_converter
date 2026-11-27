using System.CommandLine;
using System.Diagnostics;
using PerfConverter.Report;

namespace CLI;

/// <summary><c>report &lt;parquet dir&gt;</c>: builds the static web report (viewer + binary trace index).</summary>
static class ReportCommand
{
    public static Command Create()
    {
        var command = new Command("report", "Build the interactive web report (timeline viewer) from a converted parquet directory.");
        var input = new Argument<DirectoryInfo>("parquet-dir", "Directory written by 'convert' or 'record' (…/parquet)");
        var output = new Option<DirectoryInfo?>(["--output", "-o"], "Report directory (default: <parquet-dir>/../report)");
        var noInstructions = new Option<bool>("--no-instructions", "Skip branch/instruction data (smaller report, no instruction-level zoom)");
        command.AddArgument(input);
        command.AddOption(output);
        command.AddOption(noInstructions);
        command.SetHandler(context =>
        {
            var source = context.ParseResult.GetValueForArgument(input);
            var target = context.ParseResult.GetValueForOption(output) ?? DefaultReportDirectory(source.FullName);
            context.ExitCode = Build(source.FullName, target.FullName, !context.ParseResult.GetValueForOption(noInstructions));
        });
        return command;
    }

    public static DirectoryInfo DefaultReportDirectory(string parquetDirectory)
        => new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(parquetDirectory).TrimEnd('/')) ?? ".", "report"));

    public static int Build(string parquetDirectory, string reportDirectory, bool instructions = true)
    {
        if (!File.Exists(Path.Combine(parquetDirectory, "stack_frames.parquet")))
        {
            Console.Error.WriteLine($"{parquetDirectory} has no stack_frames.parquet (convert it first, without --no-stacks).");
            return 1;
        }

        var stopwatch = Stopwatch.StartNew();
        if (Directory.Exists(Path.Combine(reportDirectory, "data")))
            Directory.Delete(Path.Combine(reportDirectory, "data"), recursive: true);

        var summary = ReportBuilder.Build(parquetDirectory, reportDirectory, new ReportOptions { Instructions = instructions }, Console.Error);
        CopyViewer(reportDirectory);
        Console.Error.WriteLine(
            $"Report: {reportDirectory} ({summary.Threads} threads, {summary.Frames:N0} frames, {summary.Branches:N0} branches, " +
            $"{summary.Instructions:N0} instructions, {summary.Bytes / 1048576.0:F1} MiB, {stopwatch.Elapsed.TotalSeconds:F1}s)");
        Console.Error.WriteLine($"Open it:  perfconverter view {reportDirectory}");
        return 0;
    }

    /// <summary>The viewer (viewer/ in the repository) is shipped next to the CLI and copied into each report.</summary>
    static void CopyViewer(string reportDirectory)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "viewer");
        if (!Directory.Exists(source))
        {
            Console.Error.WriteLine($"warning: viewer assets not found at {source}; the report has data only.");
            return;
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(reportDirectory, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
