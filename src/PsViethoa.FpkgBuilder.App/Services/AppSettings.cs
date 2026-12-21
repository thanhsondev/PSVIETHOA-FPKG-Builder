using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Cấu hình được lưu giữa các phiên làm việc.</summary>
public sealed class AppSettings
{
    /// <summary>Thư mục ứng dụng, tệp ảnh .exfat hoặc tệp dự án .gp5.</summary>
    public string SourcePath { get; set; } = string.Empty;

    public ExFatStrategy ExFat { get; set; } = ExFatStrategy.Auto;

    /// <summary>Cách đọc thư mục nguồn: tự dùng .gp5 ở cấp trên cùng (Auto) hay chỉ thư mục (Folder). Nguồn .gp5 luôn dùng Gp5Project.</summary>
    public SourceMode SourceMode { get; set; } = SourceMode.Auto;

    /// <summary>Ngôn ngữ giao diện: "vi" hoặc "en".</summary>
    public string Language { get; set; } = "en";

    /// <summary>Mặc định ngôn ngữ đã áp: 0 = trước 3.4.0 (mặc định tiếng Việt), 1 = tiếng Anh. Xem Loc.MigrateOldDefault.</summary>
    public int LanguageRevision { get; set; }

    public const int CurrentLanguageRevision = 1;

    public string OutputFolder { get; set; } = string.Empty;

    /// <summary>Bật = thư mục xuất luôn tự đặt theo nguồn ("&lt;nguồn&gt;-pkg" cạnh nguồn); tắt = người dùng tự chọn.</summary>
    public bool OutputFolderAuto { get; set; } = true;

    public string TemporaryFolder { get; set; } = string.Empty;

    public string ContentId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Version { get; set; } = VersionHelper.Default;

    public PackageKind Kind { get; set; } = PackageKind.Application;

    public OuterImageMode ImageMode { get; set; } = OuterImageMode.PlaintextNoAuth;

    public KrakenBackendKind KrakenBackend { get; set; } = KrakenBackendKind.Auto;

    public int KrakenLevel { get; set; } = BuildRequest.DefaultKrakenLevel;

    public int Threads { get; set; }

    public PfsFormat PfsFormat { get; set; } = PfsFormat.V2;

    public int KrakenBlockKiB { get; set; } = BuildRequest.DefaultKrakenBlockKiB;

    public ShufflePatternKind ShufflePattern { get; set; } = ShufflePatternKind.None;

    public bool ShuffleAnalysis { get; set; }

    public bool SkipPfsInputCheck { get; set; }

    public bool LayoutOptimization { get; set; } = true;

    /// <summary>Ép applicationDrmType = "standard" khi tạo gói (mặc định bật; engine 0.6.8 làm trong bộ nhớ).</summary>
    public bool ForceStandardDrm { get; set; } = true;

    /// <summary>Tạo gói bằng SDK Sony (Publishing Tools 2.79 kèm theo) thay vì engine tích hợp — mặc định bật từ 2.2.0.</summary>
    public bool UseSonySdk { get; set; } = true;

    /// <summary>SDK Sony trên Windows: quét trước song song tệp nguồn (Windows Defender) trước Publishing Tools — mặc định bật.</summary>
    public bool SdkPrescan { get; set; } = true;

    /// <summary>SDK Sony: giữ .gp5 / scenario / .gp5-assets cạnh gói sau khi tạo xong (mặc định xoá như bộ fix6).</summary>
    public bool SdkKeepIntermediate { get; set; }

    /// <summary>SDK Sony: PlayGo dự phòng cho nguồn không còn playgo-chunk.dat — mặc định tắt (như bộ công cụ gốc).</summary>
    public bool SdkPlayGoFallback { get; set; } = true;

    /// <summary>SDK Sony: giữ thư mục rỗng của nguồn trong gói (&lt;empty_dir&gt;) như engine tích hợp — mặc định bật (từ 2.2.7).</summary>
    public bool SdkKeepEmptyFolders { get; set; } = true;

