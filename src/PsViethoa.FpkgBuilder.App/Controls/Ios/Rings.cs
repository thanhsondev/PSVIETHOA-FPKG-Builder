using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Media;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Nền chung của các hình tiến độ: giá trị trôi đều từ lần báo trước tới lần báo này, trên luồng dựng hình. Lùi lại, nhảy xa (đổi việc) hay báo lần đầu thì tới ngay.
/// </summary>
public abstract class ProgressShape : LiveControl
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<ProgressShape, double>(nameof(Value));
    public static readonly StyledProperty<double> MinimumProperty = AvaloniaProperty.Register<ProgressShape, double>(nameof(Minimum));
    public static readonly StyledProperty<double> MaximumProperty = AvaloniaProperty.Register<ProgressShape, double>(nameof(Maximum), 1);
    public static readonly StyledProperty<double> ThicknessProperty = AvaloniaProperty.Register<ProgressShape, double>(nameof(Thickness), 3);
    public static readonly StyledProperty<IBrush?> BrushProperty = AvaloniaProperty.Register<ProgressShape, IBrush?>(nameof(Brush));
    public static readonly StyledProperty<IBrush?> TrackBrushProperty = AvaloniaProperty.Register<ProgressShape, IBrush?>(nameof(TrackBrush));

    private long _reportedAt = -1;

    private protected ProgressShape(int channels = 1)
        : base(channels)
    {
    }

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }

    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    public IBrush? Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    /// <summary>Phần đã đi, 0..1.</summary>
    protected double Part => Maximum > Minimum && !double.IsNaN(Value) ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1) : 0;

    /// <summary>Đồng hồ đo (nhiệt độ) lên xuống tự do; tiến độ thì chỉ trôi khi tăng.</summary>
    private protected virtual bool GlidesBack => false;

    private protected virtual double NaturalSize => 34;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == MinimumProperty || change.Property == MaximumProperty)
        {
            var now = Environment.TickCount64;
            var gap = _reportedAt < 0 ? 0 : now - _reportedAt;
            _reportedAt = now;
            var step = Part - TargetOf(0);
            var glides = GlidesBack || (step > 0 && step < 0.4);
            Retarget(0, Part, gap > 0 && glides ? GlidesBack ? Curves.Glide : new Linear(Math.Clamp(gap / 1000d, 0.06, 1.2)) : null);
        }
        else if (change.Property == ThicknessProperty || change.Property == BrushProperty || change.Property == TrackBrushProperty)
        {
            Repaint();
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(Math.Min(NaturalSize, availableSize.Width), Math.Min(NaturalSize, availableSize.Height));

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Trình đọc màn hình thấy một thanh tiến độ chỉ đọc.</summary>
    private sealed class Peer(ProgressShape owner) : ControlAutomationPeer(owner), IRangeValueProvider
    {
        public bool IsReadOnly => true;

        public double Minimum => owner.Minimum;

        public double Maximum => owner.Maximum;

        public double Value => owner.Value;

        public double LargeChange => 0;

        public double SmallChange => 0;

        public void SetValue(double value) => throw new InvalidOperationException();

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

        protected override string? GetNameCore() => AutomationProperties.GetName(owner) is { Length: > 0 } name ? name : owner.Part.ToString("P0", CultureInfo.CurrentCulture);

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>Mặt số bằng vạch: 72 vạch, cứ sáu vạch có một vạch dài; vạch đã qua sáng lên và dày hơn. Vạch đang tới sáng dần.</summary>
public sealed class TickDial : ProgressShape
{
    public static readonly StyledProperty<int> TicksProperty = AvaloniaProperty.Register<TickDial, int>(nameof(Ticks), 72);

    public static readonly StyledProperty<bool> IsCompleteProperty = AvaloniaProperty.Register<TickDial, bool>(nameof(IsComplete));

    public TickDial()
        : base(2)
    {
    }

    public int Ticks { get => GetValue(TicksProperty); set => SetValue(TicksProperty, value); }

    private protected override double NaturalSize => 206;

    /// <summary>Việc vừa xong: một vệt sáng chạy đúng một vòng các vạch. Mở trang ra mà việc đã xong từ trước thì không chạy; giảm chuyển động cũng không.</summary>
    public bool IsComplete { get => GetValue(IsCompleteProperty); set => SetValue(IsCompleteProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TicksProperty)
        {
            Repaint();
        }
        else if (change.Property == IsCompleteProperty && IsComplete && IsEffectivelyVisible && MotionSettings.Moves)
        {
            Retarget(1, 0, null);
            Retarget(1, 1, new Linear(0.9));
        }
    }

    private protected override LivePainter CreatePainter() => new Painter(Math.Max(1, Ticks), Brush.ToSk(), TrackBrush.ToSk());

    private sealed record Painter(int Ticks, SKColor On, SKColor Off) : LivePainter
    {
        /// <summary>Mỗi vạch sáng dần qua 12 nấc: thấy liền mạch mà không vẽ lại mặt số ở mọi khung hình khi tiến độ nhích chậm.</summary>
        public override bool Differs(ReadOnlySpan<double> before, ReadOnlySpan<double> after) => before[1] != after[1] || Math.Round(before[0] * Ticks * 12) != Math.Round(after[0] * Ticks * 12);

        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
            // Số đo của bản mẫu trên mặt 206: vạch bắt đầu cách tâm 98, dài 10 hoặc 14, dày 1,7 hoặc 2,4.
            var side = (float)Math.Min(size.Width, size.Height);
            var scale = side / 206;
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            paint.IsStroke = true;
            paint.StrokeCap = SKStrokeCap.Round;
            canvas.Save();
            canvas.Translate((float)size.Width / 2, (float)size.Height / 2);
            canvas.Scale(scale);
            var lit = Math.Round(values[0] * Ticks * 12) / 12;
            for (var i = 0; i < Ticks; i++)
            {
                // Như bản mẫu: vạch sáng ngay khi tiến độ chạm tới nó, chỉ dịu đi trong 1/4 đầu.
                var on = Math.Clamp((lit - i) * 4, 0, 1);
                paint.Color = SkiaTools.Mix(Off, On, on);
                if (values[1] is > 0 and < 1)
                {
                    // Vệt sáng: vạch vừa bị đầu vệt đi qua trắng nhất, phía sau nhạt dần trong 1/5 vòng.
                    var behind = (values[1] * 1.2) - ((double)i / Ticks);
                    paint.Color = SkiaTools.Mix(paint.Color, SKColors.White, behind is >= 0 and < 0.2 ? 1 - (behind / 0.2) : 0);
                }

                paint.StrokeWidth = (float)(1.7 + (0.7 * on));
                canvas.DrawLine(0, -98, 0, i % 6 == 0 ? -84 : -88, paint);
                canvas.RotateDegrees(360f / Ticks);
            }

            canvas.Restore();
        }
    }
}

/// <summary>Đồng hồ cung tròn hở đáy (nhiệt độ). Cọ chuyển màu thì chuyển dọc theo cung.</summary>
public sealed class ArcGauge : ProgressShape
{
    public static readonly StyledProperty<double> SweepProperty = AvaloniaProperty.Register<ArcGauge, double>(nameof(Sweep), 270);

    static ArcGauge()
    {
        ThicknessProperty.OverrideDefaultValue<ArcGauge>(9);
        MaximumProperty.OverrideDefaultValue<ArcGauge>(100);
    }

    /// <summary>Độ mở của cung, tính bằng độ; phần hở nằm ở đáy.</summary>
    public double Sweep { get => GetValue(SweepProperty); set => SetValue(SweepProperty, value); }

    private protected override double NaturalSize => 118;

    private protected override bool GlidesBack => true;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SweepProperty)
        {
            Repaint();
        }
    }

    private protected override LivePainter CreatePainter()
    {
        var stops = Brush is IGradientBrush { GradientStops: { Count: > 1 } list } ? list.OrderBy(s => s.Offset).Select(s => (s.Color.ToSk(), (float)s.Offset)).ToArray() : null;
        return new ArcPainter(180 + ((360 - Sweep) / 2), Sweep, Thickness, 11, Brush.ToSk(), stops, TrackBrush.ToSk());
    }
}

