using System.Buffers.Binary;
using PsViethoa.FpkgBuilder.Core.ExFat;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Một mục DLC trong dlc_emu.ini.</summary>
/// <param name="MountPoint">mount_point của khối (ví dụ <c>/app0/dlc00</c>): nơi game tìm dữ liệu riêng của DLC, null khi không ghi.</param>
/// <param name="Section">Tên khối trong ini: PSAC (nội dung thêm), PSAL (chỉ là quyền), PSCONS… (vật phẩm dùng một lần, không đóng thành gói được).</param>
/// <param name="EntitlementKey">entitlement_key của khối, 32 chữ số hex; null khi không ghi.</param>
/// <param name="Index">Khối hợp lệ thứ mấy của tệp, đếm từ 0 và đếm mọi loại khối: bộ giả lập suy khoá mặc định từ số này.</param>
/// <param name="DefaultMountPoint">Chỗ bộ giả lập gắn DLC khi khối không ghi mount_point: <c>/app0/addcontN</c>.</param>
/// <param name="Name">Tên DLC ghi ở dòng chú thích ngay trên khối ("# Overcooked! All You Can Eat - Swedish Chef"); null khi không có.</param>
public sealed record DlcEmuEntry(string ContentId, string DownloadStatus, string? MountPoint = null, string Section = "PSAC", string? EntitlementKey = null, int Index = 0, string? DefaultMountPoint = null, string? Name = null)
{
    private const int DefaultKeyBase = 1024;

    /// <summary>Khối đóng thành gói DLC được: nội dung thêm, quyền, hoặc ini cũ không ghi tên khối.</summary>
    public bool IsAdditionalContent => Section.Length == 0 || Section.Equals("PSAC", StringComparison.OrdinalIgnoreCase) || IsLicenseOnly;

    /// <summary>
    /// [PSAL]: chỉ là quyền, không bao giờ có dữ liệu. Gói đúng loại của nó là một CNT trần mà trình cài của PS5 từ chối, nên nó cũng được đóng thành gói DLC rỗng; game
    /// tìm DLC theo nhãn.
    /// </summary>
    public bool IsLicenseOnly => Section.Equals("PSAL", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Khoá quyền 16 byte mà game nhận được. Khối không ghi thì là đúng giá trị bộ giả lập trả về (số thứ tự + 1024, little-endian): bản dump đã chạy được với nó, còn
    /// khoá toàn số 0 thì chưa game nào từng thấy.
    /// </summary>
    public byte[] Key
    {
        get
        {
            if (EntitlementKey is { Length: 32 } hex && hex.All(char.IsAsciiHexDigit))
            {
                return Convert.FromHexString(hex);
            }

            var key = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(key, Index + DefaultKeyBase);
            return key;
        }
    }

    /// <summary>ini nói rõ DLC này có dữ liệu ở một thư mục riêng (khác gốc game), nên không thấy thư mục đó là điều đáng báo.</summary>
    public bool ExpectsData => !NoExtraData && !IsLicenseOnly && DlcEmuInspector.RelativeMountPoint(MountPoint) != null;

    /// <summary>
    /// Content ID của gói DLC đi với game có Content ID <paramref name="game"/>. PS5 chỉ đưa cho game những DLC mang cùng mã dịch vụ (19 ký tự đầu), trong khi ini hay chép lại
    /// mã của bản phát hành vùng khác; nhãn (16 ký tự cuối) là thứ game hỏi tới nên giữ nguyên.
    /// </summary>
    public string ContentIdFor(string? game) =>
        ContentIdHelper.TitleIdOf(ContentId) != null && ContentIdHelper.TitleIdOf(game?.Trim() ?? string.Empty) != null && ContentId.Length == 36
            ? string.Concat(game!.Trim().AsSpan(0, 19), ContentId.AsSpan(19))
            : ContentId;

    /// <summary>
    /// Thư mục dữ liệu riêng theo ini, tính từ gốc game: mount_point <c>/app0/dlc00</c> → <c>dlc00</c>, không ghi thì là chỗ mặc định của bộ giả lập. Null khi DLC không có dữ liệu
    /// hoặc dữ liệu của nó chính là gốc game. Thư mục có thật hay không: <see cref="DlcEmuInspector.MatchData(IReadOnlyList{DlcEmuEntry}, string)"/>.
    /// </summary>
    public string? DataPath => NoExtraData || IsLicenseOnly ? null : DlcEmuInspector.RelativeMountPoint(MountPoint ?? DefaultMountPoint);

    /// <summary>DLC chỉ cần quyền sở hữu, không có dữ liệu kèm theo — tạo được gói DLC rỗng để cài.</summary>
    public bool NoExtraData => string.Equals(DownloadStatus, "NO_EXTRA_DATA", StringComparison.OrdinalIgnoreCase);

    /// <summary>Phần đuôi của Content ID (nhãn ngắn để đặt tên gói).</summary>
    public string Label => ContentId.Length > 20 ? ContentId[20..] : ContentId;
}

/// <summary>
/// Đọc <c>dlc_emu.ini</c> của một game (mỗi game một danh sách riêng). Định dạng của drakmor/dlc_emu: nhiều khối
/// <c>[PSAC]</c>, mỗi khối có <c>content_id</c> và <c>download_status</c>.
/// </summary>
public static class DlcEmuIni
{
    private const long MaxBytes = 64 * 1024;