    /// <summary>SDK Sony: tệp giữ chỗ 1 MiB cho chunk PlayGo không có tệp nào (PS5 coi chunk rỗng là chưa cài) — mặc định bật (từ 2.2.7).</summary>
    public bool SdkFillEmptyChunks { get; set; } = true;

    /// <summary>SDK Sony (bộ fix15): giữ thứ tự chunk và số chunk initial của kịch bản PlayGo retail — mặc định tắt (mọi kịch bản gồm mọi chunk).</summary>
    public bool SdkRetailPlayGoScenarios { get; set; }

    /// <summary>SDK Sony: mức --compression_level; null = mặc định của Publishing Tools (7), như bộ công cụ gốc.</summary>
    public int? SdkCompressionLevel { get; set; }

    public int PlayGoChunks { get; set; } = BuildRequest.DefaultPlayGoChunks;

    /// <summary>
    /// Đánh dấu đã chuyển số khối PlayGo sang mặc định của engine 0.6.8. Bản cũ lưu 64 (vừa là mặc định vừa là tối đa cũ); cấu
    /// hình chưa có dấu này mà vẫn giữ 64 thì được đưa về 100.
    /// </summary>
    public int PlayGoDefaultsRevision { get; set; }

    /// <summary>Phiên bản mặc định PlayGo hiện tại: 1 = 100 khối (0.6.8), 2 = attribute3 tắt (2.2.1), 3 = giữ playgo* của nguồn (2.2.6).</summary>
    public const int CurrentPlayGoDefaultsRevision = 3;

    /// <summary>
    /// Đánh dấu đã bật lại "Tự đặt thư mục xuất theo nguồn" (3.0.0). Cấu hình cũ tắt ô này thì gói của game mới dễ rơi vào thư mục
    /// của game trước; bản 3.0.0 bật lại một lần, người dùng vẫn tắt được.
    /// </summary>
    public int OutputAutoRevision { get; set; }

    public const int CurrentOutputAutoRevision = 1;

    /// <summary>
    /// Phiên bản quy tắc của "Ghi đè SDK" / "Bố cục PlayGo". Trước 3.0.1 hai ô này chỉ có tác dụng với engine tích hợp, SDK Sony bỏ qua; từ
    /// bộ fix15 chúng áp dụng cho cả SDK Sony (--sdk-version, --playgo-languages), nên giá trị cũ còn lưu (có thể đã quên từ lâu) được đưa
    /// về mặc định một lần để không lặng lẽ đổi gói SDK.
    /// </summary>
    public int SdkOptionsRevision { get; set; }

    public const int CurrentSdkOptionsRevision = 1;

    /// <summary>Hạ requiredSystemSoftwareVersion về SDK của game khi tạo gói (mặc định bật, theo fpkg-gui 0.6.8).</summary>
    public bool LowerRequiredFirmware { get; set; } = true;

    /// <summary>Kiểm tra đầy đủ gói sau khi tạo (giải nén thử toàn bộ trong bộ nhớ).</summary>
    public bool FullVerify { get; set; }

    public bool Deterministic { get; set; } = true;

    public bool ComputeSha256 { get; set; }

    public bool PreventSleep { get; set; } = true;

    public bool OverrideSdk { get; set; }

    public int SdkMajor { get; set; } = 1;

    public string PublishingToolsPath { get; set; } = string.Empty;

    public bool AdvancedExpanded { get; set; }

    public bool AutoScrollLog { get; set; } = true;

    /// <summary>Tên theme (ThemeManager): "Dark" = theme gốc (mặc định), "Light", "ViceCity".</summary>
    public string Theme { get; set; } = "Dark";

    /// <summary>Đã chọn theme ở hộp chào lần đầu mở app (chưa chọn thì hiện hộp chọn, theme gốc được chọn sẵn).</summary>
    public bool ThemeChosen { get; set; }

