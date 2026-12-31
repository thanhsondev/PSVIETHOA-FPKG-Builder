using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Vòng quay của một bước đang chạy mà chưa biết còn bao lâu: một cung sáng chạy trên vành, mỗi giây một vòng. Chỉ quay khi đang hiện; giảm chuyển động thì đứng yên.</summary>
public sealed class Spinner : LiveControl
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<double> ThicknessProperty = AvaloniaProperty.Register<Spinner, double>(nameof(Thickness), 2.6);
    public static readonly StyledProperty<IBrush?> BrushProperty = AvaloniaProperty.Register<Spinner, IBrush?>(nameof(Brush));
    public static readonly StyledProperty<IBrush?> TrackBrushProperty = AvaloniaProperty.Register<Spinner, IBrush?>(nameof(TrackBrush));

    private const double Hour = 3600;

    /// <summary>Mọi thứ chứa vòng này. Một khung bên trên bị ẩn thì vòng cũng không ai thấy, dù IsVisible của chính nó vẫn đúng.</summary>
    private readonly List<Visual> _above = [];
    private bool _attached;
    private bool _turning;

    public Spinner()
        : base(1)
    {
        Bind(BrushProperty, this.GetResourceObservable("IosProgress"));
        Bind(TrackBrushProperty, this.GetResourceObservable("IosFill2"));
    }

    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    public IBrush? Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        foreach (var parent in this.GetVisualAncestors())
        {
            parent.PropertyChanged += OnParentChanged;
            _above.Add(parent);
        }

        // Lớp hình vừa được tạo mới, đang đứng yên.
        _turning = false;
        Turn();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        foreach (var parent in _above)
        {
            parent.PropertyChanged -= OnParentChanged;
        }

        _above.Clear();
    }

    private void OnParentChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            Turn();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            Turn();
        }
        else if (change.Property == ThicknessProperty || change.Property == BrushProperty || change.Property == TrackBrushProperty)
        {
            Repaint();
        }
    }

    private void Turn()
    {
        var turns = _attached && IsVisible && _above.TrueForAll(parent => parent.IsVisible);
        if (turns == _turning)
        {
            return;
        }

        // Không ai thấy mà vẫn quay thì cả cửa sổ bị vẽ lại 120 lần mỗi giây.
        _turning = turns;
        Retarget(0, 0, null);
        if (turns)
        {
            Retarget(0, Hour, new Linear(Hour));
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(Math.Min(22, availableSize.Width), Math.Min(22, availableSize.Height));

    private protected override LivePainter CreatePainter() => new Painter((float)Thickness, Brush.ToSk(), TrackBrush.ToSk());

    private sealed record Painter(float Thickness, SKColor On, SKColor Off) : LivePainter
    {
        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
            var side = (float)Math.Min(size.Width, size.Height) - Thickness;
            var ring = SKRect.Create(((float)size.Width - side) / 2, ((float)size.Height - side) / 2, side, side);
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = Thickness;
            paint.Color = Off;
            canvas.DrawOval(ring, paint);
            paint.Color = On;
            paint.StrokeCap = SKStrokeCap.Round;
            canvas.DrawArc(ring, (float)(-90 + (360 * (values[0] % 1))), 108, false, paint);
        }
    }
}
