namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Hệ điều hành quyết định quy tắc cập nhật; là tham số riêng để phép thử chạy được quy tắc của cả ba hệ trên một máy.</summary>
public enum UpdatePlatform
{
    MacOS,
    Windows,
    Linux,
}

/// <summary>Cách bản đang chạy được cài trên máy.</summary>
public enum UpdateLayoutKind
{
    /// <summary>Không tự cập nhật được (lý do ở <see cref="UpdateLayout.Problem"/>): chỉ mở trang tải.</summary>
    Unsupported,

    /// <summary>macOS: gói .app, có thể kèm thư mục fpkg-cli bên cạnh.</summary>
    MacBundle,

    /// <summary>Windows: cài bằng Setup.exe (Uninstall.exe nằm cạnh ứng dụng).</summary>
    WindowsSetup,

    /// <summary>Windows: giải nén từ tệp .zip.</summary>
    WindowsPortable,

    /// <summary>Linux: giải nén từ tệp .tar.gz.</summary>
    LinuxFolder,
}

/// <summary>Bản đang cài: cái gì cần thay, thư mục chuẩn bị đặt ở đâu, và lý do nếu không tự cập nhật được.</summary>
/// <param name="ExecutablePath">Tệp chạy của ứng dụng.</param>
/// <param name="AppPath">Gói .app (macOS) hoặc thư mục chứa tệp chạy (Windows, Linux).</param>
/// <param name="StagingParent">Nơi đặt thư mục chuẩn bị: cùng ổ với bản đang cài để lúc thay chỉ cần đổi tên.</param>
/// <param name="CliFolder">Thư mục fpkg-cli đi cùng ứng dụng; null khi người dùng không giữ nó — khi đó không thêm vào.</param>
/// <param name="Problem">Lý do (đã dịch) khi <see cref="Kind"/> là <see cref="UpdateLayoutKind.Unsupported"/>.</param>
public sealed record UpdateLayout(
    UpdateLayoutKind Kind,
    UpdatePlatform Platform,
    string ExecutablePath,
    string AppPath,
    string StagingParent,
    string? CliFolder = null,
    string? Problem = null)
{
    public bool CanSelfUpdate => Kind != UpdateLayoutKind.Unsupported;

    /// <summary>Thứ được mở lại sau khi cập nhật: gói .app trên macOS, tệp chạy ở nơi khác.</summary>
    public string RelaunchPath => Kind == UpdateLayoutKind.MacBundle ? AppPath : ExecutablePath;

    /// <summary>Các tệp chạy không được còn tiến trình nào dùng khi thay: ứng dụng (cửa sổ khác) và fpkg-cli đang tạo gói.</summary>
    public IReadOnlyList<string> Programs => CliFolder == null
        ? [ExecutablePath]
        : [ExecutablePath, Path.Combine(CliFolder, AppUpdater.CliFileName(Platform))];
}

/// <summary>Loại lỗi của bước cập nhật (thông điệp đã dịch nằm ở <see cref="Exception.Message"/>).</summary>
public enum UpdateFailure
{
    /// <summary>GitHub không công bố SHA-256: không có gì để đối chiếu nên không cài.</summary>
    NoDigest,

    /// <summary>Bản phát hành không có tệp dùng được cho cách cài này.</summary>
    NoAsset,

    /// <summary>Địa chỉ tải (hoặc nơi nó chuyển hướng tới) không phải GitHub.</summary>
    HostNotAllowed,

    Network,

    /// <summary>Tệp tải về không đủ (hoặc thừa) so với dung lượng GitHub công bố.</summary>
    SizeMismatch,

    HashMismatch,

    /// <summary>Không ghi được tệp, hoặc ổ đĩa không đủ chỗ.</summary>
    Storage,

    /// <summary>Gói nén có mục trỏ ra ngoài thư mục giải nén.</summary>
    UnsafeArchive,

    /// <summary>Giải nén lỗi hoặc gói không có thứ cần tìm.</summary>
    BadContent,

    /// <summary>macOS: chữ ký hỏng hoặc không phải ứng dụng này.</summary>
    Signature,

