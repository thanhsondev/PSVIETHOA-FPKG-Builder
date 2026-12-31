namespace PsViethoa.FpkgBuilder.Core.Models;

/// <summary>Toàn bộ tham số của một lần tạo gói.</summary>
public sealed class BuildRequest
{
    public const int PasscodeLength = 32;
    public const int MinKrakenLevel = -4;
    public const int MaxKrakenLevel = 9;
    public const int DefaultKrakenLevel = 4;
    public const int MaxThreads = 256;
    public const int MinPlayGoChunks = 1;
    public const int MaxPlayGoChunks = 255;

    /// <summary>Số chunk dự phòng tối đa của SDK Sony (bộ fix15: 1..800); engine tích hợp vẫn tối đa <see cref="MaxPlayGoChunks"/>.</summary>
    public const int MaxSdkPlayGoChunks = 800;

    /// <summary>Số khối PlayGo dự phòng mặc định của engine 0.6.8 (dùng khi nguồn không có playgo-chunk.dat).</summary>
    public const int DefaultPlayGoChunks = 100;
    public const int MinSdkMajor = 1;
    public const int MaxSdkMajor = 11;
    public const int MinKrakenBlockKiB = 128;
    public const int MaxKrakenBlockKiB = 256;
    public const int DefaultKrakenBlockKiB = 256;

    /// <summary>Thư mục ứng dụng (chứa sce_sys) hoặc tệp ảnh đĩa exFAT (.exfat).</summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>Cách xử lý khi nguồn là ảnh exFAT.</summary>
    public ExFatStrategy ExFat { get; set; } = ExFatStrategy.Auto;

    public string OutputFolder { get; set; } = string.Empty;

    /// <summary>Thư mục tạm cho ảnh trung gian. Để trống sẽ tự chọn cùng ổ đĩa với thư mục xuất.</summary>
    public string TemporaryFolder { get; set; } = string.Empty;

    public string ContentId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Version { get; set; } = "01.000.000";

    public string Passcode { get; set; } = new('0', PasscodeLength);

    public PackageKind Kind { get; set; } = PackageKind.Application;

    public OuterImageMode ImageMode { get; set; } = OuterImageMode.PlaintextNoAuth;

    public KrakenBackendKind KrakenBackend { get; set; } = KrakenBackendKind.Auto;

    /// <summary>Mức nén Kraken -4..9 (7 = mặc định SDK).</summary>
    public int KrakenLevel { get; set; } = DefaultKrakenLevel;

    /// <summary>Số luồng nén; 0 = số nhân CPU logic.</summary>
    public int Threads { get; set; }

    /// <summary>
    /// SDK Sony: đọc số nhân cho phép ngay trong lúc img_create chạy (giao diện đổi ô "Luồng nén" giữa chừng). Null = dùng
    /// <see cref="Threads"/> cố định. Engine tích hợp chạy trong tiến trình của công cụ nên chỉ lấy giá trị lúc bắt đầu.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<int>? LiveThreads { get; set; }

    /// <summary>Định dạng container nén PFS (v2 mặc định, v3 mở các tuỳ chọn shuffle).</summary>
    public PfsFormat PfsFormat { get; set; } = PfsFormat.V2;

    /// <summary>Kích thước khối nén Kraken, KiB (128..256; 256 = mặc định SDK).</summary>
    public int KrakenBlockKiB { get; set; } = DefaultKrakenBlockKiB;

    /// <summary>Mẫu shuffle trước nén (chỉ có tác dụng với PFS v3).</summary>
    public ShufflePatternKind ShufflePattern { get; set; } = ShufflePatternKind.None;

    /// <summary>Tự đánh giá mọi mẫu shuffle trong lúc nén và chọn mẫu tốt nhất (PFS v3).</summary>
    public bool ShuffleAnalysis { get; set; }

    /// <summary>Mức Kraken dùng để phân giải bí danh shuffle dự đoán; null = tự động theo SDK (PFS v3).</summary>
    public int? ShufflePredictionLevel { get; set; }

    /// <summary>Bỏ kiểm tra tương thích input-header PFS v3 (chuyên gia).</summary>
    public bool SkipPfsInputCheck { get; set; }

    /// <summary>Gộp khối và điều chỉnh canh lề bố cục vật lý như Publishing Tools (khuyên bật).</summary>
    public bool LayoutOptimization { get; set; } = true;

