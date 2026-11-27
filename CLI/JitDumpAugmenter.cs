using System.Buffers.Binary;
using System.Text;

namespace CLI;

/// <summary>
/// Repairs a .NET jitdump with the code snapshot taken at process exit by the CodeSnapshotHook, before
/// <c>perf inject --jit</c> turns it into ELF images for Intel PT decoding.
/// </summary>
/// <remarks>
/// Intel PT decoding walks the actual code bytes and stops ("decode error") where perf has none or wrong ones.
/// The .NET runtime's jitdump is exact for methods but not for all stubs:
/// <list type="bullet">
/// <item>some stubs are logged shorter than their code (interface dispatch resolve stubs, R2R delay-load
/// helpers): the bytes after the logged end are added as extra records named after the stub;</item>
/// <item>some executable memory is never logged: added as <c>[unlogged code]</c> records;</item>
/// <item>some stubs are rewritten after being logged (the copied GC write barrier is swapped for another
/// variant once the GC is initialised): their bytes are replaced with the final ones.</item>
/// </list>
/// Added records get the timestamp of the first record so they are mapped for the whole trace; they never
/// overlap a logged record, so logged code always wins.
/// </remarks>
static class JitDumpAugmenter
{
    const uint CodeLoadRecord = 0;
    const int HeaderSize = 40;
    const int RecordHeaderSize = 16;
    const int CodeLoadFixedSize = RecordHeaderSize + 40; // pid, tid, vma, code_addr, code_size, code_index
    const int MinimumZeroRunToSplit = 64;

    public sealed record Result(int RecordsAdded, long BytesAdded, int StubsRefreshed);

    public static string SnapshotPathPattern(string jitDirectory) => Path.Combine(jitDirectory, "code-{pid}.snapshot");

    /// <summary>Augments every jit-&lt;pid&gt;.dump that has a matching code-&lt;pid&gt;.snapshot.</summary>
    public static IReadOnlyList<(string JitDump, Result Result)> AugmentDirectory(string jitDirectory)
    {
        var results = new List<(string, Result)>();
        foreach (var dump in Directory.EnumerateFiles(jitDirectory, "jit-*.dump"))
        {
            var pid = Path.GetFileNameWithoutExtension(dump)["jit-".Length..];
            var snapshot = Path.Combine(jitDirectory, $"code-{pid}.snapshot");
            if (File.Exists(snapshot))
                results.Add((dump, Augment(dump, snapshot)));
        }

        return results;
    }

    public static Result Augment(string jitDumpPath, string snapshotPath)
    {
        var dump = File.ReadAllBytes(jitDumpPath);
        if (dump.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(dump) != 0x4A695444)
            throw new InvalidDataException($"{jitDumpPath} is not a little-endian jitdump.");

        var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(dump.AsSpan(8));
        var pid = BinaryPrimitives.ReadUInt32LittleEndian(dump.AsSpan(20));
        var snapshot = ReadSnapshot(snapshotPath);

        var loads = new List<CodeLoad>();
        ulong firstTimestamp = ulong.MaxValue;
        ulong maxIndex = 0;
        for (var offset = headerSize; offset + RecordHeaderSize <= dump.Length;)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(dump.AsSpan(offset));
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(dump.AsSpan(offset + 4));
            if (size < RecordHeaderSize || offset + size > dump.Length)
                break; // truncated tail (process killed while writing)

            var timestamp = BinaryPrimitives.ReadUInt64LittleEndian(dump.AsSpan(offset + 8));
            firstTimestamp = Math.Min(firstTimestamp, timestamp);
            if (id == CodeLoadRecord && size >= CodeLoadFixedSize)
            {
                var codeAddress = BinaryPrimitives.ReadUInt64LittleEndian(dump.AsSpan(offset + 32));
                var codeSize = BinaryPrimitives.ReadUInt64LittleEndian(dump.AsSpan(offset + 40));
                var index = BinaryPrimitives.ReadUInt64LittleEndian(dump.AsSpan(offset + 48));
                var nameEnd = Array.IndexOf(dump, (byte)0, offset + CodeLoadFixedSize, size - (CodeLoadFixedSize));
                if (nameEnd > 0)
                {
                    var name = Encoding.UTF8.GetString(dump, offset + CodeLoadFixedSize, nameEnd - offset - CodeLoadFixedSize);
                    var codeOffset = nameEnd + 1;
                    var hasBytes = codeOffset + (long)codeSize <= offset + size && codeSize > 0;
                    loads.Add(new CodeLoad(codeAddress, codeSize, name, hasBytes ? codeOffset : -1));
                    maxIndex = Math.Max(maxIndex, index);
                }
            }

            offset += size;
        }

        if (loads.Count == 0 || snapshot.Count == 0)
            return new Result(0, 0, 0);

        var refreshed = RefreshPatchedStubs(dump, loads, snapshot);
        var added = BuildGapRecords(loads, snapshot, pid, firstTimestamp, maxIndex + 1, out var bytesAdded);

        var original = jitDumpPath + ".orig";
        if (!File.Exists(original))
            File.Copy(jitDumpPath, original);

        using (var output = File.Create(jitDumpPath))
        {
            // Added records go first: perf inject handles records in file order, and these must not depend
            // on anything later. They never overlap logged code.
            output.Write(dump, 0, headerSize);
            foreach (var record in added)
                output.Write(record);
            output.Write(dump, headerSize, dump.Length - headerSize);
        }

