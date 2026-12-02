using System.Text;
using System.Text.Json.Nodes;
using Temp.Schema.Schema;

namespace PerfConverter.Report;

/// <summary>Markers with a raw perf timestamp (decode errors, AUX losses, context switches), read once.</summary>
sealed class RawMarkers
{
    readonly Dictionary<uint, List<(ulong Time, uint Code, string Message, ulong Ip)>> _errors = [];
    readonly Dictionary<uint, List<(ulong Time, uint Cpu)>> _losses = [];
    readonly Dictionary<uint, List<(ulong Time, uint Cpu, bool Out, bool Preempt)>> _switches = [];

    public static RawMarkers Read(string parquetDirectory)
    {
        var markers = new RawMarkers();
        var errorsPath = Path.Combine(parquetDirectory, "decode_errors.parquet");
        if (File.Exists(errorsPath))
        {
            using var stream = File.OpenRead(errorsPath);
            using var reader = DecodeErrorRowSchema.CreateRowReader(stream);
            foreach (var row in reader)
                Add(markers._errors, row.Tid, (row.Time, row.Code, Encoding.UTF8.GetString(row.Message.Value), row.Ip));
        }

        var lossPath = Path.Combine(parquetDirectory, "aux_loss.parquet");
        if (File.Exists(lossPath))
        {
            using var stream = File.OpenRead(lossPath);
            using var reader = AuxDataLossRowSchema.CreateRowReader(stream);
            foreach (var row in reader)
                Add(markers._losses, row.Tid, (row.Time, row.Cpu));
        }

        var switchesPath = Path.Combine(parquetDirectory, "switches.parquet");
        if (File.Exists(switchesPath))
        {
            using var stream = File.OpenRead(switchesPath);
            using var reader = SwitchRowSchema.CreateRowReader(stream);
            foreach (var row in reader)
                Add(markers._switches, row.Tid, (row.Time, row.Cpu, row.Out == 1, row.Preempt == 1));
        }

        return markers;
    }

    static void Add<T>(Dictionary<uint, List<T>> map, uint tid, T value)
    {
        if (!map.TryGetValue(tid, out var list))
            map[tid] = list = [];
        list.Add(value);
    }

    public IReadOnlyList<(ulong Time, uint Cpu, bool Out, bool Preempt)> SwitchesFor(uint tid)
        => _switches.TryGetValue(tid, out var list) ? list : [];

    /// <summary>Decode errors and AUX losses of a thread, placed on its timeline.</summary>
    public void MapForThread(uint tid, ThreadBranches? branches, ulong origin, JsonArray errors, JsonArray losses)
    {
        double Map(ulong raw) => branches is { Count: > 0 } ? branches.MapRawTime(raw, origin).Time : raw - (double)origin;
        if (_errors.TryGetValue(tid, out var threadErrors))
        {
            foreach (var (time, code, message, ip) in threadErrors)
            {
                // The trace is missing from the last branch decoded before the error to the first branch decoded
                // after it (the decoder resynchronises at the next PSB packet).
                double start = time - (double)origin, end = start, lostNs = 0, instruction = 0;
                if (branches is { Count: > 0 })
                {
                    var (mapped, last) = branches.MapRawTime(time, origin);
                    start = last >= 0 ? branches.VirtualTime[last] : mapped;
                    var next = last + 1;
                    if (next < branches.Count)
                    {
                        end = branches.VirtualTime[next];
                        lostNs = branches.Time[next] - (double)(last >= 0 ? branches.Time[last] : time);
                        instruction = branches.InstructionBefore.Length > next ? branches.InstructionBefore[next] : 0;
                    }
                    else
                    {
                        end = Math.Max(start, mapped);
                    }
                }

                // [tid, start, code, message, ip, end, lost ns (raw clock), instruction position where decoding resumed]
                errors.Add(new JsonArray(tid, start, code, message, $"0x{ip:x}", end, lostNs, instruction));
            }
        }
        if (_losses.TryGetValue(tid, out var threadLosses))
            foreach (var (time, cpu) in threadLosses)
                losses.Add(new JsonArray(tid, Map(time), cpu));
    }
}

/// <summary>
/// When a thread was not running its own user-space code: off the CPU (from context switches: preempted or
/// blocked) or in the kernel while on the CPU (where the user-space trace stops: interrupts and faults are
/// asynchronous trace ends, syscalls are calls into the kernel).
/// </summary>
static class CpuStates
{
    const uint FlagCall = 1 << 1, FlagSyscall = 1 << 4, FlagAsync = 1 << 5, FlagInterrupt = 1 << 6, FlagTraceEnd = 1 << 9;