/// <summary>Vòng tiến độ nhỏ (thanh đang chạy, hàng trong danh sách).</summary>
public sealed class ProgressRing : ProgressShape
{
    private protected override LivePainter CreatePainter() => new ArcPainter(0, 360, Thickness, 0, Brush.ToSk(), null, TrackBrush.ToSk());
}

/// <summary>Cung nền và cung giá trị, đầu tròn; 0° ở đỉnh, theo chiều kim đồng hồ.</summary>
/// <param name="Inset">Lề từ mép control (px trên cỡ 118) để chừa chỗ như trong bản mẫu; vòng nhỏ thì sát mép.</param>
internal sealed record ArcPainter(double Start, double Sweep, double Thickness, double Inset, SKColor Color, (SKColor Color, float At)[]? Stops, SKColor Track) : LivePainter
{
    public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
    {
        var side = Math.Min(size.Width, size.Height);
        var radius = (float)(Inset > 0 ? (side / 2) - (Inset * side / 118) : (side - Thickness) / 2);
        if (radius <= 0)
        {
            return;
        }

        var (x, y) = ((float)size.Width / 2, (float)size.Height / 2);
        var circle = new SKRect(x - radius, y - radius, x + radius, y + radius);
        using var paint = new SKPaint();
        paint.IsAntialias = true;
        paint.IsStroke = true;
        paint.StrokeWidth = (float)Thickness;
        paint.StrokeCap = SKStrokeCap.Round;
        Draw(Track, null, Sweep);
        var length = Sweep * Math.Clamp(values[0], 0, 1);
        if (length < 0.2)
        {
            return;
        }

        SKShader? shader = null;
        if (Stops is { } stops)
        {
            // Màu chạy từ đầu cung tới đầu đang sáng, như trong bản mẫu. Xoay hệ toạ độ để chỗ nối 0°/360° của gradient nằm giữa phần hở.
            var turn = SKMatrix.CreateRotationDegrees((float)(Start - 90 - ((360 - Sweep) / 2)), x, y);
            var lead = (360 - Sweep) / 2 / 360;
            shader = SKShader.CreateSweepGradient(new SKPoint(x, y), [.. stops.Select(s => s.Color)], [.. stops.Select(s => (float)(lead + (s.At * length / 360)))], turn);
        }

        Draw(Color, shader, length);
        shader?.Dispose();

        void Draw(SKColor color, SKShader? fill, double sweep)
        {
            paint.Color = fill == null ? color : SKColors.Black;
            paint.Shader = fill;
            if (sweep >= 360)
            {
                canvas.DrawOval(circle, paint);
            }
            else
            {
                canvas.DrawArc(circle, (float)(Start - 90), (float)sweep, false, paint);
            }

            paint.Shader = null;
        }
    }
}