    /// <summary>Số hiệu thông báo khi mở app đã bấm "Không hiển thị lại" (MainViewModel.SecurityNoticeRevision); nhỏ hơn số hiện tại thì còn hiện.</summary>
    public int SecurityNoticeRevision { get; set; }

    public double WindowWidth { get; set; } = 1320;

    public double WindowHeight { get; set; } = 880;

    /// <summary>Chế độ cuối cùng: true = giải nén gói, false = tạo gói.</summary>
    public bool ExtractMode { get; set; }

    /// <summary>Trang mở lần trước (tên <c>AppPage</c>, từ 3.0.0).</summary>
    public string? LastPage { get; set; }

    /// <summary>Thanh bên thu gọn chỉ còn biểu tượng.</summary>
    public bool SidebarCollapsed { get; set; }

    /// <summary>Bề rộng thanh bên do người dùng kéo (px); null = tự theo cỡ cửa sổ.</summary>
    public double? SidebarUserWidth { get; set; }

    /// <summary>PS4 PKG: thư mục xuất dùng chung cho năm chức năng.</summary>
    public string? Ps4OutputFolder { get; set; }

    /// <summary>Trang ZSTD PS5 (beta): thư mục game, thư mục xuất, mức nén, thẻ đang mở.</summary>
    public string? ZstdSourcePath { get; set; }

    public string? ZstdOutputFolder { get; set; }

    public int ZstdLevel { get; set; } = 5;

    public string? ZstdMode { get; set; }

    /// <summary>PS4 PKG: chế độ đầy đủ (digest + kiểm tra toàn vẹn khi đóng gói, đọc lại kiểm tra khi xả).</summary>
    public bool Ps4FullVerify { get; set; }

    /// <summary>FTP PS5: các máy đã kết nối (IP, cổng, tài khoản; không lưu mật khẩu).</summary>
    public List<FtpHostSetting> FtpHosts { get; set; } = new();

    /// <summary>FTP PS5: số tệp truyền song song.</summary>
    public int FtpParallelFiles { get; set; } = 4;

    /// <summary>FTP PS5: số luồng cho mỗi tệp lớn.</summary>
    public int FtpThreadsPerFile { get; set; } = 4;

    /// <summary>FTP PS5: thư mục máy tính mở lần trước.</summary>
    public string? FtpLocalFolder { get; set; }

    /// <summary>FTP PS5: tự tăng luồng cho nhiều tệp nhỏ, giảm khi có tệp nặng (như bản Studio).</summary>
    public bool FtpAutoThreads { get; set; } = true;

    /// <summary>FTP PS5: khi tệp đích đã có — Resume (tiếp tục phần còn thiếu), Overwrite, Skip, OverwriteIfNewer, OverwriteIfSizeDiffers.</summary>
    public string FtpExistsPolicy { get; set; } = "Resume";

    /// <summary>Save PS5: IP máy PS5 và Account ID (hex 16 ký tự) dùng lần trước.</summary>
    public string? SaveHost { get; set; }

    public string? SaveAccountId { get; set; }

    /// <summary>Save PS5: cổng dịch vụ (8082 = garlic-savemgr), User ID (hex 8 ký tự), Title ID mới và có tự chép vào máy không.</summary>
    public string? SavePort { get; set; }

    public string? SaveUserId { get; set; }

    public string? SaveTitleId { get; set; }

    public bool SaveInstall { get; set; } = true;

    /// <summary>Hiệu ứng chuyển động (đổi trang, huy hiệu, nút) — tắt cho máy yếu hoặc người không thích.</summary>
    public bool Animations { get; set; } = true;

    /// <summary>Hàng chờ: số lượt tạo gói chạy cùng lúc (1..4).</summary>
    public int QueueConcurrency { get; set; } = 2;

    /// <summary>Tệp .pkg mở gần nhất trong chế độ giải nén.</summary>
    public string ExtractPackagePath { get; set; } = string.Empty;

    /// <summary>Thư mục giải nén gần nhất.</summary>
    public string ExtractOutputFolder { get; set; } = string.Empty;

