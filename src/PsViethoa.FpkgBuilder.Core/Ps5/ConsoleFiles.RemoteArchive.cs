using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public sealed partial class ConsoleFiles
{
    /// <summary>Đọc nhanh tiêu đề một kho lưu trữ nằm trên PS5 mà không tải toàn bộ kho về máy tính.</summary>
    public Task<ArchiveSummary> InspectRemoteArchiveAsync(
        string remoteArchivePath,
        string? password = null,
        Encoding? fallbackEncoding = null,
        CancellationToken ct = default)
        => ArchiveInspector.InspectRemoteAsync(this, remoteArchivePath, password, fallbackEncoding, ct);

    /// <summary>Giải nén một kho lưu trữ đang nằm trên PS5 vào <paramref name="toFolder"/> trên PS5 mà không tải kho về máy tính trước.</summary>
    public Task<FileJobResult> UnpackRemoteArchiveAsync(
        string remoteArchivePath,
        string toFolder,
        ConflictChoice onConflict,
        ArchiveUnpackOptions? options = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
        => ArchiveUnpacker.UnpackRemoteToConsoleAsync(this, remoteArchivePath, toFolder, onConflict, options, progress, ct);
}