    /// <summary>
    /// Ép applicationDrmType = "standard" trong gói (tránh game bị khoá trên PS5). Từ engine 0.6.8 việc này do chính thư viện làm
    /// trong bộ nhớ (ForceStandardApplicationDrm), nên không cần sửa hay sao chép param.json.
    /// </summary>
    public bool ForceStandardDrm { get; set; } = true;

    /// <summary>
    /// Bỏ tàn dư AMPR emu (ampr_emu.index, fakelib/libSceAmpr.sprx) khỏi gói. Engine luôn bỏ module giả; tệp chỉ mục hiện còn
    /// sót lại và tác giả thư viện cho biết sẽ bỏ nốt — bỏ sẵn ở đây để gói sạch như gói thật.
    /// </summary>
    public bool RemoveAmprLeftovers { get; set; } = true;

    /// <summary>
    /// Bỏ tàn dư của bản dump khỏi gói: thư mục <c>_DUBLEX_</c> ở gốc và các thư mục <c>Saved</c> của Unreal Engine (<c>Engine/Saved</c>,
    /// <c>&lt;dự án&gt;/Saved</c>) — theo hướng dẫn sửa treo splash của Stellar Blade (<see cref="Services.DumpLeftoverInspector"/>).
    /// Thư mục nguồn không bị đụng tới.
    /// </summary>
    public bool RemoveDumpLeftovers { get; set; } = true;

    /// <summary>
    /// Bỏ các tệp sce_sys/playgo* của bản dump khỏi gói để thư viện tự tạo bộ PlayGo mới. Mặc định TẮT từ 2.2.6 (engine 0.6.11):
    /// engine đọc playgo-chunk.dat + playgo-ficm.dat + playgo-hash-table.dat của nguồn để chia tệp vào đúng chunk gốc (ngôn ngữ thoại
    /// tách riêng, gỡ được qua menu nội dung bổ sung) rồi dựng lại vị trí vật lý cho ảnh mới — không còn chép bảng cũ vào gói.
    /// </summary>
    public bool RemovePlayGoFiles { get; set; }

    /// <summary>
    /// Engine tích hợp: giữ bố cục PlayGo của nguồn (tệp thuộc chunk nào, nhãn, ngôn ngữ từng chunk) khi nguồn còn bảng playgo*
    /// (<c>PreserveSourcePlayGoLayout</c> của engine 0.6.11). Tắt = "tạo theo ngôn ngữ": bỏ qua bố cục nguồn, engine tạo
    /// <see cref="PlayGoChunks"/> chunk cho các ngôn ngữ ở <see cref="PlayGoLanguages"/>.
    /// </summary>
    public bool PreserveSourcePlayGoLayout { get; set; } = true;

    /// <summary>
    /// Mã ngôn ngữ PlayGo (ja-JP, en-US…) khi <see cref="PreserveSourcePlayGoLayout"/> tắt; null/rỗng = mọi ngôn ngữ. Bố cục nguồn
    /// được giữ thì engine lấy danh sách ngôn ngữ của nguồn và bỏ qua trường này.
    /// </summary>
    public IReadOnlyList<string>? PlayGoLanguages { get; set; }

    /// <summary>
    /// Giữ bộ giả lập DLC của Drakmor (dlc_emu.ini + module libSceAppContent / libSceNpEntitlementAccess / libSceGameUpdate trong
    /// fakelib) trong gói. Mặc định bật. Tắt để loại chúng khỏi gói (fakelib trống sau khi dọn cũng bị bỏ) và cài DLC bằng gói riêng.
    /// </summary>
    public bool KeepDlcEmu { get; set; } = true;

    /// <summary>
    /// DLC là nội dung thêm của PS5: gói game không mang bộ giả lập DLC và dữ liệu DLC, và sau gói game mỗi DLC trong dlc_emu.ini thành một gói riêng. Có bộ giả lập trong gói
    /// thì game hỏi nó chứ không hỏi PS5, nên hai cách không đi cùng nhau. App và dòng lệnh bật sẵn (chủ dự án quyết định ngày 2026-12-31). Bản update đi theo gói gốc: gói gốc còn
    /// bộ giả lập thì giữ nguyên, không còn thì không đưa trở lại; không bao giờ tạo lại gói DLC.
    /// </summary>
    public bool DlcAsPackages { get; set; }

    /// <summary>Chỉ những DLC này thành gói, theo Content ID ghi trong ini hoặc theo nhãn; null = mọi DLC. Dữ liệu của DLC không chọn không nằm trong gói nào.</summary>
    public IReadOnlyCollection<string>? DlcOnly { get; set; }

