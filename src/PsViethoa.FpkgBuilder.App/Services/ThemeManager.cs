using Avalonia;
using Avalonia.Styling;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Một lựa chọn màu của app: tối, sáng hoặc theo hệ điều hành; màu nằm trong Styles/Ios/IosTokens.axaml và Styles/Tokens.axaml.</summary>
public sealed record AppTheme(string Key, ThemeVariant Variant);

/// <summary>Áp màu theo tên đã lưu (AppSettings.Theme).</summary>
public static class ThemeManager
{
    public const string DarkKey = "Dark";
    public const string LightKey = "Light";
    public const string SystemKey = "System";

    /// <summary>Mặc định.</summary>
    public static readonly AppTheme Dark = new(DarkKey, ThemeVariant.Dark);

    public static readonly AppTheme Light = new(LightKey, ThemeVariant.Light);

    /// <summary>Sáng hay tối theo hệ điều hành.</summary>
    public static readonly AppTheme System = new(SystemKey, ThemeVariant.Default);

    public static IReadOnlyList<AppTheme> All { get; } = [System, Light, Dark];

    /// <summary>Tên lạ, tên của giao diện đã bỏ (ViceCity, Xmas) hoặc trống → tối.</summary>
    public static AppTheme Find(string? key) =>
        All.FirstOrDefault(theme => string.Equals(theme.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Dark;

    public static void Apply(AppTheme theme)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = theme.Variant;
        }
    }
}
