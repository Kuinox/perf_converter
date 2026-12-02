using PerfConverter.PerfStructs;
using Plank.Reading;
using Plank.Schema;
using Plank.Writing;
using System.Runtime.InteropServices;
using Temp.Schema;
using Temp.Schema.Schema;

namespace StackFixer;

class Program
{
    static int Main(string[] args)
    {
        if (args.Length is < 1 or > 2)
        {
            Console.Error.WriteLine("Usage: StackFixer <parquet_output> [stack_frames.parquet]");
            return 1;
        }

        try
        {
            var outputFile = args.Length == 2 ? args[1] : null;
            var summary = StackFrameReconstruction.Run(args[0], outputFile, Console.Out);
            Console.WriteLine(summary);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }
}

/// <summary>
/// Rebuilds call stacks from the Intel PT branch parquet files written by the PerfConverter dlfilter
/// and writes them to <c>stack_frames.parquet</c>.
/// </summary>
public static class StackFrameReconstruction
{
    public const string DefaultFileName = "stack_frames.parquet";

    /// <summary>Reconstructs stack frames and returns a one-line summary.</summary>
    public static string Run(string inputFolder, string? outputFile = null, TextWriter? log = null)
    {
        outputFile ??= Path.Combine(inputFolder, DefaultFileName);
        if (!Directory.Exists(inputFolder))
            throw new DirectoryNotFoundException($"Input folder does not exist: {inputFolder}");

        if (File.Exists(outputFile))
            File.Delete(outputFile);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFile))!);
        using var output = File.Create(outputFile);
        var writerOptions = new ParquetWriterOptions { Compression = CompressionKind.Snappy };
        var writer = StackFrameRowSchema.CreateRowWriter(output, writerOptions);
        var processor = new StackReconstructionProcessor(log ?? TextWriter.Null);
        processor.Process(inputFolder);
        processor.WriteRows(writer);
        writer.Complete();

        return $"Wrote {outputFile}. Frames: {processor.Frames}, calls: {processor.Calls}, ignored calls: {processor.IgnoredCalls}, returns: {processor.Returns}, skipped returns: {processor.SkippedReturns}, ignored returns: {processor.IgnoredReturns}, resyncs: {processor.Resyncs}, unwound frames: {processor.UnwoundFrames}, interrupts: {processor.Interrupts}, trace clips: {processor.TraceClips}, aux losses: {processor.AuxLossesApplied}";
    }
}

sealed class StackReconstructionProcessor(TextWriter log)
{
    public ulong Frames { get; private set; }
    public ulong Calls { get; private set; }
    public ulong Returns { get; private set; }
    public ulong SkippedReturns { get; private set; }
    public ulong TraceClips { get; private set; }
    public ulong AuxLossesApplied { get; private set; }
    public ulong Resyncs { get; private set; }
    public ulong UnwoundFrames { get; private set; }
    public ulong Interrupts { get; private set; }
    public ulong IgnoredReturns { get; private set; }
    public ulong IgnoredCalls { get; private set; }

    ulong _nextFrameId = 1;
    IReadOnlyDictionary<uint, Queue<AuxLossRow>> _auxLosses = new Dictionary<uint, Queue<AuxLossRow>>();
    IReadOnlyDictionary<ulong, SourceLocationKey> _sourceLocations = new Dictionary<ulong, SourceLocationKey>();
    IReadOnlyDictionary<FunctionKey, ulong> _functionEntries = new Dictionary<FunctionKey, ulong>();
    readonly List<StackFrameOutput> _frames = [];

    public void Process(string inputDirectory)
    {
        _auxLosses = AuxLossParquetReader.ReadByTid(inputDirectory, log);
        _sourceLocations = SourceLocationParquetReader.Read(inputDirectory);
        _functionEntries = SourceLocationParquetReader.GetFunctionEntries(_sourceLocations.Values);

        foreach (var group in DiscoverBranchFiles(inputDirectory))
            ProcessThread(group.Tid, group.Files);
    }

