using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Temp.Schema;
using Temp.Schema.Schema;

namespace PerfConverter.Report;

public sealed record ReportOptions
{
    /// <summary>Records per fetchable block of a level.</summary>
    public int BlockSize { get; init; } = 2048;

    /// <summary>A frame is stored in the first level where it is at least 1/PixelsPerSpan of the level span wide.</summary>
    public int PixelsPerSpan { get; init; } = 2048;

    public int MaxLevel { get; init; } = 48;

    /// <summary>Also write branches and the disassembled code they ran, for instruction-level zoom.</summary>
    public bool Instructions { get; init; } = true;
}

public sealed record ReportSummary(int Threads, long Frames, long Branches, long Instructions, long Bytes);

/// <summary>
/// Builds the static trace report read by the web viewer (viewer/): a manifest plus per-thread binary files.
/// See docs/report-format.md for the layout.
/// </summary>
public static class ReportBuilder
{
    public const int FormatVersion = 1;
    public const int FrameRecordSize = 32;

    /// <summary>Per frame, same order as the frame file: f64 first instruction, f64 instructions, f32 self instructions, f32 cycles, u32 first branch, u32 branch count.</summary>
    public const int StatsRecordSize = 32;

    public static ReportSummary Build(string parquetDirectory, string outputDirectory, ReportOptions? options = null, TextWriter? log = null)
    {
        options ??= new ReportOptions();
        log ??= TextWriter.Null;
        var dataDirectory = Path.Combine(outputDirectory, "data");
        Directory.CreateDirectory(dataDirectory);

        log.WriteLine("report: reading source locations");
        var locations = LocationTable.Read(Path.Combine(parquetDirectory, "source_locations.parquet"));

        log.WriteLine("report: reading stack frames");
        var framesByTid = ReadFrames(Path.Combine(parquetDirectory, "stack_frames.parquet"));

        var branchFiles = Directory.EnumerateFiles(parquetDirectory, "branches.parquet", SearchOption.AllDirectories)
            .Select(path => (Path: path, Pid: ParsePrefixed(Path.GetDirectoryName(Path.GetDirectoryName(path)), "pid="), Tid: ParsePrefixed(Path.GetDirectoryName(path), "tid=")))
            .Where(static f => f.Pid is not null && f.Tid is not null)
            .ToDictionary(static f => f.Tid!.Value, static f => (f.Path, Pid: f.Pid!.Value));

        // A 'record --kernel' output keeps a copy of the kernel code next to the parquet directory.
        var kcore = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(parquetDirectory).TrimEnd('/')) ?? ".", "perf.data", "kcore_dir", "kcore");
        var code = options.Instructions ? new CodeBlocks(locations, log, File.Exists(kcore) ? kcore : null) : null;
        var threads = new List<ThreadReport>();
        var tids = framesByTid.Keys.Union(branchFiles.Keys).ToList();

        // Raw time origin: the earliest branch or frame of the trace.
        ulong origin = ulong.MaxValue;
        foreach (var frames in framesByTid.Values)
            foreach (var frame in frames)
                origin = Math.Min(origin, frame.StartTime);

        var branchesByTid = new Dictionary<uint, ThreadBranches>();
        foreach (var tid in tids)
        {
            if (!branchFiles.TryGetValue(tid, out var file))
                continue;

            log.WriteLine($"report: reading branches of tid {tid}");
            var branches = ThreadBranches.Read(file.Path, file.Pid, tid);
            if (branches.Count > 0)
                origin = Math.Min(origin, branches.Time[0]);
            branchesByTid[tid] = branches;
        }

        if (origin == ulong.MaxValue)
            origin = 0;

        var rawMarkers = RawMarkers.Read(parquetDirectory);
        var cpuStates = new JsonArray();
        var decodeErrors = new JsonArray();
        var auxLosses = new JsonArray();
        long totalFrames = 0, totalBranches = 0, totalInstructions = 0;
        foreach (var tid in tids.OrderByDescending(t => framesByTid.TryGetValue(t, out var f) ? f.Count : 0))
        {
            branchesByTid.TryGetValue(tid, out var branches);
            framesByTid.TryGetValue(tid, out var frames);
            frames ??= [];

            if (branches is not null)
            {
                var blockIds = code?.AssignBlocks(branches);
                branches.ComputeVirtualTime(i => blockIds is null ? 1.0 : Math.Max(1, code!.InstructionCount(blockIds[i])));
                for (var i = 0; i < branches.Count; i++)
                    branches.VirtualTime[i] -= origin;
                // Blocks without code still executed at least the branch instruction: count 1.
                branches.ComputeInstructionPositions(i => blockIds is null ? 1 : Math.Max(1, code!.InstructionCount(blockIds[i])));
                CpuStates.Add(cpuStates, branches, rawMarkers.SwitchesFor(tid), origin);

                if (blockIds is not null)
                    totalInstructions += WriteBranches(dataDirectory, branches, blockIds, code!);
                totalBranches += branches.Count;
            }

            var thread = WriteThread(dataDirectory, tid, branches, frames, locations, origin, options, log);
            CpuStates.AddKernelEntries(cpuStates, tid, thread.FrameKind, thread.FrameParent, thread.FrameStart, thread.FrameDuration,
                thread.FrameName, thread.FrameInstruction, locations.Names.Values);
            rawMarkers.MapForThread(tid, branches, origin, decodeErrors, auxLosses);
            threads.Add(thread);
            totalFrames += frames.Count;
            branchesByTid.Remove(tid); // free memory early
        }

        code?.Write(dataDirectory);
        var markers = new JsonObject
        {
            ["decodeErrors"] = decodeErrors, // [tid, time, code, message, ip]
            ["auxLoss"] = auxLosses,         // [tid, time, cpu]
            ["cpuStates"] = cpuStates,       // [tid, start, end, kind, cpu, instruction]
        };
        var profile = BuildProfile(threads, locations);

        using (var names = File.Create(Path.Combine(dataDirectory, "names.json")))
            JsonSerializer.Serialize(names, locations.Names.Values, ReportJson.Default.ListString);
        WriteLocations(Path.Combine(dataDirectory, "locations.json"), locations);
        File.WriteAllText(Path.Combine(dataDirectory, "profile.json"), profile.ToJsonString());
        File.WriteAllText(Path.Combine(dataDirectory, "markers.json"), markers.ToJsonString());

        var manifest = new JsonObject
        {
            ["format"] = FormatVersion,
            ["source"] = Path.GetFullPath(parquetDirectory),
            ["created"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["timeOrigin"] = origin,
            ["frameRecordSize"] = FrameRecordSize,
            ["pixelsPerSpan"] = options.PixelsPerSpan,
            ["blockSize"] = options.BlockSize,
            ["instructions"] = code is not null,
            ["threads"] = new JsonArray(threads.Select(static t => t.ToJson()).ToArray<JsonNode?>()),
        };
        File.WriteAllText(Path.Combine(dataDirectory, "manifest.json"), manifest.ToJsonString());

        var bytes = Directory.EnumerateFiles(dataDirectory, "*", SearchOption.AllDirectories).Sum(static f => new FileInfo(f).Length);
        return new ReportSummary(threads.Count, totalFrames, totalBranches, totalInstructions, bytes);
    }

    /// <summary>Display name of a frame; synthetic interrupt frames (user-only traces) have no code location.</summary>
    static int NameOf(FrameRow frame, int location, LocationTable locations)
        => frame.Kind == (byte)StackFrameKind.Interrupt ? locations.Names.Intern("[interrupt]") : locations.NameId[location];

    sealed record FrameRow(
        ulong FrameId, ulong ParentFrameId, uint Tid, uint Depth, ulong StartTime, ulong EndTime,
        ulong StartTrace, ulong EndTrace, ulong LocationId, byte StartReason, byte EndReason, byte Kind);

    static Dictionary<uint, List<FrameRow>> ReadFrames(string path)
    {
        var result = new Dictionary<uint, List<FrameRow>>();
        if (!File.Exists(path))
            return result;

        using var stream = File.OpenRead(path);
        using var reader = StackFrameRowSchema.CreateRowReader(stream);
        foreach (var row in reader)
        {
            if (!result.TryGetValue(row.Tid, out var list))
                result[row.Tid] = list = [];

            list.Add(new FrameRow(row.FrameId, row.ParentFrameId, row.Tid, row.Depth, row.StartTime, row.EndTime,
                row.StartTrace, row.EndTrace, row.LocationId, row.StartReason, row.EndReason, row.Kind));
        }

        return result;
    }

    sealed class ThreadReport
    {
        public required uint Tid;
        public required uint Pid;
        public required string Name;
        public double Start;
        public double End;
        public int MaxDepth;
        public long FrameCount;
        public long BranchCount;
        public double LevelZeroSpan;
        public readonly List<(int Level, long Offset, int Count, double Start, double MaxEnd, double InstructionStart, double InstructionMaxEnd)> Blocks = [];
        public double Instructions;
        public double Cycles;
        public double[] BranchChunkInstructions = [];
        public long[] BranchChunkOffsets = [];
        public double[] BranchChunkStarts = [];
        public int BranchChunkSize;

        // For the profile: per frame name, duration, parent.
        public int[] FrameName = [];
        public bool[] FrameEntry = [];
        public double[] FrameDuration = [];
        public int[] FrameParent = [];
        public double[] FrameStart = [];
        public int[] FrameDepth = [];
        public byte[] FrameKind = [];
        public double[] FrameInstruction = [];

        public JsonObject ToJson() => new()
        {
            ["tid"] = Tid,
            ["pid"] = Pid,
            ["name"] = Name,
            ["start"] = Start,
            ["end"] = End,
            ["maxDepth"] = MaxDepth,
            ["frames"] = FrameCount,
            ["branches"] = BranchCount,
            ["levelZeroSpan"] = LevelZeroSpan,
            ["frameFile"] = $"t{Tid}.frames.bin",
            // [level, byteOffset, count, firstStart, maxEnd, firstInstruction, maxEndInstruction] per block, ordered by level then start.
            ["blocks"] = new JsonArray(Blocks.Select(static b => (JsonNode?)new JsonArray(b.Level, b.Offset, b.Count, b.Start, b.MaxEnd, b.InstructionStart, b.InstructionMaxEnd)).ToArray()),
            ["statsFile"] = $"t{Tid}.stats.bin",
            ["instructions"] = Instructions,
            ["cycles"] = Cycles,
            ["branchFile"] = BranchCount > 0 && BranchChunkOffsets.Length > 0 ? $"t{Tid}.branches.bin" : null,
            ["branchChunkSize"] = BranchChunkSize,
            // [byteOffset, firstVirtualTime, instructionsBefore] per chunk.
            ["branchChunks"] = new JsonArray(BranchChunkOffsets.Select((o, i) => (JsonNode?)new JsonArray(o, BranchChunkStarts[i], BranchChunkInstructions[i])).ToArray()),
        };
    }

    static ThreadReport WriteThread(
        string dataDirectory, uint tid, ThreadBranches? branches, List<FrameRow> frames,
        LocationTable locations, ulong origin, ReportOptions options, TextWriter log)
    {
        var report = new ThreadReport
        {
            Tid = tid,
            Pid = branches?.Pid ?? 0,
            Name = branches?.Comm ?? string.Empty,
            FrameCount = frames.Count,
            BranchCount = branches?.Count ?? 0,
            BranchChunkOffsets = branches?.ChunkOffsets ?? [],
            BranchChunkStarts = branches?.ChunkStarts ?? [],
            BranchChunkInstructions = branches?.ChunkInstructions ?? [],
            Instructions = branches is { Count: > 0 } ? branches.InstructionBefore[branches.Count] : 0,
            Cycles = branches is { Count: > 0 } ? branches.CyclesBefore[branches.Count] : 0,
            BranchChunkSize = BranchChunkSize,
        };

        var n = frames.Count;
        var start = new double[n];
        var end = new double[n];
        var startBranch = new int[n];
        var endBranch = new int[n];
        for (var i = 0; i < n; i++)
        {
            var frame = frames[i];
            if (branches is { Count: > 0 } && frame.StartTrace != 0)
            {
                startBranch[i] = branches.IndexOf(frame.StartTrace);
                endBranch[i] = Math.Max(startBranch[i], branches.IndexOf(frame.EndTrace));
                start[i] = branches.VirtualTime[startBranch[i]];
                end[i] = branches.VirtualTime[endBranch[i]];
            }
            else
            {
                start[i] = frame.StartTime - (double)origin;
                end[i] = frame.EndTime - (double)origin;
            }

            if (end[i] < start[i])
                end[i] = start[i];
        }

        report.Start = n == 0 ? 0 : start.Min();
        report.End = n == 0 ? 0 : end.Max();
        if (branches is { Count: > 0 })
        {
            report.Start = Math.Min(report.Start, branches.VirtualTime[0]);
            report.End = Math.Max(report.End, branches.VirtualTime[branches.Count - 1]);
        }

        report.MaxDepth = n == 0 ? 0 : (int)frames.Max(static f => f.Depth);
        var span = Math.Max(1, report.End - report.Start);
        var levelZeroSpan = Math.Pow(2, Math.Ceiling(Math.Log2(span)));
        report.LevelZeroSpan = levelZeroSpan;

        // Level of each frame: the first level whose blocks are fetched when the frame is >= ~1px.
        var level = new int[n];
        for (var i = 0; i < n; i++)
        {
            var duration = end[i] - start[i];
            level[i] = duration <= 0
                ? options.MaxLevel
                : Math.Clamp((int)Math.Ceiling(Math.Log2(levelZeroSpan / (options.PixelsPerSpan * duration))), 0, options.MaxLevel);
        }

        var order = Enumerable.Range(0, n).ToArray();
        Array.Sort(order, (a, b) => level[a] != level[b] ? level[a].CompareTo(level[b]) : start[a].CompareTo(start[b]));

        var frameIndexById = new Dictionary<ulong, int>(n);
        for (var i = 0; i < n; i++)
            frameIndexById[frames[i].FrameId] = i;
        var parent = new int[n];
        for (var i = 0; i < n; i++)
            parent[i] = frames[i].ParentFrameId != 0 && frameIndexById.TryGetValue(frames[i].ParentFrameId, out var p) ? p : -1;

        // Exact instruction counts: instructions executed between the frame's first and last branch.
        var hasInstructions = branches is { Count: > 0 };
        var startInstruction = new double[n];
        var inclusiveInstructions = new double[n];
        var inclusiveCycles = new double[n];
        var childInstructions = new double[n];
        if (hasInstructions)
        {
            for (var i = 0; i < n; i++)
            {
                startInstruction[i] = branches!.InstructionBefore[startBranch[i]];
                inclusiveInstructions[i] = branches.InstructionBefore[endBranch[i]] - startInstruction[i];
                inclusiveCycles[i] = branches.CyclesBefore[endBranch[i]] - branches.CyclesBefore[startBranch[i]];
            }

            for (var i = 0; i < n; i++)
                if (parent[i] >= 0)
                    childInstructions[parent[i]] += inclusiveInstructions[i];
        }

        using var statsOutput = new FileStream(Path.Combine(dataDirectory, $"t{tid}.stats.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var statsRecord = new byte[StatsRecordSize];

        using var output = new FileStream(Path.Combine(dataDirectory, $"t{tid}.frames.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var record = new byte[FrameRecordSize];
        for (var blockStart = 0; blockStart < n;)
        {
            var blockLevel = level[order[blockStart]];
            var blockEnd = blockStart;
            var maxEnd = double.MinValue;
            var maxEndInstruction = 0.0;
            var offset = output.Position;
            while (blockEnd < n && blockEnd - blockStart < options.BlockSize && level[order[blockEnd]] == blockLevel)
            {
                var i = order[blockEnd];
                var frame = frames[i];
                var location = (int)Math.Min(frame.LocationId, (ulong)(locations.Count - 1));
                var isEntry = locations.SymbolOffset[location] == 0 && frame.StartReason == (byte)StackFrameBoundaryReason.Call && !locations.IsOsr[location];
                byte flags = 0;
                if (isEntry) flags |= 1;
                if (frame.Kind == (byte)StackFrameKind.Kernel) flags |= 2;
                if (frame.Kind == (byte)StackFrameKind.Interrupt) flags |= 8;
                if (locations.IsJit[location]) flags |= 4;

                var span1 = record.AsSpan();
                BinaryPrimitives.WriteDoubleLittleEndian(span1, start[i]);
                BinaryPrimitives.WriteDoubleLittleEndian(span1[8..], end[i] - start[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(span1[16..], (uint)NameOf(frame, location, locations));
                BinaryPrimitives.WriteUInt32LittleEndian(span1[20..], (uint)frame.FrameId);
                BinaryPrimitives.WriteUInt32LittleEndian(span1[24..], (uint)location);
                BinaryPrimitives.WriteUInt16LittleEndian(span1[28..], (ushort)Math.Min(frame.Depth, ushort.MaxValue));
                span1[30] = flags;
                span1[31] = (byte)(frame.StartReason | (frame.EndReason << 4));
                output.Write(record);

                var stats = statsRecord.AsSpan();
                BinaryPrimitives.WriteDoubleLittleEndian(stats, startInstruction[i]);
                BinaryPrimitives.WriteDoubleLittleEndian(stats[8..], inclusiveInstructions[i]);
                BinaryPrimitives.WriteSingleLittleEndian(stats[16..], (float)Math.Max(0, inclusiveInstructions[i] - childInstructions[i]));
                BinaryPrimitives.WriteSingleLittleEndian(stats[20..], (float)inclusiveCycles[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(stats[24..], (uint)startBranch[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(stats[28..], (uint)(endBranch[i] - startBranch[i]));
                statsOutput.Write(statsRecord);

                maxEnd = Math.Max(maxEnd, end[i]);
                maxEndInstruction = Math.Max(maxEndInstruction, startInstruction[i] + inclusiveInstructions[i]);
                blockEnd++;
            }

            report.Blocks.Add((blockLevel, offset, blockEnd - blockStart, start[order[blockStart]], maxEnd, startInstruction[order[blockStart]], maxEndInstruction));
            blockStart = blockEnd;
        }

        // Keep what the profile needs.
        report.FrameName = new int[n];
        report.FrameEntry = new bool[n];
        report.FrameDuration = new double[n];
        report.FrameParent = new int[n];
        report.FrameStart = start;
        report.FrameDepth = new int[n];
        report.FrameKind = new byte[n];
        report.FrameInstruction = startInstruction;
        for (var i = 0; i < n; i++)
        {
            var frame = frames[i];
            var location = (int)Math.Min(frame.LocationId, (ulong)(locations.Count - 1));
            report.FrameName[i] = NameOf(frame, location, locations);
            report.FrameKind[i] = frame.Kind;
            report.FrameEntry[i] = locations.SymbolOffset[location] == 0 && frame.StartReason == (byte)StackFrameBoundaryReason.Call && !locations.IsOsr[location];
            report.FrameDuration[i] = end[i] - start[i];
            report.FrameParent[i] = parent[i];
            report.FrameDepth[i] = (int)frame.Depth;
        }

        log.WriteLine($"report: tid {tid}: {n:N0} frames in {report.Blocks.Count:N0} blocks, {report.BranchCount:N0} branches");
        return report;
    }

    public const int BranchChunkSize = 16384;
    public const int BranchRecordSize = 16;

    /// <summary>
    /// Branch records in trace order, in chunks of <see cref="BranchChunkSize"/>:
    /// f64 virtual time, u32 code block executed after the branch (0 = unknown), u16 flags, u16 reserved.
    /// </summary>
    static long WriteBranches(string dataDirectory, ThreadBranches branches, int[] blockIds, CodeBlocks code)
    {
        long instructions = 0;
        var chunks = (branches.Count + BranchChunkSize - 1) / BranchChunkSize;
        branches.ChunkOffsets = new long[chunks];
        branches.ChunkStarts = new double[chunks];
        branches.ChunkInstructions = new double[chunks];
        using var output = new FileStream(Path.Combine(dataDirectory, $"t{branches.Tid}.branches.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var record = new byte[BranchRecordSize];
        for (var i = 0; i < branches.Count; i++)
        {
            if (i % BranchChunkSize == 0)
            {
                branches.ChunkOffsets[i / BranchChunkSize] = output.Position;
                branches.ChunkStarts[i / BranchChunkSize] = branches.VirtualTime[i];
                branches.ChunkInstructions[i / BranchChunkSize] = branches.InstructionBefore[i];
            }

            var span = record.AsSpan();
            BinaryPrimitives.WriteDoubleLittleEndian(span, branches.VirtualTime[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)blockIds[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(span[12..], (ushort)branches.Flags[i]);
            output.Write(record);
            instructions += code.InstructionCount(blockIds[i]);
        }

        return instructions;
    }

    static JsonObject BuildProfile(List<ThreadReport> threads, LocationTable locations)
    {
        var names = locations.Names.Values.Count;
        var calls = new long[names];
        var frames = new long[names];
        var self = new double[names];
        var inclusive = new double[names];
        var maxCall = new double[names];
        var maxTid = new uint[names];
        var maxStart = new double[names];

        foreach (var thread in threads)
        {
            var n = thread.FrameName.Length;
            var childTime = new double[n];
            for (var i = 0; i < n; i++)
            {
                if (thread.FrameParent[i] >= 0)
                    childTime[thread.FrameParent[i]] += thread.FrameDuration[i];
            }

            // Inclusive time without double counting recursion: skip frames with a same-name ancestor.
            var active = new Dictionary<int, int>();
            var stack = new List<int>();
            var order = Enumerable.Range(0, n).ToArray();
            Array.Sort(order, (a, b) =>
            {
                var c = thread.FrameStart[a].CompareTo(thread.FrameStart[b]);
                return c != 0 ? c : thread.FrameDepth[a].CompareTo(thread.FrameDepth[b]);
            });

            foreach (var i in order)
            {
                while (stack.Count > 0 && !IsAncestor(thread, stack[^1], i))
                {
                    var popped = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    if (--active[thread.FrameName[popped]] == 0)
                        active.Remove(thread.FrameName[popped]);
                }

                var name = thread.FrameName[i];
                var duration = thread.FrameDuration[i];
                frames[name]++;
                if (thread.FrameEntry[i])
                    calls[name]++;
                self[name] += Math.Max(0, duration - childTime[i]);
                if (duration >= maxCall[name])
                {
                    maxCall[name] = duration;
                    maxTid[name] = thread.Tid;
                    maxStart[name] = thread.FrameStart[i];
                }
                if (!active.ContainsKey(name))
                    inclusive[name] += duration;

                active[name] = active.GetValueOrDefault(name) + 1;
                stack.Add(i);
            }
        }

        var rows = Enumerable.Range(0, names)
            .Where(i => frames[i] > 0)
            .OrderByDescending(i => self[i])
            .Select(i => (JsonNode?)new JsonArray(i, calls[i], frames[i], Math.Round(self[i], 1), Math.Round(inclusive[i], 1), Math.Round(maxCall[i], 1), maxTid[i], maxStart[i]))
            .ToArray();

        return new JsonObject
        {
            ["columns"] = new JsonArray("nameId", "calls", "frames", "selfNs", "inclusiveNs", "maxCallNs", "maxCallTid", "maxCallStart"),
            ["rows"] = new JsonArray(rows),
        };
    }

    static bool IsAncestor(ThreadReport thread, int candidate, int frame)
    {
        for (var p = thread.FrameParent[frame]; p >= 0; p = thread.FrameParent[p])
        {
            if (p == candidate)
                return true;
            if (thread.FrameDepth[p] < thread.FrameDepth[candidate])
                return false;
        }

        return false;
    }

    static void WriteLocations(string path, LocationTable locations)
    {
        var json = new JsonObject
        {
            ["dsos"] = new JsonArray(locations.Dsos.Values.Select(static v => (JsonNode?)v).ToArray()),
            ["tiers"] = new JsonArray(locations.Tiers.Values.Select(static v => (JsonNode?)v).ToArray()),
            ["files"] = new JsonArray(locations.Files.Values.Select(static v => (JsonNode?)v).ToArray()),
            // Columnar, indexed by location id.
            ["name"] = new JsonArray(locations.NameId.Select(static v => (JsonNode?)v).ToArray()),
            ["dso"] = new JsonArray(locations.DsoId.Select(static v => (JsonNode?)v).ToArray()),
            ["tier"] = new JsonArray(locations.TierId.Select(static v => (JsonNode?)v).ToArray()),
            ["file"] = new JsonArray(locations.FileId.Select(static v => (JsonNode?)v).ToArray()),
            ["line"] = new JsonArray(locations.Line.Select(static v => (JsonNode?)v).ToArray()),
            ["offset"] = new JsonArray(locations.SymbolOffset.Select(static v => (JsonNode?)v).ToArray()),
            ["address"] = new JsonArray(locations.RelativeAddress.Select(static v => (JsonNode?)$"{v:x}").ToArray()),
        };
        File.WriteAllText(path, json.ToJsonString());
    }

    static uint? ParsePrefixed(string? path, string prefix)
    {
        var name = Path.GetFileName(path);
        return name is not null && name.StartsWith(prefix, StringComparison.Ordinal) && uint.TryParse(name[prefix.Length..], out var value)
            ? value
            : null;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<string>))]
partial class ReportJson : System.Text.Json.Serialization.JsonSerializerContext;