    /// <summary>Những DLC đã có gói từ lượt trước, theo Content ID ghi trong ini: không làm lại.</summary>
    public IReadOnlyCollection<string>? DlcReady { get; set; }

    /// <summary>Tên người dùng đặt cho từng DLC, theo Content ID ghi trong ini hoặc theo nhãn 16 ký tự.</summary>
    public IReadOnlyDictionary<string, string>? DlcNames { get; set; }

    /// <summary>Bộ giả lập DLC có ở lại trong gói game không.</summary>
    public bool HoldsDlcEmu => KeepDlcEmu && !DlcAsPackages;

    /// <summary>
    /// Đặt <c>versionFileUri</c> trong param.json thành chuỗi rỗng lúc tạo gói: gói tự tạo không cập nhật qua URL phiên bản của
    /// gói gốc. Mặc định bật; tệp nguồn được khôi phục nguyên vẹn sau khi tạo gói.
    /// </summary>
    public bool ClearVersionFileUri { get; set; } = true;

    /// <summary>
    /// Khôi phục metadata online (engine fpkg-gui 0.6.12): trước khi đóng gói, tải mảnh metadata <c>*_sc.pkg</c> đúng Content ID và
    /// phiên bản của bản dump từ máy chủ Sony (theo versionFileUri của param.json, hoặc <see cref="MetadataSourceUrl"/>) rồi đưa các tệp
    /// sce_sys mà bản dump làm mất/hỏng vào gói (param.json giữ SDK/firmware/DRM của bản dump, icon, bảng PlayGo, trophy/uds khi không
    /// bị niêm phong). Thư mục nguồn chỉ được đọc. Cần mạng; lỗi thì chỉ cảnh báo. Mặc định tắt; không dùng cho dự án GP5 và gói update.
    /// </summary>
    public bool RestoreMetadataOnline { get; set; }

    /// <summary>URL tuỳ chọn cho <see cref="RestoreMetadataOnline"/>: XML phiên bản, manifest JSON hoặc *_sc.pkg đúng phiên bản; null = versionFileUri.</summary>
    public string? MetadataSourceUrl { get; set; }

    /// <summary>
    /// Đặt <c>attribute3</c> trong param.json về 0 lúc tạo gói — bước "xoá cờ PlayGo trong attribute3" của hướng dẫn sửa lỗi
    /// màn hình đen cũ. <b>Mặc định tắt từ 2.2.1</b>: attribute3 chứa các cờ tính năng (bit 7 = 120 Hz, bit 19 = VRR, bit 23 =
    /// PS5 Pro Enhanced…), đặt về 0 làm PS5 Pro không nhận "PS5 Pro Enhanced" và mất 120 Hz/VRR; tài liệu công khai không mô tả
    /// bit PlayGo nào ở đây, còn lỗi PlayGo thật đã được xử lý ở bảng playgo. Bộ công cụ Sony gốc cũng giữ nguyên trường này.
    /// </summary>
    public bool ClearPlayGoAttributes { get; set; }

    /// <summary>
    /// Hạ requiredSystemSoftwareVersion về đúng SDK của game khi nó đang cao hơn (fpkg-gui 0.6.8: "Automatic downgrading of the
    /// required software version to the SDK-specified version"). Khi chọn SDK riêng, engine tự đặt cả hai trường theo SDK đó
    /// nên tuỳ chọn này chỉ có tác dụng khi giữ SDK của game. Mặc định bật.
    /// </summary>
    public bool LowerRequiredFirmware { get; set; } = true;

    /// <summary>
    /// Các sửa đổi param.json công cụ tự làm trong lúc tạo gói. DRM không nằm ở đây vì engine đã làm; hạ phiên bản hệ thống chỉ
    /// cần khi không chọn SDK riêng.
    /// </summary>
    public Services.ParamJsonPatchOptions ParamPatch =>
        new(
            SonySdkActive,
            ClearVersionFileUri,
            ClearPlayGoAttributes,
            LowerRequiredFirmware && SdkMajorOverride is null,
            SonySdkActive && SdkApplyPackageDetails ? Version : null,
            SonySdkActive && SdkApplyPackageDetails ? Title : null);

    /// <summary>
    /// SDK Sony: ghi <see cref="Version"/> (contentVersion) và <see cref="Title"/> (titleName của ngôn ngữ mặc định) vào bản
    /// param.json chuẩn hoá khi chúng khác nguồn — để đổi phiên bản/tên ngay trong công cụ (cần cho bản vá). Giao diện luôn bật
    /// (hai ô tự điền từ nguồn nên không sửa thì không đổi gì); mã gọi trực tiếp mặc định tắt vì Version có giá trị mặc định.
    /// </summary>
    public bool SdkApplyPackageDetails { get; set; }

