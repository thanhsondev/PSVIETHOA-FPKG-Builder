using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4.Native;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps4;

/// <summary>
/// Ảnh của nguồn mà trình đóng gói PS4 từ chối: icon tự làm lưu ở chế độ RGBA, sai cỡ, JPEG đổi đuôi thành .png, tệp hỏng. Một ảnh như vậy trước đây làm dừng cả lượt
/// đóng gói; giờ bản đúng chuẩn được ghi vào thư mục tác vụ và dùng thay. Ảnh đã đúng thì không đụng tới, nguồn không bao giờ bị sửa.
/// </summary>
internal static partial class Ps4Pictures
{
    [GeneratedRegex(@"^sce_sys/(?:(?<icon>icon0(?:_[0-9]{2})?)|pic0|pic1(?:_[0-9]{2})?)\.png$", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    /// <param name="paths">Đường dẫn trong gói → tệp nguồn; mục nào phải thay thì trỏ sang bản đã chuyển.</param>
    /// <param name="needsIcon">Gói này bắt buộc có icon0.png (game gốc, DLC): hỏng hẳn thì thay bằng ảnh trơn, còn ảnh khác thì bỏ.</param>
    public static void Repair(IDictionary<string, string> paths, string stage, bool needsIcon, Action<string, string> log)
    {
        foreach (var target in paths.Keys.Where(path => Pattern().IsMatch(path)).ToList())
        {
            var source = paths[target];
            var (width, height) = Pattern().Match(target).Groups["icon"].Success ? (512, 512) : (1920, 1080);
            if (IsAccepted(source, width) && PictureRepair.CanRead(source))
            {
                continue;
            }

            var copy = Path.Combine(stage, Path.GetFileName(target));
            if (PictureRepair.CanRead(source))
            {
                PictureRepair.Convert(source, copy, alpha: false, (width, height));
                paths[target] = copy;
                log(Loc.F("Ps4.Project.PictureConverted", target, $"{width}x{height}"), Ps4LogLevel.Warn);
            }
            else if (needsIcon && target.Equals("sce_sys/icon0.png", StringComparison.OrdinalIgnoreCase))
            {
                PictureRepair.WritePlain(copy);
                paths[target] = copy;
                log(Loc.F("Sdk.PngPlain", target), Ps4LogLevel.Warn);
            }
            else
            {
                paths.Remove(target);
                log(Loc.F("Ps4.Project.PictureDropped", target), Ps4LogLevel.Warn);
            }
        }
    }

    /// <summary>Đúng những gì Publishing Tools đòi ở phần đầu tệp: PNG, 24 bit, đúng cỡ.</summary>
    private static bool IsAccepted(string path, int width)
    {
        var head = new byte[33];
        using (var stream = File.OpenRead(path))
        {
            head = head[..stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)];
        }

        try
        {
            Ps4SourceCheck.Picture(width == 512 ? 0x1200u : 0x1220u, Path.GetFileName(path), head);
            return true;
        }
        catch (Ps4RejectedException)
        {
            return false;
        }
    }
}
