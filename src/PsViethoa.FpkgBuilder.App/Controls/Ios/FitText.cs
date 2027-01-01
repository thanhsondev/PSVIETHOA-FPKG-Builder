using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Một dòng chữ tự nhỏ lại vừa đủ khi chỗ không đủ rộng, không cụt và không xuống dòng: tên dưới biểu tượng ("Copie de secours", "Учётные записи" ở cửa sổ nhỏ). Nhỏ tới 80% mà vẫn không vừa thì mới rút gọn.</summary>
public sealed class FitText : TextBlock
{
    private const double Least = 0.8;

    /// <summary>Thu nhỏ quá chừng này thì lạc lõng giữa các tên bên cạnh: có tên ngắn thì dùng tên ngắn.</summary>
    private const double Short = 0.93;

    public static readonly StyledProperty<string?> ShortTextProperty = AvaloniaProperty.Register<FitText, string?>(nameof(ShortText));

    private double _room = double.PositiveInfinity;

    /// <summary>Tên thay thế khi tên đầy đủ không vừa.</summary>
    public string? ShortText { get => GetValue(ShortTextProperty); set => SetValue(ShortTextProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShortTextProperty)
        {
            InvalidateTextLayout();
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Math.Abs(_room - availableSize.Width) > 0.01 || double.IsInfinity(_room) != double.IsInfinity(availableSize.Width))
        {
            _room = availableSize.Width;
            InvalidateTextLayout();
        }

        return base.MeasureOverride(availableSize);
    }

    protected override TextLayout CreateTextLayout(string? text)
    {
        TextLayout Lay(double size, bool cut) => new(text ?? string.Empty, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), size, Foreground, TextAlignment, TextWrapping.NoWrap,
            cut ? TextTrimming.CharacterEllipsis : TextTrimming.None, flowDirection: FlowDirection, maxWidth: cut ? _room : double.PositiveInfinity, letterSpacing: LetterSpacing);

        var full = Lay(FontSize, false);
        if (double.IsInfinity(_room) || full.Width <= _room)
        {
            return full;
        }

        var part = Math.Max(Least, _room / full.Width * 0.995);
        full.Dispose();
        if (part < Short && ShortText is { Length: > 0 } brief && brief != text)
        {
            return CreateTextLayout(brief);
        }

        return Lay(FontSize * part, part <= Least);
    }
}
