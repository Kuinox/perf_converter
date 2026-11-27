using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Plank.Schema;
using Plank.Writing;
using Temp.Schema.Schema;

namespace CLI;

/// <summary>
/// Collects the "instruction trace error" lines perf script prints on stdout (requested by the 'e' in
/// --itrace) and writes them to decode_errors.parquet. The dlfilter never sees these: they are not samples.
/// </summary>
sealed partial class DecodeErrorWriter : IDisposable
{
    public const string FileName = "decode_errors.parquet";

    // instruction trace error type 1 time 14417405.046761947 cpu 3 pid 880813 tid 880813 ip 0x7fa11fe70028 code 5: Failed to get instruction
    [GeneratedRegex(@"instruction trace error type \d+ time (?<s>\d+)\.(?<ns>\d+) cpu (?<cpu>-?\d+) pid (?<pid>-?\d+) tid (?<tid>-?\d+) ip 0x(?<ip>[0-9a-fA-F]+) code (?<code>\d+): (?<msg>.*)$")]
    private static partial Regex ErrorLine();

    readonly FileStream _stream;
    readonly DecodeErrorRowSchema.PipelineWriter _writer;
    readonly object _gate = new();
    readonly Dictionary<string, byte[]> _messages = new(StringComparer.Ordinal);
    ulong _nextId = 1;
    bool _completed;

    public DecodeErrorWriter(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        _stream = File.Create(Path.Combine(outputDirectory, FileName));
        _writer = DecodeErrorRowSchema.CreateRowWriter(_stream, new ParquetWriterOptions { Compression = CompressionKind.Snappy });
    }

    public long Count => (long)(_nextId - 1);

    /// <summary>Returns true when the line was a decoder error (and was recorded).</summary>
    public bool TryAdd(string line)
    {
        if (!line.Contains("instruction trace error", StringComparison.Ordinal))
            return false;

        var match = ErrorLine().Match(line);
        if (!match.Success)
            return false;

        var nanoseconds = match.Groups["ns"].Value.PadRight(9, '0')[..9];
        var time = ulong.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) * 1_000_000_000UL +
                   ulong.Parse(nanoseconds, CultureInfo.InvariantCulture);

        lock (_gate)
        {
            if (_completed)
                return true;

            var message = match.Groups["msg"].Value.Trim();
            if (!_messages.TryGetValue(message, out var messageBytes))
                _messages[message] = messageBytes = Encoding.UTF8.GetBytes(message);

            var row = _writer.GetRow();
            row.Id = _nextId++;
            row.Time = time;
            row.Cpu = unchecked((uint)int.Parse(match.Groups["cpu"].Value, CultureInfo.InvariantCulture));
            row.Pid = unchecked((uint)int.Parse(match.Groups["pid"].Value, CultureInfo.InvariantCulture));
            row.Tid = unchecked((uint)int.Parse(match.Groups["tid"].Value, CultureInfo.InvariantCulture));
            row.Ip = ulong.Parse(match.Groups["ip"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            row.Code = uint.Parse(match.Groups["code"].Value, CultureInfo.InvariantCulture);
            row.Message = messageBytes;
        }

        return true;
    }

    public void Complete()
    {
        lock (_gate)
        {
            if (_completed)
                return;

            _writer.Complete();
            _completed = true;
        }
    }

    public void Dispose()
    {
        Complete();
        _stream.Dispose();
    }
}
