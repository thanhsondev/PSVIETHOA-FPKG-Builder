namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Trình cài của hệ thống trong helper: đang khởi tạo, sẵn sàng, hoặc hỏng.</summary>
public enum InstallReadiness
{
    Starting,
    Ready,
    Failed,
}

/// <summary>Lời chào của helper: phiên bản, firmware, các cổng và trạng thái trình cài.</summary>
public sealed record HelperHello(string Version, string Build, int Protocol, string Firmware, int FtpPort, int PagePort, InstallReadiness Install, bool Installing);


/// <summary>Trạng thái nhìn từ máy tính.</summary>
public enum ConsoleState
{
    /// <summary>Không trả lời gì: tắt, ở chế độ nghỉ, sai IP hoặc khác mạng.</summary>
    Offline,

    /// <summary>Máy có trên mạng nhưng helper chưa chạy.</summary>
    NoHelper,

    /// <summary>Helper của phiên bản ứng dụng khác đang chạy; sẽ được thay ở lần dùng tới.</summary>
    OtherHelper,

    Ready,
}

public sealed record ConsoleStatus(ConsoleState State, HelperHello? Hello);

/// <summary>Thông tin máy cho trang tổng quan. Trường null = firmware này không cho biết.</summary>
public sealed record ConsoleInfo(
    string Firmware,
    string Model,
    TimeSpan Uptime,
    int? CpuTemperature,
    int? SocTemperature,
    int? FanPercent,
    int? FanTarget,
    string RunningTitleId,
    string RunningName,
    bool Installing)
{
    /// <summary>Nhiệt độ quạt nhắm tới do Sony đặt cho máy này: mức cao nhất đặt được, và là mức quay về khi bấm "mặc định".</summary>
    public int? FanDefault { get; init; }

    public bool IsGameRunning => RunningTitleId.Length > 0;

    /// <summary>"PS5 Pro", "PS5 Slim", "PS5" suy từ mã máy (CFI-7xxx, CFI-2xxx, CFI-1xxx).</summary>
    public string ModelName => Model.StartsWith("CFI-7", StringComparison.Ordinal) ? "PS5 Pro" : Model.StartsWith("CFI-2", StringComparison.Ordinal) ? "PS5 Slim" : "PS5";
}

public enum VolumeKind
{
    Internal,
    M2,
    Extended,
    Usb,
}

public sealed record ConsoleVolume(string Path, VolumeKind Kind, string Device, string FileSystem, long Total, long Free)
{
    public long Used => Math.Max(0, Total - Free);
}

/// <summary>Người dùng của máy. <see cref="AccountId"/> = 0: tài khoản chưa có mã (chưa kích hoạt).</summary>
public sealed record ConsoleUser(uint Id, string Name, ulong AccountId, bool IsForeground)
{
    public string IdHex => Id.ToString("x8");

    public string AccountHex => PsnAccount.Hex(AccountId);

    /// <summary>Cách viết mà Chiaki, chiaki-ng và Pylux hỏi.</summary>
    public string AccountBase64 => PsnAccount.Base64(AccountId);

    /// <summary>Cách viết mà PXPlay hỏi.</summary>
    public string AccountNumber => PsnAccount.Number(AccountId);
}

public enum SavePlatform
{
    Ps5,
    Ps4,
}

/// <summary>Save của một game ở một người dùng: mọi phần (ảnh sdimg_*) cùng nằm trong một thư mục và luôn được xử lý cùng nhau.</summary>
/// <param name="Name">Tên game, rỗng khi game không còn cài.</param>
/// <param name="Parts">Tên các phần, không có tiền tố "sdimg_".</param>
public sealed record ConsoleSave(uint UserId, SavePlatform Platform, string TitleId, string Name, string Path, long Size, DateTime ModifiedUtc, IReadOnlyList<string> Parts)
{
    /// <summary>Tên ghi trong chính save ("Grand Theft Auto V"), có cả khi game không còn cài. Rỗng khi máy không ghi tên riêng.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>Ảnh của save trên PS5 (tải qua FTP), có cả khi game không còn cài. Rỗng khi không có.</summary>
    public string IconPath { get; init; } = string.Empty;

    /// <summary>Tên để hiện: tên game, không có thì tên ghi trong save, không có nữa thì mã game.</summary>
    public string DisplayName => Name.Length > 0 ? Name : Label.Length > 0 ? Label : TitleId;

    public string ImagePath(string part) => Path + "/sdimg_" + part;
}

/// <summary>Một tệp đã tải lên inbox của helper, nơi nó sẽ được đặt, và cỡ đúng của nó.</summary>
public sealed record InboxFile(string InboxPath, string SavePath, long Size);

/// <summary>Chủ của một phần save, đọc từ param.sfo của nó.</summary>
public sealed record SaveOwner(string TitleId, string DirectoryName, string MainTitle, string SubTitle, ulong AccountId, uint UserId);

/// <summary>Một save đang mở: nội dung đã giải mã nằm ở <see cref="MountPath"/>, đọc và sửa qua FTP.</summary>
public sealed record OpenSave(string ImagePath, string MountPath, SavePlatform Platform, bool ReadOnly)
{
    /// <summary>
    /// true: save đã tháo ra nhưng bản sửa chưa ghi lại được vào save thật, nên không đọc được ở <see cref="MountPath"/> nữa. Đóng lại để thử ghi lần nữa
    /// (<see cref="HelperClient.CloseSaveAsync"/>) hoặc bỏ bản sửa (<see cref="HelperClient.DiscardSaveAsync"/>).
    /// </summary>
    public bool Pending { get; init; }
}

public sealed record InstalledFile(long Size, string ContentId, string Path);

/// <summary>Máy đang có gì của một game.</summary>
public sealed record TitleStatus(string TitleId, string Name, string Version, InstalledFile? Base, InstalledFile? Patch, InstalledFile? Addon)
{
    /// <summary>Lượt cài mới nhất của game này (hoặc của DLC được hỏi) trong danh sách tải xuống của máy; null khi không có hoặc máy không cho đọc.</summary>
    public InstallTask? Task { get; init; }
}

/// <param name="IsClosed">Máy đã đóng xong hẳn lượt cài. Tệp gói nằm đủ trên ổ khoảng một giây trước đó.</param>
/// <param name="Error">Mã lỗi của Sony, 0 khi không có.</param>
public sealed record InstallTask(long Id, bool IsClosed, uint Error);

public enum InstalledPart
{
    App,
    Patch,
    Addon,
}

public sealed record ConsoleProcess(int Pid, string Name, string TitleId, long Memory, bool IsHelper);

public enum JunkKind
{
    /// <summary>Gói .pkg còn nằm trên ổ.</summary>
    Package,

    /// <summary>Tệp ẩn macOS / Windows để lại, gộp theo ổ.</summary>
    System,

    /// <summary>Tệp tạm của helper.</summary>
    Temporary,

    /// <summary>Dữ liệu tải tạm của game không còn cài.</summary>
    Download,

    /// <summary>Bản update của game không còn cài.</summary>
    OrphanPatch,

    /// <summary>Bản sửa save chưa ghi lại được vào save thật. Có thể là thứ duy nhất còn giữ thay đổi của người dùng: không bao giờ chọn sẵn để xoá.</summary>
    UnsavedEdit,
}

public sealed record JunkItem(JunkKind Kind, string Path, long Size, int Count, string TitleId, string Name, DateTime? ModifiedUtc);

public sealed record FolderUsage(long Bytes, long Files, long Folders, bool Partial);

public enum PowerAction
{
    Restart,
    Rest,
    ShutDown,
}
