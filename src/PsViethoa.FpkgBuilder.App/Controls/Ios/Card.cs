using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Thẻ: nền bo tròn có bóng. Dùng thay Border có BoxShadow ở mọi chỗ của giao diện mới: Avalonia nhoè mỗi bóng trong một lớp riêng và mỗi lớp cắt ngang lượt vẽ của cả cửa sổ, vài thẻ là hết ngân sách 8,3 ms của màn hình 120 Hz;
/// ở đây bóng vẽ bằng đường tắt có sẵn của Skia cho hình chữ nhật bo tròn, gần như không tốn gì và nhìn giống hệt.
/// </summary>
public class Card : Decorator
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty = Border.BackgroundProperty.AddOwner<Card>();
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner<Card>();
    public static readonly StyledProperty<BoxShadows> ShadowProperty = AvaloniaProperty.Register<Card, BoxShadows>(nameof(Shadow));

    static Card() => AffectsRender<Card>(BackgroundProperty, CornerRadiusProperty, ShadowProperty);

    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }

    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    public BoxShadows Shadow { get => GetValue(ShadowProperty); set => SetValue(ShadowProperty, value); }

    public override void Render(DrawingContext context)
    {
        var area = new Rect(Bounds.Size);
        var corner = Math.Min(CornerRadius.TopLeft, Math.Min(area.Width, area.Height) / 2);
        ShadowDraw.Draw(context, area, corner, Shadow, false);
        context.DrawRectangle(Background, null, new RoundedRect(area, corner));
        ShadowDraw.Draw(context, area, corner, Shadow, true);
    }
}

/// <summary>Bóng của hình chữ nhật bo tròn, vẽ thẳng bằng Skia. Xem <see cref="Card"/>.</summary>
internal static class ShadowDraw
{
    /// <summary><paramref name="inset"/> = các vạch sáng nằm trong mép (inset, không nhoè), vẽ sau nền; không thì các bóng ở ngoài, vẽ trước nền.</summary>
    public static void Draw(DrawingContext context, Rect area, double corner, BoxShadows shadows, bool inset)
    {
        for (var i = 0; i < shadows.Count; i++)
        {
            if (shadows[i].IsInset == inset && shadows[i] != default && area is { Width: > 0, Height: > 0 })
            {
                context.Custom(new Operation(area, (float)corner, shadows, inset));
                return;
            }
        }
    }

    private sealed class Operation(Rect area, float corner, BoxShadows shadows, bool inset) : ICustomDrawOperation
    {
        private readonly BoxShadow[] _shadows = shadows.ToArray();

        public Rect Bounds { get; } = inset ? area : area.Inflate(shadows.Reach());

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => other is Operation same && same.Bounds == Bounds && same._shadows.AsSpan().SequenceEqual(_shadows);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
            {
                return;
            }

            using var lease = feature.Lease();
            using var shape = new SKRoundRect(area.ToSk(), corner);
            if (inset)
            {
                SkiaTools.InnerLines(lease.SkCanvas, shape, _shadows, lease.CurrentOpacity);
            }
            else
            {
                SkiaTools.Shadow(lease.SkCanvas, shape, _shadows, lease.CurrentOpacity);
            }
        }

        public void Dispose()
        {
        }
    }
}
