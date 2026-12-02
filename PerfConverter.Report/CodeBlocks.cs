using System.Buffers.Binary;
using System.Text.Json;
using Iced.Intel;
using Microsoft.Win32.SafeHandles;

namespace PerfConverter.Report;

/// <summary>
/// The straight-line code executed between two consecutive taken branches ("blocks"), disassembled.
/// </summary>
/// <remarks>
/// Intel PT records taken branches; between branch i (landing at its target) and branch i+1 (leaving from its
/// source) the CPU executed every instruction of that address range in order. Disassembling the range
/// therefore gives the exact executed instructions. Code bytes are read from the DSO or jitted image file:
/// perf's DSO-relative address is <c>ip - map.start + map.pgoff</c>, i.e. a file offset.
/// </remarks>
sealed class CodeBlocks(LocationTable locations, TextWriter log, string? kcorePath = null)
{
    // Kernel code (traced with --kernel): perf saves the kernel and module text in perf.data/kcore_dir/kcore,
    // an ELF core file whose PT_LOAD segments map kernel virtual addresses to file offsets.
    readonly List<(ulong Address, ulong Size, long Offset)> _kcoreSegments = ReadKcoreSegments(kcorePath);
    readonly SafeFileHandle? _kcore = kcorePath is not null && File.Exists(kcorePath) ? File.OpenHandle(kcorePath) : null;

    const int MaxBlockBytes = 1 << 16;
    const int MaxInstructions = 4096;

    // Keyed by module too: addresses are absolute, but a module can be unmapped and another mapped at its place.
    readonly Dictionary<(int Dso, ulong Start, ulong End), int> _blockIds = [];
    readonly List<Block> _blocks = [new Block(0, 0, 0, 0, 0)]; // 0 = unknown
    readonly List<(ushort Offset, byte Length, byte Kind, int Text)> _instructions = [];
    readonly StringTable _texts = new();
    readonly Dictionary<string, SafeFileHandle?> _files = new(StringComparer.Ordinal);
    readonly IntelFormatter _formatter = CreateFormatter();
    readonly StringOutput _output = new();
    readonly byte[] _buffer = new byte[MaxBlockBytes + 16];
    long _failures;

    readonly record struct Block(ulong Address, int FirstInstruction, int InstructionCount, int NameId, int DsoId);

    public int InstructionCount(int blockId) => _blocks[blockId].InstructionCount;

    /// <summary>Block executed after each branch (landing at its target, up to the next branch's source).</summary>
    public int[] AssignBlocks(ThreadBranches branches)
    {
        var ids = new int[branches.Count];
        for (var i = 0; i + 1 < branches.Count; i++)
        {
            var start = branches.Address[i];
            var end = branches.Ip[i + 1];
            if (start == 0 || end < start || end - start > MaxBlockBytes)
                continue;

            var startLocation = (int)branches.AddressLocation[i];
            var dso = startLocation > 0 && startLocation < locations.Count ? locations.DsoId[startLocation] : -1;
            if (!_blockIds.TryGetValue((dso, start, end), out var id))
            {
                id = Disassemble(start, end, startLocation, (int)branches.IpLocation[i + 1]);
                _blockIds[(dso, start, end)] = id;
            }

            ids[i] = id;
        }

        return ids;
    }

    int Disassemble(ulong start, ulong end, int startLocation, int endLocation)
    {
        if (startLocation <= 0 || startLocation >= locations.Count || endLocation <= 0 || endLocation >= locations.Count)
            return 0;

        var dso = locations.DsoPath[startLocation];
        if (dso.Length == 0 || locations.DsoId[startLocation] != locations.DsoId[endLocation])
            return 0;

        // Kernel and kernel modules ('[kernel.kallsyms]', '[ext4]', …): from kcore, by absolute address.
        // Other '[…]' maps ([vdso], [anon], …) have no file.
        SafeFileHandle? handle;
        long offset;
        if (dso[0] == '[')
        {
            if (_kcore is null || dso == "[vdso]" || !TryKcoreOffset(start, end - start + 15, out offset))
                return 0;
            handle = _kcore;
        }
        else
        {
            handle = Open(dso);
            offset = (long)locations.RelativeAddress[startLocation];
        }

        if (handle is null)
            return 0;

        var length = (int)(end - start) + 15; // the last instruction starts at 'end'
        int read;
        try
        {
            read = RandomAccess.Read(handle, _buffer.AsSpan(0, length), offset);
        }
        catch (IOException)
        {
            return Fail();
        }

        var decoder = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(_buffer, 0, read), start);
        var first = _instructions.Count;
        var count = 0;
        while (decoder.IP <= end && count < MaxInstructions)
        {
            decoder.Decode(out var instruction);
            if (instruction.IsInvalid)
            {
                _instructions.RemoveRange(first, _instructions.Count - first);
                return Fail();
            }

            _output.Reset();
            _formatter.Format(instruction, _output);
            var kind = instruction.FlowControl switch
            {
                FlowControl.Call or FlowControl.IndirectCall => (byte)1,
                FlowControl.Return => (byte)2,
                FlowControl.UnconditionalBranch or FlowControl.IndirectBranch => (byte)3,
                FlowControl.ConditionalBranch => (byte)4,
                FlowControl.Interrupt or FlowControl.Exception => (byte)5,
                _ => (byte)0,
            };
            _instructions.Add(((ushort)(instruction.IP - start), (byte)instruction.Length, kind, _texts.Intern(_output.ToString())));
            count++;
        }

