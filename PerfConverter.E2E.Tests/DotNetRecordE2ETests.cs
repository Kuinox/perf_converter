using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using Temp.Schema;
using Temp.Schema.Schema;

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

        // The report's instruction stream must be exactly perf's own instruction trace (perf script --itrace=i1i).
        var middle = frames
            .Where(f => MethodOf(f) == "E2ETarget::Middle" && f.EndTrace - f.StartTrace is > 1000 and < 50000)
            .OrderByDescending(static f => f.StartTime)
            .First();
        var (reportInstructions, perfInstructions, identical) = await CompareWithPerfInstructionTraceAsync(traceDirectory, parquet, reportDirectory, middle);
        Log($"instruction stream check on frame {middle.FrameId}: {identical:N0} of {reportInstructions:N0} report instructions identical to perf ({perfInstructions:N0} perf samples in the window)");
        Assert.That(reportInstructions, Is.GreaterThan(1000));
        Assert.That(identical, Is.EqualTo(reportInstructions), "report instructions identical to perf --itrace=i1i (address and length)");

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

    /// <summary>
    /// Rebuilds the instructions of a frame from the report (branch records -> code blocks) and compares them with
    /// perf's instruction samples (one per instruction) over the frame's time window.
    /// Returns (report instruction count, perf sample count, identical instructions).
    /// </summary>
    static async Task<(int Report, int Perf, int Identical)> CompareWithPerfInstructionTraceAsync(
        string traceDirectory, string parquet, string reportDirectory, StackFrame frame)
    {
        // Branch index (row order of the thread's branches.parquet) of the frame's first and last branch.
        var branchFile = Directory.EnumerateFiles(parquet, "branches.parquet", SearchOption.AllDirectories)
            .Single(path => path.Contains($"tid={frame.Tid}{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var ids = new List<ulong>();
        using (var stream = File.OpenRead(branchFile))
        using (var reader = TraceSampleRowSchema.CreateRowReader(stream, TraceSampleRowSchema.Projection.Id))
            foreach (var row in reader)
                ids.Add(row.Id);
        var first = ids.BinarySearch(frame.StartTrace);
        var last = ids.BinarySearch(frame.EndTrace);
        Assert.That(first >= 0 && last > first, Is.True, "frame branches found");

        var data = Path.Combine(reportDirectory, "data");
        var branches = File.ReadAllBytes(Path.Combine(data, $"t{frame.Tid}.branches.bin"));
        var blocks = File.ReadAllBytes(Path.Combine(data, "code.blocks.bin"));
        var insns = File.ReadAllBytes(Path.Combine(data, "code.insns.bin"));
        var mine = new List<(ulong Address, int Length)>();
        for (var k = first; k < last; k++)
        {
            var block = BinaryPrimitives.ReadInt32LittleEndian(branches.AsSpan(k * 16 + 8));
            Assert.That(block, Is.Not.Zero, $"code available for branch {k}");
            var address = BinaryPrimitives.ReadUInt64LittleEndian(blocks.AsSpan(block * 24));
            var firstInstruction = BinaryPrimitives.ReadInt32LittleEndian(blocks.AsSpan(block * 24 + 8));
            var count = BinaryPrimitives.ReadInt32LittleEndian(blocks.AsSpan(block * 24 + 12));
            for (var j = firstInstruction; j < firstInstruction + count; j++)
                mine.Add((address + BinaryPrimitives.ReadUInt16LittleEndian(insns.AsSpan(j * 8)), insns[j * 8 + 2]));
        }

        static string PerfTime(ulong ns) => $"{ns / 1_000_000_000}.{ns % 1_000_000_000:D9}";
        var perf = await RunPerfCommandAsync(
            ["script", "-i", Path.Combine(traceDirectory, "perf.jit.data"), "--itrace=i1i", "--tid", frame.Tid.ToString(CultureInfo.InvariantCulture),
             "--time", $"{PerfTime(frame.StartTime - 2000)},{PerfTime(frame.EndTime + 2000)}", "-F", "ip,insnlen"],
            traceDirectory, TimeSpan.FromMinutes(5));
        var theirs = new List<(ulong Address, int Length)>();
        foreach (var line in perf.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && ulong.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ip) && int.TryParse(parts[^1], out var length))
                theirs.Add((ip, length));
        }

        // perf's window is cut by time and is wider: find where the report's sequence starts in it.
        var probe = Math.Min(32, mine.Count);
        var start = -1;
        for (var i = 0; i + probe <= theirs.Count && start < 0; i++)
        {
            var k = 0;
            while (k < probe && theirs[i + k] == mine[k])
                k++;
            if (k == probe)
                start = i;
        }
        if (start < 0)
            return (mine.Count, theirs.Count, 0);

        var identical = mine.Select((instruction, i) => start + i < theirs.Count && theirs[start + i] == instruction).Count(static same => same);
        return (mine.Count, theirs.Count, identical);
    }

    [GeneratedRegex(@"([A-Za-z0-9_+<>`]+::[A-Za-z0-9_<>]+)\(")]
    private static partial Regex MethodName();
}
