using System.Globalization;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Các câu ngắn dùng chung giữa các trang: còn bao lâu, cách đây bao lâu, ghép các mẩu thông tin của một hàng.</summary>
public static class Words
{
    /// <summary>"còn 3 phút", "còn 2 giờ 05 phút", "còn dưới 1 phút"; trống khi chưa biết.</summary>
    public static string Left(TimeSpan? span) => span switch
    {
        null => string.Empty,
        { TotalMinutes: < 1 } => Loc.T("Words.LeftSoon"),
        { TotalHours: < 1 } s => Loc.F("Words.LeftMinutes", (int)Math.Ceiling(s.TotalMinutes)),
        { } s => Loc.F("Words.LeftHours", (int)s.TotalHours, s.Minutes),
    };

    /// <summary>"vừa xong", "12 phút trước", "3 giờ trước", "hôm qua", hoặc ngày.</summary>
    public static string Ago(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var passed = DateTime.Now - local;
        return passed switch
        {
            { TotalMinutes: < 1 } => Loc.T("Words.JustNow"),
            { TotalHours: < 1 } => Loc.F("Words.MinutesAgo", (int)passed.TotalMinutes),
            { TotalHours: < 2 } => Loc.T("Words.HourAgo"),
            { TotalHours: < 12 } => Loc.F("Words.HoursAgo", (int)passed.TotalHours),
            _ when local.Date == DateTime.Today => Loc.T("Words.Today"),
            _ when local.Date == DateTime.Today.AddDays(-1) => Loc.T("Words.Yesterday"),
            _ => Date(local),
        };
    }

    /// <summary>Ngày giờ gọn cho cột trong danh sách: hôm nay thì chỉ giờ, còn lại là ngày và giờ.</summary>
    public static string When(DateTime local) => local.Date == DateTime.Today
        ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
        : DateAndTime(local);

    /// <summary>Cách viết ngày của ngôn ngữ đang chọn: đủ ngày, ngày trong năm nay, tháng của năm khác.</summary>
    private static (string Full, string Day, string Month) DatePatterns => Loc.Current.Language switch
    {
        Loc.English => ("d MMM yyyy", "d MMM", "MMM yyyy"),
        "de" or "ru" => ("dd.MM.yyyy", "dd.MM.", "MM.yyyy"),
        "zh" => ("yyyy/MM/dd", "MM/dd", "yyyy/MM"),
        "ko" => ("yyyy.MM.dd", "MM.dd", "yyyy.MM"),
        _ => ("dd/MM/yyyy", "dd/MM", "MM/yyyy"),
    };

    public static string Date(DateTime local) => local.ToString(DatePatterns.Full, CultureInfo.InvariantCulture);

    public static string DateAndTime(DateTime local, bool seconds = false) =>
        Date(local) + local.ToString(seconds ? " HH:mm:ss" : " HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Ngày thật ngắn cho cột hẹp: năm nay thì ngày và tháng, năm khác thì tháng và năm.</summary>
    public static string ShortDate(DateTime local) =>
        local.ToString(local.Year == DateTime.Today.Year ? DatePatterns.Day : DatePatterns.Month, CultureInfo.InvariantCulture);

    /// <summary>Ghép các mẩu có nội dung bằng dấu phẩy.</summary>
    public static string Join(params string?[] parts) =>
        string.Join(Loc.Current.Language switch { "zh" => "，", "ar" => "، ", _ => ", " }, parts.Where(part => !string.IsNullOrEmpty(part)).Select(part => Loc.Keep(part!)));
}
