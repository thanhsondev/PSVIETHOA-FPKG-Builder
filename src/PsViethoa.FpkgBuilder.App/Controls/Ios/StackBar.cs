using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Media;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Một phần của <see cref="StackBar"/>.</summary>
public sealed record StackPart(double Value, IBrush Brush);

/// <summary>
/// Thanh nhiều phần màu nối nhau, cách nhau 2 px (bộ nhớ). Giá trị cùng đơn vị với <see cref="Total"/>; mặc định Total = 1 nên mỗi phần là tỉ lệ 0..1. Số đổi thì các mép trôi tới chỗ mới; tối đa 12 phần.
/// </summary>
public sealed class StackBar : LiveControl
{
    private const int Most = 12;
    private const double Gap = 2;

    public static readonly StyledProperty<IReadOnlyList<StackPart>?> PartsProperty = AvaloniaProperty.Register<StackBar, IReadOnlyList<StackPart>?>(nameof(Parts));
    public static readonly StyledProperty<double> TotalProperty = AvaloniaProperty.Register<StackBar, double>(nameof(Total), 1);
    public static readonly StyledProperty<IBrush?> TrackBrushProperty = AvaloniaProperty.Register<StackBar, IBrush?>(nameof(TrackBrush));

    private bool _shown;

    public StackBar()
        : base(Most)
    {
    }

    public IReadOnlyList<StackPart>? Parts { get => GetValue(PartsProperty); set => SetValue(PartsProperty, value); }

    public double Total { get => GetValue(TotalProperty); set => SetValue(TotalProperty, value); }

    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PartsProperty || change.Property == TotalProperty)
        {
            var parts = Parts ?? [];
            for (var i = 0; i < Most; i++)
            {
                var share = i < parts.Count && Total > 0 ? Math.Clamp(parts[i].Value / Total, 0, 1) : 0;
                Retarget(i, share, _shown ? Curves.Glide : null);
            }

            _shown = parts.Count > 0;
            Repaint();
        }
        else if (change.Property == TrackBrushProperty)
        {
            Repaint();
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 12);

    protected override AutomationPeer OnCreateAutomationPeer() => new NoneAutomationPeer(this);

    private protected override LivePainter CreatePainter() => new Painter([.. (Parts ?? []).Take(Most).Select(p => p.Brush.ToSk())], TrackBrush.ToSk());

    private sealed record Painter(SKColor[] Colors, SKColor Track) : LivePainter
    {
        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
            var rect = new Rect(size).ToSk();
            using var shape = new SKRoundRect(rect, rect.Height / 2);
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            paint.Color = Track;
            canvas.DrawRoundRect(shape, paint);
            canvas.Save();
            canvas.ClipRoundRect(shape, antialias: true);
            var x = 0d;
            for (var i = 0; i < Colors.Length; i++)
            {
                var width = values[i] * size.Width;
                if (width > 0.5)
                {
                    paint.Color = Colors[i];
                    canvas.DrawRect(new SKRect((float)x, 0, (float)(x + width), rect.Height), paint);
                    x += width + Gap;
                }
            }

            canvas.Restore();
        }
    }
}
