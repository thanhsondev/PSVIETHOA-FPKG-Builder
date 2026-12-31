using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using SharpCompress.Common;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.ZStandard;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SharpCompress.Writers.Tar;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Tạo các tệp kho lưu trữ giả lập sạch cho các phép thử (.zip, .7z, .rar, .tar.*, .gz, .xz, .bz2, .zst, phân mảnh, mật khẩu, hỏng, độc hại).
/// Không dùng dữ liệu game thật.
/// </summary>
internal static class ArchiveFixtures
{
    public static bool Has7zCli => FindTool("7z") is not null || FindTool("7zz") is not null;

    public static string? SevenZipTool => FindTool("7z") ?? FindTool("7zz");

    public static string? FindTool(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (File.Exists(full))
            {
                return full;
            }
        }

        foreach (var extra in new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" })
        {
            var full = Path.Combine(extra, name);
            if (File.Exists(full))
            {
                return full;
            }
        }

        return null;
    }

    public static void RunTool(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new IOException($"Không chạy được {exe}");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);
        if (proc.ExitCode != 0)
        {
            throw new IOException($"{exe} lỗi ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    /// <summary>Tạo tệp .zip với các mục tuỳ ý (hỗ trợ lưu không nén hoặc nén Deflate).</summary>
    public static string CreateZip(string path, IEnumerable<(string EntryName, byte[] Data, bool Stored)> entries)
    {
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach (var (name, data, stored) in entries)
        {
            var entry = zip.CreateEntry(name, stored ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
            using var s = entry.Open();
            s.Write(data);
        }

        return path;
    }

    /// <summary>Tạo tệp .zip bằng cách ghi raw bytes cho tên tệp (không đặt cờ UTF-8 bit 11) để kiểm thử bảng mã cũ (CP437, Shift-JIS, Windows-1252) hoặc đường dẫn độc hại.</summary>
    public static string CreateRawZip(string path, IEnumerable<(byte[] RawName, byte[] Data, uint ExternalAttr, ushort Flags, uint? OverrideUncompSize)> entries)
    {
        using var fs = File.Create(path);
        var cd = new MemoryStream();
        ushort count = 0;

        foreach (var (rawName, data, extAttr, flags, overrideSize) in entries)
        {
            var localOffset = (uint)fs.Position;
            var crc = ComputeCrc32(data);
            var announcedSize = overrideSize ?? (uint)data.Length;

            // Local file header (30 bytes + rawName)
            var lfh = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(0), 0x04034B50u);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(6), flags);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(8), 0); // Stored
            BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(14), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(18), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(22), announcedSize);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(26), (ushort)rawName.Length);
            fs.Write(lfh);
            fs.Write(rawName);
            fs.Write(data);

