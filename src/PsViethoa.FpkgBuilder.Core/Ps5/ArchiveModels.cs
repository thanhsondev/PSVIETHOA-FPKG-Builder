using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Định dạng kho lưu trữ được nhận diện.</summary>
public enum ArchiveFormat
{
    Unknown,
    Zip,
    SevenZip,
    Rar,
    Tar,
    TarGZip,
    TarXz,
    TarBZip2,
    TarZstd,
    GZip,
    Xz,
    BZip2,
    Zstd,
}

/// <summary>Tập các tệp thành phần tạo nên một kho lưu trữ (một tệp đơn hoặc nhiều phần: .part1.rar, .r00, .zip.001, .7z.001, .z01).</summary>
/// <param name="PrimaryPath">Tệp đầu tiên dùng để mở kho lưu trữ.</param>
/// <param name="VolumePaths">Danh sách toàn bộ các phần đã tìm thấy theo đúng thứ tự.</param>
/// <param name="IsSplitStream">true khi các phần cần ghép nối tuần tự theo byte (.zip.001, .7z.001, .tar.zst.001…).</param>
/// <param name="MissingParts">Tên các phần bị thiếu phát hiện được trong dãy số thứ tự (rỗng nếu đủ).</param>
public sealed record ArchiveVolumeSet(
    string PrimaryPath,
    IReadOnlyList<string> VolumePaths,
    ArchiveFormat Format,
    bool IsSplitStream,
    IReadOnlyList<string> MissingParts)
{
    public bool IsMultiVolume => VolumePaths.Count > 1 || MissingParts.Count > 0;
}

/// <summary>Một gói .pkg / .fpkg nằm bên trong kho lưu trữ.</summary>
/// <param name="EntryPath">Đường dẫn chuẩn hoá bên trong kho lưu trữ (phân cách bằng '/').</param>
/// <param name="IsStored">true khi gói lưu không nén và không mã hoá (đọc trực tiếp theo offset, không ghi ra đĩa).</param>
/// <param name="ProbedPackage">Thông tin gói đọc sẵn trực tiếp khi không nén; null khi cần giải nén tạm trước.</param>
public sealed record ArchivePackageEntry(
    string EntryPath,
    string FileName,
    long Size,
    bool IsStored,
    bool IsEncrypted,
    InstallPackage? ProbedPackage);

/// <summary>Tóm tắt nội dung một kho lưu trữ sau khi đọc phần tiêu đề.</summary>
/// <param name="UnpackedSize">Tổng dung lượng sau khi giải nén nếu tiêu đề cho biết; null khi cần mật khẩu hoặc luồng không ghi sẵn.</param>
/// <param name="SingleTopFolder">Tên thư mục gốc duy nhất của kho (đã loại rác macOS/Windows), null nếu có nhiều mục ở gốc.</param>
/// <param name="LooksLikeGameDump">true khi bên trong có sce_sys/param.json hoặc sce_sys/param.sfo.</param>
public sealed record ArchiveSummary(
    string Path,
    ArchiveFormat Format,
    IReadOnlyList<string> VolumePaths,
    long ArchiveSize,
    long? UnpackedSize,
    long? EntryCount,
    bool NeedsPassword,
    bool IsEncrypted,
    bool IsSolid,
    string? SingleTopFolder,
    bool LooksLikeGameDump,
    IReadOnlyList<ArchivePackageEntry> Packages,
    string? MissingPartMessage)
{
    public bool HasPackages => Packages.Count > 0;
}

/// <summary>Tuỳ chọn khi giải nén kho lưu trữ trực tiếp lên PS5.</summary>
/// <param name="WrapLooseFiles">true: nếu kho có nhiều mục rời ở gốc thì gom vào một thư mục cùng tên kho; kho có 1 thư mục gốc thì không lồng hai lần.</param>
/// <param name="DeduplicateTopFolder">true: nếu thư mục đích đã trùng tên thư mục gốc duy nhất của kho thì không tạo lồng thêm một cấp nữa.</param>
/// <param name="FallbackEncoding">Bảng mã dự phòng cho tên tệp không đánh dấu UTF-8; null = tự đoán (UTF-8 → Shift-JIS → Windows-1252/CP437).</param>
public sealed record ArchiveUnpackOptions(
    string? Password = null,
    bool WrapLooseFiles = true,
    bool DeduplicateTopFolder = true,
    Encoding? FallbackEncoding = null);