    /// <summary>Bản mới không khởi động được trên máy này.</summary>
    SelfTest,

    /// <summary>Còn cửa sổ khác của ứng dụng hoặc fpkg-cli đang chạy.</summary>
    OtherInstance,

    /// <summary>Không khởi động được bước cài.</summary>
    Installer,

    /// <summary>Người dùng bấm "Không" ở hộp thoại quyền quản trị của Windows.</summary>
    Declined,
}

/// <summary>Lỗi cập nhật có thông điệp đã dịch để hiện thẳng cho người dùng.</summary>
public sealed class UpdateException(UpdateFailure reason, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public UpdateFailure Reason { get; } = reason;
}

/// <summary>Tiến độ tải: số byte đã nhận trên tổng số.</summary>
public sealed record UpdateProgress(long Received, long Total)
{
    public double Percent => Total <= 0 ? 0 : Math.Clamp(Received * 100.0 / Total, 0, 100);
}

/// <summary>Các giới hạn và phần phụ thuộc bên ngoài của bộ cập nhật; giá trị mặc định dùng khi chạy thật, phép thử thay từng phần.</summary>
public sealed class UpdaterOptions
{
    public static UpdaterOptions Default { get; } = new();

    /// <summary>Địa chỉ được phép tải, xét ở mọi lần chuyển hướng. Mặc định: https tới github.com và *.githubusercontent.com.</summary>
    public Func<Uri, bool> AllowUrl { get; init; } = AppUpdater.IsTrustedDownload;

    /// <summary>Không nhận được byte nào trong chừng này thời gian thì coi như đứt mạng.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Lần chạy đầu của bản mới có thể chậm vì phần mềm diệt virus quét cả gói.</summary>
    public TimeSpan SelfTestTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Chờ tiến trình cài báo đã sẵn sàng trước khi ứng dụng thoát.</summary>
    public TimeSpan InstallerTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Tiến trình cài chờ ứng dụng cũ thoát; quá hạn thì bỏ, không đụng tới gì.</summary>
    public TimeSpan OldProcessTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Chờ các cửa sổ khác của ứng dụng đóng lại theo lời xin, trước khi giao việc cài.</summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Không có cửa sổ lâu chừng này thì không phải đang mở ra mà là đã đóng rồi kẹt lại.</summary>
    public TimeSpan StuckAfter { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Tiến trình còn cửa sổ không; null = không biết.</summary>
    public Func<System.Diagnostics.Process, bool?> HasWindow { get; init; } = AppUpdater.HasWindow;

    /// <summary>Xin một cửa sổ đóng lại, đúng như khi người dùng bấm nút đóng của nó.</summary>
    public Action<System.Diagnostics.Process> AskToClose { get; init; } = process => process.CloseMainWindow();

    /// <summary>Chờ các cửa sổ khác / fpkg-cli thoát trước khi bỏ.</summary>
    public TimeSpan OtherInstanceTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Mở lại ứng dụng sau khi thay (hoặc sau khi trả bản cũ về).</summary>
    public Action<UpdatePlan> Relaunch { get; init; } = AppUpdater.Relaunch;
}

/// <summary>Bản mới đã tải, kiểm tra và sẵn sàng thay bản cũ.</summary>
/// <param name="UpdateFolder">Thư mục chuẩn bị (new/, runner/); null khi cập nhật bằng Setup.exe.</param>
/// <param name="Runner">Bản sao tệp chạy mới dùng làm tiến trình cài; null khi cập nhật bằng Setup.exe.</param>
public sealed record StagedUpdate(
    UpdateLayout Layout,
    string FromVersion,
    string ToVersion,
    string ArchivePath,
    string Sha256,
    string? UpdateFolder,
    string? Runner);

/// <summary>Một thứ được thay: bản mới ở <paramref name="From"/> vào chỗ <paramref name="To"/>, bản cũ (nếu có) sang <paramref name="Backup"/>.</summary>
public sealed record UpdateItem(string From, string To, string Backup);

/// <summary>
/// Kế hoạch thay tệp mà bản CŨ ghi ra và bản MỚI đọc (<c>--apply-update plan.json</c>). Tên các thuộc tính là giao ước giữa hai phiên bản:
/// bản sau chỉ được thêm thuộc tính tuỳ chọn, không đổi tên hay đổi nghĩa.
/// </summary>
public sealed class UpdatePlan
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; }

    public string FromVersion { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    public int OldProcessId { get; set; }

    /// <summary>Giờ khởi động (UTC) của tiến trình cũ: số tiến trình có thể đã được cấp lại cho chương trình khác.</summary>
    public DateTime? OldProcessStartedUtc { get; set; }

    /// <summary>Thư mục chuẩn bị ".psviethoa-update-…": mọi nguồn và mọi bản lưu đều phải nằm trong đó.</summary>
    public string UpdateFolder { get; set; } = string.Empty;

    /// <summary>Theo đúng thứ tự thay; tệp chạy của ứng dụng đứng cuối.</summary>
    public List<UpdateItem> Items { get; set; } = new();

    /// <summary>Tệp chạy của ứng dụng (trên macOS nằm trong .app).</summary>
    public string Executable { get; set; } = string.Empty;

    /// <summary>Các tệp chạy không được còn tiến trình nào dùng: <see cref="Executable"/> và fpkg-cli đi cùng.</summary>
    public List<string> Programs { get; set; } = new();

    /// <summary>Thứ được mở lại: gói .app trên macOS, tệp chạy ở nơi khác.</summary>
    public string RelaunchPath { get; set; } = string.Empty;

    /// <summary>Thư mục trạng thái của bộ cập nhật (khoá, kết quả).</summary>
    public string StateFolder { get; set; } = string.Empty;

    public string ResultFile { get; set; } = string.Empty;
}

