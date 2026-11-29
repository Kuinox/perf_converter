using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Plank.Schema;
using Plank.Writing;
using Temp.Schema.Schema;

namespace CLI;

/// <summary>
/// Extracts context switches (recorded with <c>perf record --switch-events</c>) into switches.parquet with a
/// second, cheap <c>perf script</c> pass that does not decode the Intel PT trace. They tell when a thread was
/// off the CPU, and whether it was preempted or blocked.
/// </summary>
static partial class SwitchEventWriter
{
    public const string FileName = "switches.parquet";

    //  :2189313 2189313 [000] 14557368.501547: PERF_RECORD_SWITCH_CPU_WIDE OUT preempt  next pid/tid: 14/14
    //  dotnet  2189313/2189313 [000] ...: PERF_RECORD_SWITCH OUT
    [GeneratedRegex(@"\s(?<pid>\d+)?/?(?<tid>\d+)\s+\[(?<cpu>\d+)\]\s+(?<s>\d+)\.(?<ns>\d+):\s+PERF_RECORD_SWITCH(?:_CPU_WIDE)?\s+(?<dir>IN|OUT)(?<preempt>\s+preempt)?")]
    private static partial Regex SwitchLine();

    public static int Write(string perfData, string outputDirectory)
    {
        var path = Path.Combine(outputDirectory, FileName);
        var startInfo = new ProcessStartInfo("perf") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "script", "-i", perfData, "--itrace=", "--show-switch-events", "-F", "comm,pid,tid,cpu,time" })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo);
        if (process is null)
            return 0;
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginErrorReadLine();

        var rows = new List<(ulong Time, uint Pid, uint Tid, uint Cpu, bool Out, bool Preempt)>();
        while (process.StandardOutput.ReadLine() is { } line)
        {
            if (!line.Contains("PERF_RECORD_SWITCH", StringComparison.Ordinal))
                continue;

            var match = SwitchLine().Match(line);
            if (!match.Success)
                continue;

            var tid = uint.Parse(match.Groups["tid"].Value, CultureInfo.InvariantCulture);
            if (tid == 0)
                continue; // idle task

            var time = ulong.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) * 1_000_000_000UL +
                       ulong.Parse(match.Groups["ns"].Value.PadRight(9, '0')[..9], CultureInfo.InvariantCulture);
            rows.Add((time,
                match.Groups["pid"].Success ? uint.Parse(match.Groups["pid"].Value, CultureInfo.InvariantCulture) : tid,
                tid,
                uint.Parse(match.Groups["cpu"].Value, CultureInfo.InvariantCulture),
                match.Groups["dir"].Value == "OUT",
                match.Groups["preempt"].Success));
        }

        process.WaitForExit();
        if (rows.Count == 0)
            return 0;

        rows.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        using var stream = File.Create(path);
        var writer = SwitchRowSchema.CreateRowWriter(stream, new ParquetWriterOptions { Compression = CompressionKind.Snappy });
        foreach (var (time, pid, tid, cpu, isOut, preempt) in rows)
        {
            var row = writer.GetRow();
            row.Time = time;
            row.Pid = pid;
            row.Tid = tid;
            row.Cpu = cpu;
            row.Out = isOut ? (byte)1 : (byte)0;
            row.Preempt = preempt ? (byte)1 : (byte)0;
        }

        writer.Complete();
        return rows.Count;
    }
}
