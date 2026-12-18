using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace PsViethoa.FpkgBuilder.Core.Localization;

public sealed record LanguageOption(string Code, string Name);

/// <summary>
/// Bảng chuỗi đa ngôn ngữ (vi/en) nạp từ tài nguyên nhúng Localization/*.json.
/// Đổi ngôn ngữ lúc chạy: các binding tới chỉ mục this[key] được cập nhật qua PropertyChanged("Item[]").
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public const string Vietnamese = "vi";
    public const string English = "en";
    public const string German = "de";

    /// <summary>
    /// Built-in languages plus external language packs: any <c>lang/&lt;code&gt;.json</c> next to the app, in the folder from
    /// <c>PSVIETHOA_LANG_DIR</c> or in <see cref="UserLanguageDirectory"/>. External files add to / override the built-in
    /// strings; missing keys fall back to English.
    /// </summary>
    public static IReadOnlyList<LanguageOption> Languages => _languages ??= DiscoverLanguages();

    private static IReadOnlyList<LanguageOption>? _languages;

    private static string? _userLanguageDirectory;

    /// <summary>Set by the app (data folder/lang) so users can drop language packs without write access to the app folder.</summary>
    public static string? UserLanguageDirectory
    {
        get => _userLanguageDirectory;
        set
        {
            _userLanguageDirectory = value;
            _languages = null;
        }
    }

    public static Loc Current { get; } = new();

    private static readonly Dictionary<string, string> Fallback = LoadTable(English);

    private Dictionary<string, string> _table;

    private Loc()
    {
        Language = Vietnamese;
        _table = LoadTable(Vietnamese);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? LanguageChanged;

    public string Language { get; private set; }

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (_table.TryGetValue(key, out var value))
        {
            return value;
        }

        return Fallback.TryGetValue(key, out var fallback) ? fallback : key;
    }

    /// <summary>Chuỗi theo khoá.</summary>
    public static string T(string key) => Current.Get(key);

    /// <summary>Chuỗi theo khoá, có định dạng tham số.</summary>
    public static string F(string key, params object?[] args)
    {
        var format = Current.Get(key);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    /// <summary>Known (built-in or external) language → its code ("en-US" → "en"); anything else → Vietnamese, as before.</summary>
    public static string Normalize(string? code)
    {
        var trimmed = code?.Trim().ToLowerInvariant() ?? string.Empty;
        var two = trimmed.Length >= 2 ? trimmed[..2] : trimmed;
        return Languages.Any(language => language.Code == two) ? two : Vietnamese;
    }

    public static string DetectSystemLanguage()
    {
        var two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        if (two is "iv" or "")
        {
            // InvariantCulture (e.g. DOTNET_SYSTEM_GLOBALIZATION_INVARIANT): fall back to LC_ALL / LC_MESSAGES / LANG.
            // Empty variables (LC_ALL=) count as unset; "C" / "POSIX" give no language.
            var env = new[] { "LC_ALL", "LC_MESSAGES", "LANG" }
                .Select(Environment.GetEnvironmentVariable)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
            two = env.Length >= 2 && char.IsLetter(env[0]) && char.IsLetter(env[1]) ? env[..2].ToLowerInvariant() : string.Empty;
        }

        return Languages.Any(language => language.Code == two) ? two : English;
    }

    private static IEnumerable<string> LanguageDirectories()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "lang");
        if (Environment.GetEnvironmentVariable("PSVIETHOA_LANG_DIR") is { Length: > 0 } custom)
        {
            yield return custom;
        }

        if (UserLanguageDirectory is { Length: > 0 } user)
        {
            yield return user;
        }
    }

    private static List<LanguageOption> DiscoverLanguages()
    {
        var list = new List<LanguageOption> { new(Vietnamese, "Tiếng Việt"), new(English, "English"), new(German, "Deutsch") };
        foreach (var directory in LanguageDirectories())
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
                {
                    var code = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                    if (code.Length is < 2 or > 5 || list.Any(language => language.Code == code))
                    {
                        continue;
                    }

                    var table = ReadJson(File.OpenRead(file));
                    list.Add(new LanguageOption(code, table.TryGetValue("Lang." + code, out var name) && name.Length > 0 ? name : code));
                }
            }
            catch (Exception)
            {
                // A broken language pack must never stop the app from starting.
            }
        }

        return list;
    }

    public void SetLanguage(string? code)
    {
        var normalized = Normalize(code);
        if (normalized == Language)
        {
            return;
        }

        _table = LoadTable(normalized);
        Language = normalized;

        // Binding tới chỉ mục this[key]: WPF lắng nghe "Item[]", Avalonia lắng nghe "Item" hoặc tên rỗng/null
        // (= mọi thuộc tính đổi). Phát đủ các dạng để mọi binding {l:T} cập nhật ngay.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static Dictionary<string, string> LoadTable(string code)
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var stream = typeof(Loc).Assembly.GetManifestResourceStream($"PsViethoa.FpkgBuilder.Core.Localization.{code}.json");
            if (stream != null)
            {
                table = ReadJson(stream);
            }
        }
        catch (Exception)
        {
            // Thiếu bảng chuỗi thì hiển thị khoá — không được làm ứng dụng sập.
        }

        // External language packs add to / override the built-in strings (later folders win).
        foreach (var directory in LanguageDirectories())
        {
            try
            {
                var file = Path.Combine(directory, code + ".json");
                if (File.Exists(file))
                {
                    foreach (var (key, value) in ReadJson(File.OpenRead(file)))
                    {
                        table[key] = value;
                    }
                }
            }
            catch (Exception)
            {
                // Ignore a broken language pack.
            }
        }

        return table;
    }

    private static Dictionary<string, string> ReadJson(Stream stream)
    {
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        using (stream)
        {
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    table[property.Name] = property.Value.GetString() ?? string.Empty;
                }
            }
        }

        return table;
    }
}
