namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Loại mục nhận diện được khi người dùng thả tệp hoặc thư mục vào trang Cài đặt.</summary>
public enum IntakeKind
{
    /// <summary>Gói PS4 hoặc PS5 (.pkg / .fpkg).</summary>
    Package,

    /// <summary>Thư mục game / bản dump chứa sce_sys/param.json hoặc sce_sys/param.sfo (ở gốc hoặc sâu 1–2 cấp).</summary>
    GameFolder,

    /// <summary>Ảnh đĩa game (.exfat, .ffpkg, .ffpfs, .ffpfsc).</summary>
    DiskImage,

    /// <summary>Kho lưu trữ (.zip, .7z, .rar, .tar.*, .gz, .xz, .bz2, .zst và các tập chia phần).</summary>
    Archive,

    /// <summary>Tệp thông thường khác.</summary>
    File,

    /// <summary>Thư mục thông thường khác.</summary>
    Folder,
}

/// <summary>Hành động hợp lệ có thể làm với một <see cref="IntakeItem"/>.</summary>
public enum IntakeAction
{
    /// <summary>Cài gói trực tiếp (hoặc cài các gói bên trong kho lưu trữ).</summary>
    Install,

    /// <summary>Đóng gói bằng bộ tạo gói của ứng dụng rồi cài lên PS5.</summary>
    BuildAndInstall,

    /// <summary>Chép game vào thư mục homebrew/&lt;tên thư mục&gt; trên ổ PS5 đã chọn.</summary>
    CopyGame,

    /// <summary>Giải nén kho lưu trữ trực tiếp lên PS5 (không ghi bản giải nén ra máy tính).</summary>
    UnpackToConsole,

    /// <summary>Chép nguyên tệp / thư mục vào một thư mục trên PS5.</summary>
    CopyFile,
}

/// <summary>Một mục đã đọc từ đường dẫn người dùng thả vào.</summary>
/// <param name="Path">Đường dẫn gốc (hoặc phần đầu tiên với kho lưu trữ nhiều phần).</param>
/// <param name="ResolvedPath">Đường dẫn thực tế để thao tác (ví dụ thư mục con chứa sce_sys/ khi nằm sâu 1–2 cấp).</param>
/// <param name="Size">Dung lượng tính bằng byte; null khi là thư mục chưa đếm xong trong nền.</param>
/// <param name="UnpackedSize">Dung lượng sau giải nén với kho lưu trữ (khi tiêu đề có ghi).</param>
/// <param name="Actions">Danh sách hành động hợp lệ, hành động đề xuất nằm đầu tiên.</param>
/// <param name="SuggestedFolderName">Tên thư mục mặc định khi chép game vào homebrew/&lt;tên&gt; hoặc giải nén kho.</param>
public sealed record IntakeItem(
    IntakeKind Kind,
    string Path,
    string ResolvedPath,
    string Title,
    string TitleId,
    string Version,
    SavePlatform? Platform,
    byte[]? Icon,
    long? Size,
    long? UnpackedSize,
    IReadOnlyList<IntakeAction> Actions,
    string SuggestedFolderName,
    InstallPackage? Package,
    ArchiveSummary? Archive,
    string? Error)
{
    public IntakeAction SuggestedAction => Actions.Count > 0 ? Actions[0] : IntakeAction.CopyFile;

    public string DisplayName => Title.Length > 0 ? Title : System.IO.Path.GetFileName(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));

    public bool NeedsSizeCalculation => Size is null && Kind is IntakeKind.GameFolder or IntakeKind.Folder;

    public bool NeedsPassword => Archive?.NeedsPassword == true;
}

/// <summary>Tiến độ đếm dung lượng thư mục trong nền.</summary>
public sealed record IntakeSizeProgress(long Bytes, long Files, long Folders);

/// <summary>Kết quả đếm dung lượng thư mục trong nền.</summary>
public sealed record IntakeSizeResult(long Bytes, long Files, long Folders, TimeSpan Elapsed);

/// <summary>Kết quả kiểm tra dung lượng trống trước khi chép, giải nén hoặc cài.</summary>
public sealed record IntakeSpaceCheck(string Target, long NeededBytes, long FreeBytes, bool Sufficient, string Summary)
{
    public long MissingBytes => FreeBytes >= 0 && NeededBytes > FreeBytes ? NeededBytes - FreeBytes : 0;
}

/// <summary>Thông tin hệ thống tệp của một đường dẫn trên PS5 (lệnh FS_STAT).</summary>
public sealed record ConsoleFsStat(string Path, long TotalBytes, long FreeBytes, string FileSystem, bool IsExFat);