    /// <summary>Bật = thư mục xuất của chế độ giải nén luôn tự đặt theo gói ("&lt;gói&gt;-extract" cạnh tệp .pkg).</summary>
    public bool ExtractOutputAuto { get; set; } = true;

    public List<string> RecentSources { get; set; } = new();

    /// <summary>Tự kiểm tra bản mới trên GitHub Releases khi khởi động (tối đa một lần mỗi 6 giờ).</summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>Bỏ sce_sys/playgo* của bản dump khỏi gói để thư viện tạo bộ PlayGo mới (mặc định tắt từ 2.2.6 — engine 0.6.11 giữ bố cục nguồn).</summary>
    public bool RemovePlayGoFiles { get; set; }

    /// <summary>Engine tích hợp: giữ bố cục PlayGo của nguồn (mặc định); tắt = tạo theo <see cref="PlayGoLanguages"/>.</summary>
    public bool PreserveSourcePlayGoLayout { get; set; } = true;

    /// <summary>Ngôn ngữ PlayGo đã chọn cho chế độ "tạo theo ngôn ngữ"; null = mọi ngôn ngữ.</summary>
    public List<string>? PlayGoLanguages { get; set; }

    /// <summary>Giữ bộ giả lập DLC (dlc_emu.ini + module fakelib) trong gói (mặc định bật); tắt = dọn khỏi gói.</summary>
    public bool KeepDlcEmu { get; set; } = true;

    /// <summary>Xoá versionFileUri trong param.json khi tạo gói (mặc định bật).</summary>
    public bool ClearVersionFileUri { get; set; } = true;

    /// <summary>Khôi phục metadata online trước khi đóng gói (engine 0.6.12) — mặc định tắt. URL tuỳ chọn không lưu (mỗi game một URL).</summary>
    public bool RestoreMetadataOnline { get; set; }

    /// <summary>Đặt attribute3 trong param.json về 0 khi tạo gói (mặc định tắt từ 2.2.1: giữ cờ PS5 Pro / 120 Hz / VRR).</summary>
    public bool ClearPlayGoAttributes { get; set; }


    /// <summary>Dọn tàn dư AMPR emu (ampr_emu.index) khỏi gói.</summary>
    public bool RemoveAmprLeftovers { get; set; } = true;

    /// <summary>Bỏ tàn dư của bản dump (_DUBLEX_, thư mục Saved của Unreal) khỏi gói.</summary>
    public bool RemoveDumpLeftovers { get; set; } = true;

    /// <summary>Đã hỏi "cài Dokan để gắn ảnh trực tiếp?" một lần rồi (Windows) — không hỏi lại.</summary>
    public bool DokanPromptShown { get; set; }

    public DateTime? LastUpdateCheckUtc { get; set; }

    /// <summary>Giải nén gói: ổ / thư mục gốc để tự tạo "&lt;Tên game&gt; &lt;PPSAxxxxx&gt;" bên trong; trống = cạnh tệp .pkg.</summary>
    public string ExtractBaseFolder { get; set; } = string.Empty;

    /// <summary>FPKG trên PS5: ổ / thư mục gốc để trích tệp về; trống = Màn hình nền.</summary>
    public string RemotePkgBaseFolder { get; set; } = string.Empty;

    /// <summary>FPKG trên PS5: tự tạo thư mục "&lt;Tên game&gt; &lt;PPSAxxxxx&gt;" trong thư mục gốc (mặc định bật).</summary>
    public bool RemotePkgAutoFolder { get; set; } = true;

    /// <summary>FPKG trên PS5: thư mục gõ tay khi tắt tự tạo thư mục.</summary>
    public string RemotePkgOutputFolder { get; set; } = string.Empty;

    /// <summary>Giao diện Giáng sinh (nền xanh thông, dây đèn, tuyết, xe tuần lộc, mũ Noel…) — nút "Noel" ở thanh bên.</summary>
    public bool XmasTheme { get; set; } = true;

