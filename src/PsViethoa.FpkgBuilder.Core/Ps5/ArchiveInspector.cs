using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Tar;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Nhận diện kho lưu trữ, gom tập chia phần, chuẩn hoá tên tệp đa bảng mã/Unicode NFC và đọc nhanh danh sách mục.</summary>
public static partial class ArchiveInspector
{
    private const long QuickCompressedTarLimitBytes = 64L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Lazy<Encoding> Cp437 = new(() => Encoding.GetEncoding(437));
    private static readonly Lazy<Encoding> Cp932 = new(() => Encoding.GetEncoding(932));
    private static readonly Lazy<Encoding> Cp1252 = new(() => Encoding.GetEncoding(1252));

    static ArchiveInspector()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [GeneratedRegex(@"^(?<base>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RarPartRegex();

    [GeneratedRegex(@"^(?<base>.+)\.(?<letter>[rs])(?<num>\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RarOldVolumeRegex();

    [GeneratedRegex(@"^(?<base>.+)\.z(?<num>\d{2,})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ZipSpanVolumeRegex();

    [GeneratedRegex(@"^(?<base>.+)\.(?<num>\d{3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitNumberVolumeRegex();

    /// <summary>Kiểm tra nhanh theo đuôi tên tệp xem đường dẫn có phải kho lưu trữ hoặc một phần của kho nhiều phần hay không.</summary>
    public static bool IsArchivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (RarPartRegex().IsMatch(name) || RarOldVolumeRegex().IsMatch(name) || ZipSpanVolumeRegex().IsMatch(name))
        {
            return true;
        }

        var splitMatch = SplitNumberVolumeRegex().Match(name);
        if (splitMatch.Success && DetectFormatFromName(splitMatch.Groups["base"].Value) != ArchiveFormat.Unknown)
        {
            return true;
        }

        return DetectFormatFromName(name) != ArchiveFormat.Unknown;
    }

    /// <summary>Phân giải định dạng và toàn bộ các tệp thành phần (.part1.rar, .r00, .zip.001, .7z.001, .z01…) của một đường dẫn.</summary>
    public static ArchiveVolumeSet ResolveVolumes(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full) ?? ".";
        var name = Path.GetFileName(full);

        // 1. Tập chia phần dạng cắt byte: .zip.001, .7z.001, .rar.001, .tar.zst.001…
        var splitMatch = SplitNumberVolumeRegex().Match(name);
        if (splitMatch.Success)
        {
            var baseName = splitMatch.Groups["base"].Value;
            var innerFmt = DetectFormatFromName(baseName);
            if (innerFmt != ArchiveFormat.Unknown)
            {
                return ResolveSplitNumberVolumes(dir, baseName, innerFmt, full);
            }
        }

        // 2. RAR mới: .part1.rar, .part01.rar, .part2.rar…
        var rarPartMatch = RarPartRegex().Match(name);
        if (rarPartMatch.Success)
        {
            return ResolveRarPartVolumes(dir, rarPartMatch.Groups["base"].Value, full);
        }

        // 3. RAR cũ: .rar + .r00, .r01…
        var rarOldMatch = RarOldVolumeRegex().Match(name);
        if (rarOldMatch.Success)
        {
            return ResolveRarOldVolumes(dir, rarOldMatch.Groups["base"].Value, full);
        }

        if (name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
        {
            var stem = name[..^4];
            var oldSet = ResolveRarOldVolumes(dir, stem, full);
            if (oldSet.VolumePaths.Count > 1 || oldSet.MissingParts.Count > 0)
            {
                return oldSet;
            }

            return new ArchiveVolumeSet(full, [full], ArchiveFormat.Rar, IsSplitStream: false, []);
        }

        // 4. ZIP chia nhiều phần: .z01, .z02, …, .zip
        var zipSpanMatch = ZipSpanVolumeRegex().Match(name);
        if (zipSpanMatch.Success)
        {
            return ResolveZipSpanVolumes(dir, zipSpanMatch.Groups["base"].Value, full);
        }

        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var stem = name[..^4];
            var spanned = ResolveZipSpanVolumes(dir, stem, full);
            if (spanned.VolumePaths.Count > 1 || spanned.MissingParts.Count > 0)
            {
                return spanned;
            }

            return new ArchiveVolumeSet(full, [full], ArchiveFormat.Zip, IsSplitStream: false, []);
        }

        // 5. Tệp kho lưu trữ đơn lẻ
        var fmt = DetectFormatFromName(name);
        return new ArchiveVolumeSet(full, [full], fmt, IsSplitStream: false, []);
    }

    /// <summary>Gom các đường dẫn thuộc cùng một tập chia phần thành một đại diện duy nhất, giữ nguyên các đường dẫn khác.</summary>
    internal static List<(string OriginalPath, ArchiveVolumeSet? Volumes)> GroupDroppedPaths(IReadOnlyList<string> paths)
    {
        var seen = new HashSet<string>(PathComparer);
        var result = new List<(string, ArchiveVolumeSet?)>(paths.Count);

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (HelperFtp.IsAppleDouble(full) || seen.Contains(full))
            {
                continue;
            }

            if (File.Exists(full) && IsArchivePath(full))
            {
                var set = ResolveVolumes(full);
                if (!seen.Add(set.PrimaryPath))
                {
                    continue;
                }

                foreach (var vol in set.VolumePaths)
                {
                    seen.Add(vol);
                }

                result.Add((set.PrimaryPath, set));
            }
            else if (seen.Add(full))
            {
                result.Add((full, null));
            }
        }

        return result;
    }

    /// <summary>Đọc tiêu đề kho lưu trữ (không giải nén dữ liệu ra đĩa). Ném <see cref="ArchivePasswordException"/> khi mật khẩu sai.</summary>
    public static ArchiveSummary Inspect(string archivePath, string? password = null, Encoding? fallbackEncoding = null, CancellationToken ct = default) =>
        InspectCore(archivePath, password, fallbackEncoding, preview: true, ct);

    // Cài toàn bộ không thể dựa vào 512 mục đầu của bản xem nhanh TAR nén.
    internal static Task<ArchiveSummary> InspectAllAsync(string archivePath, string? password, Encoding? fallbackEncoding, CancellationToken ct) =>
        Task.Run(() => InspectCore(archivePath, password, fallbackEncoding, preview: false, ct), ct);

    private static ArchiveSummary InspectCore(string archivePath, string? password, Encoding? fallbackEncoding, bool preview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var volumes = ResolveVolumes(archivePath);
        if (volumes.Format == ArchiveFormat.Unknown)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", Path.GetFileName(archivePath)));
        }

        long totalArchiveSize = 0;
        foreach (var vol in volumes.VolumePaths)
        {
            if (File.Exists(vol))
            {
                totalArchiveSize += new FileInfo(vol).Length;
            }
        }

        if (volumes.MissingParts.Count > 0)
        {
            var missingMsg = Loc.F("Archive.Error.MissingPart", string.Join(", ", volumes.MissingParts));
            return new ArchiveSummary(
                volumes.PrimaryPath,
                volumes.Format,
                volumes.VolumePaths,
                totalArchiveSize,
                UnpackedSize: null,
                EntryCount: null,
                NeedsPassword: false,
                IsEncrypted: false,
                IsSolid: false,
                SingleTopFolder: null,
                LooksLikeGameDump: false,
                Packages: [],
                MissingPartMessage: missingMsg);
        }

        if (IsSingleFileCompressedFormat(volumes.Format))
        {
            return InspectSingleCompressedFile(volumes, totalArchiveSize, ct);
        }

        if (IsCompressedTarFormat(volumes.Format))
        {
            return InspectCompressedTar(volumes, totalArchiveSize, fallbackEncoding, preview, ct);
        }

        return InspectContainerArchive(volumes, totalArchiveSize, password, fallbackEncoding, ct);
    }

    /// <summary>
    /// Chuẩn hoá và kiểm tra an toàn một đường dẫn bên trong kho lưu trữ.
    /// Trả về null cho mục rác (__MACOSX, ._*, .DS_Store, Thumbs.db); ném <see cref="ArchiveUnsafePathException"/> khi thoát khỏi thư mục đích.
    /// </summary>
    public static string? SanitizeEntryPath(string rawEntryPath)
    {
        if (string.IsNullOrEmpty(rawEntryPath))
        {
            return null;
        }

        if (rawEntryPath.Contains('\0'))
        {
            throw new ArchiveUnsafePathException(rawEntryPath, Loc.F("Archive.Error.UnsafePath", rawEntryPath));
        }

        // Chặn đường dẫn tuyệt đối (/..., \..., \\server\share) và ký tự ổ đĩa Windows (C:...)
        if (rawEntryPath[0] is '/' or '\\')
        {
            throw new ArchiveUnsafePathException(rawEntryPath, Loc.F("Archive.Error.UnsafePath", rawEntryPath));
        }

        if (rawEntryPath.Length >= 2 && char.IsAsciiLetter(rawEntryPath[0]) && rawEntryPath[1] == ':')
        {
            throw new ArchiveUnsafePathException(rawEntryPath, Loc.F("Archive.Error.UnsafePath", rawEntryPath));
        }

        var normalized = rawEntryPath.Normalize(NormalizationForm.FormC);
        var rawSegments = normalized.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            return null;
        }

        var clean = new List<string>(rawSegments.Length);
        foreach (var seg in rawSegments)
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == ".." || (seg.Length >= 2 && char.IsAsciiLetter(seg[0]) && seg[1] == ':'))
            {
                throw new ArchiveUnsafePathException(rawEntryPath, Loc.F("Archive.Error.UnsafePath", rawEntryPath));
            }

            if (IsJunkSegment(seg))
            {
                return null;
            }

            clean.Add(seg);
        }

        if (clean.Count == 0)
        {
            return null;
        }

        var leaf = clean[^1];
        if (IsJunkFileName(leaf))
        {
            return null;
        }

        return string.Join('/', clean);
    }

    internal static bool IsJunkSegment(string segment) =>
        segment.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase);