        // The block must end exactly on the instruction that left it, or the bytes do not match the trace.
        if (count == 0 || start + _instructions[^1].Offset != end)
        {
            _instructions.RemoveRange(first, _instructions.Count - first);
            return Fail();
        }

        _blocks.Add(new Block(start, first, count, locations.NameId[startLocation], locations.DsoId[startLocation]));
        return _blocks.Count - 1;
    }

    bool TryKcoreOffset(ulong address, ulong length, out long offset)
    {
        foreach (var (segmentAddress, size, segmentOffset) in _kcoreSegments)
        {
            if (address >= segmentAddress && address + length <= segmentAddress + size)
            {
                offset = segmentOffset + (long)(address - segmentAddress);
                return true;
            }
        }

        offset = 0;
        return false;
    }

    static List<(ulong Address, ulong Size, long Offset)> ReadKcoreSegments(string? path)
    {
        var segments = new List<(ulong, ulong, long)>();
        if (path is null || !File.Exists(path))
            return segments;

        using var file = File.OpenRead(path);
        var header = new byte[64];
        if (file.Read(header) < 64 || header[0] != 0x7f || header[1] != (byte)'E' || header[4] != 2 /* 64-bit */)
            return segments;

        var programHeaders = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0x20));
        var entrySize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x36));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x38));
        var entry = new byte[entrySize];
        for (var i = 0; i < count; i++)
        {
            file.Position = programHeaders + (long)i * entrySize;
            if (file.Read(entry) < 56)
                break;
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry) != 1) // PT_LOAD
                continue;

            segments.Add((BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(16)),   // p_vaddr
                BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(32)),               // p_filesz
                (long)BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(8))));        // p_offset
        }

        return segments;
    }

    int Fail()
    {
        _failures++;
        return 0;
    }

    SafeFileHandle? Open(string path)
    {
        if (_files.TryGetValue(path, out var handle))
            return handle;

        try
        {
            handle = File.Exists(path) ? File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            handle = null;
        }

        // Thousands of jitted images: keep handles bounded.
        if (_files.Count > 512)
        {
            foreach (var open in _files.Values)
                open?.Dispose();
            _files.Clear();
        }

        _files[path] = handle;
        return handle;
    }

    /// <summary>
    /// code.blocks.bin: per block 24 bytes (u64 address, u32 first instruction, u32 count, u32 nameId, u32 dsoId);
    /// code.insns.bin: per instruction 8 bytes (u16 offset in block, u8 length, u8 kind, u32 text id);
    /// code.text.json: instruction texts.
    /// </summary>
    public void Write(string dataDirectory)
    {
        _kcore?.Dispose();
        foreach (var handle in _files.Values)
            handle?.Dispose();
        _files.Clear();

        using (var blocks = new BinaryWriter(File.Create(Path.Combine(dataDirectory, "code.blocks.bin"))))
        {
            foreach (var block in _blocks)
            {
                blocks.Write(block.Address);
                blocks.Write(block.FirstInstruction);
                blocks.Write(block.InstructionCount);
                blocks.Write(block.NameId);
                blocks.Write(block.DsoId);
            }
        }

        using (var instructions = new BinaryWriter(File.Create(Path.Combine(dataDirectory, "code.insns.bin"))))
        {
            foreach (var (offset, length, kind, text) in _instructions)
            {
                instructions.Write(offset);
                instructions.Write(length);
                instructions.Write(kind);
                instructions.Write(text);
            }
        }

        using (var text = File.Create(Path.Combine(dataDirectory, "code.text.json")))
            JsonSerializer.Serialize(text, _texts.Values, ReportJson.Default.ListString);

        log.WriteLine($"report: {(_blocks.Count - 1):N0} code blocks, {_instructions.Count:N0} instructions disassembled, {_failures:N0} blocks without code");
    }

    static IntelFormatter CreateFormatter()
    {
        var formatter = new IntelFormatter();
        formatter.Options.HexPrefix = "0x";
        formatter.Options.HexSuffix = "";
        formatter.Options.UppercaseHex = false;
        formatter.Options.SpaceAfterOperandSeparator = true;
        formatter.Options.FirstOperandCharIndex = 0;
        return formatter;
    }
}