    /// <summary>Nhạc nền Giáng sinh tự phát khi mở app — nút "Nhạc" ở thanh bên. Mặc định tắt (người dùng tự bật).</summary>
    public bool XmasMusic { get; set; }

    /// <summary>Âm lượng nhạc nền (0..1, âm lượng riêng của app).</summary>
    public double XmasVolume { get; set; } = 0.35;

    // ───── Tuỳ chỉnh giao diện (cửa sổ Giao diện ở chân thanh bên) ─────

    /// <summary>Cỡ nút / chữ thanh bên: Small (0,85×), Medium (1×), Large (1,15×), Auto (theo cửa sổ 0,9–1,3× như 3.1).</summary>
    public string SidebarSize { get; set; } = "Medium";

    /// <summary>Kiểu danh sách công cụ: List (chi tiết như 3.0, mặc định), Auto (hai cột khi đủ rộng), Grid (luôn hai cột), Single (một cột).</summary>
    public string SidebarLayout { get; set; } = "List";

    /// <summary>Khung Hệ thống ở thanh bên (Windows đủ số liệu; macOS / Linux tải CPU).</summary>
    public bool ShowSystemPanel { get; set; } = true;

    /// <summary>Khung Hệ thống thu gọn còn một dòng (bấm tiêu đề "HỆ THỐNG" để thu / mở).</summary>
    public bool SystemPanelCollapsed { get; set; }

    /// <summary>Khung Hệ thống: dòng tên CPU.</summary>
    public bool SystemPanelCpuName { get; set; } = true;

    /// <summary>Khung Hệ thống: nhiệt độ CPU (Windows) — tắt là không đọc cảm biến nhiệt CPU nữa.</summary>
    public bool SystemPanelCpuTemp { get; set; } = true;

    /// <summary>Khung Hệ thống: danh sách ổ đĩa (Windows) — tắt là không đọc tốc độ / nhiệt độ ổ nữa.</summary>
    public bool SystemPanelDisks { get; set; } = true;

    /// <summary>Giáng sinh: tuyết rơi.</summary>
    public bool XmasSnow { get; set; } = true;

    /// <summary>Giáng sinh: dây đèn mép trên + quả châu ở vùng tiêu đề.</summary>
    public bool XmasLights { get; set; } = true;

    /// <summary>Giáng sinh: ông già Noel cưỡi xe tuần lộc bay ngang.</summary>
    public bool XmasSleigh { get; set; } = true;

    /// <summary>Giáng sinh: làng tuyết cuối thanh bên + cảnh làng / cây thông trong chỗ trống khung log / danh sách.</summary>
    public bool XmasScenes { get; set; } = true;

    /// <summary>Giáng sinh: tuyết đọng trên nút thanh bên và ô tìm công cụ.</summary>
    public bool XmasSnowCaps { get; set; } = true;

}

public static class SettingsService
{
    /// <summary>Thư mục dữ liệu; biến môi trường PSVIETHOA_FPKG_SETTINGS (một thư mục) tách cài đặt khi chạy thử / kiểm thử giao diện.</summary>
    public static string Directory => Environment.GetEnvironmentVariable("PSVIETHOA_FPKG_SETTINGS") is { Length: > 0 } custom
        ? custom
        : JsonFileStore.AppDataDirectory(AppInfo.DataFolderName);

    public static string Path => System.IO.Path.Combine(Directory, "settings.json");

    public static AppSettings Load() => JsonFileStore.Load<AppSettings>(Path);

    public static bool Save(AppSettings settings) => JsonFileStore.Save(Path, settings);
}

/// <summary>Một máy PS5 đã kết nối qua FTP (không lưu mật khẩu).</summary>
public sealed class FtpHostSetting
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 2121;

    public string User { get; set; } = string.Empty;

    /// <summary>Lần kết nối thành công gần nhất (sắp xếp danh sách "Kết nối gần đây").</summary>
    public DateTime LastUsed { get; set; }
}
