using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Biểu tượng ứng dụng trên màn hình chính: ô bo liên tục hai màu, hình trắng, tên ở dưới. Nhấn thì ô lún và tối đi, thả thì nảy lại.</summary>
[TemplatePart("PART_Tile", typeof(AppTile))]
public class AppIcon : Button
{
    public static readonly StyledProperty<Geometry?> GlyphProperty = AvaloniaProperty.Register<AppIcon, Geometry?>(nameof(Glyph));
    public static readonly StyledProperty<Color> FromProperty = AvaloniaProperty.Register<AppIcon, Color>(nameof(From), Color.FromRgb(0x5b, 0x62, 0xff));
    public static readonly StyledProperty<Color> ToProperty = AvaloniaProperty.Register<AppIcon, Color>(nameof(To), Color.FromRgb(0x2b, 0x23, 0xd4));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<AppIcon, string?>(nameof(Text));
    public static readonly StyledProperty<double> GlyphBoxProperty = AvaloniaProperty.Register<AppIcon, double>(nameof(GlyphBox), 20);

    public static readonly StyledProperty<string?> ShortTextProperty = AvaloniaProperty.Register<AppIcon, string?>(nameof(ShortText));

    private AppTile? _tile;

    /// <summary>Hình nét vẽ trên lưới <see cref="GlyphBox"/>.</summary>
    public Geometry? Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    /// <summary>Cạnh lưới của hình: 20 với IosIcons.axaml, 24 với Icons.axaml.</summary>
    public double GlyphBox { get => GetValue(GlyphBoxProperty); set => SetValue(GlyphBoxProperty, value); }

    /// <summary>Màu ở mép trên.</summary>
    public Color From { get => GetValue(FromProperty); set => SetValue(FromProperty, value); }

    /// <summary>Màu ở mép dưới.</summary>
    public Color To { get => GetValue(ToProperty); set => SetValue(ToProperty, value); }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>Tên ngắn, dùng khi chỗ dưới biểu tượng không đủ cho tên đầy đủ.</summary>
    public string? ShortText { get => GetValue(ShortTextProperty); set => SetValue(ShortTextProperty, value); }