    public void WriteRows(StackFrameRowSchema.PipelineWriter writer)
    {
        foreach (var frame in NormalizeDepths(_frames))
        {
            var row = writer.GetRow();
            row.FrameId = frame.FrameId;
            row.Tid = frame.Tid;
            row.Depth = frame.Depth;
            row.StartTime = frame.StartTime;
            row.EndTime = frame.EndTime;
            row.StartTrace = frame.StartTrace;
            row.EndTrace = frame.EndTrace;
            row.LocationId = frame.LocationId;
            row.StartCpu = frame.StartCpu;
            row.EndCpu = frame.EndCpu;
            row.StartReason = (byte)frame.StartReason;
            row.EndReason = (byte)frame.EndReason;
            row.Kind = (byte)frame.Kind;
            row.ParentFrameId = frame.ParentFrameId;
        }
    }

    void ProcessThread(uint tid, IReadOnlyList<string> branchFiles)
    {
        var state = new ThreadStackState(tid);
        var auxLosses = _auxLosses.TryGetValue(tid, out var losses)
            ? losses
            : new Queue<AuxLossRow>();

        foreach (var branchFile in branchFiles)
        {
            log.WriteLine($"Reconstructing tid={tid} from {branchFile}...");
            foreach (var row in TraceParquetReader.ReadRows(branchFile))
            {
                ApplyAuxLossesBefore(row, state, auxLosses);
                ProcessBranchRow(state, row);
                state.LastTime = row.Time;
                state.LastTrace = row.Id;
                state.LastCpu = row.Cpu;
                state.SeenRows = true;
            }
        }

        ApplyRemainingAuxLosses(state, auxLosses);
        CloseActiveIntervals(state, state.LastTime, state.LastTrace, state.LastCpu, StackFrameBoundaryReason.EndOfInput);
    }

    void ApplyAuxLossesBefore(TraceRow row, ThreadStackState state, Queue<AuxLossRow> auxLosses)
    {
        while (auxLosses.TryPeek(out var loss) && loss.Time < row.Time)
        {
            auxLosses.Dequeue();
            ApplyAuxLoss(state, loss);
        }
    }

    void ApplyRemainingAuxLosses(ThreadStackState state, Queue<AuxLossRow> auxLosses)
    {
        while (auxLosses.TryDequeue(out var loss))
            ApplyAuxLoss(state, loss);
    }

    void ApplyAuxLoss(ThreadStackState state, AuxLossRow loss)
    {
        AuxLossesApplied++;
        var endTrace = state.SeenRows ? state.LastTrace : 0;
        var endCpu = state.SeenRows ? state.LastCpu : loss.Cpu;
        CloseActiveIntervals(state, loss.Time, endTrace, endCpu, StackFrameBoundaryReason.AuxLoss);
        foreach (var stack in state.Stacks)
        {
            stack.OpenFrames.Clear();
            stack.IsActive = false;
        }
        state.ActiveKind = null;
    }

