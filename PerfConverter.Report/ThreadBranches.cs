using System.Text;
using Temp.Schema.Schema;

namespace PerfConverter.Report;

/// <summary>
/// One thread's branches (branches.parquet) in trace order, with an interpolated "virtual time".
/// </summary>
/// <remarks>
/// Without cycle-accurate packets Intel PT only timestamps every few hundred nanoseconds, so long runs of
/// branches share one raw time and most calls would be zero wide on a timeline. Virtual time spreads each
/// run of equal timestamps over the time until the next timing update, proportionally to a per-branch
/// weight (instructions executed when known, else 1). The spread is capped by the thread's typical rate
/// so a run right before an off-CPU gap is not smeared across the whole gap.
/// Raw times are kept: every branch is placed at or after its raw time and before the next distinct one.
/// </remarks>
sealed class ThreadBranches
{
    public required uint Pid { get; init; }
    public required uint Tid { get; init; }
    public string Comm { get; set; } = string.Empty;

    public int Count;
    public ulong[] Id = [];
    public ulong[] Time = [];
    public uint[] Flags = [];
    public uint[] IpLocation = [];
    public uint[] AddressLocation = [];
    public ulong[] Ip = [];
    public ulong[] Address = [];
    public double[] VirtualTime = [];
    public long[] ChunkOffsets = [];
    public double[] ChunkStarts = [];
    public double[] ChunkInstructions = [];
    public ulong[] Cycles = [];

    /// <summary>Instructions executed on the thread before branch i (exact; length Count + 1).</summary>
    public double[] InstructionBefore = [];

    /// <summary>Cycles before branch i (from cycle-accurate packets; all zero otherwise).</summary>
    public double[] CyclesBefore = [];

    public static ThreadBranches Read(string path, uint pid, uint tid)
    {
        var branches = new ThreadBranches { Pid = pid, Tid = tid };
        var capacity = 1 << 16;
        branches.Allocate(capacity);
        byte[] lastComm = [];

        using (var stream = File.OpenRead(path))
        using (var reader = TraceSampleRowSchema.CreateRowReader(
                   stream,
                   TraceSampleRowSchema.Projection.Id |
                   TraceSampleRowSchema.Projection.Time |
                   TraceSampleRowSchema.Projection.Flags |
                   TraceSampleRowSchema.Projection.Ip |
                   TraceSampleRowSchema.Projection.Addr |
                   TraceSampleRowSchema.Projection.IpLocationId |
                   TraceSampleRowSchema.Projection.AddressLocationId |
                   TraceSampleRowSchema.Projection.CycCnt |
                   TraceSampleRowSchema.Projection.IpComm))
        {
            foreach (var row in reader)
            {
                if (branches.Count == capacity)
                {
                    capacity *= 2;
                    branches.Allocate(capacity);
                }

                var i = branches.Count++;
                branches.Id[i] = row.Id;
                branches.Time[i] = row.Time;
                branches.Flags[i] = row.Flags;
                branches.Ip[i] = row.Ip;
                branches.Address[i] = row.Addr;
                branches.IpLocation[i] = (uint)row.IpLocationId;
                branches.AddressLocation[i] = (uint)row.AddressLocationId;
                branches.Cycles[i] = row.CycCnt;
                // The thread's last name (a thread starting a program is named after the program only after exec).
                if (!row.IpComm.IsNull && !row.IpComm.Value.IsEmpty && !row.IpComm.Value.SequenceEqual(lastComm))
                {
                    lastComm = row.IpComm.Value.ToArray();
                    branches.Comm = Encoding.UTF8.GetString(lastComm);
                }
            }
        }

        return branches;
    }

    void Allocate(int capacity)
    {
        Array.Resize(ref Id, capacity);
        Array.Resize(ref Time, capacity);
        Array.Resize(ref Flags, capacity);
        Array.Resize(ref Ip, capacity);
        Array.Resize(ref Address, capacity);
        Array.Resize(ref IpLocation, capacity);
        Array.Resize(ref AddressLocation, capacity);
        Array.Resize(ref Cycles, capacity);
    }

