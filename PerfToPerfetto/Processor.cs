using System.Text;
using Google.Protobuf;
using Perfetto.Protos;
using Plank.Reading;
using Plank.Schema;
using Temp.Schema;
using Temp.Schema.Schema;

namespace PerfToPerfetto;

public sealed class Processor : IDisposable
{
    const byte TracePacketFieldTag = 10;
    const int MaxThreadNameParts = 16;
    const ulong AuxLossTrackUuid = 0x4000_0000_0000_0000UL;

    readonly CodedOutputStream _output;
    readonly Dictionary<ulong, SourceLocationInfo> _sourceLocations = [];
    readonly Dictionary<ulong, string> _traceLocationNames = [];
    readonly HashSet<ulong> _writtenProcessTracks = [];
    bool _disposed;

    public Processor(Stream output)
    {
        _output = new CodedOutputStream(output, leaveOpen: true);
    }

    public Task ProcessAsync(string inputDirectory)
    {
        LoadSourceLocations(inputDirectory);

        var stackFrameFile = FindStackFrameFile(inputDirectory)
            ?? throw new FileNotFoundException(
                "Could not find stack_frames.parquet. Run StackFixer before PerfToPerfetto.",
                Path.Combine(inputDirectory, "stack_frames.parquet"));

        var threadInfos = DiscoverThreadInfos(inputDirectory);
        foreach (var info in threadInfos.Values.OrderBy(static info => info.Pid).ThenBy(static info => info.Tid))
        {
            WriteProcessTrack(info.Pid);
            WriteThreadTrack(info.Pid, info.Tid, info.TrackUuid, info.ThreadName);
        }

        WriteAuxLossMarkers(inputDirectory);

        foreach (var group in StackFrameParquetReader.ReadRows(stackFrameFile).GroupBy(static row => (row.Tid, row.Kind)).OrderBy(static group => group.Key.Tid).ThenBy(static group => group.Key.Kind))
        {
            if (!threadInfos.TryGetValue(group.Key.Tid, out var info))
            {
                info = new ThreadInfo(0, group.Key.Tid, [], ThreadTrackUuid(0, group.Key.Tid), $"Thread {group.Key.Tid}");
                WriteProcessTrack(info.Pid);
                WriteThreadTrack(info.Pid, info.Tid, info.TrackUuid, info.ThreadName);
            }

            var stackTrackUuid = StackTrackUuid(info.Pid, info.Tid, group.Key.Kind);
            WriteStackTrack(info.TrackUuid, stackTrackUuid, info.ThreadName, group.Key.Kind);
            Console.WriteLine($"Writing Perfetto {group.Key.Kind.ToString().ToLowerInvariant()} stack slices for tid={group.Key.Tid}...");
            WriteStackFrames(stackTrackUuid, group);
        }

        _output.Flush();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _output.Flush();
        _output.Dispose();
        _disposed = true;
    }

    void WriteStackFrames(ulong trackUuid, IEnumerable<StackFrameRow> frames)
    {
        var endpoints = CreateStackFrameEndpoints(frames);

        endpoints.Sort(StackFrameEndpointComparer.Instance);

        foreach (var endpoint in endpoints)
        {
            WriteTrackEvent(
                endpoint.Frame,
                trackUuid,
                endpoint.IsBegin ? TrackEvent.Types.Type.SliceBegin : TrackEvent.Types.Type.SliceEnd);
        }
    }

    public static List<StackFrameEndpoint> CreateStackFrameEndpoints(IEnumerable<StackFrameRow> frames)
    {
        var endpoints = new List<StackFrameEndpoint>();
        foreach (var frame in frames)
        {
            endpoints.Add(new StackFrameEndpoint(frame.StartTime, frame.StartTrace, frame.Depth, IsBegin: true, frame));

            if (frame.EndReason is StackFrameBoundaryReason.Return
                or StackFrameBoundaryReason.TraceEnd
                or StackFrameBoundaryReason.AuxLoss
                or StackFrameBoundaryReason.EndOfInput
                or StackFrameBoundaryReason.Unwound)
            {
                endpoints.Add(new StackFrameEndpoint(frame.EndTime, frame.EndTrace, frame.Depth, IsBegin: false, frame));
            }
        }

        endpoints.Sort(StackFrameEndpointComparer.Instance);
        return endpoints;
    }