    void ProcessBranchRow(ThreadStackState state, TraceRow row)
    {
        var flags = (DLFilterFlag)row.Flags;
        // One stack per thread: kernel code (traced with --kernel) and interrupts nest under the user frame they
        // interrupted instead of suspending it.
        var kind = GetStackKind(row);
        SwitchActiveStack(state, row, kind);
        var stack = state.GetStack(kind);

        // Back in user mode: the kernel frames on top of the stack are over (iret/sysret are not plain returns).
        if (row.CpuMode == PerfCpuMode.User)
            CloseTopFrames(stack, row, static frame => frame.Kind == StackFrameKind.Kernel);

        var traceBegin = (flags & DLFilterFlag.PERF_DLFILTER_FLAG_TRACE_BEGIN) != 0;
        var traceEnd = (flags & DLFilterFlag.PERF_DLFILTER_FLAG_TRACE_END) != 0;
        var isCallFlag = (flags & DLFilterFlag.PERF_DLFILTER_FLAG_CALL) != 0;
        if (traceBegin)
        {
            ResumeTrace(state);
            // The trace resumes where it stopped: end the interrupt / syscall frames that covered the gap.
            CloseTopFrames(stack, row, frame => frame.Kind == StackFrameKind.Interrupt || IsKernelGap(frame.LocationId));
            if (!isCallFlag)
                return; // 'tr strt' marks where decoding resumes; it is not a branch of the program
        }

        if (traceEnd && !isCallFlag)
        {
            // 'tr end': the trace stops (kernel entry when only user space is traced). Not a return: the frame goes on.
            if ((flags & DLFilterFlag.PERF_DLFILTER_FLAG_ASYNC) != 0 && state.TraceActive)
            {
                stack.OpenFrames.Add(new OpenStackFrame(row.Tid, StackFrameKind.Interrupt, 0, row.Time, row.Id, row.Cpu, StackFrameBoundaryReason.Call));
                Interrupts++;
            }

            SuspendTrace(state, row);
            return;
        }

        var callee = GetLocation(row.AddressLocationId);
        // An asynchronous branch into the kernel (interrupt, fault: traced with --kernel) enters its handler like a call.
        var isAsyncKernelEntry = (flags & DLFilterFlag.PERF_DLFILTER_FLAG_ASYNC) != 0 && callee.IsKernel && row.CpuMode == PerfCpuMode.User;
        var isCall = isAsyncKernelEntry || IsCallBranch(row, flags);
        if (isCall)
        {
            Calls++;
            if (!isAsyncKernelEntry && !IsStackCall(row))
            {
                IgnoredCalls++;
                return;
            }

            SynchronizeCaller(stack, row);
            var locationId = row.AddressLocationId != 0 ? row.AddressLocationId : row.IpLocationId;
            var frame = new OpenStackFrame(
                Tid: row.Tid,
                Kind: GetLocation(locationId).IsKernel ? StackFrameKind.Kernel : StackFrameKind.User,
                LocationId: locationId,
                ActiveStartTime: row.Time,
                ActiveStartTrace: row.Id,
                ActiveStartCpu: row.Cpu,
                StartReason: StackFrameBoundaryReason.Call);
            stack.OpenFrames.Add(frame);
        }

        if (!isCall && IsReturnBranch(row, flags))
        {
            Returns++;
            ProcessReturn(stack, row);
        }

        if ((flags & DLFilterFlag.PERF_DLFILTER_FLAG_TRACE_END) != 0)
            SuspendTrace(state, row);
    }

    bool IsStackCall(TraceRow row)
    {
        var caller = GetLocation(row.IpLocationId);
        var callee = GetLocation(row.AddressLocationId);
        if (!caller.IsSameFunction(callee))
            return true;

        return IsFunctionEntry(callee);
    }

    bool IsCallBranch(TraceRow row, DLFilterFlag flags)
    {
        if ((flags & DLFilterFlag.PERF_DLFILTER_FLAG_CALL) != 0)
            return true;

        var caller = GetLocation(row.IpLocationId);
        var callee = GetLocation(row.AddressLocationId);
        return !caller.IsSameFunction(callee) && IsFunctionEntry(callee);
    }

    bool IsReturnBranch(TraceRow row, DLFilterFlag flags)
    {
        if ((flags & DLFilterFlag.PERF_DLFILTER_FLAG_RETURN) != 0)
            return true;

        var source = GetLocation(row.IpLocationId);
        var target = GetLocation(row.AddressLocationId);
        return !source.IsSameFunction(target) && !IsFunctionEntry(target);
    }

    bool IsFunctionEntry(SourceLocationKey location)
        => _functionEntries.TryGetValue(location.Function, out var entryAddress) &&
           location.RelativeAddress == entryAddress;

    /// <summary>All frames of a thread live on one stack; their kind comes from their code (user, kernel, interrupt).</summary>
    static StackFrameKind GetStackKind(TraceRow row) => StackFrameKind.User;