            // Central directory header (46 bytes + rawName)
            var cdh = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(cdh.AsSpan(0), 0x02014B50u);
            BinaryPrimitives.WriteUInt16LittleEndian(cdh.AsSpan(4), (3 << 8) | 20); // Unix creator
            BinaryPrimitives.WriteUInt16LittleEndian(cdh.AsSpan(6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(cdh.AsSpan(8), flags);
            BinaryPrimitives.WriteUInt16LittleEndian(cdh.AsSpan(10), 0); // Stored
            BinaryPrimitives.WriteUInt32LittleEndian(cdh.AsSpan(16), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(cdh.AsSpan(20), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(cdh.AsSpan(24), announcedSize);
            BinaryPrimitives.WriteUInt16LittleEndian(cdh.AsSpan(28), (ushort)rawName.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(cdh.AsSpan(38), extAttr);
            BinaryPrimitives.WriteUInt32LittleEndian(cdh.AsSpan(42), localOffset);
            cd.Write(cdh);
            cd.Write(rawName);
            count++;
        }

        var cdOffset = (uint)fs.Position;
        var cdBytes = cd.ToArray();
        fs.Write(cdBytes);

        // EOCD (22 bytes)
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(0), 0x06054B50u);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), count);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), count);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)cdBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), cdOffset);
        fs.Write(eocd);
        return path;
    }

    /// <summary>Tạo .tar (và tuỳ chọn nén thành .tar.gz, .tar.bz2, .tar.zst, .tar.xz).</summary>
    public static string CreateTar(string path, IEnumerable<(string EntryName, byte[] Data)> entries, CompressionType compression = CompressionType.None)
    {
        if (compression == CompressionType.LZMA || path.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
        {
            var rawTar = path + ".tmp.tar";
            try
            {
                CreateTar(rawTar, entries, CompressionType.None);
                var python = FindTool("python3") ?? throw new InvalidOperationException("python3 missing");
                RunTool(python, "-c", "import lzma, sys; open(sys.argv[2],'wb').write(lzma.compress(open(sys.argv[1],'rb').read()))", rawTar, path);
                return path;
            }
            finally
            {
                if (File.Exists(rawTar)) File.Delete(rawTar);
            }
        }

        if (compression == CompressionType.ZStandard || path.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase))
        {
            using var fsOut = File.Create(path);
            using var zst = new CompressionStream(fsOut, level: 3);
            using var tarWriter = WriterFactory.OpenWriter(zst, ArchiveType.Tar, new TarWriterOptions(CompressionType.None, finalizeArchiveOnClose: true));
            foreach (var (name, data) in entries)
            {
                using var ms = new MemoryStream(data, writable: false);
                tarWriter.Write(name, ms, DateTime.UtcNow);
            }

            return path;
        }

        using var fs = File.Create(path);
        var opts = new TarWriterOptions(compression, finalizeArchiveOnClose: true);
        using var writer = WriterFactory.OpenWriter(fs, ArchiveType.Tar, opts);
        foreach (var (name, data) in entries)
        {
            using var ms = new MemoryStream(data, writable: false);
            writer.Write(name, ms, DateTime.UtcNow);
        }

        return path;
    }

    /// <summary>Tạo tệp nén đơn .gz, .bz2, .zst hoặc .xz.</summary>
    public static string CreateSingleCompressed(string path, byte[] data)
    {
        var lower = path.ToLowerInvariant();
        if (lower.EndsWith(".gz", StringComparison.Ordinal))
        {
            using var fs = File.Create(path);
            using var gz = new GZipStream(fs, CompressionLevel.Fastest);
            gz.Write(data);
        }
        else if (lower.EndsWith(".bz2", StringComparison.Ordinal))
        {
            using var fs = File.Create(path);
            using var bz = BZip2Stream.Create(fs, SharpCompress.Compressors.CompressionMode.Compress, false);
            bz.Write(data);
        }
        else if (lower.EndsWith(".zst", StringComparison.Ordinal))
        {
            using var fs = File.Create(path);
            using var zst = new CompressionStream(fs, level: 3);
            zst.Write(data);
        }
        else if (lower.EndsWith(".xz", StringComparison.Ordinal))
        {
            var raw = path + ".raw";
            try
            {
                File.WriteAllBytes(raw, data);
                var python = FindTool("python3") ?? throw new InvalidOperationException("python3 missing");
                RunTool(python, "-c", "import lzma, sys; open(sys.argv[2],'wb').write(lzma.compress(open(sys.argv[1],'rb').read()))", raw, path);
            }
            finally
            {
                if (File.Exists(raw)) File.Delete(raw);
            }
        }

        return path;
    }

    /// <summary>Tạo .7z bằng công cụ 7z khi có trên máy (hỗ trợ solid, mật khẩu, -mhe=on) hoặc SharpCompress SevenZipWriter.</summary>
    public static string Create7z(string outputPath, IEnumerable<(string RelName, byte[] Data)> entries, string? password = null, bool encryptHeaders = false, bool solid = false)
    {
        var staging = Path.Combine(Path.GetDirectoryName(outputPath)!, "s7z-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var names = new List<string>();
            foreach (var (rel, data) in entries)
            {
                var full = Path.Combine(staging, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, data);
                names.Add(rel);
            }

            if (SevenZipTool is { } tool)
            {
                var args = new List<string> { "a", "-t7z", solid ? "-ms=on" : "-ms=off" };
                if (!string.IsNullOrEmpty(password))
                {
                    args.Add("-p" + password);
                    if (encryptHeaders)
                    {
                        args.Add("-mhe=on");
                    }
                }

                args.Add(outputPath);
                var psi = new ProcessStartInfo(tool)
                {
                    WorkingDirectory = staging,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.ArgumentList.Add(".");
                using var proc = Process.Start(psi)!;
                var err = proc.StandardError.ReadToEnd();
                proc.WaitForExit(60_000);
                if (proc.ExitCode != 0)
                {
                    throw new IOException($"7z failed: {err}");
                }

                return outputPath;
            }

            if (!string.IsNullOrEmpty(password))
            {
                throw new NotSupportedException("7z CLI required for password-encrypted 7z fixture.");
            }

            using var fs = File.Create(outputPath);
            using var writer = WriterFactory.OpenWriter(fs, ArchiveType.SevenZip, new SevenZipWriterOptions());
            foreach (var rel in names)
            {
                var full = Path.Combine(staging, rel.Replace('/', Path.DirectorySeparatorChar));
                using var input = File.OpenRead(full);
                writer.Write(rel, input, DateTime.UtcNow);
            }

            return outputPath;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    /// <summary>Cắt một tệp thành các phần .001, .002, … để kiểm thử kho chia phần.</summary>
    public static List<string> SplitIntoNumberedVolumes(string sourceFile, long partSize)
    {
        var bytes = File.ReadAllBytes(sourceFile);
        var parts = new List<string>();
        var idx = 1;
        for (long offset = 0; offset < bytes.Length; offset += partSize, idx++)
        {
            var len = (int)Math.Min(partSize, bytes.Length - offset);
            var partPath = $"{sourceFile}.{idx:D3}";
            using var fs = File.Create(partPath);
            fs.Write(bytes, (int)offset, len);
            parts.Add(partPath);
        }

        File.Delete(sourceFile);
        return parts;
    }

    /// <summary>
    /// Tạo tệp RAR4 lưu không nén (method 0x30) chuẩn đặc tả RAR 4.x — hoàn toàn tổng hợp (không chứa dữ liệu game thật).
    /// Hỗ trợ tạo cả tệp đơn lẫn tập nhiều phần (.part1.rar, .part2.rar…) với một mục bị tách ngang hai phần.
    /// </summary>
    public static List<string> CreateSyntheticRar4Stored(string basePathWithoutExt, string entryName, byte[] data, int partsCount = 1)
    {
        var nameBytes = Encoding.ASCII.GetBytes(entryName.Replace('/', '\\'));
        var fileCrc = ComputeCrc32(data);
        var results = new List<string>();

        if (partsCount <= 1)
        {
            var path = basePathWithoutExt + ".rar";
            using var fs = File.Create(path);
            WriteRar4HeaderAndFile(fs, nameBytes, data, 0, data.Length, (uint)data.Length, fileCrc, isMultiVolume: false, splitBefore: false, splitAfter: false, isLastVolume: true);
            results.Add(path);
            return results;
        }

        var chunkSize = (data.Length + partsCount - 1) / partsCount;
        var offset = 0;
        for (var p = 1; p <= partsCount; p++)
        {
            var take = Math.Min(chunkSize, data.Length - offset);
            var path = $"{basePathWithoutExt}.part{p}.rar";
            using var fs = File.Create(path);
            WriteRar4HeaderAndFile(
                fs, nameBytes, data, offset, take, (uint)data.Length, fileCrc,
                isMultiVolume: true,
                splitBefore: p > 1,
                splitAfter: p < partsCount,
                isLastVolume: p == partsCount);
            offset += take;
            results.Add(path);
        }

        return results;
    }

    private static void WriteRar4HeaderAndFile(
        Stream output,
        byte[] nameBytes,
        byte[] fullData,
        int dataOffset,
        int packLen,
        uint unpSize,
        uint fileCrc,
        bool isMultiVolume,
        bool splitBefore,
        bool splitAfter,
        bool isLastVolume)
    {
        // 1. RAR4 Marker block (7 bytes)
        output.Write("Rar!\x1a\x07\x00"u8);

        // 2. Main Archive Header (13 bytes, type 0x73)
        var main = new byte[13];
        main[2] = 0x73;
        ushort mainFlags = 0;
        if (isMultiVolume)
        {
            mainFlags |= 0x0001; // MHD_VOLUME
            mainFlags |= 0x0010; // MHD_NEWNUMBERING
        }

        BinaryPrimitives.WriteUInt16LittleEndian(main.AsSpan(3), mainFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(main.AsSpan(5), (ushort)main.Length);
        var mainCrc = (ushort)(ComputeCrc32(main.AsSpan(2)) & 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(main.AsSpan(0), mainCrc);
        output.Write(main);

        // 3. File Header (32 + nameBytes.Length, type 0x74)
        var fh = new byte[32 + nameBytes.Length];
        fh[2] = 0x74;
        ushort fflags = 0x8000; // LONG_BLOCK
        if (splitBefore) fflags |= 0x0001;
        if (splitAfter) fflags |= 0x0002;
        BinaryPrimitives.WriteUInt16LittleEndian(fh.AsSpan(3), fflags);
        BinaryPrimitives.WriteUInt16LittleEndian(fh.AsSpan(5), (ushort)fh.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fh.AsSpan(7), (uint)packLen);
        BinaryPrimitives.WriteUInt32LittleEndian(fh.AsSpan(11), unpSize);
        fh[15] = 2; // Host OS: Win32
        BinaryPrimitives.WriteUInt32LittleEndian(fh.AsSpan(16), fileCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(fh.AsSpan(20), 0x5A000000u); // DOS time
        fh[24] = 29; // UnpVer 2.9
        fh[25] = 0x30; // Method = Store
        BinaryPrimitives.WriteUInt16LittleEndian(fh.AsSpan(26), (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fh.AsSpan(28), 0x20); // File attr
        nameBytes.CopyTo(fh, 32);
        var fhCrc = (ushort)(ComputeCrc32(fh.AsSpan(2)) & 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(fh.AsSpan(0), fhCrc);
        output.Write(fh);
        output.Write(fullData, dataOffset, packLen);

        // 4. End of Archive Header (7 bytes, type 0x7B)
        var end = new byte[7];
        end[2] = 0x7B;
        ushort endFlags = isLastVolume ? (ushort)0x4000 : (ushort)0x4001; // 0x0001 = next volume
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(3), endFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(5), (ushort)end.Length);
        var endCrc = (ushort)(ComputeCrc32(end.AsSpan(2)) & 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(0), endCrc);
        output.Write(end);
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[i] = c;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }
}
