using Plank.Schema;

namespace Temp.Schema.Schema;

/// <summary>
/// An Intel PT decoder error reported by perf ("instruction trace error"). The decoder loses the
/// trace from this point until it resynchronises, so branches (and calls) in between are missing.
/// </summary>
[ParquetSchema]
public sealed partial class DecodeErrorRowSchema
{
    [ParquetColumn("id", Encodings = [EncodingKind.DeltaBinaryPacked])]
    public ulong Id { get; set; }

    [ParquetColumn("time", Encodings = [EncodingKind.DeltaBinaryPacked])]
    public ulong Time { get; set; }

    [ParquetColumn("pid", Encodings = [EncodingKind.RleDictionary])]
    public uint Pid { get; set; }

    [ParquetColumn("tid", Encodings = [EncodingKind.RleDictionary])]
    public uint Tid { get; set; }

    [ParquetColumn("cpu", Encodings = [EncodingKind.RleDictionary])]
    public uint Cpu { get; set; }

    [ParquetColumn("ip", Encodings = [EncodingKind.Plain])]
    public ulong Ip { get; set; }

    /// <summary>perf/intel-pt-decoder error code (5 = no code at ip, 6 = trace does not match code, 7 = overflow, …).</summary>
    [ParquetColumn("code", Encodings = [EncodingKind.RleDictionary])]
    public uint Code { get; set; }

    [ParquetColumn("message", Encodings = [EncodingKind.RleDictionary], LogicalType = LogicalTypeKind.String)]
    public ReadOnlyMemory<byte> Message { get; set; }
}
