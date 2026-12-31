using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Tấm kính mờ: nhoè thật thứ nằm dưới nó. Người dùng giảm trong suốt, hay máy phải dựng hình bằng phần mềm, thì thành nền đặc (<c>IosGlassSolid</c>).
/// </summary>
public class GlassPanel : ContentControl
{
    public static readonly StyledProperty<double> BlurRadiusProperty = AvaloniaProperty.Register<GlassPanel, double>(nameof(BlurRadius), 24);

    public static readonly StyledProperty<BoxShadows> BoxShadowProperty = Border.BoxShadowProperty.AddOwner<GlassPanel>();

    public static readonly StyledProperty<bool> IsStillProperty = AvaloniaProperty.Register<GlassPanel, bool>(nameof(IsStill));

    /// <summary>
    /// Dưới kính không có gì chuyển động (thanh trên cùng nằm trên phần đặc của <see cref="ScrollEdge"/>): chỉ nhoè một lần, rồi dùng lại ảnh đó cho tới khi kính đổi chỗ, đổi cỡ hay đổi màu. Trang cuộn bên dưới thì không tốn gì cho tấm này.
    /// </summary>
    public bool IsStill
    {
        get => GetValue(IsStillProperty);
        set => SetValue(IsStillProperty, value);
    }

    /// <summary>Độ nhoè tính như blur() của CSS (độ lệch chuẩn, px).</summary>
    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public BoxShadows BoxShadow
    {
        get => GetValue(BoxShadowProperty);
        set => SetValue(BoxShadowProperty, value);
    }
}

/// <summary>
/// Mặt kính, nằm dưới nội dung của <see cref="GlassPanel"/>: ảnh nhoè của thứ nằm dưới (<see cref="Frost"/>), phủ màu kính và kẻ vạch sáng ở mép trên. Vẽ trên luồng dựng hình, và chỉ khi có gì đó ở dưới vừa đổi.
/// </summary>
public sealed class GlassSurface : LiveControl
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<double> BlurRadiusProperty = GlassPanel.BlurRadiusProperty.AddOwner<GlassSurface>();
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner<GlassSurface>();
    public static readonly StyledProperty<IBrush?> TintProperty = AvaloniaProperty.Register<GlassSurface, IBrush?>(nameof(Tint));
    public static readonly StyledProperty<IBrush?> SolidProperty = AvaloniaProperty.Register<GlassSurface, IBrush?>(nameof(Solid));
    public static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<GlassSurface, IBrush?>(nameof(Line));
    public static readonly StyledProperty<BoxShadows> ShadowProperty = Card.ShadowProperty.AddOwner<GlassSurface>();
    public static readonly StyledProperty<bool> IsStillProperty = GlassPanel.IsStillProperty.AddOwner<GlassSurface>();

    public GlassSurface()
        : base(0)
    {
    }

    public double BlurRadius { get => GetValue(BlurRadiusProperty); set => SetValue(BlurRadiusProperty, value); }

    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    /// <summary>Màu phủ lên ảnh nhoè.</summary>
    public IBrush? Tint { get => GetValue(TintProperty); set => SetValue(TintProperty, value); }

    /// <summary>Nền đặc thay cho kính.</summary>
    public IBrush? Solid { get => GetValue(SolidProperty); set => SetValue(SolidProperty, value); }

    /// <summary>Vạch sáng ở mép trên.</summary>
    public IBrush? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }

    /// <summary>Bóng ở ngoài tấm kính.</summary>
    public BoxShadows Shadow { get => GetValue(ShadowProperty); set => SetValue(ShadowProperty, value); }

    public bool IsStill { get => GetValue(IsStillProperty); set => SetValue(IsStillProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShadowProperty || change.Property == IsStillProperty || change.Property == BlurRadiusProperty || change.Property == CornerRadiusProperty || change.Property == TintProperty || change.Property == SolidProperty || change.Property == LineProperty)
        {
            Repaint();
        }
    }

    private protected override LivePainter CreatePainter() => new Painter((float)CornerRadius.TopLeft, (float)BlurRadius, Tint.ToSk(), Solid.ToSk(), Line.ToSk(), Shadow.ToArray(), Shadow.Reach(), IsStill, MotionSettings.ReduceTransparency);

    private sealed record Painter(float Corner, float Blur, SKColor Tint, SKColor Solid, SKColor Line, BoxShadow[] Shadows, double Reach, bool Still, bool Reduced) : LivePainter
    {
        public override double Overflow => Reach;

        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
        }

        public override bool PaintOver(in LiveSurface surface, Size size, ReadOnlySpan<double> values)
        {
            var canvas = surface.Canvas;
            var rect = new Rect(size).ToSk();
            var glass = !Reduced && Frost.Can(surface);
            var fresh = !glass || surface.Memory.Refresh(surface, rect, Blur, true, Still);
            var count = surface.Fade();
            using var shape = new SKRoundRect(rect, Math.Min(Corner, Math.Min(rect.Width, rect.Height) / 2));
            SkiaTools.Shadow(canvas, shape, Shadows);
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            paint.FilterQuality = SKFilterQuality.Low;
            using var backdrop = glass ? surface.Memory.CreateShader(canvas) : null;
            if (backdrop != null)
            {
                paint.Shader = backdrop;
                canvas.DrawRoundRect(shape, paint);
                paint.Shader = null;
            }

            paint.Color = backdrop != null ? Tint : Solid;
            canvas.DrawRoundRect(shape, paint);

            canvas.ClipRoundRect(shape, antialias: true);
            SkiaTools.InnerLine(canvas, shape, 0, 0.5f, Line);
            canvas.RestoreToCount(count);
            return fresh;
        }
    }
}