    /// <summary>
    /// Tạo gói theo chuẩn SDK Sony thay vì engine tích hợp kiểu fpkg-gui. Mặc định bật. Windows: bằng chính Publishing Tools 2.79 đã vá (bộ công cụ
    /// sdk-fpkg729-fix); macOS và Linux: bằng engine của ứng dụng, cho ra gói như vậy. Chỉ áp dụng cho gói ứng dụng dạng lớp ngoài không mã hoá; nguồn
    /// phải có sce_sys/keystone 96 byte. Không dùng được thì tạo bằng engine tích hợp.
    /// </summary>
    public bool UseSonySdk { get; set; } = true;

    /// <summary>
    /// Tạo gói ứng dụng và bản cập nhật bằng engine của ứng dụng từ đúng dự án GP5 của SDK Sony (chunk PlayGo, tệp giữ chỗ, UCP, SELF, param.json như nhau).
    /// Khi dùng được thì đứng trước <see cref="UseSonySdk"/>. Ứng dụng và CLI đặt <see cref="DefaultNativeEngine"/>; ở đây để Off cho nơi gọi nào không nói gì.
    /// </summary>
    public NativeEngineMode NativeEngine { get; set; }

    /// <summary>Mặc định của ứng dụng và CLI: macOS và Linux dùng engine của ứng dụng; Windows chạy thẳng công cụ của Sony như trước.</summary>
    public static NativeEngineMode DefaultNativeEngine => OperatingSystem.IsWindows() ? NativeEngineMode.Off : NativeEngineMode.Automatic;

    /// <summary>Mức nén riêng cho engine của ứng dụng (CLI: --level, --preset); null = theo <see cref="SdkCompressionLevel"/>, rồi mức 7 như SDK Sony.</summary>
    public int? NativeCompressionLevel { get; set; }

    /// <summary>Mức Publishing Tools dùng khi không truyền --compression_level.</summary>
    public const int SonyDefaultCompressionLevel = 7;

    /// <summary>
    /// SDK Sony trên Windows: mở trước song song mọi tệp nguồn (chỉ đọc) để Windows Defender quét song song trước khi Publishing
    /// Tools kiểm tra tuần tự từng tệp (<see cref="Services.SonySdkPrescan"/>). Không đổi GP5 hay gói. Mặc định bật.
    /// </summary>
    public bool SdkPrescan { get; set; } = true;

    /// <summary>
    /// SDK Sony: mức nén truyền cho <c>img_create --compression_level</c> (-4..9). Null (mặc định) = không truyền, Publishing Tools
    /// dùng mức 7 — đúng như bộ công cụ gốc. Mức thấp nén nhanh hơn nhưng gói lớn hơn (tuỳ chọn opt-in, xem docs/research).
    /// </summary>
    public int? SdkCompressionLevel { get; set; }

    /// <summary>
    /// SDK Sony: giữ .gp5, .playgo-scenario.json và .gp5-assets cạnh gói sau khi tạo xong (mặc định xoá như build-from-folder.ps1
    /// của bộ fix6; thư mục -build-logs luôn được giữ).
    /// </summary>
    public bool SdkKeepIntermediate { get; set; }

    /// <summary>
    /// SDK Sony (bộ fix8): gói .pkg gốc đã cài trên máy để tạo BẢN VÁ thay vì gói đầy đủ (<c>img_create --ref_pkg_path</c>). Kết quả là
    /// &lt;tên&gt;.pkg (delta, cài đè lên gói gốc) và &lt;tên&gt;.pkg.remastered.pkg (gói đầy đủ đi kèm để kiểm tra/giải nén).
    /// contentVersion của nguồn phải cao hơn gói gốc. Null = gói đầy đủ.
    /// </summary>
    public string? SdkReferencePackage { get; set; }

    /// <summary>
    /// Các bản cập nhật (UPDATE_….pkg) đang cài trên gói gốc <see cref="SdkReferencePackage"/>, thứ tự nào cũng được. PS5 chỉ nhận bản cập nhật được
    /// tạo từ đúng trạng thái đang có trên máy; rỗng = máy chỉ có gói gốc.
    /// </summary>
    public IReadOnlyList<string> InstalledUpdates { get; set; } = [];