/// <summary>Vì sao lần cập nhật trước không xong (lưu trong tệp kết quả; ứng dụng dịch khi hiện).</summary>
public enum UpdateOutcome
{
    Updated,

    /// <summary>Bản cũ không thoát kịp: chưa đụng tới gì.</summary>
    OldStillRunning,

    /// <summary>Còn cửa sổ khác của ứng dụng / fpkg-cli: chưa đụng tới gì.</summary>
    OtherInstance,

    /// <summary>Không thay được một tệp; đã trả bản cũ về đủ.</summary>
    RolledBack,

    /// <summary>Không thay được một tệp và cũng không trả lại được hết; bản cũ còn trong <see cref="UpdateResult.KeptFolder"/>.</summary>
    RollbackIncomplete,

    /// <summary>Tiến trình cài dừng giữa chừng (tắt máy…).</summary>
    Interrupted,

    /// <summary>Windows: Setup.exe không cài xong.</summary>
    SetupFailed,
}

/// <summary>Kết quả của lần cập nhật trước, báo đúng một lần ở lần mở kế tiếp.</summary>
public sealed class UpdateResult
{
    public UpdateOutcome Outcome { get; set; } = UpdateOutcome.Interrupted;

    public string FromVersion { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    /// <summary>Thông báo lỗi của hệ điều hành (không dịch), nếu có.</summary>
    public string? Detail { get; set; }

    /// <summary>Thư mục còn giữ bản cũ vì chưa trả lại được hết; null khi không còn gì phải giữ.</summary>
    public string? KeptFolder { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Success => Outcome == UpdateOutcome.Updated;
}

/// <summary>Trạng thái của bộ cập nhật giữa các lần mở (state.json): còn gì phải báo, còn gì phải xoá.</summary>
public sealed class UpdateState
{
    public UpdateLayoutKind Kind { get; set; }

    public string FromVersion { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    /// <summary>Đã giao cho tiến trình cài / Setup.exe: lần mở sau phải báo kết quả.</summary>
    public bool Started { get; set; }

    /// <summary>Các thư mục chuẩn bị chưa xoá được.</summary>
    public List<string> Folders { get; set; } = new();

    /// <summary>Thư mục không được xoá: trong đó còn bản cũ chưa trả về chỗ được.</summary>
    public string? KeptFolder { get; set; }
}