    void WriteAuxLossMarkers(string inputDirectory)
    {
        var auxLossFile = FindAuxLossFile(inputDirectory);
        if (auxLossFile is null)
            return;

        var markerCount = 0;
        foreach (var row in AuxLossParquetReader.ReadRows(auxLossFile))
        {
            if (markerCount == 0)
                WriteAuxLossTrack();

            WriteAuxLossMarker(row);
            markerCount++;
        }

        if (markerCount != 0)
            Console.WriteLine($"Writing {markerCount} AUX loss markers...");
    }

    void WriteAuxLossTrack()
    {
        WritePacket(new TracePacket
        {
            TrackDescriptor = new TrackDescriptor
            {
                Uuid = AuxLossTrackUuid,
                Name = "AUX loss"
            }
        });
    }

    void WriteAuxLossMarker(AuxLossRow row)
    {
        WritePacket(new TracePacket
        {
            Timestamp = row.Time,
            TrackEvent = new TrackEvent
            {
                Type = TrackEvent.Types.Type.Instant,
                TrackUuid = AuxLossTrackUuid,
                Name = GetAuxLossMarkerName(row)
            },
            TrustedPacketSequenceId = checked((uint)(AuxLossTrackUuid & uint.MaxValue))
        });
    }

    public static string GetAuxLossMarkerName(AuxLossRow row)
        => $"AUX loss tid={row.Tid} cpu={row.Cpu} flags=0x{row.Flags:x}";

    void WriteProcessTrack(uint pid)
    {
        var trackUuid = ProcessTrackUuid(pid);
        if (!_writtenProcessTracks.Add(trackUuid))
            return;

        WritePacket(new TracePacket
        {
            TrackDescriptor = new TrackDescriptor
            {
                Uuid = trackUuid,
                Process = new ProcessDescriptor
                {
                    Pid = (int)pid,
                    ProcessName = pid == 0 ? "Unknown process" : $"Process {pid}"
                }
            }
        });
    }

    void WriteThreadTrack(uint pid, uint tid, ulong trackUuid, string threadName)
    {
        WritePacket(new TracePacket
        {
            TrackDescriptor = new TrackDescriptor
            {
                Uuid = trackUuid,
                ParentUuid = ProcessTrackUuid(pid),
                Name = threadName,
                Thread = new ThreadDescriptor
                {
                    Pid = (int)pid,
                    Tid = (int)tid,
                    ThreadName = threadName
                }
            }
        });
    }

    void WriteStackTrack(ulong parentTrackUuid, ulong trackUuid, string threadName, StackFrameKind kind)
    {
        WritePacket(new TracePacket
        {
            TrackDescriptor = new TrackDescriptor
            {
                Uuid = trackUuid,
                ParentUuid = parentTrackUuid,
                Name = $"{threadName} / {(kind == StackFrameKind.Kernel ? "kernel" : "user")}"
            }
        });
    }

    void WriteTrackEvent(StackFrameRow row, ulong trackUuid, TrackEvent.Types.Type type)
    {
        var trackEvent = new TrackEvent
        {
            Type = type,
            TrackUuid = trackUuid
        };

        if (type == TrackEvent.Types.Type.SliceBegin)
        {
            trackEvent.Name = GetEventName(row.LocationId);
            if (GetSourceLocation(row.LocationId) is { } sourceLocation)
                trackEvent.SourceLocation = sourceLocation;
        }

        WritePacket(new TracePacket
        {
            Timestamp = type == TrackEvent.Types.Type.SliceBegin ? row.StartTime : row.EndTime,
            TrackEvent = trackEvent,
            TrustedPacketSequenceId = checked((uint)(trackUuid & uint.MaxValue))
        });
    }

    void WritePacket(TracePacket packet)
    {
        _output.WriteRawTag(TracePacketFieldTag);
        _output.WriteMessage(packet);
    }

    SourceLocation? GetSourceLocation(ulong locationId)
    {
        if (locationId != 0 && _sourceLocations.TryGetValue(locationId, out var location))
            return location.ToPerfettoSourceLocation();

        return null;
    }

