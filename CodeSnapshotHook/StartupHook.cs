using System.Buffers.Binary;
using System.Globalization;

/// <summary>
/// Loaded by the runtime through DOTNET_STARTUP_HOOKS (type name must be exactly 'StartupHook', no namespace).
/// When the process exits it copies every anonymous executable memory region (JIT code heaps, runtime stubs,
/// the copied GC write barrier) to the file named by PERFCONVERTER_CODE_SNAPSHOT.
/// </summary>
/// <remarks>
/// Intel PT decoding needs the exact bytes that ran. The jitdump has them for methods, but the runtime
/// logs some stubs shorter than their code (interface dispatch resolve stubs, R2R delay-load helpers)
/// and patches others after logging them (the write barrier). The CLI uses this snapshot to fill
/// those holes before 'perf inject --jit'.
/// File format: repeated [u64 start][u64 length][bytes], little endian.
/// </remarks>
internal static class StartupHook
{
    public static void Initialize()
    {
        var path = Environment.GetEnvironmentVariable("PERFCONVERTER_CODE_SNAPSHOT");
        if (string.IsNullOrEmpty(path) || !OperatingSystem.IsLinux())
            return;

        path = path.Replace("{pid}", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Snapshot(path);
    }

    static void Snapshot(string path)
    {
        try
        {
            using var memory = new FileStream("/proc/self/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            using var output = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            Span<byte> header = stackalloc byte[16];
            var buffer = new byte[1 << 20];

            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                // 7f1c2a000000-7f1c2a010000 rwxp 00000000 00:00 0      [pathname]
                var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 || parts[1].Length < 3 || parts[1][2] != 'x')
                    continue;

                var name = parts.Length >= 6 ? parts[5].Trim() : string.Empty;
                // Anonymous or runtime double-mapped (memfd) code only; files are on disk already.
                if (name.Length != 0 && !name.StartsWith("[anon", StringComparison.Ordinal) && !name.Contains("doublemapper", StringComparison.Ordinal))
                    continue;

                var range = parts[0].Split('-');
                var start = ulong.Parse(range[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var end = ulong.Parse(range[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                CopyRegion(memory, output, header, buffer, start, end);
            }

            output.Flush();
            output.Close();
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PerfConverter code snapshot failed: {ex.Message}");
        }
    }

    static void CopyRegion(FileStream memory, FileStream output, Span<byte> header, byte[] buffer, ulong start, ulong end)
    {
        // Copy page-aligned chunks; skip chunks the kernel refuses (guard pages) instead of failing the region.
        for (var chunkStart = start; chunkStart < end;)
        {
            var length = (int)Math.Min((ulong)buffer.Length, end - chunkStart);
            int read;
            try
            {
                memory.Position = (long)chunkStart;
                read = memory.Read(buffer, 0, length);
            }
            catch (IOException)
            {
                read = 0;
            }

            if (read > 0)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(header, chunkStart);
                BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)read);
                output.Write(header);
                output.Write(buffer, 0, read);
                chunkStart += (ulong)read;
            }
            else
            {
                chunkStart += 4096;
            }
        }
    }
}