    /// <summary>Tệp đang được đọc trong thư mục xuất: không bao giờ đổi tên hay ghi đè.</summary>
    internal IReadOnlyList<string> KeepFiles { get; set; } = [];

    /// <summary>
    /// Bản vá (có <see cref="SdkReferencePackage"/>) từ nguồn là thư mục: công cụ so đường dẫn tệp của nguồn với gói gốc; tệp gói gốc
    /// có mà nguồn KHÔNG có được lấy lại từ gói gốc (chỉ giải nén đúng những tệp thiếu vào thư mục tạm, hoặc đọc từ
    /// <see cref="SdkPatchBaseFolder"/>) — nên nguồn có thể chỉ là "thư mục update" gồm tệp thay đổi/thêm như Patch Builder của PS4.
    /// Bật cờ này để coi nguồn là bản ĐẦY ĐỦ đúng như nó có: tệp thiếu = đã xoá khỏi phiên bản mới (hành vi của bộ công cụ gốc).
    /// </summary>
    public bool SdkPatchExactSource { get; set; }

    /// <summary>Bản vá: giữ lại tệp nào sau khi Publishing Tools tạo xong (nó luôn ghi cả hai; tệp không chọn bị xoá sau khi kiểm tra cấu trúc).</summary>
    public SdkPatchOutput SdkPatchOutput { get; set; } = SdkPatchOutput.Both;

    /// <summary>Thư mục game gốc đầy đủ (bản dump đã dùng để tạo gói gốc) để lấy tệp thiếu mà không phải giải nén gói gốc; chỉ đọc. Null = lấy từ gói gốc.</summary>
    public string? SdkPatchBaseFolder { get; set; }

    /// <summary>
    /// SDK Sony: khi nguồn KHÔNG còn <c>sce_sys/playgo-chunk.dat</c> (đa số bản dump) thì tạo <see cref="PlayGoChunks"/> chunk và số kịch
    /// bản của playgo-scenario.json gốc như engine tích hợp, thay vì 1 chunk / 1 kịch bản của script gốc — để game hỏi chunk ngôn ngữ
    /// thoại hay chế độ chơi (The Last of Us Part I/II có 2 kịch bản) vẫn thấy đã cài. Nguồn còn bảng gốc thì luôn dùng bảng gốc.
    /// Tuỳ chọn opt-in, mặc định tắt (như bộ công cụ).
    /// </summary>
    public bool SdkPlayGoFallback { get; set; } = true;

    /// <summary>
    /// SDK Sony: giữ mọi thư mục rỗng của nguồn trong gói (khai báo &lt;empty_dir&gt; trong GP5), như engine tích hợp giữ nguyên cây thư
    /// mục. Script gốc chỉ liệt kê tệp nên thư mục rỗng mất; game mở hay liệt kê thư mục đó giữa chừng (thư mục gắn DLC, nội dung tuỳ
    /// chọn) thì lỗi ở đúng đoạn ấy trong khi bản dump và gói của fpkg-gui chạy được. Mặc định bật (khác bộ công cụ khi nguồn có thư
    /// mục rỗng); thư mục gắn DLC của dlc_emu.ini vẫn được giữ khi tắt.
    /// </summary>
    public bool SdkKeepEmptyFolders { get; set; } = true;

    /// <summary>
    /// SDK Sony: cho mỗi chunk PlayGo không có tệp nào một tệp giữ chỗ 1 MiB không nén (<c>playgo-chunks/NNN.bin</c>), như script đã làm
    /// cho chunk ngôn ngữ. PS5 coi chunk rỗng là chưa cài: game chờ chunk đó thì đứng ở "Đang cài đặt trò chơi 0GB/0" (Control PPSA34547:
    /// bản dump mất bảng ánh xạ tệp nên mọi tệp vào chunk 0, chunk 1 rỗng, game kẹt ở thang máy). Mặc định bật (khác bộ công cụ khi có
    /// chunk rỗng, kể cả các chunk thừa của bố cục 100 chunk); tắt = để rỗng như script.
    /// </summary>
    public bool SdkFillEmptyChunks { get; set; } = true;

    /// <summary>
    /// SDK Sony (bộ fix15): khi nguồn còn bảng PlayGo hợp lệ, kịch bản trong GP5 giữ thứ tự chunk và số chunk "initial" (cần trước khi chạy)
    /// của gói retail đúng như script ("recreate retail PlayGo scenario layout / early launch flags"). Mặc định tắt: mọi kịch bản gồm mọi chunk
    /// và mọi chunk initial như công cụ làm từ 2.2.x — giữ số initial retail (Ghost of Yōtei 32/35) làm game hỏi hệ thống các chunk còn lại và
    /// hiện "Something went wrong (CE-108111-2)".
    /// </summary>
    public bool SdkRetailPlayGoScenarios { get; set; }