    /// <summary>Index of the branch with this trace id (ids are increasing), or the nearest one before it.</summary>
    public int IndexOf(ulong id)
    {
        var index = Array.BinarySearch(Id, 0, Count, id);
        if (index >= 0)
            return index;

        index = ~index - 1;
        return Math.Clamp(index, 0, Math.Max(0, Count - 1));
    }

    /// <summary>Virtual time of the first branch at or after a raw time.</summary>
    public double VirtualTimeAt(ulong rawTime)
    {
        var index = Array.BinarySearch(Time, 0, Count, rawTime);
        if (index < 0)
            index = ~index;
        else
            while (index > 0 && Time[index - 1] == rawTime)
                index--;

        return index >= Count ? (Count == 0 ? rawTime : VirtualTime[Count - 1]) : VirtualTime[index];
    }

    /// <summary>Prefix sums of executed instructions and cycles (instruction count of the block after each branch).</summary>
    public void ComputeInstructionPositions(Func<int, int> instructionsAfter)
    {
        InstructionBefore = new double[Count + 1];
        CyclesBefore = new double[Count + 1];
        for (var i = 0; i < Count; i++)
        {
            InstructionBefore[i + 1] = InstructionBefore[i] + instructionsAfter(i);
            // perf's cyc_cnt on a sample = cycles since the previous sample that had a count.
            CyclesBefore[i + 1] = CyclesBefore[i] + (i + 1 < Count ? Cycles[i + 1] : 0);
        }
    }

    /// <summary>
    /// Viewer time of an arbitrary raw perf timestamp (an event between branches, e.g. a context switch):
    /// the virtual time of the last branch at or before it, plus the raw time elapsed since, capped at the next branch.
    /// Returns (time, index of that branch or -1).
    /// </summary>
    public (double Time, int Branch) MapRawTime(ulong rawTime, ulong origin)
    {
        var index = Array.BinarySearch(Time, 0, Count, rawTime);
        if (index < 0)
            index = ~index - 1;
        else
            while (index + 1 < Count && Time[index + 1] == rawTime)
                index++;

        if (index < 0)
            return (rawTime - (double)origin, -1);

        var time = VirtualTime[index] + (rawTime - Time[index]);
        if (index + 1 < Count)
            time = Math.Min(time, VirtualTime[index + 1]);
        return (time, index);
    }

    /// <param name="weight">Relative duration of the code executed after branch i (before branch i+1).</param>
    public void ComputeVirtualTime(Func<int, double> weight)
    {
        VirtualTime = new double[Count];
        if (Count == 0)
            return;

        // Typical nanoseconds per unit of weight, from runs followed by a short gap (thread was running).
        double gapSum = 0, weightSum = 0;
        ForEachRun((start, end, gap) =>
        {
            if (gap is > 0 and < 5_000)
            {
                gapSum += gap;
                for (var i = start; i < end; i++)
                    weightSum += weight(i);
            }
        });
        var rate = weightSum > 0 ? gapSum / weightSum : 1.0;

        ForEachRun((start, end, gap) =>
        {
            double total = 0;
            for (var i = start; i < end; i++)
                total += weight(i);

            var width = total * rate * 2;
            if (gap > 0)
                width = Math.Min(width, gap);

            double position = 0;
            for (var i = start; i < end; i++)
            {
                VirtualTime[i] = Time[start] + (total > 0 ? width * position / total : 0);
                position += weight(i);
            }
        });
    }

    void ForEachRun(Action<int, int, double> action)
    {
        for (var start = 0; start < Count;)
        {
            var end = start + 1;
            while (end < Count && Time[end] == Time[start])
                end++;

            var gap = end < Count ? (double)(Time[end] - Time[start]) : 0;
            action(start, end, gap);
            start = end;
        }
    }
}