/// <summary>
/// Mép cuộn: dải màu nền nằm giữa nội dung đang cuộn và thanh nổi, để không có gì trượt lộ ra dưới thanh. Đặc từ mép trên tới <see cref="SolidTo"/>, rồi tan dần và nhoè dần cho tới hết <c>Height</c>. Đổi hai số đó
/// thì mép trôi tới chỗ mới. Không nhận chuột.
/// </summary>
public sealed class ScrollEdge : LiveControl
{
    public static readonly StyledProperty<double> SolidToProperty = AvaloniaProperty.Register<ScrollEdge, double>(nameof(SolidTo), 60);
    public static readonly StyledProperty<IBrush?> GroundProperty = AvaloniaProperty.Register<ScrollEdge, IBrush?>(nameof(Ground));
    public static readonly StyledProperty<double> BlurRadiusProperty = AvaloniaProperty.Register<ScrollEdge, double>(nameof(BlurRadius), 6);

    private bool _placed;

    static ScrollEdge()
    {
        HeightProperty.OverrideDefaultValue<ScrollEdge>(104);
        VerticalAlignmentProperty.OverrideDefaultValue<ScrollEdge>(Avalonia.Layout.VerticalAlignment.Top);
    }

    public ScrollEdge()
        : base(2)
    {
    }

    /// <summary>Từ mép trên tới đây là màu nền đặc.</summary>
    public double SolidTo { get => GetValue(SolidToProperty); set => SetValue(SolidToProperty, value); }

    /// <summary>Màu nền của trang.</summary>
    public IBrush? Ground { get => GetValue(GroundProperty); set => SetValue(GroundProperty, value); }

    /// <summary>Độ nhoè của phần đang tan; 0 = không nhoè.</summary>
    public double BlurRadius { get => GetValue(BlurRadiusProperty); set => SetValue(BlurRadiusProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Place(false);
        _placed = true;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _placed = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HeightProperty || change.Property == SolidToProperty)
        {
            Place(_placed);
        }
        else if (change.Property == GroundProperty || change.Property == BlurRadiusProperty)
        {
            Repaint();
        }
    }

    private void Place(bool animate)
    {
        // Bản mẫu: height .4s cubic-bezier(.22,1,.36,1).
        Retarget(0, double.IsNaN(Height) ? Bounds.Height : Height, animate ? Curves.Edge : null);
        Retarget(1, SolidTo, animate ? Curves.Edge : null);
    }

    private protected override LivePainter CreatePainter() => new Painter(Ground.ToSk(), (float)BlurRadius, MotionSettings.ReduceTransparency);

    private sealed record Painter(SKColor Ground, float Blur, bool Reduced) : LivePainter
    {
        /// <summary>Lúc đang co lại thì mép còn thấp hơn khung mới của control.</summary>
        public override double Overflow => 80;

        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
        }

        public override bool PaintOver(in LiveSurface surface, Size size, ReadOnlySpan<double> values)
        {
            var canvas = surface.Canvas;
            var (width, bottom, solid) = ((float)size.Width, (float)values[0], (float)Math.Min(values[0], values[1]));
            var zone = new SKRect(0, solid, width, bottom);
            var glass = !Reduced && Blur > 0 && zone.Height >= 1 && Frost.Can(surface);
            var fresh = !glass || surface.Memory.Refresh(surface, zone, Blur, false);
            var count = surface.Fade();
            using var paint = new SKPaint();
            paint.FilterQuality = SKFilterQuality.Low;
            using var backdrop = glass ? surface.Memory.CreateShader(canvas) : null;
            if (backdrop != null)
            {
                // Ảnh nhoè rõ hẳn ở mép trên của vùng tan, hết ở mép dưới: nội dung nhoè dần khi trượt tới gần thanh.
                using var mask = SKShader.CreateLinearGradient(new SKPoint(0, solid), new SKPoint(0, bottom), [SKColors.White, SKColors.White.WithAlpha(0)], SKShaderTileMode.Clamp);
                using var masked = SKShader.CreateCompose(backdrop, mask, SKBlendMode.DstIn);
                paint.Shader = masked;
                canvas.DrawRect(zone, paint);
                paint.Shader = null;
            }

            using var fall = SKShader.CreateLinearGradient(new SKPoint(0, solid), new SKPoint(0, bottom), [Ground, Ground.WithAlpha(0)], SKShaderTileMode.Clamp);
            paint.Shader = fall;
            canvas.DrawRect(new SKRect(0, 0, width, bottom), paint);
            canvas.RestoreToCount(count);
            return fresh;
        }
    }
}
