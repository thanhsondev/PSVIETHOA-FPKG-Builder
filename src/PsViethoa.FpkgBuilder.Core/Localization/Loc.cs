using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace PsViethoa.FpkgBuilder.Core.Localization;

/// <param name="Name">Tên ngôn ngữ viết bằng chính ngôn ngữ đó.</param>
/// <param name="IsMain">Tiếng Anh (mặc định) và tiếng Việt: đứng đầu danh sách, là hai bản gốc của mọi chuỗi.</param>
public sealed record LanguageOption(string Code, string Name, bool IsMain = false);

/// <summary>
/// Bảng chuỗi đa ngôn ngữ nạp từ tài nguyên nhúng Localization/*.json. Tiếng Việt và tiếng Anh là bản gốc; khoá thiếu ở ngôn ngữ khác thì hiện tiếng Anh.
/// Đổi ngôn ngữ lúc chạy: các binding tới chỉ mục this[key] được cập nhật qua PropertyChanged("Item[]").
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public const string Vietnamese = "vi";
    public const string English = "en";

    public static IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new(English, "English", IsMain: true),
        new(Vietnamese, "Tiếng Việt", IsMain: true),
        new("zh", "简体中文"),
        new("ko", "한국어"),
        new("ru", "Русский"),
        new("fr", "Français"),
        new("de", "Deutsch"),
        new("it", "Italiano"),
        new("es", "Español"),
        new("ar", "العربية"),
    ];

    public static Loc Current { get; } = new();

    /// <summary>Tiếng Anh thay cho khoá thiếu; bảng nào đủ khoá thì không bao giờ phải đọc tới.</summary>
    private static readonly Lazy<Dictionary<string, string>> Fallback = new(() => LoadTable(English));

    /// <summary>Null = chưa ai cần tới: ứng dụng đặt ngôn ngữ ngay khi mở, nên người không dùng tiếng Việt khỏi phải đọc bảng tiếng Việt.</summary>
    private Dictionary<string, string>? _table;

    private Loc() => Language = Vietnamese;

    private Dictionary<string, string> Table => _table ??= LoadTable(Language);

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public string Language { get; private set; }

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (Table.TryGetValue(key, out var value))
        {
            return value;
        }

        return Fallback.Value.TryGetValue(key, out var fallback) ? fallback : key;
    }

    /// <summary>Ngôn ngữ đang dùng đọc từ phải sang trái: cả bố cục lật theo.</summary>
    public bool IsRightToLeft => Language == "ar";

    /// <summary>
    /// Ứng dụng đồ hoạ bật lên: tên tệp, đường dẫn, mã chèn vào câu Ả Rập được kẹp giữa hai dấu hướng đọc (<see cref="Keep"/>). CLI để tắt, vì người dùng chép đường dẫn thẳng từ cửa sổ dòng lệnh.
    /// </summary>
    public static bool MarksDirection { get; set; }

    /// <summary>U+200E và U+200F: không nhìn thấy, chỉ báo cho bộ dàn chữ rằng chỗ này đi từ trái sang phải, hay từ phải sang trái.</summary>
    private const char LeftToRightMark = '\u200e', RightToLeftMark = '\u200f';

    /// <summary>
    /// Mẩu không phải chữ Ả Rập nằm giữa câu Ả Rập: ký hiệu ở đầu hay cuối mẩu nhảy sang đầu kia ("/data/x" thành "data/x/", "3.5.0-test1" thành "test1-3.5.0"), và con số đứng sau
    /// nó bị kéo rời khỏi đơn vị ("PS5، 9 م.ب"). Dấu hướng đọc ở hai đầu giữ nó nguyên vẹn. Có ký tự làm đúng việc này (U+2066-2069) nhưng phông của macOS không có, chúng hiện thành ô vuông.
    /// </summary>
    public static string Keep(string text)
    {
        if (!MarksDirection || !Current.IsRightToLeft || !IsForeign(text))
        {
            return text;
        }

        var opensWell = char.IsLetter(text[0]) || (char.IsDigit(text[0]) && !text.Any(char.IsLetter));
        var whole = opensWell && (char.IsLetterOrDigit(text[^1]) || text[^1] is '%' or '°') ? text : LeftToRightMark + text + LeftToRightMark;
        return text.Any(char.IsLetter) ? RightToLeftMark + whole + RightToLeftMark : whole;
    }

    /// <summary>Có chữ hoặc số, và không có chữ Ả Rập nào: tên tệp, tên game, đường dẫn, mã, số đo.</summary>
    public static bool IsForeign(string? text)
    {
        var found = false;
        foreach (var letter in text ?? string.Empty)
        {
            if (letter is >= '\u0600' and <= '\u08ff' or >= '\ufb50' and <= '\ufdff' or >= '\ufe70' and <= '\ufefc')
            {
                return false;
            }

            found |= char.IsLetterOrDigit(letter);
        }

        return found;
    }

    /// <summary>Bỏ các dấu hướng đọc: dùng cho mọi thứ được chép ra ngoài hay ghi vào tệp.</summary>
    public static string Plain(string text) => text.Contains(LeftToRightMark) || text.Contains(RightToLeftMark) ? text.Replace("\u200e", string.Empty).Replace("\u200f", string.Empty) : text;

    /// <summary>Chuỗi theo khoá.</summary>
    public static string T(string key) => Current.Get(key);

    private static readonly Dictionary<string, NumberFormatInfo> NumberForms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ru"] = Form(",", "\u00A0"),
        ["fr"] = Form(",", "\u202F"),
        ["de"] = Form(",", "."),
        ["it"] = Form(",", "."),
        ["es"] = Form(",", "."),
    };

    /// <summary>
    /// Dấu thập phân và dấu ngăn hàng nghìn của ngôn ngữ đang dùng. Bảng riêng chứ không lấy từ hệ điều hành: mỗi hệ mỗi khác, và Linux có thể không có dữ liệu vùng. Tiếng Việt giữ dấu chấm ("18.7 GB") như giao diện từ trước tới nay.
    /// </summary>
    public static NumberFormatInfo Numbers => NumberForms.GetValueOrDefault(Current.Language, NumberFormatInfo.InvariantInfo);

    private static NumberFormatInfo Form(string point, string group)
    {
        var form = (NumberFormatInfo)NumberFormatInfo.InvariantInfo.Clone();
        (form.NumberDecimalSeparator, form.NumberGroupSeparator) = (point, group);
        return NumberFormatInfo.ReadOnly(form);
    }

    /// <summary>Chuỗi theo khoá, có định dạng tham số.</summary>
    public static string F(string key, params object?[] args)
    {
        var format = Current.Get(key);
        try
        {
            if (MarksDirection && Current.IsRightToLeft)
            {
                args = Array.ConvertAll(args, value => value is string text ? Keep(text) : value);
            }

            return string.Format(Numbers, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    /// <summary>"1 game", "5 games": khoá đếm có thêm dạng số ít ở <c>khoá.One</c>.</summary>
    public static string Count(string key, long count) => count == 1 ? T(key + ".One") : F(key, count);

    /// <summary>"vi", "vi-VN", "de_AT"… → mã trong <see cref="Languages"/>. Mã lạ / trống → tiếng Anh (mặc định từ 3.4.0).</summary>
    public static string Normalize(string? code)
    {
        var language = code?.Split('-', '_', '.')[0].Trim();
        return Languages.FirstOrDefault(l => string.Equals(l.Code, language, StringComparison.OrdinalIgnoreCase))?.Code ?? English;
    }

    /// <summary>
    /// Chuyển mặc định tiếng Việt cũ sang tiếng Anh, chạy một lần (AppSettings.LanguageRevision). Trước 3.4.0 settings.json ghi "vi" cho mọi
    /// người kể cả khi chưa từng chọn, nên không phân biệt được với lựa chọn thật: máy dùng tiếng Việt hoặc đặt vùng Việt Nam thì giữ
    /// tiếng Việt, còn lại chuyển sang tiếng Anh.
    /// </summary>
    public static string MigrateOldDefault(string? stored, string uiLanguage, string region) =>
        Normalize(stored) == Vietnamese
        && !uiLanguage.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(region, "VN", StringComparison.OrdinalIgnoreCase)
            ? English
            : Normalize(stored);

    /// <summary>Mã vùng của hệ điều hành ("VN", "US"…); rỗng nếu không xác định được.</summary>
    public static string SystemRegion()
    {
        try
        {
            return RegionInfo.CurrentRegion.TwoLetterISORegionName;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public static string DetectSystemLanguage() => Normalize(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    public void SetLanguage(string? code)
    {
        var normalized = Normalize(code);
        if (normalized == Language)
        {
            return;
        }

        _table = normalized == English ? Fallback.Value : LoadTable(normalized);
        Language = normalized;

        // Binding tới chỉ mục this[key]: WPF lắng nghe "Item[]", Avalonia lắng nghe "Item" hoặc tên rỗng/null
        // (= mọi thuộc tính đổi). Phát đủ các dạng để mọi binding {l:T} cập nhật ngay.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Các bảng nhúng của một ngôn ngữ: "vi.json" và mọi bảng theo mảng "vi-&lt;mảng&gt;.json" (vi-ps5.json…). Tách tệp để nhiều người sửa cùng lúc không
    /// giẫm lên nhau; khoá phải khác nhau giữa các tệp (CrossPlatformTests kiểm tra).
    /// </summary>
    public static IReadOnlyList<string> TableResources(string code)
    {
        var prefix = "PsViethoa.FpkgBuilder.Core.Localization." + code;
        return typeof(Loc).Assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".json", StringComparison.Ordinal)
                           && (name.StartsWith(prefix + ".", StringComparison.Ordinal) || name.StartsWith(prefix + "-", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static Dictionary<string, string> LoadTable(string code)
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in TableResources(code))
        {
            try
            {
                using var stream = typeof(Loc).Assembly.GetManifestResourceStream(resource)!;
                using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        table[property.Name] = property.Value.GetString() ?? string.Empty;
                    }
                }
            }
            catch (Exception)
            {
                // Thiếu hoặc hỏng một bảng chuỗi thì hiển thị khoá — không được làm ứng dụng sập.
            }
        }

        return table;
    }
}