    /// <summary>A syscall frame of a user-only trace: a call into the untraced kernel (no module, address 0).</summary>
    bool IsKernelGap(ulong locationId)
    {
        var location = GetLocation(locationId);
        return string.IsNullOrEmpty(location.Dso) && location.RelativeAddress == 0;
    }

    /// <summary>Pops the frames on top of the stack matching the predicate, ending them at this row.</summary>
    void CloseTopFrames(StackDomainState stack, TraceRow row, Func<OpenStackFrame, bool> predicate)
    {
        while (stack.OpenFrames.Count > 0 && predicate(stack.OpenFrames[^1]))
        {
            var index = stack.OpenFrames.Count - 1;
            var frame = stack.OpenFrames[index];
            stack.OpenFrames.RemoveAt(index);
            WriteFrame(frame, checked((uint)index), row.Time, row.Id, row.Cpu, StackFrameBoundaryReason.Return);
        }
    }

    void SwitchActiveStack(ThreadStackState state, TraceRow row, StackFrameKind kind)
    {
        if (state.ActiveKind == kind)
            return;

        if (state.ActiveKind is { } activeKind)
        {
            var activeStack = state.GetStack(activeKind);
            SuspendStack(activeStack, row.Time, row.Id, row.Cpu, StackFrameBoundaryReason.TraceEnd);
            activeStack.IsActive = false;
        }

        state.ActiveKind = kind;
        ResumeStack(state.GetStack(kind), row.Time, row.Id, row.Cpu);
    }

    void SuspendStack(
        StackDomainState stack,
        ulong endTime,
        ulong endTrace,
        uint endCpu,
        StackFrameBoundaryReason endReason)
    {
        if (!stack.IsActive)
            return;

        for (var i = stack.OpenFrames.Count - 1; i >= 0; i--)
        {
            var frame = stack.OpenFrames[i];
            WriteFrame(frame, checked((uint)i), endTime, endTrace, endCpu, endReason);
        }
    }

    static void ResumeStack(StackDomainState stack, ulong startTime, ulong startTrace, uint startCpu)
    {
        stack.IsActive = true;
        for (var i = 0; i < stack.OpenFrames.Count; i++)
        {
            var frame = stack.OpenFrames[i];
            stack.OpenFrames[i] = frame with
            {
                ActiveStartTime = startTime,
                ActiveStartTrace = startTrace,
                ActiveStartCpu = startCpu,
                StartReason = StackFrameBoundaryReason.TraceResume
            };
        }
    }

    void ProcessReturn(StackDomainState state, TraceRow row)
    {
        if (state.OpenFrames.Count == 0)
        {
            SkippedReturns++;
            return;
        }

        var returnSource = GetLocation(row.IpLocationId);
        var returnTarget = GetLocation(row.AddressLocationId);
        if (returnSource.IsSameFunction(returnTarget) && !IsRecursiveReturn(state, returnSource))
        {
            IgnoredReturns++;
            return;
        }

        var frameIndex = FindReturningFrame(state, row.IpLocationId);
        if (frameIndex < 0)
        {
            if (state.OpenFrames.Count > 1)
            {
                var topIndex = state.OpenFrames.Count - 1;
                var unmatchedFrame = state.OpenFrames[topIndex];
                state.OpenFrames.RemoveAt(topIndex);
                WriteFrame(unmatchedFrame, checked((uint)topIndex), row.Time, row.Id, row.Cpu, StackFrameBoundaryReason.Return);
                Resyncs++;
                return;
            }

            SkippedReturns++;
            return;
        }

        if (frameIndex != state.OpenFrames.Count - 1)
        {
            UnwindAbove(state, frameIndex, row);
            Resyncs++;
        }

        var frame = state.OpenFrames[frameIndex];
        state.OpenFrames.RemoveAt(frameIndex);
        WriteFrame(frame, checked((uint)frameIndex), row.Time, row.Id, row.Cpu, StackFrameBoundaryReason.Return);
    }