        return new Result(added.Count, bytesAdded, refreshed);
    }

    static int RefreshPatchedStubs(byte[] dump, List<CodeLoad> loads, List<Region> snapshot)
    {
        var refreshed = 0;
        foreach (var load in loads)
        {
            // Methods are never rewritten in place; stubs can be (the write barrier is).
            if (load.CodeOffset < 0 || !load.Name.StartsWith("stub ", StringComparison.Ordinal))
                continue;

            var current = TryGetBytes(snapshot, load.Address, load.Size);
            if (current.IsEmpty)
                continue;

            var logged = dump.AsSpan(load.CodeOffset, (int)load.Size);
            if (!logged.SequenceEqual(current))
            {
                current.CopyTo(logged);
                refreshed++;
            }
        }

        return refreshed;
    }

    static List<byte[]> BuildGapRecords(List<CodeLoad> loads, List<Region> snapshot, uint pid, ulong timestamp, ulong nextIndex, out long bytesAdded)
    {
        long totalBytes = 0;
        var covered = loads
            .Where(static load => load.Size > 0)
            .Select(static load => (Start: load.Address, End: load.Address + load.Size, load.Name))
            .OrderBy(static range => range.Start)
            .ToList();

        var records = new List<byte[]>();
        foreach (var region in snapshot)
        {
            var regionEnd = region.Start + (ulong)region.Bytes.Length;
            var cursor = region.Start;
            string? previousName = null;
            var firstCovered = LowerBound(covered, region.Start);

            for (var i = firstCovered; i <= covered.Count; i++)
            {
                var nextStart = i < covered.Count ? Math.Min(covered[i].Start, regionEnd) : regionEnd;
                if (nextStart > cursor)
                    AddGap(region, cursor, nextStart, previousName);

                if (i >= covered.Count || covered[i].Start >= regionEnd)
                    break;

                if (covered[i].End > cursor)
                {
                    cursor = covered[i].End;
                    previousName = covered[i].Name;
                }
            }
        }

        bytesAdded = totalBytes;
        return records;

        void AddGap(Region region, ulong start, ulong end, string? previousName)
        {
            // Split on long zero runs (unused heap space) and keep only runs that contain code.
            var bytes = region.Bytes.AsSpan((int)(start - region.Start), (int)(end - start));
            var position = 0;
            var isTail = previousName is not null;
            while (position < bytes.Length)
            {
                while (position < bytes.Length && bytes[position] == 0)
                {
                    position++;
                    isTail = false;
                }

                var runStart = position;
                var zeros = 0;
                while (position < bytes.Length && zeros < MinimumZeroRunToSplit)
                {
                    zeros = bytes[position] == 0 ? zeros + 1 : 0;
                    position++;
                }

                var runEnd = position - zeros;
                if (runEnd > runStart)
                {
                    var name = isTail && runStart == 0 ? previousName! : "[unlogged code]";
                    records.Add(CreateCodeLoad(pid, timestamp, start + (ulong)runStart, bytes[runStart..runEnd], nextIndex++, name));
                    totalBytes += runEnd - runStart;
                }

                isTail = false;
            }
        }
    }

    static int LowerBound(List<(ulong Start, ulong End, string Name)> covered, ulong address)
    {
        int low = 0, high = covered.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (covered[middle].End <= address)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    static byte[] CreateCodeLoad(uint pid, ulong timestamp, ulong address, ReadOnlySpan<byte> code, ulong index, string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var size = CodeLoadFixedSize + nameBytes.Length + 1 + code.Length;
        var record = new byte[size];
        var span = record.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, CodeLoadRecord);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)size);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..], timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], pid);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..], pid);
        BinaryPrimitives.WriteUInt64LittleEndian(span[24..], address); // vma
        BinaryPrimitives.WriteUInt64LittleEndian(span[32..], address); // code_addr
        BinaryPrimitives.WriteUInt64LittleEndian(span[40..], (ulong)code.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(span[48..], index);
        nameBytes.CopyTo(span[CodeLoadFixedSize..]);
        code.CopyTo(span[(CodeLoadFixedSize + nameBytes.Length + 1)..]);
        return record;
    }

    static ReadOnlySpan<byte> TryGetBytes(List<Region> snapshot, ulong address, ulong size)
    {
        foreach (var region in snapshot)
        {
            if (address >= region.Start && address + size <= region.Start + (ulong)region.Bytes.Length)
                return region.Bytes.AsSpan((int)(address - region.Start), (int)size);
        }

        return default;
    }

    static List<Region> ReadSnapshot(string path)
    {
        var regions = new List<Region>();
        var data = File.ReadAllBytes(path);
        for (var offset = 0; offset + 16 <= data.Length;)
        {
            var start = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset));
            var length = (int)BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset + 8));
            offset += 16;
            if (offset + length > data.Length)
                break;

            regions.Add(new Region(start, data.AsSpan(offset, length).ToArray()));
            offset += length;
        }

        // Merge adjacent chunks so stubs that straddle a chunk boundary are found.
        regions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<Region>();
        for (var i = 0; i < regions.Count;)
        {
            var start = regions[i].Start;
            var end = start + (ulong)regions[i].Bytes.Length;
            var j = i + 1;
            while (j < regions.Count && regions[j].Start == end)
                end += (ulong)regions[j++].Bytes.Length;

            if (j == i + 1)
            {
                merged.Add(regions[i]);
            }
            else
            {
                var bytes = new byte[end - start];
                for (var k = i; k < j; k++)
                    regions[k].Bytes.CopyTo(bytes, (int)(regions[k].Start - start));
                merged.Add(new Region(start, bytes));
            }

            i = j;
        }

        return merged;
    }

    readonly record struct CodeLoad(ulong Address, ulong Size, string Name, int CodeOffset);

    readonly record struct Region(ulong Start, byte[] Bytes);
}