    /// <summary>
    /// SDK Sony: danh sách <c>--playgo-languages</c> (fix15) — null = ngôn ngữ của nguồn (bố cục nguồn hoặc playgo-scenario.json). Cùng tuỳ chọn
    /// "Bố cục PlayGo" với engine tích hợp: "tạo theo ngôn ngữ" dùng các ngôn ngữ đã chọn, không chọn ngôn ngữ nào = mọi ngôn ngữ.
    /// </summary>
    public IReadOnlyList<string>? SdkPlayGoLanguages =>
        PreserveSourcePlayGoLayout
            ? null
            : (PlayGoLanguages is { Count: > 0 } languages ? languages : Services.SonySdkPlayGo.LanguageCodes)
                .Select(code => Services.SonySdkPlayGo.LanguageCodes.FirstOrDefault(known => string.Equals(known, code.Trim(), StringComparison.OrdinalIgnoreCase)))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();

    /// <summary>
    /// SDK Sony: <c>--sdk-version</c> (fix15) từ <see cref="SdkMajorOverride"/> — dạng hex đầy đủ (major/minor BCD như param.json, 16 bit cao).
    /// Truyền dạng hex chứ không phải số thập phân vì script đổi "10" thành 0x0A… thay vì 0x10… (sai với SDK 10 trở lên).
    /// </summary>
    public ulong? SdkVersionOverrideValue =>
        SdkMajorOverride is { } major && Services.SdkVersions.Get(major) is { ExecutableVersion: var version } && (version & 0xFFFF000000000000UL) != 0
            ? version & 0xFFFF000000000000UL
            : null;

    /// <summary>
    /// Do BuildEngine đặt khi lượt này thật sự chạy SDK Sony: bộ công cụ luôn chuẩn hoá param.json với applicationDrmType =
    /// "standard" (không có tuỳ chọn tắt), nên <see cref="ForceStandardDrm"/> không có tác dụng ở chế độ này.
    /// </summary>
    internal bool SonySdkActive { get; set; }

    /// <summary>
    /// Sau khi tạo gói, giải mã và giải nén thử toàn bộ nội dung trong bộ nhớ để đối chiếu (VerifyPackageFull của engine). Kiểm tra
    /// nhanh (cấu trúc, chữ ký CNT, bố cục PlayGo, NAPS, inode) luôn chạy; kiểm tra đầy đủ chậm ngang một lượt đọc hết gói.
    /// </summary>
    public bool FullVerify { get; set; }

    /// <summary>Cách đọc nguồn (thư mục rời / GP5).</summary>
    public SourceMode SourceMode { get; set; } = SourceMode.Auto;

    /// <summary>Tệp dự án GP5 khi SourceMode = Gp5Project.</summary>
    public string? ProjectFilePath { get; set; }

    /// <summary>Số khối PlayGo dự phòng (1..255; SDK Sony 1..800). Nguồn còn playgo-chunk.dat thì lấy số khối/kịch bản từ tệp đó.</summary>
    public int PlayGoChunks { get; set; } = DefaultPlayGoChunks;

    public bool Deterministic { get; set; } = true;

    public bool ComputeSha256 { get; set; }

    /// <summary>Ghi đè SDK major (1..11); null = giữ nguyên metadata gốc.</summary>
    public int? SdkMajorOverride { get; set; }

    /// <summary>Đường dẫn libScePubTools.dll (chỉ dùng khi backend là PublishingTools/Auto trên Windows).</summary>
    public string? PublishingToolsPath { get; set; }

    /// <summary>Ngăn máy ngủ trong lúc tạo gói.</summary>
    public bool PreventSleep { get; set; } = true;

    public BuildRequest Clone() => (BuildRequest)MemberwiseClone();
}

/// <summary>Tệp xuất ra của một lượt tạo gói Update.</summary>
public enum SdkPatchOutput
{
    /// <summary>UPDATE_….pkg (delta, cài đè lên gói base) và ….remastered.pkg (cả game bản mới).</summary>
    Both,

    /// <summary>Chỉ UPDATE_….pkg.</summary>
    UpdateOnly,

    /// <summary>Chỉ ….remastered.pkg — gói game đầy đủ đã kèm update.</summary>
    FullOnly,
}