    /// <summary>
    /// Closes the frames above <paramref name="index"/> that never returned by themselves, at the current row,
    /// instead of discarding them: the calls happened, only their exit is inferred.
    /// </summary>
    void UnwindAbove(StackDomainState state, int index, TraceRow row)
    {
        for (var i = state.OpenFrames.Count - 1; i > index; i--)
        {
            WriteFrame(state.OpenFrames[i], checked((uint)i), row.Time, row.Id, row.Cpu, StackFrameBoundaryReason.Unwound);
            UnwoundFrames++;
        }

        state.OpenFrames.RemoveRange(index + 1, state.OpenFrames.Count - index - 1);
    }

    void SynchronizeCaller(StackDomainState state, TraceRow row)
    {
        var caller = GetLocation(row.IpLocationId);
        var callee = GetLocation(row.AddressLocationId);
        if (caller.IsSameFunction(callee))
            return;

        var callerIndex = FindReturningFrame(state, row.IpLocationId);
        if (callerIndex >= 0)
        {
            if (callerIndex != state.OpenFrames.Count - 1)
            {
                UnwindAbove(state, callerIndex, row);
                Resyncs++;
            }

            return;
        }

        if (string.IsNullOrEmpty(caller.Symbol))
            return;

        state.OpenFrames.Add(new OpenStackFrame(
            Tid: row.Tid,
            Kind: caller.IsKernel ? StackFrameKind.Kernel : StackFrameKind.User,
            LocationId: row.IpLocationId,
            ActiveStartTime: row.Time,
            ActiveStartTrace: row.Id,
            ActiveStartCpu: row.Cpu,
            StartReason: StackFrameBoundaryReason.Call));
        Resyncs++;
    }

    bool IsRecursiveReturn(StackDomainState state, SourceLocationKey returnLocation)
    {
        if (state.OpenFrames.Count < 2)
            return false;

        var top = GetLocation(state.OpenFrames[^1].LocationId);
        var parent = GetLocation(state.OpenFrames[^2].LocationId);
        return top.IsSameFunction(returnLocation) && parent.IsSameFunction(returnLocation);
    }

    int FindReturningFrame(StackDomainState state, ulong returnLocationId)
    {
        for (var i = state.OpenFrames.Count - 1; i >= 0; i--)
        {
            if (IsSameFunction(state.OpenFrames[i].LocationId, returnLocationId))
                return i;
        }

        return -1;
    }

    bool IsSameFunction(ulong frameLocationId, ulong returnLocationId)
    {
        if (frameLocationId == 0 || returnLocationId == 0)
            return frameLocationId == returnLocationId;

        if (frameLocationId == returnLocationId)
            return true;

        var frameLocation = GetLocation(frameLocationId);
        var returnLocation = GetLocation(returnLocationId);
        return frameLocation.IsSameFunction(returnLocation);
    }

    SourceLocationKey GetLocation(ulong locationId)
        => _sourceLocations.TryGetValue(locationId, out var location) ? location : default;

    void ResumeTrace(ThreadStackState state)
    {
        if (state.TraceActive)
            return;

        state.TraceActive = true;
    }

    void SuspendTrace(ThreadStackState state, TraceRow row)
    {
        if (!state.TraceActive)
            return;

        TraceClips++;
        state.TraceActive = false;
    }

    void CloseActiveIntervals(
        ThreadStackState state,
        ulong endTime,
        ulong endTrace,
        uint endCpu,
        StackFrameBoundaryReason endReason)
    {
        foreach (var stack in state.Stacks)
        {
            SuspendStack(stack, endTime, endTrace, endCpu, endReason);
        }
    }