    string GetEventName(ulong locationId)
    {
        if (locationId != 0 && _sourceLocations.TryGetValue(locationId, out var location))
        {
            var name = location.GetDisplayName();
            if (!string.IsNullOrEmpty(name))
                return name;
        }

        if (locationId != 0 && _traceLocationNames.TryGetValue(locationId, out var traceName) && !string.IsNullOrEmpty(traceName))
            return traceName;

        return locationId == 0 ? "Unknown" : $"location:{locationId}";
    }

    void LoadSourceLocations(string inputDirectory)
    {
        var sourceLocationFile = FindSourceLocationFile(inputDirectory);
        if (sourceLocationFile is null)
            return;

        foreach (var location in SourceLocationParquetReader.ReadRows(sourceLocationFile))
            _sourceLocations[location.Id] = location;
    }

    static string? FindSourceLocationFile(string inputDirectory)
    {
        var path = Path.Combine(inputDirectory, "source_locations.parquet");
        if (File.Exists(path))
            return path;

        var directory = new DirectoryInfo(inputDirectory);
        while (directory.Parent is not null)
        {
            path = Path.Combine(directory.Parent.FullName, "source_locations.parquet");
            if (File.Exists(path))
                return path;
            directory = directory.Parent;
        }

        return null;
    }

    static string? FindStackFrameFile(string inputDirectory)
    {
        var path = Path.Combine(inputDirectory, "stack_frames.parquet");
        if (File.Exists(path))
            return path;

        var directory = new DirectoryInfo(inputDirectory);
        while (directory.Parent is not null)
        {
            path = Path.Combine(directory.Parent.FullName, "stack_frames.parquet");
            if (File.Exists(path))
                return path;
            directory = directory.Parent;
        }

        return null;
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

    Dictionary<uint, ThreadInfo> DiscoverThreadInfos(string inputDirectory)
    {
        var result = new Dictionary<uint, ThreadInfo>();

        foreach (var group in Directory.EnumerateFiles(inputDirectory, "branches.parquet", SearchOption.AllDirectories)
                     .Select(path => new
                     {
                         Path = path,
                         Tid = TryParsePrefixedUInt(new DirectoryInfo(Path.GetDirectoryName(path)!).Name, "tid="),
                         Pid = TryParsePrefixedUInt(new DirectoryInfo(Path.GetDirectoryName(path)!).Parent?.Name, "pid=")
                     })
                     .Where(static item => item.Tid.HasValue)
                     .GroupBy(static item => item.Tid!.Value)
                     .OrderBy(static group => group.Key))
        {
            var branchFiles = group.Select(static item => item.Path).Order(StringComparer.Ordinal).ToArray();
            var pid = group.Select(static item => item.Pid).FirstOrDefault(static pid => pid.HasValue) ?? 0;
            var tid = group.Key;
            var threadName = BuildThreadName(tid, branchFiles);
            result[tid] = new ThreadInfo(pid, tid, branchFiles, ThreadTrackUuid(pid, tid), threadName);
        }

        return result;
    }

    string BuildThreadName(uint tid, IReadOnlyList<string> traceFiles)
    {
        var comms = new List<string>();
        foreach (var traceFile in traceFiles)
        {
            foreach (var hint in TraceParquetReader.TryReadHints(traceFile))
            {
                AddTraceLocationName(hint.IpLocationId, hint.IpSym);
                AddTraceLocationName(hint.AddressLocationId, hint.AddressSym);

                var comm = BytesToString(hint.IpComm) ?? BytesToString(hint.AddressComm);
                if (string.IsNullOrEmpty(comm) || comms.LastOrDefault() == comm)
                    continue;

                comms.Add(comm);
                if (comms.Count == MaxThreadNameParts)
                    return string.Join(" -> ", comms);
            }
        }

        return comms.Count == 0 ? $"Thread {tid}" : string.Join(" -> ", comms);
    }

    void AddTraceLocationName(ulong locationId, byte[]? symbol)
    {
        if (locationId == 0 || symbol is not { Length: > 0 } || _traceLocationNames.ContainsKey(locationId))
            return;

        var name = BytesToString(symbol);
        if (!string.IsNullOrEmpty(name))
            _traceLocationNames[locationId] = name;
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

    static ulong ProcessTrackUuid(uint pid)
        => 0x1000_0000_0000_0000UL | pid;

    static ulong ThreadTrackUuid(uint pid, uint tid)
        => 0x2000_0000_0000_0000UL | ((ulong)pid << 32) | tid;

    static ulong StackTrackUuid(uint pid, uint tid, StackFrameKind kind)
        => 0x3000_0000_0000_0000UL | ((ulong)(byte)kind << 56) | ((ulong)pid << 32) | tid;

    static string? BytesToString(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
            return null;

        return Encoding.UTF8.GetString(bytes);
    }

    static string? BytesToString(Plank.RowApi.RowReaderBinaryValue value)
        => value.IsNull || value.Value.IsEmpty ? null : Encoding.UTF8.GetString(value.Value);

    static byte[]? ToArray(Plank.RowApi.RowReaderBinaryValue value)
        => value.IsNull ? null : value.Value.ToArray();

    readonly record struct ThreadInfo(uint Pid, uint Tid, IReadOnlyList<string> BranchFiles, ulong TrackUuid, string ThreadName);

    public readonly record struct StackFrameRow(
        ulong FrameId,
        uint Tid,
        uint Depth,
        ulong StartTime,
        ulong EndTime,
        ulong StartTrace,
        ulong EndTrace,
        ulong LocationId,
        StackFrameBoundaryReason StartReason,
        StackFrameBoundaryReason EndReason,
        StackFrameKind Kind = StackFrameKind.User);

    public readonly record struct SliceEndpoint(ulong Time, ulong Trace, uint Depth, ulong FrameId, bool IsBegin);

    public readonly record struct AuxLossRow(ulong Id, ulong Time, uint Pid, uint Tid, uint Cpu, ulong Flags);

    public readonly record struct StackFrameEndpoint(ulong Time, ulong Trace, uint Depth, bool IsBegin, StackFrameRow Frame)
    {
        public SliceEndpoint ToSliceEndpoint()
            => new(Time, Trace, Depth, Frame.FrameId, IsBegin);
    }

    public sealed class SliceEndpointComparer : IComparer<SliceEndpoint>
    {
        public static SliceEndpointComparer Instance { get; } = new();

        public int Compare(SliceEndpoint left, SliceEndpoint right)
        {
            var compare = left.Time.CompareTo(right.Time);
            if (compare != 0)
                return compare;

            compare = left.Trace.CompareTo(right.Trace);
            if (compare != 0)
                return compare;

            if (left.FrameId == right.FrameId && left.IsBegin != right.IsBegin)
                return left.IsBegin ? -1 : 1;

            if (left.IsBegin != right.IsBegin)
                return left.IsBegin ? 1 : -1;

            if (left.IsBegin)
            {
                compare = left.Depth.CompareTo(right.Depth);
                if (compare != 0)
                    return compare;
            }
            else
            {
                compare = right.Depth.CompareTo(left.Depth);
                if (compare != 0)
                    return compare;
            }

            return left.FrameId.CompareTo(right.FrameId);
        }
    }

    public sealed class StackFrameEndpointComparer : IComparer<StackFrameEndpoint>
    {
        public static StackFrameEndpointComparer Instance { get; } = new();

        public int Compare(StackFrameEndpoint left, StackFrameEndpoint right)
            => SliceEndpointComparer.Instance.Compare(left.ToSliceEndpoint(), right.ToSliceEndpoint());
    }

    sealed record SourceLocationInfo(
        ulong Id,
        string? Dso,
        ulong RelativeAddress,
        string? Symbol,
        string? SourceFileName,
        uint SourceLineNumber)
    {
        public SourceLocation? ToPerfettoSourceLocation()
        {
            if (string.IsNullOrEmpty(Symbol) && string.IsNullOrEmpty(SourceFileName))
                return null;

            var sourceLocation = new SourceLocation();
            if (!string.IsNullOrEmpty(Symbol))
                sourceLocation.FunctionName = Symbol;
            if (!string.IsNullOrEmpty(SourceFileName))
                sourceLocation.FileName = SourceFileName;
            if (SourceLineNumber != 0)
                sourceLocation.LineNumber = SourceLineNumber;

            return sourceLocation;
        }

        public string GetDisplayName()
        {
            if (!string.IsNullOrEmpty(Symbol))
                return Symbol;

            if (!string.IsNullOrEmpty(SourceFileName) && SourceLineNumber != 0)
                return $"{Path.GetFileName(SourceFileName)}:{SourceLineNumber}";

            if (!string.IsNullOrEmpty(Dso))
                return $"{Path.GetFileName(Dso)}+0x{RelativeAddress:x}";

            return RelativeAddress == 0 ? string.Empty : $"0x{RelativeAddress:x}";
        }
    }

    static class AuxLossParquetReader
    {
        public static IEnumerable<AuxLossRow> ReadRows(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = AuxDataLossRowSchema.CreateRowReader(stream);
            while (reader.MoveNext())
                yield return Read(reader);
        }

        static AuxLossRow Read(AuxDataLossRowSchema.RowReader reader)
        {
            var row = reader.Current;
            return new AuxLossRow(row.Id, row.Time, row.Pid, row.Tid, row.Cpu, row.Flags);
        }
    }

    static class StackFrameParquetReader
    {
        public static IEnumerable<StackFrameRow> ReadRows(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = StackFrameRowSchema.CreateRowReader(stream);
            while (reader.MoveNext())
                yield return Read(reader);
        }

        static StackFrameRow Read(StackFrameRowSchema.RowReader reader)
        {
            var row = reader.Current;
            return new StackFrameRow(
                FrameId: row.FrameId,
                Tid: row.Tid,
                Depth: row.Depth,
                StartTime: row.StartTime,
                EndTime: row.EndTime,
                StartTrace: row.StartTrace,
                EndTrace: row.EndTrace,
                LocationId: row.LocationId,
                StartReason: (StackFrameBoundaryReason)row.StartReason,
                EndReason: (StackFrameBoundaryReason)row.EndReason,
                Kind: (StackFrameKind)row.Kind);
        }
    }

    static class TraceParquetReader
    {
        static readonly TraceSampleRowSchema.Projection HintProjection =
            TraceSampleRowSchema.Projection.IpLocationId |
            TraceSampleRowSchema.Projection.AddressLocationId |
            TraceSampleRowSchema.Projection.IpSym |
            TraceSampleRowSchema.Projection.AddressSym |
            TraceSampleRowSchema.Projection.IpComm |
            TraceSampleRowSchema.Projection.AddressComm;

        public static IEnumerable<TraceHint> TryReadHints(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = TraceSampleRowSchema.CreateRowReader(stream, HintProjection);
            while (reader.MoveNext())
                yield return Read(reader);
        }

        static TraceHint Read(TraceSampleRowSchema.RowReader reader)
        {
            var row = reader.Current;
            return new TraceHint(
                IpLocationId: row.IpLocationId,
                AddressLocationId: row.AddressLocationId,
                IpSym: ToArray(row.IpSym),
                AddressSym: ToArray(row.AddressSym),
                IpComm: ToArray(row.IpComm),
                AddressComm: ToArray(row.AddressComm));
        }
    }

    readonly record struct TraceHint(
        ulong IpLocationId,
        ulong AddressLocationId,
        byte[]? IpSym,
        byte[]? AddressSym,
        byte[]? IpComm,
        byte[]? AddressComm);

    static class SourceLocationParquetReader
    {
        public static IEnumerable<SourceLocationInfo> ReadRows(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = SourceLocationRowSchema.CreateRowReader(stream);
            while (reader.MoveNext())
                yield return Read(reader);
        }

        static SourceLocationInfo Read(SourceLocationRowSchema.RowReader reader)
        {
            var row = reader.Current;
            return new SourceLocationInfo(
                Id: row.Id,
                Dso: BytesToString(row.Dso),
                RelativeAddress: row.RelativeAddress,
                Symbol: BytesToString(row.Symbol),
                SourceFileName: BytesToString(row.SourceFileName),
                SourceLineNumber: row.SourceLineNumber);
        }
    }
}
