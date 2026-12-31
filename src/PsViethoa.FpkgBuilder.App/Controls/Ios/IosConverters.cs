using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Bộ đổi giá trị dùng trong các khuôn của giao diện mới.</summary>
public static class IosConverters
{
    /// <summary>Độ đậm 550 của bản mẫu (thanh chọn, nút nhỏ, viên trạng thái): giữa Medium và SemiBold. Inter không có thì tự lấy SemiBold.</summary>
    public static readonly FontWeight Strong = (FontWeight)550;

    /// <summary>Cũng 550 nhưng ở cỡ 14: trình duyệt tô đậm hơn hẳn, và bản mẫu được duyệt với hình đó. Xem SystemFont.Wanted.</summary>
    public static readonly FontWeight Strong14 = (FontWeight)560;

    /// <summary>IsChecked có ba trạng thái; chỉ true mới là bật.</summary>
    public static readonly IValueConverter IsTrue = new FuncValueConverter<bool?, bool>(value => value == true);

    /// <summary>Phím tắt viết theo hệ điều hành đang chạy (⌘C, Ctrl+C).</summary>
    public static readonly IValueConverter Gesture = new FuncValueConverter<KeyGesture?, string?>(value => value?.ToString("p", CultureInfo.CurrentCulture));
}
