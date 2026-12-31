using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Một hình nét của giao diện mới (Styles/Ios/IosIcons.axaml, lưới 20 × 20). Nét phóng theo hình như trong bản mẫu; màu lấy từ Foreground của chỗ đặt nó. Hình vẽ trên lưới 24 (Styles/Icons.axaml) thì đặt Box="24".</summary>
public sealed class Glyph : Control
{
    /// <summary>Hình thì không lật theo hướng đọc, trừ mũi tên chỉ hướng đi.</summary>
    protected override bool BypassFlowDirectionPolicies => !Turns;

    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<Glyph, Geometry?>(nameof(Data));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<Glyph>();
    public static readonly StyledProperty<double> StrokeProperty = AvaloniaProperty.Register<Glyph, double>(nameof(Stroke), 1.7);
    public static readonly StyledProperty<double> BoxProperty = AvaloniaProperty.Register<Glyph, double>(nameof(Box), 20);
    public static readonly StyledProperty<bool> IsFilledProperty = AvaloniaProperty.Register<Glyph, bool>(nameof(IsFilled));

    public static readonly StyledProperty<bool> TurnsProperty = AvaloniaProperty.Register<Glyph, bool>(nameof(Turns));

    static Glyph()
    {
        AffectsRender<Glyph>(DataProperty, ForegroundProperty, StrokeProperty, BoxProperty, IsFilledProperty);
        WidthProperty.OverrideDefaultValue<Glyph>(20);
        HeightProperty.OverrideDefaultValue<Glyph>(20);
    }

    public Glyph() => IsHitTestVisible = false;

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>Độ dày nét, tính trên lưới của hình.</summary>
    public double Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    /// <summary>Cạnh của lưới mà hình được vẽ trên đó.</summary>
    public double Box { get => GetValue(BoxProperty); set => SetValue(BoxProperty, value); }

    /// <summary>Tô đặc thay vì vẽ nét (hình vuông của nút dừng).</summary>
    public bool IsFilled { get => GetValue(IsFilledProperty); set => SetValue(IsFilledProperty, value); }

    /// <summary>Mũi tên sang phải thành sang trái trong giao diện viết từ phải sang.</summary>
    public bool Turns { get => GetValue(TurnsProperty); set => SetValue(TurnsProperty, value); }

    public override void Render(DrawingContext context)
    {
        var side = Math.Min(Bounds.Width, Bounds.Height);
        if (Data is not { } data || side <= 0 || Box <= 0)
        {
            return;
        }

        var scale = side / Box;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation((Bounds.Width - side) / 2, (Bounds.Height - side) / 2)))
        {
            context.DrawGeometry(IsFilled ? Foreground : null, IsFilled ? null : new Pen(Foreground, Stroke, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), data);
        }
    }
}
