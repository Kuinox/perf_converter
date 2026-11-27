using System.Text.RegularExpressions;
using Temp.Schema;

namespace PerfConverter.E2E.Tests;

public sealed partial class IntelPtPipelineE2ETests
{
    /// <summary>
    /// Runs the whole agent-facing workflow on a real .NET program: <c>CLI record -- dotnet app.dll</c>
    /// (Intel PT + jitdump + code snapshot repair + perf inject --jit + conversion + stack reconstruction),
    /// then checks exact managed call counts (see Targets/dotnet/Program.cs) for direct calls, interface
    /// dispatch, exceptions, async continuations and locks.
    /// </summary>
    [Test]
    public async Task DotNetRecord_ReconstructsManagedCallTree()
    {
        Log("checking Linux perf tooling");
        await RequireLinuxToolingAsync();

        var repoRoot = FindRepoRoot();
        var tools = FindPublishedTools(repoRoot);
        using var work = new LocalTempDirectory("perfconverter-e2e-dotnet-");
        Log($"work={work.Path}");

        var targetSource = Path.Combine(TestContext.CurrentContext.TestDirectory, "Targets", "dotnet");
        var targetProject = Path.Combine(work.Path, "target");
        Directory.CreateDirectory(targetProject);
        foreach (var file in Directory.EnumerateFiles(targetSource))
            File.Copy(file, Path.Combine(targetProject, Path.GetFileName(file)));

        var targetBin = Path.Combine(work.Path, "bin");
        await RunAsync(
            "dotnet",
            ["build", Path.Combine(targetProject, "E2EDotNetTarget.csproj"), "-c", "Release", "-o", targetBin],
            work.Path,
            TimeSpan.FromMinutes(5));

        var traceDirectory = Path.Combine(work.Path, "trace");
        var record = await RunAsync(
            "dotnet",
            [
                tools.CliDll, "record",
                "-o", traceDirectory,
                "--no-ui",
                "--", "dotnet", Path.Combine(targetBin, "E2EDotNetTarget.dll")
            ],
            work.Path,
            TimeSpan.FromMinutes(30),
            assertSuccess: false);

        if (record.ExitCode != 0 && IsPermissionFailure(record))
            Assert.Ignore(CombinedOutput(record));
        Assert.That(record.ExitCode, Is.EqualTo(0), CombinedOutput(record));
        Log(record.StandardError);

        var parquet = Path.Combine(traceDirectory, "parquet");
        Assert.That(Directory.EnumerateFiles(Path.Combine(traceDirectory, "jit"), "jitted-*.so"), Is.Not.Empty, "perf inject --jit produced no JIT images");
        Assert.That(Directory.EnumerateFiles(Path.Combine(traceDirectory, "jit"), "code-*.snapshot"), Is.Not.Empty, "the code snapshot startup hook did not run");
        Assert.That(File.Exists(Path.Combine(parquet, "views.sql")), Is.True);
        Assert.That(File.Exists(Path.Combine(parquet, "decode_errors.parquet")), Is.True);

        var frames = StackFrameReader.Read(Path.Combine(parquet, "stack_frames.parquet"));
        var locations = SourceLocationReader.Read(Path.Combine(parquet, "source_locations.parquet"));
        var framesById = frames.ToDictionary(static frame => frame.FrameId);

        string? MethodOf(StackFrame frame)
        {
            var symbol = locations.GetValueOrDefault(frame.LocationId).Symbol;
            if (symbol is null || !symbol.Contains("[E2EDotNetTarget]", StringComparison.Ordinal))
                return null;

            // 'instance float64 [E2EDotNetTarget] Circle::Area()[OptimizedTier1]' -> 'Circle::Area'
            var match = MethodName().Match(symbol);
            return match.Success ? match.Groups[1].Value : null;
        }

        // A call is a frame that starts at the method's first instruction because of a call; catch funclets and
        // code resumed after a catch start mid-method.
        // An OSR body ([...OSR] tier) is entered by the runtime's on-stack replacement transition in the middle of
        // an invocation that already has its frame, never by a call.
        bool IsEntry(StackFrame frame)
        {
            var location = locations.GetValueOrDefault(frame.LocationId);
            return frame.StartReason == StackFrameBoundaryReason.Call &&
                   location.SymbolOffset == 0 &&
                   location.Symbol?.EndsWith("OSR]", StringComparison.Ordinal) != true;
        }

        var entries = frames.Where(IsEntry).ToList();
        var calls = entries
            .Select(MethodOf)
            .Where(static method => method is not null)
            .GroupBy(static method => method!)
            .ToDictionary(static group => group.Key, static group => group.Count());
        var edges = entries
            .Where(static frame => frame.ParentFrameId != 0)
            .Select(frame => (Parent: MethodOf(framesById[frame.ParentFrameId]), Child: MethodOf(frame)))
            .Where(static edge => edge.Child is not null)
            .GroupBy(static edge => $"{edge.Parent ?? "?"}->{edge.Child}")
            .ToDictionary(static group => group.Key, static group => group.Count());
        var report = "calls: " + string.Join(", ", calls.OrderBy(static pair => pair.Key).Select(static pair => $"{pair.Key}={pair.Value}")) +
                     "\nedges: " + string.Join(", ", edges.OrderBy(static pair => pair.Key).Select(static pair => $"{pair.Key}={pair.Value}"));
        Log(report);

        // Web report: every frame indexed, and the disassembled code matches the trace.
        var reportDirectory = Path.Combine(work.Path, "report");
        var reportRun = await RunAsync("dotnet", [tools.CliDll, "report", parquet, "-o", reportDirectory], work.Path, TimeSpan.FromMinutes(10));
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(reportDirectory, "data", "manifest.json")))!;
        var indexedFrames = manifest["threads"]!.AsArray().Sum(static t => t!["frames"]!.GetValue<long>());
        var blocksWithoutCode = Regex.Match(reportRun.StandardError, @"([\d,]+) blocks without code");
        Log(reportRun.StandardError);
        Assert.That(indexedFrames, Is.EqualTo(frames.Count), "every frame is in the report index");
        Assert.That(File.Exists(Path.Combine(reportDirectory, "index.html")), Is.True, "viewer copied into the report");
        Assert.That(blocksWithoutCode.Success, Is.True, reportRun.StandardError);
        Assert.That(long.Parse(blocksWithoutCode.Groups[1].Value.Replace(",", "")), Is.LessThanOrEqualTo(10), "code blocks whose bytes do not match the trace");

        Assert.Multiple(() =>
        {
            Assert.That(calls.GetValueOrDefault("E2ETarget::Outer"), Is.EqualTo(200), report);
            Assert.That(calls.GetValueOrDefault("E2ETarget::Middle"), Is.EqualTo(400), report);
            Assert.That(calls.GetValueOrDefault("E2ETarget::Leaf"), Is.EqualTo(800), report);
            // The parent of a frame can be lost next to a trace gap; call counts above are exact.
            Assert.That(edges.GetValueOrDefault("E2ETarget::Outer->E2ETarget::Middle"), Is.InRange(396, 400), report);

            Assert.That(calls.GetValueOrDefault("E2ETarget::TotalArea"), Is.EqualTo(10), report);
            Assert.That(calls.GetValueOrDefault("Circle::Area"), Is.EqualTo(250), report);
            Assert.That(calls.GetValueOrDefault("Square::Area"), Is.EqualTo(250), report);

            Assert.That(calls.GetValueOrDefault("Parser::ParseAll"), Is.EqualTo(1), report);
            Assert.That(calls.GetValueOrDefault("Parser::TryParseOrThrow"), Is.EqualTo(30), report);

            Assert.That(calls.GetValueOrDefault("Worker::RunAsync"), Is.EqualTo(4), report);
            Assert.That(calls.GetValueOrDefault("Worker::Step"), Is.EqualTo(40), report);

            Assert.That(calls.GetValueOrDefault("Bank::Deposit"), Is.EqualTo(400), report);
        });
    }

    [GeneratedRegex(@"([A-Za-z0-9_+<>`]+::[A-Za-z0-9_<>]+)\(")]
    private static partial Regex MethodName();
}
