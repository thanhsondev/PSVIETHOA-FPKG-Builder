using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LibProsperoPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Kiểm tra cấu trúc tệp PKG vừa tạo (header FIH, superblock PFS ngoài, dấu PLAINTEXT_NOAUTH, SHA-256 tuỳ chọn).</summary>
public static class PackageVerifier
{
    private const int HashBufferSize = 4 * 1024 * 1024;

    // "\x7FFIH" – 4 byte magic của ảnh FIH.
    private static ReadOnlySpan<byte> FihMagic => [0x7F, (byte)'F', (byte)'I', (byte)'H'];

    /// <summary>Dấu 16 byte tại superblock+880 của lớp ngoài PLAINTEXT_NOAUTH.</summary>
    public const string PlaintextMarker = "PPRPLAIN-NOAUTH!";

    /// <summary>Các trường tối thiểu đọc từ header FIH (chưa kiểm tra giá trị) — dùng chung cho kiểm tra sau build và chế độ giải nén.</summary>
    public sealed record FihSummary(byte SignedByte, long OuterSuperblockOffset, ushort OuterMode, string Marker);

    /// <summary>Tệp ngắn hơn những gì header FIH hứa: tải hay chép chưa xong. Báo bằng số để người dùng thấy ngay còn thiếu bao nhiêu.</summary>
    public static void RequireWhole(Stream stream)
    {
        Span<byte> header = stackalloc byte[0x60];
        stream.Position = 0;
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length || !header[..4].SequenceEqual(FihMagic))
        {
            return;
        }

