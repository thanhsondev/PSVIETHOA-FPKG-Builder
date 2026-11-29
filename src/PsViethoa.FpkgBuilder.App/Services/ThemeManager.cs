using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Một theme của app. Theme gốc (Tối / Sáng) là hai biến thể có sẵn trong Styles/Tokens.axaml; theme tự vẽ (Vice City) là một bảng màu
/// đè lên biến thể gốc <see cref="Variant"/>.
/// </summary>
/// <param name="ExcludesXmas">Bảng màu riêng không đi cùng nền rặng thông / màu xanh thông của Giáng sinh.</param>
public sealed record AppTheme(string Key, ThemeVariant Variant, bool ExcludesXmas, IReadOnlyList<(string Key, string Value)>? Palette = null)
{
    public bool IsDark => Variant == ThemeVariant.Dark;
}

/// <summary>
/// Áp theme theo tên đã lưu (AppSettings.Theme). Bảng màu của theme tự vẽ là MỘT ResourceDictionary gắn vào cuối
/// Application.Resources.MergedDictionaries — được tra trước Tokens.axaml, gắn / gỡ chỉ phát một lần thông báo đổi tài nguyên, và không
/// sửa brush dùng chung (Giáng sinh đổi màu tại chỗ các brush đó và tự nhớ màu gốc).
/// </summary>
public static class ThemeManager
{
    public const string DarkKey = "Dark";
    public const string LightKey = "Light";
    public const string ViceCityKey = "ViceCity";

    /// <summary>Theme gốc của PSVIETHOA — mặc định.</summary>
    public static readonly AppTheme Dark = new(DarkKey, ThemeVariant.Dark, false);

    public static readonly AppTheme Light = new(LightKey, ThemeVariant.Light, false);

    /// <summary>Vice City: đêm Miami tím sẫm, nhấn hồng neon, cam hoàng hôn, xanh biển.</summary>
    public static readonly AppTheme ViceCity = new(ViceCityKey, ThemeVariant.Dark, true,
    [
        ("BgColor", "#120A1F"), ("AccentColor", "#FF4D9D"),
        ("BgBrush", "#120A1F"), ("BgElevatedBrush", "#170D28"), ("HeaderBrush", "#0D0618"),
        ("CardBrush", "#1E1233"), ("CardHoverBrush", "#27183F"), ("MutedBrush", "#2C1B45"), ("MutedHoverBrush", "#372356"),
        ("BorderBrush", "#43295F"), ("BorderStrongBrush", "#5E3A85"), ("DividerBrush", "#2A1A40"),
        ("FgBrush", "#FFF4FB"), ("FgSecondaryBrush", "#E5CFF0"), ("FgMutedBrush", "#B39BC9"), ("FgFaintBrush", "#7E6898"),
        ("AccentBrush", "#FF4D9D"), ("AccentHoverBrush", "#FF6FB1"), ("AccentPressedBrush", "#E0337F"),
        ("AccentSoftBrush", "#3A1530"), ("OnAccentBrush", "#120A1F"),
        ("InfoBrush", "#22D3EE"), ("InfoSoftBrush", "#0E2A33"), ("SuccessBrush", "#34D399"), ("SuccessSoftBrush", "#0F2E26"),
        ("WarningBrush", "#FFA94D"), ("WarningSoftBrush", "#33210F"), ("DangerBrush", "#FF5C7A"), ("DangerSoftBrush", "#3A1220"),
        ("DangerStrongBrush", "#F43F5E"),
        ("InputBrush", "#100820"), ("InputHoverBrush", "#150C28"), ("InputFocusBrush", "#0E071C"),
        ("InputBorderBrush", "#43295F"), ("InputBorderHoverBrush", "#5E3A85"),
        ("LogBgBrush", "#0A0514"), ("LogFgBrush", "#E5CFF0"), ("LogTimeBrush", "#7E6898"),
        ("LogWarningBrush", "#FFA94D"), ("LogErrorBrush", "#FF5C7A"), ("LogSuccessBrush", "#34D399"),
        ("ScrimBrush", "#B3120A1F"),
        ("CardShadow", "0 6 18 0 #55000000"), ("AccentGlow", "0 0 22 0 #66FF4D9D"),
        // Fluent (CheckBox, Slider, ToggleSwitch, ô chọn…) lấy màu nhấn từ đây.
        ("SystemAccentColor", "#FF4D9D"), ("SystemAccentColorDark1", "#E0337F"), ("SystemAccentColorDark2", "#B81F66"),
        ("SystemAccentColorDark3", "#8C1450"), ("SystemAccentColorLight1", "#FF6FB1"), ("SystemAccentColorLight2", "#FF9ACB"),
        ("SystemAccentColorLight3", "#FFC6E2"),
    ]);

    public static IReadOnlyList<AppTheme> All { get; } = [Dark, Light, ViceCity];

    public static AppTheme Current { get; private set; } = Dark;

    /// <summary>Theme vừa đổi (sau khi tài nguyên đã đổi) — cho những gì không đi qua DynamicResource: icon cửa sổ, nền thanh bên.</summary>
    public static event Action<AppTheme>? Changed;

    private static ResourceDictionary? _applied;

    /// <summary>Tên lạ / cũ / trống → theme gốc.</summary>
    public static AppTheme Find(string? key) =>
        All.FirstOrDefault(theme => string.Equals(theme.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Dark;

    public static void Apply(AppTheme theme)
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        var merged = app.Resources.MergedDictionaries;
        if (_applied != null)
        {
            merged.Remove(_applied);
            _applied = null;
        }

        if (theme.Palette is { Count: > 0 } palette)
        {
            _applied = Build(palette);
            merged.Add(_applied);
        }

        app.RequestedThemeVariant = theme.Variant;
        Current = theme;
        Changed?.Invoke(theme);
    }

    private static ResourceDictionary Build(IReadOnlyList<(string Key, string Value)> palette)
    {
        var dictionary = new ResourceDictionary();
        foreach (var (key, value) in palette)
        {
            dictionary[key] = key switch
            {
                _ when key.EndsWith("Brush", StringComparison.Ordinal) => new SolidColorBrush(Color.Parse(value)),
                "CardShadow" or "AccentGlow" => BoxShadows.Parse(value),
                _ => Color.Parse(value),
            };
        }

        return dictionary;
    }
}
