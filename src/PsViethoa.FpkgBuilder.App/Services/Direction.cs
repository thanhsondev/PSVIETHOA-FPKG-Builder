using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Hướng đọc của giao diện (tài nguyên UiDirection). Tiếng Ả Rập đọc từ phải sang trái nên cả trang lật theo; thanh trên cùng giữ nguyên vì ba nút của cửa sổ macOS luôn ở bên trái. Hình, mã QR và
/// mặt số không được lật: chúng tự bỏ qua hướng đọc (BypassFlowDirectionPolicies). Biểu tượng cũng không lật, trừ mũi tên chỉ hướng đi (PathIcon.turn).
/// <para>
/// Chữ không có chữ Ả Rập nào (tên tệp, tên game, đường dẫn, mã, số đo) vẫn viết từ trái sang, chỉ canh theo lề phải: lớp "ltr" được gắn theo nội dung (<see cref="Mark"/>), không phải khai báo ở từng trang.
/// Mẩu như thế nằm giữa một câu thì <see cref="Loc.Keep"/> lo. Vì hướng của từng dòng chữ có thể khác hướng của trang, chữ canh theo UiStart / UiEnd chứ không theo Start / End.
/// </para>
/// </summary>
public static class Direction
{
    /// <summary>Chữ Ả Rập nối liền nhau: khoảng cách chữ âm hay dương đều làm đứt nét.</summary>
    private static readonly string[] Tracks =
    [
        "IosTrackBody14", "IosTrackStrong14", "IosTrackHead16", "IosTrackHead20", "IosTrackName20", "IosTrackName24", "IosTrackName26", "IosTrackTitle30", "IosTrackBig36", "IosTrackBig40", "IosTrackBig58",
    ];

    /// <summary>Khoảng cách của phông đang dùng: phông hệ thống trên macOS đã đổi chúng từ trước, nên phải trả lại đúng số đó chứ không phải số trong tệp giao diện.</summary>
    private static readonly Dictionary<string, object> Usual = [];

    /// <summary>Gọi sau <see cref="Controls.Ios.SystemFont.Apply"/>.</summary>
    public static void Follow()
    {
        if (Application.Current is { } app)
        {
            foreach (var track in Tracks)
            {
                if (app.TryGetResource(track, null, out var value) && value != null)
                {
                    Usual[track] = value;
                }
            }
        }

        Loc.MarksDirection = true;
        TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>((text, _) => Mark(text, text.Text));
        TextBox.TextProperty.Changed.AddClassHandler<TextBox>((box, _) => Mark(box, box.Text));
        Apply();
        Loc.Current.LanguageChanged += (_, _) =>
        {
            var before = _isRightToLeft;
            Apply();
            if (before != _isRightToLeft)
            {
                MarkAll();
            }
        };
    }

    private static bool _isRightToLeft;

    private static void Mark(Control control, string? text)
    {
        // Ngôn ngữ viết từ trái sang không cần gì cả: không gắn lớp nào nên cũng không tốn gì.
        if (_isRightToLeft || control.Classes.Contains("ltr"))
        {
            control.Classes.Set("ltr", _isRightToLeft && Loc.IsForeign(text));
        }
    }

    /// <summary>Đổi hướng lúc ứng dụng đang mở: những chữ không đổi theo ngôn ngữ (tên game, đường dẫn) thì không tự báo, phải đi tìm.</summary>
    private static void MarkAll()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        foreach (var control in desktop.Windows.SelectMany(window => window.GetVisualDescendants()).OfType<Control>())
        {
            Mark(control, control switch { TextBlock text => text.Text, TextBox box => box.Text, _ => null });
        }
    }

    private static void Apply()
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        var isRightToLeft = _isRightToLeft = Loc.Current.IsRightToLeft;
        app.Resources["UiDirection"] = isRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        app.Resources["UiStart"] = isRightToLeft ? TextAlignment.Right : TextAlignment.Left;
        app.Resources["UiEnd"] = isRightToLeft ? TextAlignment.Left : TextAlignment.Right;
        foreach (var (track, value) in Usual)
        {
            app.Resources[track] = isRightToLeft ? 0.0 : value;
        }
    }
}
