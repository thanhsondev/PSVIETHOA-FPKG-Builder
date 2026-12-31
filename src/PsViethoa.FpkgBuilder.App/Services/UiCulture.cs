using System.Globalization;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Cho luồng giao diện biết ngôn ngữ của ỨNG DỤNG. Chữ Hán và Hangul không có trong phông chính nên Avalonia hỏi hệ điều hành phông thay thế theo CurrentUICulture; để nguyên ngôn ngữ của
/// máy thì Windows và Linux có thể chọn phông Nhật cho chữ giản thể, khác nét. Cách ghi số và ngày (CurrentCulture) giữ nguyên.
/// </summary>
public static class UiCulture
{
    public static void Follow()
    {
        Apply();
        Loc.Current.LanguageChanged += (_, _) => Apply();
    }

    private static void Apply()
    {
        // "zh-CN" chứ không phải "zh": fontconfig trên Linux chỉ biết mã có vùng.
        var code = Loc.Current.Language == "zh" ? "zh-CN" : Loc.Current.Language;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(code);
        }
        catch (CultureNotFoundException ex)
        {
            DebugLog.Write("UiCulture: " + ex.Message);
        }
    }
}
