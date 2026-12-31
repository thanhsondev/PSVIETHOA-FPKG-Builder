using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Chia đều các dòng của một câu ngắn đứng giữa trang, để dòng cuối không chỉ còn một từ: giữ nguyên số dòng, tìm bề rộng nhỏ nhất vẫn đủ. Dùng như MaxWidth: c:Balanced.Width="372".
/// </summary>
public sealed class Balanced : AvaloniaObject
{
    public static readonly AttachedProperty<double> WidthProperty = AvaloniaProperty.RegisterAttached<Balanced, TextBlock, double>("Width", double.NaN);

    static Balanced()
    {
        WidthProperty.Changed.AddClassHandler<TextBlock>((text, _) => Fit(text));
        TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>((text, _) => Fit(text));
        TextBlock.FontSizeProperty.Changed.AddClassHandler<TextBlock>((text, _) => Fit(text));
    }

    public static double GetWidth(TextBlock text) => text.GetValue(WidthProperty);

    public static void SetWidth(TextBlock text, double value) => text.SetValue(WidthProperty, value);

    private static void Fit(TextBlock text)
    {
        var most = GetWidth(text);
        if (double.IsNaN(most))
        {
            return;
        }

        if (string.IsNullOrEmpty(text.Text))
        {
            text.MaxWidth = most;
            return;
        }

        int Lines(double width)
        {
            using var layout = new TextLayout(text.Text, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight), text.FontSize, null, textWrapping: TextWrapping.Wrap, maxWidth: width, letterSpacing: text.LetterSpacing);
            return layout.TextLines.Count;
        }

        var lines = Lines(most);
        var (low, high) = (most / 2, most);
        for (var i = 0; lines > 1 && i < 8; i++)
        {
            var middle = (low + high) / 2;
            (low, high) = Lines(middle) > lines ? (middle, high) : (low, middle);
        }

        // Cộng hai px: cách làm tròn của khung chữ thật có thể khác một chút.
        text.MaxWidth = Math.Min(most, Math.Ceiling(high) + 2);
    }
}
