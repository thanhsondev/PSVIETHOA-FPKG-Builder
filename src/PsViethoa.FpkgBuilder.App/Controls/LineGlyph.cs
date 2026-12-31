using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Vẽ một icon nét mảnh (Styles/Icons.axaml, lưới 20×20) theo cỡ của control. Nét 1,7 trên lưới 20, phóng cùng hình. PathIcon dùng control này làm khuôn nên mọi icon trong ứng dụng cùng một kiểu.
/// </summary>
public sealed class LineGlyph : Control
{
    private const double Grid = 20;

    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<LineGlyph, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty = AvaloniaProperty.Register<LineGlyph, IBrush?>(nameof(Foreground));

    private Pen? _pen;

    static LineGlyph() => AffectsRender<LineGlyph>(DataProperty, ForegroundProperty);

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (Data is not { } data || Foreground is not { } brush || size <= 0)
        {
            return;
        }

        // Icon của chính theme Fluent (mũi tên ô chọn…) là hình tô vẽ trên lưới riêng: vẽ như PathIcon gốc.
        var bounds = data.Bounds;
        if (bounds.Right > Grid + 1 || bounds.Bottom > Grid + 1)
        {
            var fit = size / Math.Max(bounds.Width, bounds.Height);
            using (context.PushTransform(Matrix.CreateTranslation(-bounds.Center.X, -bounds.Center.Y) * Matrix.CreateScale(fit, fit) * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2)))
            {
                context.DrawGeometry(brush, null, data);
            }

            return;
        }

        var scale = size / Grid;
        const double thickness = 1.7;
        if (_pen == null || !ReferenceEquals(_pen.Brush, brush) || Math.Abs(_pen.Thickness - thickness) > 0.001)
        {
            _pen = new Pen(brush, thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        }

        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation((Bounds.Width - size) / 2, (Bounds.Height - size) / 2)))
        {
            context.DrawGeometry(null, _pen, data);
        }
    }
}