    void WriteFrame(
        OpenStackFrame frame,
        uint depth,
        ulong endTime,
        ulong endTrace,
        uint endCpu,
        StackFrameBoundaryReason endReason)
    {
        if (endTime < frame.ActiveStartTime)
            endTime = frame.ActiveStartTime;
        if (endTrace == 0)
            endTrace = frame.ActiveStartTrace;

        if (endReason is not StackFrameBoundaryReason.Return
            and not StackFrameBoundaryReason.TraceEnd
            and not StackFrameBoundaryReason.AuxLoss
            and not StackFrameBoundaryReason.EndOfInput
            and not StackFrameBoundaryReason.Unwound)
            return;

        _frames.Add(new StackFrameOutput(
            FrameId: _nextFrameId++,
            Tid: frame.Tid,
            Kind: frame.Kind,
            Depth: depth,
            StartTime: frame.ActiveStartTime,
            EndTime: endTime,
            StartTrace: frame.ActiveStartTrace,
            EndTrace: endTrace,
            LocationId: frame.LocationId,
            StartCpu: frame.ActiveStartCpu,
            EndCpu: endCpu,
            StartReason: frame.StartReason,
            EndReason: endReason));
        Frames++;
    }

    static IEnumerable<StackFrameOutput> NormalizeDepths(IEnumerable<StackFrameOutput> frames)
    {
        foreach (var group in frames.GroupBy(static frame => frame.Tid).OrderBy(static group => group.Key))
        {
            var active = new List<StackFrameOutput>();
            foreach (var frame in group.OrderBy(static frame => frame, StackFrameStartComparer.Instance))
            {
                active.RemoveAll(open => EndsBeforeOrAt(open, frame));
                active.RemoveAll(open => !Contains(open, frame));

                var usedDepths = active.Select(static open => open.Depth).ToHashSet();
                var depth = 0u;
                while (usedDepths.Contains(depth))
                    depth++;

                // Every active frame contains this one, so the one just above it in depth is its caller.
                var parentFrameId = 0UL;
                if (depth > 0)
                {
                    foreach (var open in active)
                    {
                        if (open.Depth == depth - 1)
                        {
                            parentFrameId = open.FrameId;
                            break;
                        }
                    }
                }

                var normalized = frame with { Depth = depth, ParentFrameId = parentFrameId };
                active.Add(normalized);
                yield return normalized;
            }
        }
    }

    static bool EndsBeforeOrAt(StackFrameOutput open, StackFrameOutput next)
        => open.EndTime < next.StartTime ||
           (open.EndTime == next.StartTime && open.EndTrace <= next.StartTrace);

    static bool Contains(StackFrameOutput outer, StackFrameOutput inner)
        => outer.EndTime > inner.EndTime ||
           (outer.EndTime == inner.EndTime && outer.EndTrace >= inner.EndTrace);

    static IReadOnlyList<ThreadBranchFiles> DiscoverBranchFiles(string inputDirectory)
    {
        return Directory.EnumerateFiles(inputDirectory, "branches.parquet", SearchOption.AllDirectories)
            .Select(path => new
            {
                Path = path,
                Tid = TryParsePrefixedUInt(new DirectoryInfo(Path.GetDirectoryName(path)!).Name, "tid=")
            })
            .Where(item => item.Tid.HasValue)
            .GroupBy(item => item.Tid!.Value)
            .OrderBy(group => group.Key)
            .Select(group => new ThreadBranchFiles(
                group.Key,
                group.Select(item => item.Path).Order(StringComparer.Ordinal).ToArray()))
            .ToArray();
    }