    internal static bool IsJunkFileName(string name) =>
        name.StartsWith("._", StringComparison.Ordinal)
        || name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase);

    internal static int? TryGetAttrib(IEntry entry)
    {
        try
        {
            return entry.Attrib;
        }
        catch (NotImplementedException)
        {
            return null;
        }
    }

    internal static bool IsLinkEntry(IEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.LinkTarget))
        {
            return true;
        }

        if (TryGetAttrib(entry) is { } attr)
        {
            var high = (attr >> 16) & 0xF000;
            var low = attr & 0xF000;
            if (high == 0xA000 || low == 0xA000)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsPackageFileName(string name) =>
        name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fpkg", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSingleFileCompressedFormat(ArchiveFormat format) =>
        format is ArchiveFormat.GZip or ArchiveFormat.Xz or ArchiveFormat.BZip2 or ArchiveFormat.Zstd;

    internal static bool IsCompressedTarFormat(ArchiveFormat format) =>
        format is ArchiveFormat.TarGZip or ArchiveFormat.TarXz or ArchiveFormat.TarBZip2 or ArchiveFormat.TarZstd;

    internal static string StripArchiveExtension(string path)
    {
        var name = Path.GetFileName(path);
        var splitMatch = SplitNumberVolumeRegex().Match(name);
        if (splitMatch.Success && DetectFormatFromName(splitMatch.Groups["base"].Value) != ArchiveFormat.Unknown)
        {
            name = splitMatch.Groups["base"].Value;
        }

        var rarPart = RarPartRegex().Match(name);
        if (rarPart.Success)
        {
            return rarPart.Groups["base"].Value;
        }

        var rarOld = RarOldVolumeRegex().Match(name);
        if (rarOld.Success)
        {
            return rarOld.Groups["base"].Value;
        }

        var zipSpan = ZipSpanVolumeRegex().Match(name);
        if (zipSpan.Success)
        {
            return zipSpan.Groups["base"].Value;
        }

        foreach (var compound in new[] { ".tar.gz", ".tar.xz", ".tar.bz2", ".tar.zst" })
        {
            if (name.EndsWith(compound, StringComparison.OrdinalIgnoreCase))
            {
                return name[..^compound.Length];
            }
        }

        return Path.GetFileNameWithoutExtension(name);
    }

    internal static string StripSingleCompressionExtension(string path)
    {
        var name = Path.GetFileName(path);
        var splitMatch = SplitNumberVolumeRegex().Match(name);
        if (splitMatch.Success && DetectFormatFromName(splitMatch.Groups["base"].Value) != ArchiveFormat.Unknown)
        {
            name = splitMatch.Groups["base"].Value;
        }

        foreach (var ext in new[] { ".gz", ".xz", ".bz2", ".zst" })
        {
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && name.Length > ext.Length)
            {
                return name[..^ext.Length];
            }
        }

        return name;
    }

    internal static ReaderOptions CreateReaderOptions(string? password, Encoding? fallbackEncoding, bool leaveStreamOpen = false)
    {
        var encoding = new ArchiveEncoding
        {
            Default = fallbackEncoding ?? Cp1252.Value,
            UTF8 = Encoding.UTF8,
            CustomDecoder = (bytes, index, count, type) => DecodeEntryName(bytes, index, count, type, fallbackEncoding),
        };
        return new ReaderOptions
        {
            Password = password,
            ArchiveEncoding = encoding,
            LeaveStreamOpen = leaveStreamOpen,
            LookForHeader = true,
        };
    }

    /// <summary>
    /// Giải mã tên tệp trong kho lưu trữ cũ: ưu tiên UTF-8 khi cờ đặt hoặc chuỗi UTF-8 hợp lệ,
    /// sau đó dùng bảng mã người dùng chỉ định hoặc tự nhận diện Shift-JIS (CP932) / Windows-1252 / CP437, rồi chuẩn hoá NFC.
    /// </summary>
    internal static string DecodeEntryName(byte[] bytes, int index, int count, EncodingType type, Encoding? fallbackEncoding)
    {
        if (count <= 0)
        {
            return string.Empty;
        }

        var span = bytes.AsSpan(index, count);
        var allAscii = true;
        foreach (var b in span)
        {
            if (b >= 0x80)
            {
                allAscii = false;
                break;
            }
        }

        if (allAscii)
        {
            return Encoding.ASCII.GetString(span);
        }

        if (type == EncodingType.UTF8)
        {
            return Encoding.UTF8.GetString(span).Normalize(NormalizationForm.FormC);
        }

        try
        {
            return StrictUtf8.GetString(span).Normalize(NormalizationForm.FormC);
        }
        catch (DecoderFallbackException)
        {
        }

        if (fallbackEncoding is not null)
        {
            return fallbackEncoding.GetString(span).Normalize(NormalizationForm.FormC);
        }

        if (LooksLikeShiftJis(span))
        {
            return Cp932.Value.GetString(span).Normalize(NormalizationForm.FormC);
        }

        if (LooksLikeWindows1252(span))
        {
            return Cp1252.Value.GetString(span).Normalize(NormalizationForm.FormC);
        }

        return Cp437.Value.GetString(span).Normalize(NormalizationForm.FormC);
    }

    private static bool LooksLikeShiftJis(ReadOnlySpan<byte> bytes)
    {
        var pairs = 0;
        var i = 0;
        while (i < bytes.Length)
        {
            var b = bytes[i];
            if (b < 0x80)
            {
                i++;
                continue;
            }

            // Half-width katakana (0xA1..0xDF)
            if (b is >= 0xA1 and <= 0xDF)
            {
                i++;
                continue;
            }

            // Lead byte của cặp 2 byte Shift-JIS
            if ((b is >= 0x81 and <= 0x9F) || (b is >= 0xE0 and <= 0xEF))
            {
                if (i + 1 >= bytes.Length)
                {
                    return false;
                }

                var b2 = bytes[i + 1];
                if (b2 is (< 0x40) or 0x7F or (> 0xFC))
                {
                    return false;
                }

                // Tránh nhận nhầm chữ Latin-1 (0xE0..0xEF) đứng liền chữ thường ASCII (như "résumé") thành Shift-JIS.
                if (b >= 0xE0 && b2 is >= (byte)'a' and <= (byte)'z' && i > 0 && bytes[i - 1] is >= (byte)'A' and <= (byte)'z')
                {
                    return false;
                }

                pairs++;
                i += 2;
                continue;
            }

            return false;
        }

        if (pairs == 0)
        {
            return false;
        }

        var decoded = Cp932.Value.GetString(bytes);
        foreach (var ch in decoded)
        {
            if (ch is (>= '\u3040' and <= '\u30FF') or (>= '\u4E00' and <= '\u9FFF'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeWindows1252(ReadOnlySpan<byte> bytes)
    {
        var hasLatin1Accent = false;
        foreach (var b in bytes)
        {
            // Các byte không tồn tại trong Windows-1252 (nhưng là chữ có dấu phổ biến trong CP437: ü=0x81, ì=0x8D, Å=0x8F, É=0x90, ¥=0x9D)
            if (b is 0x81 or 0x8D or 0x8F or 0x90 or 0x9D)
            {
                return false;
            }

            if (b >= 0xC0)
            {
                hasLatin1Accent = true;
            }
        }

        return hasLatin1Accent;
    }

    /// <summary>Mở kho lưu trữ theo đúng loại (không nuốt CryptographicException như ArchiveFactory.OpenArchive).</summary>
    internal static (IArchive Archive, Stream? OwnedStream) OpenContainerArchive(
        ArchiveVolumeSet volumes,
        string? password,
        Encoding? fallbackEncoding)
    {
        var opts = CreateReaderOptions(password, fallbackEncoding, leaveStreamOpen: false);

        if (volumes.IsSplitStream)
        {
            var concat = new ConcatenatedFileStream(volumes.VolumePaths);
            try
            {
                var archive = OpenArchiveFromStream(concat, volumes.Format, opts);
                return (archive, concat);
            }
            catch
            {
                concat.Dispose();
                throw;
            }
        }

        if (volumes.VolumePaths.Count > 1)
        {
            var files = volumes.VolumePaths.Select(p => new FileInfo(p)).ToList();
            return volumes.Format switch
            {
                ArchiveFormat.Rar => (RarArchive.OpenArchive(files, opts), null),
                ArchiveFormat.Zip => (ZipArchive.OpenArchive(files, opts), null),
                _ => (ArchiveFactory.OpenArchive(files, opts), null),
            };
        }

        var stream = new FileStream(volumes.PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024);
        try
        {
            var archive = OpenArchiveFromStream(stream, volumes.Format, opts);
            return (archive, stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static IArchive OpenArchiveFromStream(Stream stream, ArchiveFormat format, ReaderOptions opts) =>
        format switch
        {
            ArchiveFormat.Zip => ZipArchive.OpenArchive(stream, opts),
            ArchiveFormat.SevenZip => SevenZipArchive.OpenArchive(stream, opts),
            ArchiveFormat.Rar => RarArchive.OpenArchive(stream, opts),
            ArchiveFormat.Tar => TarArchive.OpenArchive(stream, opts),
            _ => ArchiveFactory.OpenArchive(stream, opts),
        };

    /// <summary>Mở bộ đọc TAR nén (.tar.gz, .tar.xz, .tar.bz2, .tar.zst) trực tiếp trên luồng gốc hỗ trợ seek của SharpCompress.</summary>
    internal static (IReader Reader, Stream BaseStream) OpenCompressedTarReader(ArchiveVolumeSet volumes, ReaderOptions opts)
    {
        Stream baseStream = volumes.IsSplitStream
            ? new ConcatenatedFileStream(volumes.VolumePaths)
            : new FileStream(volumes.PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024);

        try
        {
            var reader = SharpCompress.Readers.Tar.TarReader.OpenReader(baseStream, opts);
            return (reader, baseStream);
        }
        catch
        {
            baseStream.Dispose();
            throw;
        }
    }

    /// <summary>Mở luồng giải nén cho các định dạng nén đơn tệp (.gz, .xz, .bz2, .zst) hoặc ghép chia phần của chúng.</summary>
    internal static (Stream Decompressed, Stream BaseStream) OpenSingleCompressedStream(ArchiveVolumeSet volumes)
    {
        Stream baseStream = volumes.IsSplitStream
            ? new ConcatenatedFileStream(volumes.VolumePaths)
            : new FileStream(volumes.PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024);

        try
        {
            Stream decoded = volumes.Format switch
            {
                ArchiveFormat.GZip or ArchiveFormat.TarGZip => new System.IO.Compression.GZipStream(baseStream, System.IO.Compression.CompressionMode.Decompress, leaveOpen: false),
                ArchiveFormat.BZip2 or ArchiveFormat.TarBZip2 => SharpCompress.Compressors.BZip2.BZip2Stream.Create(baseStream, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true),
                ArchiveFormat.Xz or ArchiveFormat.TarXz => new SharpCompress.Compressors.Xz.XZStream(baseStream),
                ArchiveFormat.Zstd or ArchiveFormat.TarZstd => new SharpCompress.Compressors.ZStandard.DecompressionStream(baseStream),
                _ => throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", Path.GetFileName(volumes.PrimaryPath))),
            };
            return (decoded, baseStream);
        }
        catch
        {
            baseStream.Dispose();
            throw;
        }
    }

    // GZipStream có thể trả EOF khi tệp bị cắt trước đuôi. ISIZE chỉ là số byte của thành viên cuối modulo 4 GiB.
    internal static async Task CheckGzipSizeAsync(Stream source, long written, string name, CancellationToken ct)
    {
        if (source.Length < 18)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", name));
        }

        source.Seek(-8, SeekOrigin.End);
        var trailer = new byte[8];
        await source.ReadExactlyAsync(trailer, ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(trailer.AsSpan(4));
        if (size == (uint)written)
        {
            return;
        }

        // Nhiều thành viên nối nhau: chỉ chấp nhận chênh lệch khi đuôi khớp CRC của thành viên cuối.
        var expected = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        if (size > written)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", name));
        }

        // Chỉ đọc lại một lượt. Tách khối 1 GiB vì Combine nhận độ dài kiểu int.
        source.Position = 0;
        using var decoded = new System.IO.Compression.GZipStream(source, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
        var buffer = new byte[128 * 1024];
        var blocks = new List<(int Crc, int Size)>();
        long prefix = (uint)(written - size);
        long position = 0;
        while (position < written)
        {
            var skip = position < prefix;
            var length = (int)Math.Min(1 << 30, (skip ? prefix : written) - position);
            var crc = new SharpCompress.Compressors.Deflate.CRC32();
            for (var left = length; left > 0;)
            {
                var read = await decoded.ReadAsync(buffer.AsMemory(0, Math.Min(left, buffer.Length)), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", name));
                }
                if (!skip)
                {
                    crc.SlurpBlock(buffer, 0, read);
                }
                left -= read;
            }
            if (!skip)
            {
                blocks.Add((crc.Crc32Result, length));
            }
            position += length;
        }

        for (var start = 0; start < blocks.Count || (size == 0 && start == blocks.Count); start += 4)
        {
            var crc = new SharpCompress.Compressors.Deflate.CRC32();
            for (var i = start; i < blocks.Count; i++)
            {
                crc.Combine(blocks[i].Crc, blocks[i].Size);
            }
            if ((uint)crc.Crc32Result == expected)
            {
                return;
            }
        }

        throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", name));
    }

    internal static Exception TranslateArchiveException(Exception ex, string path, bool isEncrypted, bool passwordProvided)
    {
        if (ex is ArchivePasswordException or ArchiveCorruptException or ArchiveUnsafePathException or ArchiveSpaceException or OperationCanceledException)
        {
            return ex;
        }

        if (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            return new ArchivePasswordException(
                Loc.T(passwordProvided ? "Archive.Error.PasswordWrong" : "Archive.Error.PasswordRequired"),
                passwordProvided,
                ex);
        }

        if (isEncrypted)
        {
            return new ArchivePasswordException(
                Loc.T(passwordProvided ? "Archive.Error.PasswordWrong" : "Archive.Error.PasswordRequired"),
                passwordProvided,
                ex);
        }

        if (ex is IncompleteArchiveException or EndOfStreamException)
        {
            return new ArchiveCorruptException(Loc.F("Archive.Error.Truncated", Path.GetFileName(path)), ex);
        }

        return new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", ex.Message), ex);
    }

    // ── Nội bộ: đọc tiêu đề từng nhóm định dạng ─────────────────────────────

    private static ArchiveSummary InspectSingleCompressedFile(ArchiveVolumeSet volumes, long totalArchiveSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var innerName = StripSingleCompressionExtension(volumes.PrimaryPath);
        var sanitized = SanitizeEntryPath(innerName) ?? Path.GetFileName(innerName);
        var unpacked = TryReadSingleCompressedSize(volumes);

        // Kiểm tra nhanh phần đầu luồng giải nén để phát hiện sớm tệp hỏng / sai magic.
        try
        {
            var (decoded, baseStream) = OpenSingleCompressedStream(volumes);
            using (baseStream)
            using (decoded)
            {
                Span<byte> probe = stackalloc byte[16];
                _ = decoded.Read(probe);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
        }

        var packages = new List<ArchivePackageEntry>();
        if (IsPackageFileName(sanitized))
        {
            packages.Add(new ArchivePackageEntry(sanitized, Path.GetFileName(sanitized), unpacked ?? -1, IsStored: false, IsEncrypted: false, ProbedPackage: null));
        }

        return new ArchiveSummary(
            volumes.PrimaryPath,
            volumes.Format,
            volumes.VolumePaths,
            totalArchiveSize,
            unpacked,
            EntryCount: 1,
            NeedsPassword: false,
            IsEncrypted: false,
            IsSolid: false,
            SingleTopFolder: null,
            LooksLikeGameDump: false,
            Packages: packages,
            MissingPartMessage: null);
    }

    private static ArchiveSummary InspectCompressedTar(ArchiveVolumeSet volumes, long totalArchiveSize, Encoding? fallbackEncoding, bool preview, CancellationToken ct)
    {
        var opts = CreateReaderOptions(null, fallbackEncoding, leaveStreamOpen: false);
        long unpacked = 0;
        long entryCount = 0;
        var topItems = new HashSet<string>(StringComparer.Ordinal);
        var topHasLooseFile = false;
        var looksLikeGame = false;
        var packages = new List<ArchivePackageEntry>();
        var fullScan = true;

        try
        {
            var (reader, baseStream) = OpenCompressedTarReader(volumes, opts);
            using (baseStream)
            using (reader)
            {
                while (reader.MoveToNextEntry())
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = reader.Entry;
                    if (IsLinkEntry(entry))
                    {
                        continue;
                    }

                    var rel = SanitizeEntryPath(entry.Key ?? string.Empty);
                    if (rel is null)
                    {
                        continue;
                    }

                    TrackTopLevel(rel, entry.IsDirectory, topItems, ref topHasLooseFile);
                    if (!entry.IsDirectory)
                    {
                        entryCount++;
                        unpacked += Math.Max(0, entry.Size);
                        if (LooksLikeGameParamPath(rel))
                        {
                            looksLikeGame = true;
                        }

                        if (IsPackageFileName(rel))
                        {
                            packages.Add(new ArchivePackageEntry(rel, Path.GetFileName(rel), entry.Size, IsStored: false, IsEncrypted: false, ProbedPackage: null));
                        }
                    }

                    if (preview && totalArchiveSize > QuickCompressedTarLimitBytes && entryCount >= 512)
                    {
                        fullScan = false;
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
        }

        string? singleTop = fullScan && !topHasLooseFile && topItems.Count == 1 ? topItems.First() : null;
        return new ArchiveSummary(
            volumes.PrimaryPath,
            volumes.Format,
            volumes.VolumePaths,
            totalArchiveSize,
            fullScan ? unpacked : null,
            fullScan ? entryCount : null,
            NeedsPassword: false,
            IsEncrypted: false,
            IsSolid: true,
            SingleTopFolder: singleTop,
            LooksLikeGameDump: looksLikeGame,
            Packages: packages,
            MissingPartMessage: null);
    }

    private static ArchiveSummary InspectContainerArchive(
        ArchiveVolumeSet volumes,
        long totalArchiveSize,
        string? password,
        Encoding? fallbackEncoding,
        CancellationToken ct)
    {
        IArchive archive;
        Stream? ownedStream;
        try
        {
            (archive, ownedStream) = OpenContainerArchive(volumes, password, fallbackEncoding);
        }
        catch (Exception ex) when (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            if (password is null)
            {
                return new ArchiveSummary(
                    volumes.PrimaryPath,
                    volumes.Format,
                    volumes.VolumePaths,
                    totalArchiveSize,
                    UnpackedSize: null,
                    EntryCount: null,
                    NeedsPassword: true,
                    IsEncrypted: true,
                    IsSolid: false,
                    SingleTopFolder: null,
                    LooksLikeGameDump: false,
                    Packages: [],
                    MissingPartMessage: null);
            }

            throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordWrong"), passwordWasProvided: true, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: password is not null);
        }

        using (ownedStream)
        using (archive)
        {
            List<IArchiveEntry> entries;
            try
            {
                entries = archive.Entries.ToList();
            }
            catch (Exception ex) when (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException)
            {
                if (password is null)
                {
                    return new ArchiveSummary(
                        volumes.PrimaryPath,
                        volumes.Format,
                        volumes.VolumePaths,
                        totalArchiveSize,
                        UnpackedSize: null,
                        EntryCount: null,
                        NeedsPassword: true,
                        IsEncrypted: true,
                        IsSolid: archive.IsSolid,
                        SingleTopFolder: null,
                        LooksLikeGameDump: false,
                        Packages: [],
                        MissingPartMessage: null);
                }

                throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordWrong"), passwordWasProvided: true, ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw TranslateArchiveException(ex, volumes.PrimaryPath, archive.IsEncrypted, password is not null);
            }

            long unpacked = 0;
            long entryCount = 0;
            var topItems = new HashSet<string>(StringComparer.Ordinal);
            var topHasLooseFile = false;
            var looksLikeGame = false;
            var anyEncrypted = archive.IsEncrypted;
            IArchiveEntry? firstEncryptedFile = null;
            var rawPackages = new List<(string RelPath, IArchiveEntry Entry)>();

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsEncrypted)
                {
                    anyEncrypted = true;
                    if (!entry.IsDirectory && firstEncryptedFile is null)
                    {
                        firstEncryptedFile = entry;
                    }
                }

                if (IsLinkEntry(entry))
                {
                    continue;
                }

                var rel = SanitizeEntryPath(entry.Key ?? string.Empty);
                if (rel is null)
                {
                    continue;
                }

                TrackTopLevel(rel, entry.IsDirectory, topItems, ref topHasLooseFile);
                if (entry.IsDirectory)
                {
                    continue;
                }

                entryCount++;
                unpacked += Math.Max(0, entry.Size);
                if (LooksLikeGameParamPath(rel))
                {
                    looksLikeGame = true;
                }

                if (IsPackageFileName(rel))
                {
                    rawPackages.Add((rel, entry));
                }
            }

            // Khi người dùng đã nhập mật khẩu, kiểm chứng ngay trên mục mã hoá đầu tiên để báo sai mật khẩu ngay lập tức.
            if (anyEncrypted && password is not null && firstEncryptedFile is not null)
            {
                VerifyPasswordOnEntry(archive, firstEncryptedFile, volumes.PrimaryPath);
            }

            var needsPassword = anyEncrypted && password is null;

            // Định vị offset cho các gói lưu không nén (ZIP, TAR, RAR) để đọc trực tiếp không ghi ra đĩa.
            // Lưu ý: SharpCompress trả CompressionType.Rar ngay cả với RAR lưu không nén (method 0x30), nên với RAR luôn kiểm tra bảng slice.
            Dictionary<string, List<ArchiveSlice>>? storedMap = null;
            if (rawPackages.Any(p => !p.Entry.IsEncrypted && (p.Entry.CompressionType == CompressionType.None || volumes.Format == ArchiveFormat.Rar)))
            {
                storedMap = TryLocateAllStoredSlices(volumes, fallbackEncoding);
            }

            var packages = new List<ArchivePackageEntry>(rawPackages.Count);
            foreach (var (rel, entry) in rawPackages)
            {
                ct.ThrowIfCancellationRequested();
                var isStored = !entry.IsEncrypted
                    && storedMap is not null
                    && storedMap.TryGetValue(rel, out var slices)
                    && slices.Sum(s => s.Length) == entry.Size;
                InstallPackage? probed = null;

                if (isStored && storedMap is not null && storedMap.TryGetValue(rel, out var resolvedSlices))
                {
                    try
                    {
                        var source = new ArchivePackageSource(volumes.PrimaryPath, rel, resolvedSlices, tempFilePath: null, tempCleanup: null);
                        using var sliceStream = new ArchiveSliceStream(resolvedSlices);
                        var mtime = entry.LastModifiedTime?.ToUniversalTime() ?? new FileInfo(volumes.PrimaryPath).LastWriteTimeUtc;
                        probed = PkgProbe.ReadFromSlice(Path.GetFileName(rel), sliceStream, mtime, source, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Nếu tệp .pkg bị cụt/hỏng sẽ báo rõ khi chuẩn bị cài.
                    }
                }
                else
                {
                    isStored = false;
                }

                packages.Add(new ArchivePackageEntry(rel, Path.GetFileName(rel), entry.Size, isStored, entry.IsEncrypted, probed));
            }

            string? singleTop = !topHasLooseFile && topItems.Count == 1 ? topItems.First() : null;
            return new ArchiveSummary(
                volumes.PrimaryPath,
                volumes.Format,
                volumes.VolumePaths,
                totalArchiveSize,
                unpacked,
                entryCount,
                needsPassword,
                anyEncrypted,
                archive.IsSolid,
                singleTop,
                looksLikeGame,
                packages,
                MissingPartMessage: null);
        }
    }

    private static void VerifyPasswordOnEntry(IArchive archive, IArchiveEntry entry, string archivePath)
    {
        try
        {
            if (archive.IsSolid)
            {
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    if (!reader.Entry.IsDirectory && reader.Entry.IsEncrypted)
                    {
                        using var s = reader.OpenEntryStream();
                        Span<byte> buf = stackalloc byte[4096];
                        var read = 0;
                        while (read < Math.Min(entry.Size, 65536))
                        {
                            var n = s.Read(buf);
                            if (n == 0)
                            {
                                break;
                            }

                            read += n;
                        }

                        if (entry.Size > 0 && read == 0)
                        {
                            throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordWrong"), passwordWasProvided: true);
                        }

                        return;
                    }
                }
            }
            else
            {
                using var s = entry.OpenEntryStream();
                Span<byte> buf = stackalloc byte[4096];
                long read = 0;
                var limit = Math.Min(entry.Size, 65536);
                while (read < limit)
                {
                    var n = s.Read(buf);
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (entry.Size > 0 && read == 0)
                {
                    throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordWrong"), passwordWasProvided: true);
                }
            }
        }
        catch (ArchivePasswordException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw TranslateArchiveException(ex, archivePath, isEncrypted: true, passwordProvided: true);
        }
    }

    private static void TrackTopLevel(string sanitizedPath, bool isDirectory, HashSet<string> topItems, ref bool topHasLooseFile)
    {
        var slash = sanitizedPath.IndexOf('/');
        if (slash > 0)
        {
            topItems.Add(sanitizedPath[..slash]);
        }
        else if (isDirectory)
        {
            topItems.Add(sanitizedPath);
        }
        else
        {
            topHasLooseFile = true;
            topItems.Add(sanitizedPath);
        }
    }

    internal static bool LooksLikeGameParamPath(string sanitizedPath)
    {
        var parts = sanitizedPath.Split('/');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        var parent = parts[^2];
        var leaf = parts[^1];
        return parent.Equals("sce_sys", StringComparison.OrdinalIgnoreCase)
            && (leaf.Equals("param.json", StringComparison.OrdinalIgnoreCase)
                || leaf.Equals("param.sfo", StringComparison.OrdinalIgnoreCase));
    }

    // ── Nội bộ: nhận diện định dạng & gom tập chia phần ─────────────────────

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static ArchiveFormat DetectFormatFromName(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            return ArchiveFormat.TarGZip;
        }

        if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            return ArchiveFormat.TarXz;
        }

        if (lower.EndsWith(".tar.bz2", StringComparison.Ordinal) || lower.EndsWith(".tbz2", StringComparison.Ordinal) || lower.EndsWith(".tbz", StringComparison.Ordinal))
        {
            return ArchiveFormat.TarBZip2;
        }

        if (lower.EndsWith(".tar.zst", StringComparison.Ordinal) || lower.EndsWith(".tzst", StringComparison.Ordinal))
        {
            return ArchiveFormat.TarZstd;
        }

        if (lower.EndsWith(".zip", StringComparison.Ordinal)) return ArchiveFormat.Zip;
        if (lower.EndsWith(".7z", StringComparison.Ordinal)) return ArchiveFormat.SevenZip;
        if (lower.EndsWith(".rar", StringComparison.Ordinal)) return ArchiveFormat.Rar;
        if (lower.EndsWith(".tar", StringComparison.Ordinal)) return ArchiveFormat.Tar;
        if (lower.EndsWith(".gz", StringComparison.Ordinal)) return ArchiveFormat.GZip;
        if (lower.EndsWith(".xz", StringComparison.Ordinal)) return ArchiveFormat.Xz;
        if (lower.EndsWith(".bz2", StringComparison.Ordinal)) return ArchiveFormat.BZip2;
        if (lower.EndsWith(".zst", StringComparison.Ordinal)) return ArchiveFormat.Zstd;
        return ArchiveFormat.Unknown;
    }

    private static ArchiveVolumeSet ResolveSplitNumberVolumes(string dir, string baseName, ArchiveFormat innerFmt, string fallbackFull)
    {
        var found = new SortedDictionary<int, string>();
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fname = Path.GetFileName(file);
                var m = SplitNumberVolumeRegex().Match(fname);
                if (m.Success && m.Groups["base"].Value.Equals(baseName, PathComparison))
                {
                    if (int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
                    {
                        found[n] = file;
                    }
                }
            }
        }

        var missing = new List<string>();
        if (found.Count > 0)
        {
            var max = found.Keys.Max();
            for (var i = 1; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!found.ContainsKey(i))
                {
                    missing.Add($"{baseName}.{i:D3}");
                }
            }
        }

        var ordered = found.Count > 0 ? found.Values.ToList() : [fallbackFull];
        return new ArchiveVolumeSet(ordered[0], ordered, innerFmt, IsSplitStream: true, missing);
    }

    // Số phần trong tên có thể là ngày tháng hoặc tới int.MaxValue. Chỉ liệt kê vài phần thiếu đầu tiên.
    private const int MissingPartLimit = 100;

    private static ArchiveVolumeSet ResolveRarPartVolumes(string dir, string stem, string fallbackFull)
    {
        var found = new SortedDictionary<int, (string Path, int Width)>();
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fname = Path.GetFileName(file);
                var m = RarPartRegex().Match(fname);
                if (m.Success && m.Groups["base"].Value.Equals(stem, PathComparison))
                {
                    var numStr = m.Groups["num"].Value;
                    if (int.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
                    {
                        found[n] = (file, numStr.Length);
                    }
                }
            }
        }

        var missing = new List<string>();
        if (found.Count > 0)
        {
            var width = found.Values.First().Width;
            var max = found.Keys.Max();
            for (var i = 1; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!found.ContainsKey(i))
                {
                    missing.Add($"{stem}.part{i.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')}.rar");
                }
            }
        }

        var ordered = found.Count > 0 ? found.Values.Select(v => v.Path).ToList() : [fallbackFull];
        return new ArchiveVolumeSet(ordered[0], ordered, ArchiveFormat.Rar, IsSplitStream: false, missing);
    }

    private static ArchiveVolumeSet ResolveRarOldVolumes(string dir, string stem, string fallbackFull)
    {
        string? rarFile = null;
        var parts = new SortedDictionary<int, string>();
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fname = Path.GetFileName(file);
                if (fname.Equals(stem + ".rar", PathComparison))
                {
                    rarFile = file;
                    continue;
                }

                var m = RarOldVolumeRegex().Match(fname);
                if (m.Success && m.Groups["base"].Value.Equals(stem, PathComparison))
                {
                    var letter = char.ToLowerInvariant(m.Groups["letter"].Value[0]);
                    if (int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    {
                        parts[(letter - 'r') * 100 + n] = file;
                    }
                }
            }
        }

        var missing = new List<string>();
        var ordered = new List<string>();
        if (rarFile is not null)
        {
            ordered.Add(rarFile);
        }
        else if (parts.Count > 0)
        {
            missing.Add(stem + ".rar");
        }

        if (parts.Count > 0)
        {
            var max = parts.Keys.Max();
            for (var i = 0; i <= max; i++)
            {
                if (parts.TryGetValue(i, out var p))
                {
                    ordered.Add(p);
                }
                else
                {
                    var letter = (char)('r' + (i / 100));
                    missing.Add($"{stem}.{letter}{i % 100:D2}");
                }
            }
        }

        if (ordered.Count == 0)
        {
            ordered.Add(fallbackFull);
        }

        return new ArchiveVolumeSet(ordered[0], ordered, ArchiveFormat.Rar, IsSplitStream: false, missing);
    }

    private static ArchiveVolumeSet ResolveZipSpanVolumes(string dir, string stem, string fallbackFull)
    {
        string? zipFile = null;
        var spans = new SortedDictionary<int, string>();
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fname = Path.GetFileName(file);
                if (fname.Equals(stem + ".zip", PathComparison))
                {
                    zipFile = file;
                    continue;
                }

                var m = ZipSpanVolumeRegex().Match(fname);
                if (m.Success && m.Groups["base"].Value.Equals(stem, PathComparison))
                {
                    if (int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
                    {
                        spans[n] = file;
                    }
                }
            }
        }

        var missing = new List<string>();
        var ordered = new List<string>();
        if (spans.Count > 0)
        {
            var max = spans.Keys.Max();
            ordered.AddRange(spans.Values);
            for (var i = 1; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!spans.ContainsKey(i))
                {
                    missing.Add($"{stem}.z{i:D2}");
                }
            }

            if (zipFile is not null)
            {
                ordered.Add(zipFile);
            }
            else
            {
                missing.Add(stem + ".zip");
            }
        }
        else if (zipFile is not null)
        {
            ordered.Add(zipFile);
        }
        else
        {
            ordered.Add(fallbackFull);
        }

        return new ArchiveVolumeSet(zipFile ?? ordered[0], ordered, ArchiveFormat.Zip, IsSplitStream: false, missing);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // ── Nội bộ: đọc kích thước giải nén của tệp nén đơn (.zst) ──────────────

    private static long? TryReadSingleCompressedSize(ArchiveVolumeSet volumes)
    {
        // ISIZE của gzip chỉ đếm thành viên cuối và quay vòng sau 4 GiB.
        if (volumes.Format != ArchiveFormat.Zstd)
        {
            return null;
        }

        try
        {
            using Stream stream = volumes.IsSplitStream
                ? new ConcatenatedFileStream(volumes.VolumePaths)
                : new FileStream(volumes.PrimaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length >= 18)
            {
                Span<byte> hdr = stackalloc byte[18];
                stream.ReadExactly(hdr);
                if (BinaryPrimitives.ReadUInt32LittleEndian(hdr) == 0xFD2FB528u)
                {
                    var fhd = hdr[4];
                    var singleSegment = (fhd & 0x20) != 0;
                    var fcsFlag = (fhd >> 6) & 3;
                    var dictFlag = fhd & 3;
                    var dictLen = dictFlag switch { 1 => 1, 2 => 2, 3 => 4, _ => 0 };
                    var pos = 5 + (singleSegment ? 0 : 1) + dictLen;
                    var fcsSize = fcsFlag switch
                    {
                        0 => singleSegment ? 1 : 0,
                        1 => 2,
                        2 => 4,
                        3 => 8,
                        _ => 0,
                    };
                    if (fcsSize > 0 && pos + fcsSize <= hdr.Length)
                    {
                        return fcsSize switch
                        {
                            1 => hdr[pos],
                            2 => BinaryPrimitives.ReadUInt16LittleEndian(hdr[pos..]) + 256L,
                            4 => BinaryPrimitives.ReadUInt32LittleEndian(hdr[pos..]),
                            8 => (long)BinaryPrimitives.ReadUInt64LittleEndian(hdr[pos..]),
                            _ => null,
                        };
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    // ── Nội bộ: định vị chính xác byte slice của mục lưu không nén (ZIP/TAR/RAR) ──

    internal static Dictionary<string, List<ArchiveSlice>>? TryLocateAllStoredSlices(ArchiveVolumeSet volumes, Encoding? fallbackEncoding)
    {
        try
        {
            return volumes.Format switch
            {
                ArchiveFormat.Zip when volumes.IsSplitStream || volumes.VolumePaths.Count == 1 => LocateZipStoredSlices(volumes, fallbackEncoding),
                ArchiveFormat.Tar when volumes.IsSplitStream || volumes.VolumePaths.Count == 1 => LocateTarStoredSlices(volumes, fallbackEncoding),
                ArchiveFormat.Rar when !volumes.IsSplitStream => LocateRarStoredSlices(volumes, fallbackEncoding),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, List<ArchiveSlice>> LocateZipStoredSlices(ArchiveVolumeSet volumes, Encoding? fallbackEncoding)
    {
        var result = new Dictionary<string, List<ArchiveSlice>>(StringComparer.Ordinal);
        using var concat = new ConcatenatedFileStream(volumes.VolumePaths);
        var len = concat.Length;
        if (len < 22)
        {
            return result;
        }

        var searchLen = (int)Math.Min(len, 65536 + 22);
        var tail = new byte[searchLen];
        concat.Position = len - searchLen;
        concat.ReadExactly(tail);

        var eocdPos = -1;
        for (var i = searchLen - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == 0x06054B50u)
            {
                eocdPos = i;
                break;
            }
        }

        if (eocdPos < 0)
        {
            return result;
        }

        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 12));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 16));
        long entryCount = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdPos + 10));

        // Hỗ trợ ZIP64 cho các gói PS5 > 4 GiB
        if (eocdPos >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos - 20)) == 0x07064B50u)
        {
            var z64Offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocdPos - 12));
            if (z64Offset >= 0 && z64Offset + 56 <= len)
            {
                Span<byte> z64 = stackalloc byte[56];
                concat.Position = z64Offset;
                concat.ReadExactly(z64);
                if (BinaryPrimitives.ReadUInt32LittleEndian(z64) == 0x06064B50u)
                {
                    entryCount = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64[32..]);
                    cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64[40..]);
                    cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64[48..]);
                }
            }
        }

        if (cdOffset < 0 || cdSize <= 0 || cdOffset + cdSize > len || cdSize > 256L << 20)
        {
            return result;
        }

        var cd = new byte[cdSize];
        concat.Position = cdOffset;
        concat.ReadExactly(cd);

        Span<byte> lfh = stackalloc byte[30];
        var pos = 0;
        for (long idx = 0; idx < entryCount && pos + 46 <= cd.Length; idx++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos)) != 0x02014B50u)
            {
                break;
            }

            var flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 8));
            var method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 10));
            long compSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 20));
            long uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 24));
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30));
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32));
            long localOffset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 42));

            var nameStart = pos + 46;
            var extraStart = nameStart + nameLen;
            var nextPos = extraStart + extraLen + commentLen;
            if (nextPos > cd.Length)
            {
                break;
            }

            if (method == 0 && (flags & 1) == 0)
            {
                if (uncompSize == 0xFFFFFFFFu || compSize == 0xFFFFFFFFu || localOffset == 0xFFFFFFFFu)
                {
                    ParseZip64Extra(cd.AsSpan(extraStart, extraLen), ref uncompSize, ref compSize, ref localOffset);
                }

                var encodingType = (flags & 0x0800) != 0 ? EncodingType.UTF8 : EncodingType.Default;
                var rawName = DecodeEntryName(cd, nameStart, nameLen, encodingType, fallbackEncoding);
                try
                {
                    var sanitized = SanitizeEntryPath(rawName);
                    if (sanitized is not null && uncompSize > 0 && uncompSize == compSize && localOffset >= 0 && localOffset + 30 <= len)
                    {
                        concat.Position = localOffset;
                        concat.ReadExactly(lfh);
                        if (BinaryPrimitives.ReadUInt32LittleEndian(lfh) == 0x04034B50u)
                        {
                            var lfhNameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh[26..]);
                            var lfhExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh[28..]);
                            var dataStart = localOffset + 30L + lfhNameLen + lfhExtraLen;
                            if (dataStart + uncompSize <= len)
                            {
                                result[sanitized] = concat.MapRangeToSlices(dataStart, uncompSize);
                            }
                        }
                    }
                }
                catch (ArchiveUnsafePathException)
                {
                }
            }

            pos = nextPos;
        }

        return result;
    }

    private static void ParseZip64Extra(ReadOnlySpan<byte> extra, ref long uncompSize, ref long compSize, ref long localOffset)
    {
        var p = 0;
        while (p + 4 <= extra.Length)
        {
            var tag = BinaryPrimitives.ReadUInt16LittleEndian(extra[p..]);
            var sz = BinaryPrimitives.ReadUInt16LittleEndian(extra[(p + 2)..]);
            p += 4;
            if (p + sz > extra.Length)
            {
                break;
            }

            if (tag == 0x0001)
            {
                var q = p;
                if (uncompSize == 0xFFFFFFFFu && q + 8 <= p + sz)
                {
                    uncompSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra[q..]);
                    q += 8;
                }

                if (compSize == 0xFFFFFFFFu && q + 8 <= p + sz)
                {
                    compSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra[q..]);
                    q += 8;
                }

                if (localOffset == 0xFFFFFFFFu && q + 8 <= p + sz)
                {
                    localOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra[q..]);
                }

                return;
            }

            p += sz;
        }
    }

    private static Dictionary<string, List<ArchiveSlice>> LocateTarStoredSlices(ArchiveVolumeSet volumes, Encoding? fallbackEncoding)
    {
        var result = new Dictionary<string, List<ArchiveSlice>>(StringComparer.Ordinal);
        using var concat = new ConcatenatedFileStream(volumes.VolumePaths);
        var hdr = new byte[512];
        string? pendingLongName = null;

        while (concat.Position + 512 <= concat.Length)
        {
            concat.ReadExactly(hdr);
            if (hdr.All(b => b == 0))
            {
                break;
            }

            var typeFlag = (char)hdr[156];
            var size = ParseTarSize(hdr.AsSpan(124, 12));
            var dataStart = concat.Position;
            if (size < 0 || dataStart + size > concat.Length)
            {
                break;
            }

            if (typeFlag == 'L' && size is > 0 and <= 65536)
            {
                var nameBytes = new byte[size];
                concat.ReadExactly(nameBytes);
                var nul = Array.IndexOf(nameBytes, (byte)0);
                pendingLongName = Encoding.UTF8.GetString(nameBytes, 0, nul >= 0 ? nul : nameBytes.Length);
            }
            else if (typeFlag is '\0' or '0')
            {
                var rawName = pendingLongName ?? ReadTarHeaderName(hdr, fallbackEncoding);
                pendingLongName = null;
                try
                {
                    var sanitized = SanitizeEntryPath(rawName);
                    if (sanitized is not null && size > 0)
                    {
                        result[sanitized] = concat.MapRangeToSlices(dataStart, size);
                    }
                }
                catch (ArchiveUnsafePathException)
                {
                }
            }
            else
            {
                pendingLongName = null;
            }

            var padded = ((size + 511) / 512) * 512;
            concat.Position = dataStart + padded;
        }

        return result;
    }

    private static string ReadTarHeaderName(byte[] hdr, Encoding? fallbackEncoding)
    {
        var nameLen = Array.IndexOf(hdr, (byte)0, 0, 100);
        nameLen = nameLen < 0 ? 100 : nameLen;
        var name = DecodeEntryName(hdr, 0, nameLen, EncodingType.Default, fallbackEncoding);

        var prefixLen = Array.IndexOf(hdr, (byte)0, 345, 155);
        prefixLen = prefixLen < 0 ? 155 : prefixLen - 345;
        if (prefixLen > 0)
        {
            var prefix = DecodeEntryName(hdr, 345, prefixLen, EncodingType.Default, fallbackEncoding);
            return prefix + "/" + name;
        }

        return name;
    }

    private static long ParseTarSize(ReadOnlySpan<byte> field)
    {
        if ((field[0] & 0x80) != 0)
        {
            // GNU base-256 cho tệp > 8 GiB
            long val = field[0] & 0x7F;
            for (var i = 1; i < field.Length; i++)
            {
                val = (val << 8) | field[i];
            }

            return val;
        }

        var text = Encoding.ASCII.GetString(field).Trim('\0', ' ');
        if (text.Length == 0)
        {
            return 0;
        }

        return Convert.ToInt64(text, 8);
    }

    private static Dictionary<string, List<ArchiveSlice>> LocateRarStoredSlices(ArchiveVolumeSet volumes, Encoding? fallbackEncoding)
    {
        var result = new Dictionary<string, List<ArchiveSlice>>(StringComparer.Ordinal);
        Span<byte> sig = stackalloc byte[8];
        foreach (var volPath in volumes.VolumePaths)
        {
            var info = new FileInfo(volPath);
            using var fs = new FileStream(volPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 8)
            {
                continue;
            }

            fs.ReadExactly(sig);
            if (sig[..7].SequenceEqual("Rar!\x1a\x07\x00"u8))
            {
                ScanRar4Volume(fs, volPath, info.Length, info.LastWriteTimeUtc, fallbackEncoding, result);
            }
            else if (sig.SequenceEqual("Rar!\x1a\x07\x01\x00"u8))
            {
                ScanRar5Volume(fs, volPath, info.Length, info.LastWriteTimeUtc, result);
            }
        }

        return result;
    }

    private static void ScanRar4Volume(
        FileStream fs,
        string volPath,
        long fileSize,
        DateTime mtime,
        Encoding? fallbackEncoding,
        Dictionary<string, List<ArchiveSlice>> result)
    {
        fs.Position = 7;
        Span<byte> baseHdr = stackalloc byte[7];
        while (fs.Position + 7 <= fs.Length)
        {
            var blockStart = fs.Position;
            fs.ReadExactly(baseHdr);
            var type = baseHdr[2];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(baseHdr[3..]);
            var headSize = BinaryPrimitives.ReadUInt16LittleEndian(baseHdr[5..]);
            if (headSize < 7 || blockStart + headSize > fs.Length)
            {
                break;
            }

            long addSize = 0;
            if ((flags & 0x8000) != 0 || type == 0x74)
            {
                var rest = new byte[headSize - 7];
                fs.ReadExactly(rest);
                if (rest.Length >= 4)
                {
                    addSize = BinaryPrimitives.ReadUInt32LittleEndian(rest);
                }

                if (type == 0x74 && rest.Length >= 25)
                {
                    var isEncrypted = (flags & 0x0004) != 0;
                    var isDir = (flags & 0x00E0) == 0x00E0;
                    var isLarge = (flags & 0x0100) != 0;
                    var method = rest[18]; // 0x30 = Store
                    var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(rest.AsSpan(19));
                    if (isLarge && rest.Length >= 33)
                    {
                        var highPack = BinaryPrimitives.ReadUInt32LittleEndian(rest.AsSpan(25));
                        addSize |= ((long)highPack << 32);
                    }

                    var nameOffset = isLarge ? 33 : 25;
                    if (!isEncrypted && !isDir && method == 0x30 && nameOffset + nameSize <= rest.Length && addSize > 0)
                    {
                        var dataStart = blockStart + headSize;
                        if (dataStart + addSize <= fs.Length)
                        {
                            // Lưu ý: tên RAR4 Unicode (flag 0x0200) có thể chứa phần ASCII + nén riêng; chỉ dùng trực tiếp cho tên không có flag 0x0200 hoặc phần ASCII trước NUL.
                            var nameBytes = rest.AsSpan(nameOffset, nameSize);
                            var nul = nameBytes.IndexOf((byte)0);
                            if ((flags & 0x0200) == 0 || nul < 0)
                            {
                                var rawName = DecodeEntryName(rest, nameOffset, nameSize, EncodingType.Default, fallbackEncoding);
                                try
                                {
                                    var sanitized = SanitizeEntryPath(rawName);
                                    if (sanitized is not null)
                                    {
                                        if (!result.TryGetValue(sanitized, out var list))
                                        {
                                            list = [];
                                            result[sanitized] = list;
                                        }

                                        list.Add(new ArchiveSlice(volPath, dataStart, addSize, fileSize, mtime));
                                    }
                                }
                                catch (ArchiveUnsafePathException)
                                {
                                }
                            }
                        }
                    }
                }
            }

            fs.Position = blockStart + headSize + addSize;
        }
    }

    private static void ScanRar5Volume(
        FileStream fs,
        string volPath,
        long fileSize,
        DateTime mtime,
        Dictionary<string, List<ArchiveSlice>> result)
    {
        fs.Position = 8;
        while (fs.Position + 8 <= fs.Length)
        {
            fs.Position += 4; // CRC32
            if (!TryReadRar5Vint(fs, out var headSize) || headSize == 0 || fs.Position + (long)headSize > fs.Length)
            {
                break;
            }

            var headerStart = fs.Position;
            var headerEnd = headerStart + (long)headSize;
            if (!TryReadRar5Vint(fs, out var headType) || !TryReadRar5Vint(fs, out var headFlags))
            {
                break;
            }

            ulong extraSize = 0;
            if ((headFlags & 0x01) != 0 && !TryReadRar5Vint(fs, out extraSize))
            {
                break;
            }

            ulong dataSize = 0;
            if ((headFlags & 0x02) != 0 && !TryReadRar5Vint(fs, out dataSize))
            {
                break;
            }

            // headType == 4 là header mã hoá toàn bộ tiêu đề -> dừng
            if (headType == 4)
            {
                break;
            }

            if (headType == 2 && dataSize > 0 && headerEnd + (long)dataSize <= fs.Length)
            {
                if (TryReadRar5Vint(fs, out var fileFlags)
                    && TryReadRar5Vint(fs, out _) // unpacked size
                    && TryReadRar5Vint(fs, out _)) // attributes
                {
                    if ((fileFlags & 0x02) != 0) fs.Position += 4; // mtime
                    if ((fileFlags & 0x04) != 0) fs.Position += 4; // crc32

                    if (TryReadRar5Vint(fs, out var compInfo)
                        && TryReadRar5Vint(fs, out _) // host OS
                        && TryReadRar5Vint(fs, out var nameLen))
                    {
                        var isDir = (fileFlags & 0x01) != 0;
                        var method = (compInfo >> 7) & 0x07; // 0 = Store
                        var hasEncryptionExtra = extraSize > 0 && Rar5ExtraHasEncryption(fs, headerEnd - (long)extraSize, (long)extraSize);
                        if (!isDir && method == 0 && !hasEncryptionExtra && nameLen > 0 && nameLen <= 65536 && fs.Position + (long)nameLen <= headerEnd)
                        {
                            var nameBuf = new byte[(int)nameLen];
                            fs.ReadExactly(nameBuf);
                            var rawName = Encoding.UTF8.GetString(nameBuf);
                            try
                            {
                                var sanitized = SanitizeEntryPath(rawName);
                                if (sanitized is not null)
                                {
                                    if (!result.TryGetValue(sanitized, out var list))
                                    {
                                        list = [];
                                        result[sanitized] = list;
                                    }

                                    list.Add(new ArchiveSlice(volPath, headerEnd, (long)dataSize, fileSize, mtime));
                                }
                            }
                            catch (ArchiveUnsafePathException)
                            {
                            }
                        }
                    }
                }
            }

            fs.Position = headerEnd + (long)dataSize;
        }
    }

    private static bool Rar5ExtraHasEncryption(FileStream fs, long extraStart, long extraSize)
    {
        var saved = fs.Position;
        try
        {
            fs.Position = extraStart;
            var end = extraStart + extraSize;
            while (fs.Position < end)
            {
                if (!TryReadRar5Vint(fs, out var recSize) || recSize == 0)
                {
                    break;
                }

                var recEnd = fs.Position + (long)recSize;
                if (TryReadRar5Vint(fs, out var recType) && recType == 0x01)
                {
                    return true; // bản ghi mã hoá tệp
                }

                fs.Position = recEnd;
            }

            return false;
        }
        finally
        {
            fs.Position = saved;
        }
    }

    private static bool TryReadRar5Vint(Stream stream, out ulong value)
    {
        value = 0;
        var shift = 0;
        for (var i = 0; i < 10; i++)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                return false;
            }

            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }
}
