using System.Text.Json;
using System.Text.Json.Serialization;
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

    /// <summary>Tên theme (ThemeManager): "Dark" (mặc định), "Light", "System" = theo hệ điều hành. Tên của giao diện đã bỏ (ViceCity, Xmas) hiện thành tối.</summary>
    public string Theme { get; set; } = "Dark";

    /// <summary>Thông báo khi mở app của 3.4.0 đã được tắt hay chưa. Bản này không còn thông báo đó; giữ lại để người quay về 3.4.0 không gặp lại nó.</summary>
    public int SecurityNoticeRevision { get; set; }

    public double WindowWidth { get; set; } = 1320;

    public double WindowHeight { get; set; } = 880;

    /// <summary>Chế độ cuối cùng: true = giải nén gói, false = tạo gói.</summary>
    public bool ExtractMode { get; set; }

    /// <summary>Trang mở lần trước (tên <c>AppPage</c>, từ 3.0.0).</summary>
    public string? LastPage { get; set; }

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

    /// <summary>Bản mới tìm thấy lúc khởi động được tải và kiểm tra ngầm, chỉ cài khi người dùng đồng ý khởi động lại (mặc định tắt).</summary>
    public bool AutoInstallUpdates { get; set; }

    /// <summary>Phiên bản đã tự tải mà không cài được trên máy này: lần mở sau hỏi như thường, không tự tải lại ~220 MB mỗi lần mở.</summary>
    public string? AutoUpdateFailedVersion { get; set; }

    /// <summary>Bỏ sce_sys/playgo* của bản dump khỏi gói để thư viện tạo bộ PlayGo mới (mặc định tắt từ 2.2.6 — engine 0.6.11 giữ bố cục nguồn).</summary>
    public bool RemovePlayGoFiles { get; set; }

    /// <summary>Engine tích hợp: giữ bố cục PlayGo của nguồn (mặc định); tắt = tạo theo <see cref="PlayGoLanguages"/>.</summary>
    public bool PreserveSourcePlayGoLayout { get; set; } = true;

    /// <summary>Ngôn ngữ PlayGo đã chọn cho chế độ "tạo theo ngôn ngữ"; null = mọi ngôn ngữ.</summary>
    public List<string>? PlayGoLanguages { get; set; }

    /// <summary>Giữ bộ giả lập DLC (dlc_emu.ini + module fakelib) trong gói (mặc định bật); tắt = dọn khỏi gói.</summary>
    public bool KeepDlcEmu { get; set; } = true;

    /// <summary>Số luồng khi tải từ liên kết web. Mặc định 1 như trình duyệt: nhiều kho tệp giới hạn hoặc chặn khi thấy nhiều luồng.</summary>
    public int LinkConnections { get; set; } = 1;

    /// <summary>DLC khi tạo gói game: 0 = trong gói game (bộ giả lập, như các bản trước), 1 = mỗi DLC một gói riêng, 2 = bỏ.</summary>
    public int DlcWhere { get; set; }

    /// <summary>Tên người dùng đặt cho DLC, theo Content ID ghi trong dlc_emu.ini.</summary>
    public Dictionary<string, string>? DlcNames { get; set; }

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

    // ───── Tuỳ chỉnh giao diện (cửa sổ Giao diện ở chân thanh bên) ─────

    /// <summary>Khung Hệ thống ở thanh bên (Windows đủ số liệu; macOS / Linux tải CPU) — mặc định tắt từ 4.0.</summary>
    public bool ShowSystemPanel { get; set; } = true;

    /// <summary>Khung Hệ thống thu gọn còn một dòng (bấm tiêu đề "HỆ THỐNG" để thu / mở).</summary>
    public bool SystemPanelCollapsed { get; set; }

    /// <summary>Khung Hệ thống: dòng tên CPU.</summary>
    public bool SystemPanelCpuName { get; set; } = true;

    /// <summary>Khung Hệ thống: nhiệt độ CPU (Windows) — tắt là không đọc cảm biến nhiệt CPU nữa.</summary>
    public bool SystemPanelCpuTemp { get; set; } = true;

    /// <summary>Khung Hệ thống: danh sách ổ đĩa (Windows) — tắt là không đọc tốc độ / nhiệt độ ổ nữa.</summary>
    public bool SystemPanelDisks { get; set; } = true;

    // ───── 4.0: quản lý PS5 ─────

    /// <summary>
    /// Phiên bản giao diện đã áp cho cấu hình này: 0 = trước 4.0, 1 = 4.0 (khung mới, các mục trang trí tắt, danh sách PS5 lấy từ các máy FTP đã dùng). Xem
    /// <see cref="UiMigration"/>.
    /// </summary>
    public int UiRevision { get; set; }

    public const int CurrentUiRevision = 1;

    /// <summary>Các PS5 đã lưu, theo thứ tự thêm.</summary>
    public List<ConsoleSetting> Consoles { get; set; } = new();

    /// <summary>Địa chỉ của PS5 đang dùng.</summary>
    public string CurrentConsole { get; set; } = string.Empty;

    /// <summary>Cổng ELF loader của PS5 (trang Payload, phần Nâng cao).</summary>
    public int LoaderPort { get; set; } = Core.Ps5.HelperPayload.LoaderPort;

    /// <summary>Thanh nổi có nền đặc thay vì kính mờ.</summary>
    public bool ReduceTransparency { get; set; }

    /// <summary>Ghi nhật ký chi tiết của ứng dụng ra app.log.</summary>
    public bool DetailedLog { get; set; }

    /// <summary>Tạo gói xong thì cài luôn lên PS5. Tắt sẵn, kể cả khi tệp cài đặt cũ chưa biết mục này.</summary>
    public bool InstallWhenDone { get; set; }

    /// <summary>Nhận link tải PKG do tiện ích trình duyệt gửi tới.</summary>
    public bool CatchBrowserLinks { get; set; } = true;

    /// <summary>Trang Tệp: hai khung cạnh nhau, và khung phải là PS5 thay vì máy tính này.</summary>
    public bool FilesTwoPanes { get; set; }

    public bool FilesRightIsConsole { get; set; }

    /// <summary>Trang Tệp hiện cả tệp có tên bắt đầu bằng dấu chấm.</summary>
    public bool FilesShowHidden { get; set; }

    /// <summary>Thư mục của máy tính ở khung phải và khi tải về lần trước.</summary>
    public string? FilesLocalFolder { get; set; }

    /// <summary>Thư mục trên PS5 đã ghim và mở gần đây (mới nhất trước).</summary>
    public List<string> FilePins { get; set; } = new();

    public List<string> FileRecents { get; set; } = new();

    /// <summary>Trang mở lần trước của từng vùng (tên vùng → tên trang).</summary>
    public Dictionary<string, string> ZonePages { get; set; } = new();

    /// <summary>Trang Payload: các tệp đã gửi, mới nhất trước.</summary>
    public List<string> PayloadFiles { get; set; } = new();

    /// <summary>Trang Save: thư mục giữ các bản sao lưu; trống = trong thư mục dữ liệu của ứng dụng.</summary>
    public string SaveVaultFolder { get; set; } = string.Empty;

    /// <summary>Trang Sao lưu máy: thư mục giữ các lần sao lưu; trống = trong thư mục dữ liệu của ứng dụng.</summary>
    public string ConsoleBackupFolder { get; set; } = string.Empty;

    /// <summary>Dump game về máy tính: thư mục đã chọn lần trước; trống = thư mục Downloads.</summary>
    public string DumpFolder { get; set; } = string.Empty;
}

