using System.Globalization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Dung lượng, tốc độ, thời gian và phần trăm, viết theo lối của ngôn ngữ đang dùng ("1.4 GB", "1,4 GB", "1,4 Go", "1,4 ГБ").</summary>
public static class Formatters
{
    private static readonly string[] Latin = ["B", "KB", "MB", "GB", "TB"];
    private static readonly string[] French = ["o", "Ko", "Mo", "Go", "To"];
    private static readonly string[] Russian = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
    private static readonly string[] Arabic = ["بايت", "ك.ب", "م.ب", "غ.ب", "ت.ب"];

    private static string Language => Localization.Loc.Current.Language;

    private static string[] Units => Language switch { "fr" => French, "ru" => Russian, "ar" => Arabic, _ => Latin };

    public static string Size(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        double value = bytes;
        var unit = 0;
        var units = Units;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{Count(bytes)} {units[0]}"
            : $"{value.ToString(value >= 100 ? "0" : "0.#", Localization.Loc.Numbers)} {units[unit]}";
    }

    /// <summary>"18,4 / 204 GB": đã xong trên tổng số, cùng đơn vị của tổng.</summary>
    public static string Pair(long done, long total)
    {
        var text = Size(total);
        var cut = text.LastIndexOf(' ');
        var unit = Array.IndexOf(Units, text[(cut + 1)..]);
        return unit <= 0
            ? Count(done) + " / " + text
            : (Math.Clamp(done, 0, total) / Math.Pow(1024, unit)).ToString("0.0", Localization.Loc.Numbers) + " / " + text;
    }

    public static string SizeWithBytes(long bytes) =>
        $"{Size(bytes)} ({Count(bytes)} byte)";

    public static string Count(long value) => value.ToString("N0", Localization.Loc.Numbers);

    /// <summary>"34%", hay "34 %" (dấu cách không ngắt dòng) ở những tiếng viết như vậy.</summary>
    public static string Percent(double value) => value.ToString("0", CultureInfo.InvariantCulture) + (Language is "ru" or "fr" or "de" or "es" ? "\u00A0%" : "%");

    /// <summary>Đồng hồ mm:ss hoặc h:mm:ss.</summary>
    public static string Clock(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    /// <summary>Thời lượng dễ đọc: "2 giờ 05 phút", "3 phút 20 giây", "45 giây".</summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        if (span.TotalHours >= 1)
        {
            return Localization.Loc.F("Duration.HoursMinutes", (int)span.TotalHours, span.Minutes);
        }

        if (span.TotalMinutes >= 1)
        {
            return Localization.Loc.F("Duration.MinutesSeconds", span.Minutes, span.Seconds);
        }

        return Localization.Loc.F("Duration.Seconds", Math.Max(1, (int)Math.Ceiling(span.TotalSeconds)));
    }

    public static string Rate(double bytesPerSecond) =>
        bytesPerSecond <= 0 ? "—" : Size((long)bytesPerSecond) + (Language switch { "ru" => "/с", "ar" => "/ث", _ => "/s" });
}
