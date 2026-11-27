using System.Text;
using Temp.Schema.Schema;

namespace PerfConverter.Report;

/// <summary>
/// source_locations.parquet as dense arrays indexed by location id, plus the interned strings the report
/// ships to the viewer (display names, DSOs, JIT tiers, source files).
/// </summary>
sealed class LocationTable
{
    public StringTable Names { get; } = new();
    public StringTable Dsos { get; } = new();
    public StringTable Tiers { get; } = new();
    public StringTable Files { get; } = new();

    public int[] NameId = [];
    public int[] DsoId = [];
    public int[] TierId = [];
    public int[] FileId = [];
    public uint[] Line = [];
    public uint[] SymbolOffset = [];
    public ulong[] RelativeAddress = [];
    public bool[] IsJit = [];
    public bool[] IsOsr = [];
    public string[] DsoPath = [];

    public int Count => NameId.Length;

    public static LocationTable Read(string path)
    {
        var table = new LocationTable();
        table.Names.Intern(string.Empty);
        table.Dsos.Intern(string.Empty);
        table.Tiers.Intern(string.Empty);
        table.Files.Intern(string.Empty);

        var rows = new List<(ulong Id, string Dso, ulong Rel, string Symbol, uint SymOff, string File, uint Line)>();
        if (File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            using var reader = SourceLocationRowSchema.CreateRowReader(
                stream,
                SourceLocationRowSchema.Projection.Id |
                SourceLocationRowSchema.Projection.Dso |
                SourceLocationRowSchema.Projection.RelativeAddress |
                SourceLocationRowSchema.Projection.Symbol |
                SourceLocationRowSchema.Projection.SymbolOffset |
                SourceLocationRowSchema.Projection.SourceFileName |
                SourceLocationRowSchema.Projection.SourceLineNumber);
            foreach (var row in reader)
            {
                rows.Add((row.Id, Utf8(row.Dso), row.RelativeAddress, Utf8(row.Symbol), row.SymbolOffset,
                    Utf8(row.SourceFileName), row.SourceLineNumber));
            }
        }

        var size = rows.Count == 0 ? 1 : (int)rows.Max(static r => r.Id) + 1;
        table.NameId = new int[size];
        table.DsoId = new int[size];
        table.TierId = new int[size];
        table.FileId = new int[size];
        table.Line = new uint[size];
        table.SymbolOffset = new uint[size];
        table.RelativeAddress = new ulong[size];
        table.IsJit = new bool[size];
        table.IsOsr = new bool[size];
        table.DsoPath = new string[size];
        Array.Fill(table.DsoPath, string.Empty);

        foreach (var (id, dso, rel, symbol, symOff, file, line) in rows)
        {
            var isJit = IsJitImage(dso);
            var (method, tier) = DisplayName(symbol, dso, rel, isJit);
            var i = (int)id;
            table.NameId[i] = table.Names.Intern(method);
            table.DsoId[i] = table.Dsos.Intern(dso);
            table.TierId[i] = table.Tiers.Intern(tier ?? string.Empty);
            table.FileId[i] = table.Files.Intern(file);
            table.Line[i] = line;
            table.SymbolOffset[i] = symOff;
            table.RelativeAddress[i] = rel;
            table.IsJit[i] = isJit;
            table.IsOsr[i] = tier?.EndsWith("OSR", StringComparison.Ordinal) == true;
            table.DsoPath[i] = dso;
        }

        return table;
    }

    public static bool IsJitImage(string dso)
    {
        var name = Path.GetFileName(dso);
        return name.StartsWith("jitted-", StringComparison.Ordinal) && name.EndsWith(".so", StringComparison.Ordinal);
    }

    /// <summary>Same rules as the 'method' column of views.sql (CLI/QueryKit.cs).</summary>
    public static (string Method, string? Tier) DisplayName(string symbol, string dso, ulong relativeAddress, bool isJit)
    {
        if (symbol.Length != 0)
        {
            if (isJit && symbol.EndsWith(']'))
            {
                var open = symbol.LastIndexOf('[');
                if (open > 0 && symbol.AsSpan(open + 1, symbol.Length - open - 2).IndexOfAnyExcept(
                        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-") < 0)
                    return (symbol[..open], symbol[(open + 1)..^1]);
            }

            return (symbol, null);
        }

        if (dso.Length == 0)
            return (relativeAddress == 0 ? "[kernel]" : $"[unknown]+0x{relativeAddress:x}", null);

        return ($"{Path.GetFileName(dso)}+0x{relativeAddress:x}", null);
    }

    static string Utf8(Plank.RowApi.RowReaderBinaryValue value)
        => value.IsNull || value.Value.IsEmpty ? string.Empty : Encoding.UTF8.GetString(value.Value);
}

sealed class StringTable
{
    readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    public List<string> Values { get; } = [];

    public int Intern(string value)
    {
        if (_ids.TryGetValue(value, out var id))
            return id;

        id = Values.Count;
        Values.Add(value);
        _ids[value] = id;
        return id;
    }
}