    /// <summary>Đọc từ thư mục nguồn, ảnh (.exfat, .ffpfsc, .ffpkg) hoặc chính tệp ini; trả về danh sách rỗng khi không có tệp.</summary>
    public static IReadOnlyList<DlcEmuEntry> Read(string sourcePath, CancellationToken cancellationToken)
    {
        try
        {
            if (SourceLocator.Detect(sourcePath) is SourceKind.ExFatImage or SourceKind.UfsImage)
            {
                using var tree = GameTree.Open(sourcePath);
                return tree == null ? Array.Empty<DlcEmuEntry>() : Read(tree);
            }

            var path = File.Exists(sourcePath) && sourcePath.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                ? sourcePath
                : Path.Combine(sourcePath, DlcEmuInspector.ConfigName);
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : Array.Empty<DlcEmuEntry>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Array.Empty<DlcEmuEntry>();
        }
    }

    internal static IReadOnlyList<DlcEmuEntry> Read(GameTree tree) =>
        tree.Read(DlcEmuInspector.ConfigName, MaxBytes) is { } text ? Parse(new StreamReader(new MemoryStream(text)).ReadToEnd()) : Array.Empty<DlcEmuEntry>();

    /// <summary>
    /// Phân tích nội dung ini (bỏ qua khối thiếu content_id, bỏ trùng lặp, giữ nguyên thứ tự). Số thứ tự và chỗ gắn mặc định được đếm như bộ giả lập đếm: mọi khối hợp lệ, kể
    /// cả khối chỉ có nhãn và không thành gói.
    /// </summary>
    public static IReadOnlyList<DlcEmuEntry> Parse(string text)
    {
        var entries = new List<DlcEmuEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0, mounts = 0;
        Blocks(text, (section, title, values) =>
        {
            string? Value(string key) => values.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

            var contentId = Value("content_id");
            var name = Value("label") ?? Value("entitlement_label") ?? contentId ?? Value("service_label");
            if (name == null || !seen.Add(contentId ?? name))
            {
                return;
            }

            string? automatic = null;
            if (Value("mount_point") == null && (section.Length == 0 || section.Equals("PSAC", StringComparison.OrdinalIgnoreCase)))
            {
                automatic = "/app0/addcont" + mounts++.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (contentId != null)
            {
                entries.Add(new DlcEmuEntry(contentId, Value("download_status") ?? string.Empty, Value("mount_point"), section, Value("entitlement_key"), index, automatic, title));
            }

            index++;
        });
        return entries;
    }

    /// <summary>Đọc từng khối của ini: tên khối (rỗng = các khoá đứng trước khối đầu tiên), tên ghi ở dòng chú thích, và các khoá.</summary>
    private static void Blocks(string text, Action<string, string?, IReadOnlyDictionary<string, string>> visit)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = string.Empty;
        string? title = null, comment = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] is ';' or '#')
            {
                comment = NameIn(line) ?? comment;
                continue;
            }

            if (line[0] == '[')
            {
                visit(section, title, values);
                values.Clear();
                section = line.Trim('[', ']', ' ');
                (title, comment) = (comment, null);
                continue;
            }

            if (values.Count == 0)
            {
                // Chú thích nằm ngay dưới tên khối cũng là của khối đó; nằm sau các khoá thì là của khối kế tiếp.
                title ??= comment;
            }

            comment = null;
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }

        visit(section, title, values);
    }

    /// <summary>
    /// Những mục mà chỉ bộ giả lập cấp được cho game (vật phẩm, gói đăng ký, quyền bán kèm: [PSCONS], [PSVC], [PSSUBS]…), theo tên hoặc nhãn: bình thường game hỏi máy chủ của Sony
    /// về chúng, nên không có gói nào thay được.
    /// </summary>
    internal static IReadOnlyList<string> EmulatorOnly(GameTree tree) =>
        tree.Read(DlcEmuInspector.ConfigName, MaxBytes) is { } text ? EmulatorOnly(new StreamReader(new MemoryStream(text)).ReadToEnd()) : [];

    internal static IReadOnlyList<string> EmulatorOnly(string text)
    {
        var found = new List<string>();
        Blocks(text, (section, title, values) =>
        {
            var name = title ?? values.GetValueOrDefault("label") ?? values.GetValueOrDefault("entitlement_label") ?? values.GetValueOrDefault("content_id") ?? values.GetValueOrDefault("service_label");
            if (section.Length > 0 && !new DlcEmuEntry(string.Empty, string.Empty, Section: section).IsAdditionalContent && !string.IsNullOrEmpty(name))
            {
                found.Add(name);
            }
        });
        return found;
    }

    /// <summary>Những dòng chú thích không phải tên DLC: ghi công, địa chỉ web, khoá hay khối bị tắt.</summary>
    private static readonly string[] NotNames = ["http", "www.", ".com", ".net", "credit", "dlc_emu", "dlc-emu", "generated", "created by", "made by"];

    private static string? NameIn(string line)
    {
        var text = line.TrimStart('#', ';', ' ', '\t').Trim();
        return text.Length is > 2 and <= 120 && text[0] != '[' && !text.Contains('=') && text.Any(char.IsLetter) && !NotNames.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)) ? text : null;
    }
}