    /// <summary>Ô màu của biểu tượng: đưa cho <see cref="PageHost.ShowAsync"/> làm chỗ bắt đầu (đưa cả biểu tượng cũng được).</summary>
    public Visual Tile => _tile ?? (Visual)this;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _tile = e.NameScope.Find<AppTile>("PART_Tile");
        if (_tile is { } tile)
        {
            PressScale.Attach(this, tile, 0.9, Curves.Pop);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPressedProperty)
        {
            _tile?.Dim(IsPressed);
        }
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        Lift(true);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Lift(false);
    }

    /// <summary>Rê chuột vào thì ô nhích lên 3 px.</summary>
    private void Lift(bool up)
    {
        if (_tile is { } tile && (MotionSettings.Moves || !up))
        {
            Choreo.Of(tile).Move(0, up ? -3 : 0, MotionSettings.Moves ? Curves.Pop : null);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(AppIcon owner) : ButtonAutomationPeer(owner)
    {
        protected override string? GetNameCore() => AutomationProperties.GetName(owner) is { Length: > 0 } name ? name : owner.Text ?? base.GetNameCore();
    }
}

/// <summary>Ô của <see cref="AppIcon"/>: nền hai màu, trên là hình trắng. Cả ô lún, nảy và lớn lên cùng nhau.</summary>
public sealed class AppTile : Panel
{
    public static readonly StyledProperty<Color> FromProperty = AppIcon.FromProperty.AddOwner<AppTile>();
    public static readonly StyledProperty<Color> ToProperty = AppIcon.ToProperty.AddOwner<AppTile>();
    public static readonly StyledProperty<Geometry?> GlyphProperty = AppIcon.GlyphProperty.AddOwner<AppTile>();
    public static readonly StyledProperty<double> GlyphBoxProperty = AppIcon.GlyphBoxProperty.AddOwner<AppTile>();

    private readonly TileFill _fill = new();
    private readonly Glyph _glyph = new() { Foreground = Brushes.White, Stroke = 1.8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };

    public AppTile()
    {
        Children.Add(_fill);
        Children.Add(_glyph);
    }

    public Color From { get => GetValue(FromProperty); set => SetValue(FromProperty, value); }

    public Color To { get => GetValue(ToProperty); set => SetValue(ToProperty, value); }

    public Geometry? Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    public double GlyphBox { get => GetValue(GlyphBoxProperty); set => SetValue(GlyphBoxProperty, value); }

    /// <summary>Bản sao bay thay cho biểu tượng thật khi mở (tan ra, chỉ có màu) và khi đóng (thu về chỗ, có cả hình).</summary>
    internal AppTile Copy(bool glyph) => new() { From = From, To = To, Glyph = glyph ? Glyph : null, GlyphBox = GlyphBox, IsHitTestVisible = false };

    internal void Dim(bool pressed) => _fill.Dim(pressed);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FromProperty || change.Property == ToProperty)
        {
            _fill.SetColors(From, To);
        }
        else if (change.Property == GlyphProperty || change.Property == GlyphBoxProperty)
        {
            _glyph.Data = Glyph;
            _glyph.Box = GlyphBox;
        }
        else if (change.Property == BoundsProperty)
        {
            _glyph.Width = _glyph.Height = Math.Round(Math.Min(Bounds.Width, Bounds.Height) * 28 / 58);
        }
    }

    private sealed class TileFill() : LiveControl(1)
    {
        /// <summary>Bóng dưới ô; vẽ theo đúng hình của ô chứ không theo góc tròn thường.</summary>
        private static readonly (float Y, float Blur, float Spread, byte Alpha)[] Shadows = [(1, 2, 0, 31), (6, 14, -4, 56)];

        private SKColor _from = AppIcon.FromProperty.GetDefaultValue(typeof(AppIcon)).ToSk();
        private SKColor _to = AppIcon.ToProperty.GetDefaultValue(typeof(AppIcon)).ToSk();

        public void SetColors(Color from, Color to)
        {
            (_from, _to) = (from.ToSk(), to.ToSk());
            Repaint();
        }

        public void Dim(bool pressed) => Retarget(0, pressed ? 1 : 0, Curves.Press);

        private protected override LivePainter CreatePainter() => new Painter(_from, _to);

        private sealed record Painter(SKColor From, SKColor To) : LivePainter
        {
            public override double Overflow => 20;

            public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
            {
                // Bán kính 27 của ô 58, giữ tỉ lệ ở cỡ khác.
                var side = Math.Min(size.Width, size.Height);
                using var shape = Squircle.CreatePath(new Rect(size), side * 27 / 58);
                using var paint = new SKPaint();
                paint.IsAntialias = true;
                canvas.Save();
                canvas.ClipPath(shape, SKClipOperation.Difference, true);
                foreach (var (y, blur, spread, alpha) in Shadows)
                {
                    using var filter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blur / 2);
                    using var under = Squircle.CreatePath(new Rect(size).Translate(new Vector(0, y)).Inflate(spread), (side * 27 / 58) + spread);
                    paint.MaskFilter = filter;
                    paint.Color = SKColors.Black.WithAlpha(alpha);
                    canvas.DrawPath(under, paint);
                    paint.MaskFilter = null;
                }

                canvas.Restore();

                // Nhấn: tối đi như brightness(.88).
                var dark = SKColors.Black;
                var press = values[0] * 0.12;
                using (var fill = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, (float)size.Height), [SkiaTools.Mix(From, dark, press), SkiaTools.Mix(To, dark, press)], SKShaderTileMode.Clamp))
                {
                    paint.Color = SKColors.Black;
                    paint.Shader = fill;
                    canvas.DrawPath(shape, paint);
                    paint.Shader = null;
                }

                // Vạch sáng mảnh ở mép trên: inset 0 .5px 0 trắng 45%.
                using var line = new SKPath(shape);
                line.FillType = SKPathFillType.EvenOdd;
                using var lower = new SKPath(shape);
                lower.Transform(SKMatrix.CreateTranslation(0, 0.5f));
                line.AddPath(lower);
                canvas.Save();
                canvas.ClipPath(shape, antialias: true);
                paint.Color = SKColors.White.WithAlpha(115);
                canvas.DrawPath(line, paint);
                canvas.Restore();
            }
        }
    }
}