        var image = BinaryPrimitives.ReadUInt64LittleEndian(header[0x10..]) + BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..]);
        var container = BinaryPrimitives.ReadUInt64LittleEndian(header[0x58..]);
        var need = Math.Max(image, container + 0x5A0);
        if (need > (ulong)stream.Length && need < 1UL << 50)
        {
            throw new InvalidDataException(Localization.Loc.F("Extract.Cut", Formatters.Size(stream.Length), Formatters.Size((long)need)));
        }

        // CNT còn nguyên thì biết được cả vùng SI đứng sau nó.
        Span<byte> size = stackalloc byte[8];
        stream.Position = (long)container + 0x4B8;
        stream.ReadExactly(size);
        need = container + BinaryPrimitives.ReadUInt64BigEndian(size);
        if (need > (ulong)stream.Length && need < 1UL << 50)
        {
            throw new InvalidDataException(Localization.Loc.F("Extract.Cut", Formatters.Size(stream.Length), Formatters.Size((long)need)));
        }
    }

    /// <summary>Đọc magic FIH, signed byte, offset superblock PFS ngoài, mode và dấu 16 byte của lớp ngoài.</summary>
    public static FihSummary ReadFihSummary(Stream stream)
    {
        if (stream.Length < 4096)
        {
            throw new InvalidDataException(Localization.Loc.T("Verify.TooSmall"));
        }

        stream.Position = 0;
        Span<byte> header = stackalloc byte[48];
        stream.ReadExactly(header);

        if (!header[..4].SequenceEqual(FihMagic))
        {
            throw new InvalidDataException(Localization.Loc.T("Verify.NoFih"));
        }

        var signedByte = header[5];
        var superblockOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(32, 8)));
        if (superblockOffset < 0 || superblockOffset + 896 > stream.Length)
        {
            throw new InvalidDataException(Localization.Loc.T("Verify.Superblock"));
        }

        stream.Position = superblockOffset + 28;
        Span<byte> modeBytes = stackalloc byte[2];
        stream.ReadExactly(modeBytes);
        var outerMode = BinaryPrimitives.ReadUInt16LittleEndian(modeBytes);

        stream.Position = superblockOffset + 880;
        Span<byte> markerBytes = stackalloc byte[16];
        stream.ReadExactly(markerBytes);
        return new FihSummary(signedByte, superblockOffset, outerMode, Encoding.ASCII.GetString(markerBytes));
    }

    public static PackageVerification Verify(
        string packagePath,
        OuterImageMode expectedMode,
        bool calculateSha256,
        CancellationToken cancellationToken,
        Action<double>? hashProgress = null)
    {
        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException(Localization.Loc.T("Verify.NotFound"), packagePath);
        }

        if (Delta.DeltaUpdateView.IsUpdateFile(packagePath))
        {
            return VerifyUpdate(packagePath, calculateSha256, cancellationToken, hashProgress);
        }

        var detectedType = ProsperoPkgReader.DetectType(packagePath);
        cancellationToken.ThrowIfCancellationRequested();

        using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferSize, FileOptions.SequentialScan);
        if (stream.Length < 4096)
        {
            throw new InvalidDataException(Localization.Loc.T("Verify.TooSmall"));
        }

        var summary = ReadFihSummary(stream);
        var signedByte = summary.SignedByte;
        if (signedByte != 0)
        {
            throw new InvalidDataException(Localization.Loc.F("Verify.Signed", signedByte.ToString("X2")));
        }

        var outerMode = summary.OuterMode;
        if (outerMode != 13)
        {
            throw new InvalidDataException(Localization.Loc.F("Verify.OuterMode", outerMode.ToString("X4")));
        }

        string? marker = null;
        if (expectedMode == OuterImageMode.PlaintextNoAuth)
        {
            marker = summary.Marker;
            if (!string.Equals(marker, PlaintextMarker, StringComparison.Ordinal))
            {
                throw new InvalidDataException(Localization.Loc.T("Verify.Marker"));
            }
        }

        string? sha256 = null;
        if (calculateSha256)
        {
            sha256 = ComputeSha256(stream, cancellationToken, hashProgress);
        }

        string? contentId = null;
        var entryCount = 0;
        var isOfficial = false;
        try
        {
            var package = ProsperoPkgReader.Read(packagePath);
            contentId = package.Header?.ContentId;
            entryCount = package.Entries?.Count ?? 0;
            isOfficial = package.Fih?.IsOfficial ?? false;
        }
        catch (Exception)
        {
            // Thông tin chi tiết chỉ là phần bổ sung; các kiểm tra cấu trúc phía trên mới là bắt buộc.
        }

        return new PackageVerification(
            detectedType?.ToString() ?? "Unknown",
            stream.Length,
            signedByte,
            outerMode,
            marker,
            sha256,
            contentId,
            entryCount,
            isOfficial);
    }

    /// <summary>Gói "chỉ update": header FIH của bản mới nằm trong tệp, ngay sau khối LIH.</summary>
    private static PackageVerification VerifyUpdate(string packagePath, bool calculateSha256, CancellationToken cancellationToken, Action<double>? hashProgress)
    {
        using var stack = Delta.DeltaPackageStack.OpenAlone(packagePath);
        using var full = stack.OpenStream();
        var summary = ReadFihSummary(full);
        if (summary.SignedByte != 0)
        {
            throw new InvalidDataException(Localization.Loc.F("Verify.Signed", summary.SignedByte.ToString("X2")));
        }

        if (summary.OuterMode != 13)
        {
            throw new InvalidDataException(Localization.Loc.F("Verify.OuterMode", summary.OuterMode.ToString("X4")));
        }

        using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferSize, FileOptions.SequentialScan);
        var sha256 = calculateSha256 ? ComputeSha256(stream, cancellationToken, hashProgress) : null;
        using var view = Delta.DeltaUpdateView.Open(packagePath);
        return new PackageVerification("Update", stream.Length, summary.SignedByte, summary.OuterMode, summary.Marker, sha256, Encoding.ASCII.GetString(view.Container, 0x40, 36), Delta.DeltaCnt.ParseEntries(view.Container).Count, false);
    }

    /// <summary>
    /// Kiểm tra nội dung gói bằng engine: <paramref name="full"/> = false chỉ đọc metadata (nhanh, vài mili giây tới vài giây);
    /// true giải mã và giải nén thử toàn bộ trong bộ nhớ (lâu ngang một lượt đọc hết gói). Không ghi gì ra đĩa.
    /// </summary>
    public static ContentVerification VerifyContents(
        string packagePath,
        string passcode,
        bool full,
        CancellationToken cancellationToken,
        Action<int>? progress = null,
        Action<string>? report = null)
    {
        if (!File.Exists(packagePath))
        {
            throw new FileNotFoundException(Localization.Loc.T("Verify.NotFound"), packagePath);
        }

        if (Delta.DeltaUpdateView.IsUpdateFile(packagePath))
        {
            return Delta.DeltaVerifier.Verify(packagePath, null, passcode, full, Environment.ProcessorCount, cancellationToken, percent => progress?.Invoke((int)percent));
        }

        // Kiểm tra đầy đủ: phần cấu trúc của thư viện, rồi so từng khối nội dung với SHA3-256 của nguồn. Gói không mang bảng đó thì thư viện giải nén thử mọi tệp
        // như trước.
        var compared = full
            ? Delta.DeltaVerifier.VerifyFullPackage(packagePath, Environment.ProcessorCount, cancellationToken, percent => progress?.Invoke((int)(5 + percent * 0.95)))
            : null;
        cancellationToken.ThrowIfCancellationRequested();
        var result = full && compared == null
            ? ProsperoPackageArchive.VerifyPackageFull(packagePath, passcode, cancellationToken, progress, report)
            : ProsperoPackageArchive.VerifyPackageQuick(packagePath, passcode, cancellationToken, compared == null ? progress : null, report);
        cancellationToken.ThrowIfCancellationRequested();
        var issues = result.Issues.Select(issue => new ContentVerificationIssue(issue.Stage, issue.Message)).ToList();
        var checks = result.Checks.ToList();
        AddProtectedEntries(read => Native.ProtectedEntries.FindUnreadable(packagePath, passcode, out read.Count), checks, issues);
        CheckLargePlayGo(packagePath, checks, issues);
        if (compared != null)
        {
            return compared with { Elapsed = compared.Elapsed + result.Elapsed, Checks = [.. checks, .. compared.Checks], Issues = [.. issues, .. compared.Issues] };
        }

        return new ContentVerification(
            result.IsFull,
            result.Elapsed,
            checks.ToArray(),
            issues.ToArray(),
            result.FileCount,
            result.FilesDecoded,
            result.OuterBlockCount,
            result.OuterBlocksVerified,
            result.UnpackedBytes);
    }

    /// <summary>
    /// Bộ kiểm tra của thư viện chỉ biết tới 255 chunk PlayGo; Publishing Tools và PS5 nhận nhiều hơn. Gặp gói như vậy thì tự kiểm tra ba bảng thay
    /// cho nó.
    /// </summary>
    private static void CheckLargePlayGo(string packagePath, List<string> checks, List<ContentVerificationIssue> issues)
    {
        if (issues.FindIndex(issue => issue.Message.StartsWith("Unsupported PlayGo counts", StringComparison.Ordinal)) is not (>= 0 and var index))
        {
            return;
        }

        try
        {
            using var image = Delta.DeltaPackageImage.Open(packagePath);
            checks.Add(Native.PlayGoTable.Verify(
                image.Entry(Delta.DeltaCnt.PlayGoChunkDat),
                image.Entry(Native.NativePackageWriter.PlayGoFileMap),
                image.Entry(Native.NativePackageWriter.PlayGoPaths),
                BinaryPrimitives.ReadInt64LittleEndian(image.Fih.AsSpan(0x58))));
            issues.RemoveAt(index);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or KeyNotFoundException)
        {
            issues[index] = issues[index] with { Message = issues[index].Message + " " + ex.Message };
        }
    }

    /// <summary>Tên bước dùng cho lỗi của các mục CNT mã hoá.</summary>
    public const string ProtectedEntryStage = "Protected entry";

    internal sealed class EntryCounter
    {
        public int Count;
    }

    /// <summary>Các mục CNT mã hoá (license, npbind.dat): giải mã thử, mục nào ra rác là lỗi. Xem <see cref="Native.ProtectedEntries"/>.</summary>
    internal static void AddProtectedEntries(Func<EntryCounter, IReadOnlyList<string>> find, List<string> checks, List<ContentVerificationIssue> issues)
    {
        var counter = new EntryCounter();
        try
        {
            var unreadable = find(counter);
            issues.AddRange(unreadable.Select(name => new ContentVerificationIssue(ProtectedEntryStage, Localization.Loc.F("Verify.ProtectedEntry", name))));
            if (counter.Count > 0 && unreadable.Count == 0)
            {
                checks.Add($"{counter.Count} protected CNT entries decrypt to their expected content.");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException or ArgumentException)
        {
            // Gói hỏng tới mức không đọc được bảng mục: các bước kiểm tra cấu trúc đã báo.
        }
    }

    /// <summary>Tính SHA-256 của toàn bộ tệp với bộ đệm lớn, báo tiến độ 0..100.</summary>
    public static string ComputeSha256(Stream stream, CancellationToken cancellationToken, Action<double>? progress = null)
    {
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = GC.AllocateUninitializedArray<byte>(HashBufferSize);
        long done = 0;
        var total = Math.Max(1, stream.Length);
        var lastReported = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            done += read;
            var percent = (int)(done * 100 / total);
            if (percent != lastReported && progress != null)
            {
                lastReported = percent;
                progress(percent);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
