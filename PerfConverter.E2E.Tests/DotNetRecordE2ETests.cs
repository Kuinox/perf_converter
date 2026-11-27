namespace PerfConverter.E2E.Tests;

public sealed partial class IntelPtPipelineE2ETests
{
    /// <summary>
    /// Runs the whole agent-facing workflow on a real .NET program: <c>CLI record -- dotnet app.dll</c>
    /// (Intel PT + jitdump + perf inject --jit + conversion + stack reconstruction), then checks that the
    /// managed call tree Main -> Outer x200 -> Middle x400 -> Leaf x800 comes back from the Parquet output.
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
            TimeSpan.FromMinutes(20),
            assertSuccess: false);

        if (record.ExitCode != 0 && IsPermissionFailure(record))
            Assert.Ignore(CombinedOutput(record));
        Assert.That(record.ExitCode, Is.EqualTo(0), CombinedOutput(record));

        var parquet = Path.Combine(traceDirectory, "parquet");
        Assert.That(Directory.EnumerateFiles(Path.Combine(traceDirectory, "jit"), "jitted-*.so"), Is.Not.Empty, "perf inject --jit produced no JIT images");
        Assert.That(File.Exists(Path.Combine(parquet, "views.sql")), Is.True);
        Assert.That(File.Exists(Path.Combine(parquet, "README.md")), Is.True);

        var frames = StackFrameReader.Read(Path.Combine(parquet, "stack_frames.parquet"));
        var symbols = SourceLocationReader.Read(Path.Combine(parquet, "source_locations.parquet"))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value.Symbol);
        var framesById = frames.ToDictionary(static frame => frame.FrameId);

        string? MethodOf(StackFrame frame)
        {
            var symbol = symbols.GetValueOrDefault(frame.LocationId);
            if (symbol is null)
                return null;

            // 'int64 [E2EDotNetTarget] E2ETarget::Leaf(int32)[OptimizedTier1]' -> 'Leaf'
            var marker = symbol.IndexOf("E2ETarget::", StringComparison.Ordinal);
            if (marker < 0)
                return null;

            var name = symbol[(marker + "E2ETarget::".Length)..];
            return name[..name.IndexOf('(')];
        }

        var edges = frames
            .Where(static frame => frame.ParentFrameId != 0)
            .Select(frame => (Parent: MethodOf(framesById[frame.ParentFrameId]), Child: MethodOf(frame)))
            .Where(static edge => edge.Child is not null)
            .GroupBy(static edge => $"{edge.Parent ?? "?"}->{edge.Child}")
            .ToDictionary(static group => group.Key, static group => group.Count());
        var report = string.Join(", ", edges.OrderBy(static pair => pair.Key).Select(static pair => $"{pair.Key}={pair.Value}"));
        Log($"managed call edges: {report}");

        // Exact where nothing interferes; a few calls may be attributed to runtime helpers around
        // on-stack replacement (OSR) transitions, hence the tolerance on the deeper edges.
        Assert.That(edges.GetValueOrDefault("Main->Outer"), Is.EqualTo(200), report);
        Assert.That(edges.GetValueOrDefault("Outer->Middle"), Is.InRange(392, 400), report);
        Assert.That(edges.GetValueOrDefault("Middle->Leaf"), Is.InRange(780, 800), report);
        Assert.That(frames.Where(frame => MethodOf(frame) == "Leaf").Count(), Is.InRange(790, 810), report);
    }
}
