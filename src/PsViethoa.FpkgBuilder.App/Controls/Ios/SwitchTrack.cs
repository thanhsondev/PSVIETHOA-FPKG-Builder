using Avalonia;
using Avalonia.Media;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Thân công tắc 46 × 28: núm trượt, và dài ra trong lúc đang bị giữ. Nằm trong khuôn của ToggleSwitch và ToggleButton.</summary>
public sealed class SwitchTrack : LiveControl
{
    public static readonly StyledProperty<bool> IsOnProperty = AvaloniaProperty.Register<SwitchTrack, bool>(nameof(IsOn));
    public static readonly StyledProperty<bool> IsHeldProperty = AvaloniaProperty.Register<SwitchTrack, bool>(nameof(IsHeld));
    public static readonly StyledProperty<IBrush?> OnBrushProperty = AvaloniaProperty.Register<SwitchTrack, IBrush?>(nameof(OnBrush));
    public static readonly StyledProperty<IBrush?> OffBrushProperty = AvaloniaProperty.Register<SwitchTrack, IBrush?>(nameof(OffBrush));
    public static readonly StyledProperty<IBrush?> KnobBrushProperty = AvaloniaProperty.Register<SwitchTrack, IBrush?>(nameof(KnobBrush));

    private static readonly Curve Color = new Bezier(0.25, 0.1, 0.25, 1, 0.25);
    private static readonly Curve Stretch = new Bezier(0.22, 1, 0.36, 1, 0.18);

    static SwitchTrack()
    {
        WidthProperty.OverrideDefaultValue<SwitchTrack>(46);
        HeightProperty.OverrideDefaultValue<SwitchTrack>(28);
    }

    public SwitchTrack()
        : base(3)
    {
    }

    public bool IsOn { get => GetValue(IsOnProperty); set => SetValue(IsOnProperty, value); }

    /// <summary>Đang bị giữ: núm dài ra về phía sắp trượt tới.</summary>
    public bool IsHeld { get => GetValue(IsHeldProperty); set => SetValue(IsHeldProperty, value); }

    public IBrush? OnBrush { get => GetValue(OnBrushProperty); set => SetValue(OnBrushProperty, value); }

    public IBrush? OffBrush { get => GetValue(OffBrushProperty); set => SetValue(OffBrushProperty, value); }

    public IBrush? KnobBrush { get => GetValue(KnobBrushProperty); set => SetValue(KnobBrushProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOnProperty)
        {
            Retarget(0, IsOn ? 1 : 0, Curves.Knob);
            Retarget(1, IsOn ? 1 : 0, Color);
        }
        else if (change.Property == IsHeldProperty)
        {
            Retarget(2, IsHeld ? 1 : 0, Stretch);
        }
        else if (change.Property == OnBrushProperty || change.Property == OffBrushProperty || change.Property == KnobBrushProperty)
        {
            Repaint();
        }
    }

    private protected override LivePainter CreatePainter() => new Painter(OnBrush.ToSk(), OffBrush.ToSk(), KnobBrush.ToSk());

    private sealed record Painter(SKColor On, SKColor Off, SKColor Knob) : LivePainter
    {
        private static readonly BoxShadow[] Shadow = [new() { OffsetY = 2, Blur = 6, Color = Avalonia.Media.Color.FromArgb(51, 0, 0, 0) }, new() { Spread = 0.5, Color = Avalonia.Media.Color.FromArgb(10, 0, 0, 0) }];

        public override double Overflow => 4;

        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
            var (width, height) = ((float)size.Width, (float)size.Height);
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            paint.Color = SkiaTools.Mix(Off, On, values[1]);
            using var track = new SKRoundRect(new SKRect(0, 0, width, height), height / 2);
            canvas.DrawRoundRect(track, paint);

            // Núm 24 × 24 cách mép 2; bị giữ thì dài thành 29, đầu phía mép vẫn đứng yên.
            var knob = height - 4;
            var length = knob + (float)(5 * values[2]);
            var left = 2 + (float)(values[0] * (width - 4 - length));
            using var shape = new SKRoundRect(new SKRect(left, 2, left + length, 2 + knob), knob / 2);
            SkiaTools.Shadow(canvas, shape, Shadow);
            paint.Color = Knob;
            canvas.DrawRoundRect(shape, paint);
        }
    }
}