/// <summary>Một PS5 đã lưu.</summary>
public sealed class ConsoleSetting
{
    public string Host { get; set; } = string.Empty;

    /// <summary>Tên người dùng đặt; trống thì hiện "PS5 (địa chỉ)".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Dấu nhận ra máy khi địa chỉ đổi (băm, không phải mã máy); trống khi máy chưa từng tự trả lời trong mạng.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Mã đời máy, vd "CFI-7019B": để màn hình kết nối hiện đúng ảnh.</summary>
    public string Model { get; set; } = string.Empty;
}

/// <summary>Chuyển cấu hình của bản trước sang giao diện 4.0, chạy một lần (<see cref="AppSettings.UiRevision"/>).</summary>
public static class UiMigration
{
    public static void Apply(AppSettings settings)
    {
        if (settings.UiRevision >= AppSettings.CurrentUiRevision)
        {
            return;
        }

        if (settings.Consoles.Count == 0)
        {
            // Các máy đã nối ở trang FTP / Resign cũ thành danh sách PS5, máy dùng gần nhất đứng đầu.
            var hosts = settings.FtpHosts.OrderByDescending(h => h.LastUsed).Select(h => h.Host).Append(settings.SaveHost);
            foreach (var host in hosts.Select(h => h?.Trim() ?? string.Empty).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                settings.Consoles.Add(new ConsoleSetting { Host = host });
            }

            settings.CurrentConsole = settings.Consoles.FirstOrDefault()?.Host ?? string.Empty;
        }

        settings.UiRevision = AppSettings.CurrentUiRevision;
    }
}

public static class SettingsService
{
    /// <summary>Thư mục dữ liệu; biến môi trường PSVIETHOA_FPKG_SETTINGS (một thư mục) tách cài đặt khi chạy thử / kiểm thử giao diện.</summary>
    public static string Directory => Environment.GetEnvironmentVariable("PSVIETHOA_FPKG_SETTINGS") is { Length: > 0 } custom
        ? custom
        : JsonFileStore.AppDataDirectory(AppInfo.DataFolderName);

    public static string Path => System.IO.Path.Combine(Directory, "settings.json");

    public static AppSettings Load() => JsonFileStore.Load(Path, AppSettingsJson.Default.AppSettings);

    public static bool Save(AppSettings settings) => JsonFileStore.Save(Path, settings, AppSettingsJson.Default.AppSettings);
}

/// <summary>Mã đọc và ghi settings.json sinh sẵn lúc dựng. Các lựa chọn phải giống hệt <see cref="JsonFileStore"/>: tệp của bản cũ và bản mới đọc qua lại được.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJson : JsonSerializerContext;

/// <summary>Một máy PS5 đã kết nối qua FTP (không lưu mật khẩu).</summary>
public sealed class FtpHostSetting
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 2121;

    public string User { get; set; } = string.Empty;

    /// <summary>Lần kết nối thành công gần nhất (sắp xếp danh sách "Kết nối gần đây").</summary>
    public DateTime LastUsed { get; set; }
}