/// <summary>Tiến độ giải nén tạm một gói bị nén trong kho lưu trữ ra thư mục tạm trước khi cài.</summary>
public sealed record ArchiveExtractProgress(string EntryPath, long Bytes, long TotalBytes);

/// <summary>Giai đoạn khi cài các gói nằm trong một kho lưu trữ.</summary>
public enum ArchiveInstallStage
{
    /// <summary>Đang giải nén gói bị nén ra thư mục tạm.</summary>
    Staging,

    /// <summary>Đang cài gói lên PS5 qua <see cref="PkgInstaller"/>.</summary>
    Installing,
}

/// <summary>Tuỳ chọn cài toàn bộ các gói bên trong một kho lưu trữ.</summary>
public sealed record ArchiveInstallOptions(
    string? Password = null,
    string? TempFolder = null,
    Encoding? FallbackEncoding = null);

/// <summary>Tiến độ tổng hợp khi cài các gói từ một kho lưu trữ.</summary>
public sealed record ArchiveInstallProgress(
    int PackageIndex,
    int PackageCount,
    string EntryPath,
    ArchiveInstallStage Stage,
    ArchiveExtractProgress? Extract,
    InstallProgress? Install);

/// <summary>Kho lưu trữ cần mật khẩu hoặc mật khẩu người dùng nhập bị sai.</summary>
public sealed class ArchivePasswordException(string message, bool passwordWasProvided, Exception? inner = null)
    : IOException(message, inner)
{
    public bool PasswordWasProvided { get; } = passwordWasProvided;
}

/// <summary>Kho lưu trữ bị hỏng, bị cụt hoặc kích thước giải nén lệch với tiêu đề.</summary>
public sealed class ArchiveCorruptException(string message, Exception? inner = null)
    : IOException(message, inner);

/// <summary>Đường dẫn mục bên trong kho lưu trữ tìm cách thoát ra ngoài thư mục đích.</summary>
public sealed class ArchiveUnsafePathException(string entryPath, string message)
    : IOException(message)
{
    public string EntryPath { get; } = entryPath;
}

/// <summary>Không đủ dung lượng trống để giải nén tạm gói hoặc giải nén lên PS5.</summary>
public sealed class ArchiveSpaceException(string target, long neededBytes, long freeBytes, string message)
    : IOException(message)
{
    public string Target { get; } = target;

    public long NeededBytes { get; } = neededBytes;

    public long FreeBytes { get; } = freeBytes;
}

/// <summary>
/// Một gói đã chuẩn bị sẵn từ kho lưu trữ để truyền thẳng cho <see cref="PkgInstaller"/>.
/// Với gói lưu không nén, không tạo tệp tạm; với gói bị nén, gọi <see cref="Dispose"/> sau khi cài xong hoặc huỷ để xoá tệp tạm.
/// </summary>
public sealed class PreparedArchivePackage : IDisposable
{
    private Action? _cleanup;

    internal PreparedArchivePackage(InstallPackage package, ArchivePackageEntry entry, bool extractedToTemp, string? tempFilePath, Action? cleanup)
    {
        Package = package;
        Entry = entry;
        ExtractedToTemp = extractedToTemp;
        TempFilePath = tempFilePath;
        _cleanup = cleanup;
    }

    public InstallPackage Package { get; }

    public ArchivePackageEntry Entry { get; }

    public bool ExtractedToTemp { get; }

    public string? TempFilePath { get; }

    public void Dispose() => Interlocked.Exchange(ref _cleanup, null)?.Invoke();
}

/// <summary>Tập các gói đã chuẩn bị sẵn từ một kho lưu trữ (đã sắp theo thứ tự cài của <see cref="PkgProbe.Order"/>).</summary>
public sealed class PreparedArchivePackageSet : IDisposable
{
    private readonly List<PreparedArchivePackage> _items;
    private int _disposed;

    internal PreparedArchivePackageSet(List<PreparedArchivePackage> items)
    {
        _items = items;
        Packages = items.Select(i => i.Package).ToList();
    }

    public IReadOnlyList<PreparedArchivePackage> Items => _items;

    public IReadOnlyList<InstallPackage> Packages { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var item in _items)
        {
            item.Dispose();
        }
    }
}
