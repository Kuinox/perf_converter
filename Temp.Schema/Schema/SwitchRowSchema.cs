using Plank.Schema;

namespace Temp.Schema.Schema;

/// <summary>A context switch of a thread (PERF_RECORD_SWITCH[_CPU_WIDE], recorded with --switch-events).</summary>
[ParquetSchema]
public sealed partial class SwitchRowSchema
{
    [ParquetColumn("time", Encodings = [EncodingKind.DeltaBinaryPacked])]
    public ulong Time { get; set; }

    [ParquetColumn("pid", Encodings = [EncodingKind.RleDictionary])]
    public uint Pid { get; set; }

    [ParquetColumn("tid", Encodings = [EncodingKind.RleDictionary])]
    public uint Tid { get; set; }

    [ParquetColumn("cpu", Encodings = [EncodingKind.RleDictionary])]
    public uint Cpu { get; set; }

    /// <summary>1 = the thread left the CPU, 0 = it got the CPU.</summary>
    [ParquetColumn("out", Encodings = [EncodingKind.RleDictionary])]
    public byte Out { get; set; }

    /// <summary>1 = switched out while runnable (preempted), 0 = it blocked (wait, sleep, I/O).</summary>
    [ParquetColumn("preempt", Encodings = [EncodingKind.RleDictionary])]
    public byte Preempt { get; set; }
}