    static uint? TryParsePrefixedUInt(string? value, string prefix)
    {
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) ||
            !uint.TryParse(value[prefix.Length..], out var parsed))
        {
            return null;
        }

        return parsed;
    }

    readonly record struct ThreadBranchFiles(uint Tid, IReadOnlyList<string> Files);

    readonly record struct TraceRow(
        ulong Id,
        uint Tid,
        ulong Time,
        uint Cpu,
        uint Flags,
        PerfCpuMode CpuMode,
        ulong IpLocationId,
        ulong AddressLocationId);

    readonly record struct AuxLossRow(ulong Time, uint Tid, uint Cpu);

    readonly record struct FunctionKey(string Dso, string Symbol);

    readonly record struct SourceLocationKey(string Dso, ulong RelativeAddress, string Symbol, bool IsKernel = false)
    {
        public FunctionKey Function => new(Dso, Symbol);

        public bool IsSameFunction(SourceLocationKey other)
            => !string.IsNullOrEmpty(Dso) &&
               !string.IsNullOrEmpty(Symbol) &&
               string.Equals(Dso, other.Dso, StringComparison.Ordinal) &&
               string.Equals(Symbol, other.Symbol, StringComparison.Ordinal);
    }

    readonly record struct OpenStackFrame(
        uint Tid,
        StackFrameKind Kind,
        ulong LocationId,
        ulong ActiveStartTime,
        ulong ActiveStartTrace,
        uint ActiveStartCpu,
        StackFrameBoundaryReason StartReason);

    readonly record struct StackFrameOutput(
        ulong FrameId,
        uint Tid,
        StackFrameKind Kind,
        uint Depth,
        ulong StartTime,
        ulong EndTime,
        ulong StartTrace,
        ulong EndTrace,
        ulong LocationId,
        uint StartCpu,
        uint EndCpu,
        StackFrameBoundaryReason StartReason,
        StackFrameBoundaryReason EndReason,
        ulong ParentFrameId = 0);

    sealed class ThreadStackState(uint tid)
    {
        public uint Tid { get; } = tid;
        public StackDomainState UserStack { get; } = new(StackFrameKind.User);
        public StackDomainState KernelStack { get; } = new(StackFrameKind.Kernel);
        public StackDomainState[] Stacks => [UserStack, KernelStack];
        public bool TraceActive { get; set; } = true;
        public StackFrameKind? ActiveKind { get; set; }
        public bool SeenRows { get; set; }
        public ulong LastTime { get; set; }
        public ulong LastTrace { get; set; }
        public uint LastCpu { get; set; }

        public StackDomainState GetStack(StackFrameKind kind)
            => kind == StackFrameKind.Kernel ? KernelStack : UserStack;
    }

    sealed class StackDomainState(StackFrameKind kind)
    {
        public StackFrameKind Kind { get; } = kind;
        public bool IsActive { get; set; }
        public List<OpenStackFrame> OpenFrames { get; } = [];
    }

    enum PerfCpuMode : byte
    {
        Kernel = 1,
        User = 2
    }

    static class TraceParquetReader
    {
        public static IEnumerable<TraceRow> ReadRows(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = TraceSampleRowSchema.CreateRowReader(stream, Projection);
            while (reader.MoveNext())
                yield return Read(reader);
        }

        static readonly TraceSampleRowSchema.Projection Projection =
            TraceSampleRowSchema.Projection.Id |
            TraceSampleRowSchema.Projection.Tid |
            TraceSampleRowSchema.Projection.Time |
            TraceSampleRowSchema.Projection.Cpu |
            TraceSampleRowSchema.Projection.Flags |
            TraceSampleRowSchema.Projection.Cpumode |
            TraceSampleRowSchema.Projection.IpLocationId |
            TraceSampleRowSchema.Projection.AddressLocationId;

        static TraceRow Read(TraceSampleRowSchema.RowReader reader)
        {
            var row = reader.Current;
            return new TraceRow(
                Id: row.Id,
                Tid: row.Tid,
                Time: row.Time,
                Cpu: row.Cpu,
                Flags: row.Flags,
                CpuMode: (PerfCpuMode)row.Cpumode,
                IpLocationId: row.IpLocationId,
                AddressLocationId: row.AddressLocationId);
        }
    }

    sealed class StackFrameStartComparer : IComparer<StackFrameOutput>
    {
        public static StackFrameStartComparer Instance { get; } = new();

        public int Compare(StackFrameOutput left, StackFrameOutput right)
        {
            var compare = left.StartTime.CompareTo(right.StartTime);
            if (compare != 0)
                return compare;

            compare = left.StartTrace.CompareTo(right.StartTrace);
            if (compare != 0)
                return compare;

            compare = right.EndTime.CompareTo(left.EndTime);
            if (compare != 0)
                return compare;

            compare = right.EndTrace.CompareTo(left.EndTrace);
            if (compare != 0)
                return compare;

            return left.FrameId.CompareTo(right.FrameId);
        }
    }

    static class AuxLossParquetReader
    {
        public static IReadOnlyDictionary<uint, Queue<AuxLossRow>> ReadByTid(string inputDirectory, TextWriter log)
        {
            var path = FindAuxLossFile(inputDirectory);
            if (path is null)
                return new Dictionary<uint, Queue<AuxLossRow>>();

            var rows = ReadRows(path)
                .GroupBy(row => row.Tid)
                .ToDictionary(
                    group => group.Key,
                    group => new Queue<AuxLossRow>(group.OrderBy(row => row.Time)));
            log.WriteLine($"Loaded {rows.Sum(pair => pair.Value.Count)} AUX loss entries from {path}");
            return rows;
        }

        static string? FindAuxLossFile(string inputDirectory)
        {
            var path = Path.Combine(inputDirectory, "aux_loss.parquet");
            if (File.Exists(path))
                return path;

            var directory = new DirectoryInfo(inputDirectory);
            while (directory.Parent is not null)
            {
                path = Path.Combine(directory.Parent.FullName, "aux_loss.parquet");
                if (File.Exists(path))
                    return path;
                directory = directory.Parent;
            }

            return null;
        }

        static IEnumerable<AuxLossRow> ReadRows(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = AuxDataLossRowSchema.CreateRowReader(stream);
            while (reader.MoveNext())
                yield return Read(reader);
        }

        static AuxLossRow Read(AuxDataLossRowSchema.RowReader reader)
        {
            var row = reader.Current;
            return new AuxLossRow(row.Time, row.Tid, row.Cpu);
        }
    }

    static class SourceLocationParquetReader
    {
        public static IReadOnlyDictionary<ulong, SourceLocationKey> Read(string inputDirectory)
        {
            var path = Path.Combine(inputDirectory, "source_locations.parquet");
            if (!File.Exists(path))
                return new Dictionary<ulong, SourceLocationKey>();

            var rows = new Dictionary<ulong, SourceLocationKey>();
            using var stream = File.OpenRead(path);
            using var reader = SourceLocationRowSchema.CreateRowReader(
                stream,
                SourceLocationRowSchema.Projection.Id |
                SourceLocationRowSchema.Projection.Dso |
                SourceLocationRowSchema.Projection.RelativeAddress |
                SourceLocationRowSchema.Projection.Symbol |
                SourceLocationRowSchema.Projection.IsKernelIp);

            foreach (var row in reader)
            {
                rows[row.Id] = new SourceLocationKey(
                    ToUtf8String(row.Dso),
                    row.RelativeAddress,
                    ToUtf8String(row.Symbol),
                    row.IsKernelIp != 0);
            }

            return rows;
        }

        public static IReadOnlyDictionary<FunctionKey, ulong> GetFunctionEntries(IEnumerable<SourceLocationKey> locations)
        {
            var entries = new Dictionary<FunctionKey, ulong>();
            foreach (var location in locations)
            {
                if (string.IsNullOrEmpty(location.Dso) || string.IsNullOrEmpty(location.Symbol))
                    continue;

                ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(entries, location.Function, out var exists);
                if (!exists || location.RelativeAddress < entry)
                    entry = location.RelativeAddress;
            }

            return entries;
        }

        static string ToUtf8String(Plank.RowApi.RowReaderBinaryValue value)
            => value.IsNull ? string.Empty : System.Text.Encoding.UTF8.GetString(value.Value);


    }
}