    /// <summary>
    /// With the kernel traced (record --kernel): every entry from user code into the kernel is a frame whose code
    /// says why: the interrupt, fault or syscall handler. Each becomes a CPU state named after that cause.
    /// </summary>
    public static void AddKernelEntries(JsonArray output, uint tid, byte[] kind, int[] parent, double[] start, double[] duration,
        int[] name, double[] instruction, IReadOnlyList<string> names)
    {
        const byte user = 0, kernel = 1;
        for (var i = 0; i < kind.Length; i++)
        {
            if (kind[i] != kernel || (parent[i] >= 0 && kind[parent[i]] != user))
                continue;

            var handler = names[name[i]];
            output.Add(new JsonArray(tid, start[i], start[i] + duration[i], Cause(handler), null,
                instruction.Length > i ? instruction[i] : 0, handler));
        }
    }

    /// <summary>Why the kernel was entered, from the first kernel function (x86-64 entry points).</summary>
    public static string Cause(string handler)
    {
        var h = handler.ToLowerInvariant();
        // Not a cause: the trace (re)started inside the kernel on its way back to user space, or right after
        // the thread was scheduled back in.
        if (h.Contains("irq_return") || h.Contains("iret") || h.Contains("swapgs_restore") || h.Contains("return_to_user"))
            return "return to user";
        if (h.Contains("sched_in") || h.Contains("task_switch") || h.Contains("ctx_resched") || h.Contains("schedule_tail"))
            return "context switch";
        if (h.Contains("page_fault")) return "page fault";
        if (h.Contains("apic_timer") || h.Contains("timer_interrupt")) return "timer interrupt";
        if (h.Contains("reschedule") || h.Contains("call_function") || h.Contains("irq_work")) return "IPI";
        if (h.Contains("syscall") || h.Contains("sysenter")) return "syscall";
        if (h.Contains("common_interrupt") || h.Contains("spurious") || h.Contains("_irq")) return "device interrupt";
        if (h.StartsWith("asm_exc_", StringComparison.Ordinal) || h.StartsWith("exc_", StringComparison.Ordinal)) return "exception";
        return "kernel";
    }

    public static void Add(JsonArray output, ThreadBranches branches, IReadOnlyList<(ulong Time, uint Cpu, bool Out, bool Preempt)> switches, ulong origin)
    {
        if (branches.Count == 0)
            return;

        // Off-CPU intervals: a switch out followed by the next switch in.
        var offCpu = new List<(ulong Start, ulong End)>();
        for (var i = 0; i < switches.Count; i++)
        {
            if (!switches[i].Out)
                continue;
            var j = i + 1;
            while (j < switches.Count && switches[j].Out)
                j++;
            if (j >= switches.Count)
                break;

            var (start, startBranch) = branches.MapRawTime(switches[i].Time, origin);
            var (end, _) = branches.MapRawTime(switches[j].Time, origin);
            offCpu.Add((switches[i].Time, switches[j].Time));
            output.Add(new JsonArray(branches.Tid, start, Math.Max(start, end), switches[i].Preempt ? "preempted" : "blocked",
                switches[i].Cpu, branches.InstructionBefore[Math.Max(0, startBranch + 1)]));
            i = j - 1;
        }

        // Trace gaps: the user-space trace ended (kernel entry) and resumed at the next branch.
        var o = 0;
        for (var i = 0; i + 1 < branches.Count; i++)
        {
            var flags = branches.Flags[i];
            if ((flags & FlagTraceEnd) == 0)
                continue;

            var rawStart = branches.Time[i];
            var rawEnd = branches.Time[i + 1];
            while (o < offCpu.Count && offCpu[o].End < rawStart)
                o++;
            if (o < offCpu.Count && offCpu[o].Start <= rawEnd)
                continue; // the thread was switched out: already an off-CPU interval

            var kind = (flags & (FlagAsync | FlagInterrupt)) != 0 ? "interrupt"
                : (flags & (FlagCall | FlagSyscall)) == (FlagCall | FlagSyscall) ? "syscall"
                : "kernel";
            output.Add(new JsonArray(branches.Tid, branches.VirtualTime[i], branches.VirtualTime[i + 1], kind, null, branches.InstructionBefore[i + 1]));
        }
    }
}
