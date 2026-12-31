using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Ảnh thật của đời máy PS5, đứng yên, đèn xanh, nằm ở phía phải của thẻ, chân máy bị mép dưới cắt. Cùng ảnh và cùng cách đứng với <see cref="ConsoleStage"/>. Chưa rõ đời máy thì ba máy nhỏ đứng cạnh nhau.</summary>
public sealed class ConsolePortrait : Control
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<ConsoleModel> ModelProperty = AvaloniaProperty.Register<ConsolePortrait, ConsoleModel>(nameof(Model));

    static ConsolePortrait()
    {
        AffectsRender<ConsolePortrait>(ModelProperty, FlowDirectionProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<ConsolePortrait>(false);
    }

    public ConsolePortrait() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public ConsoleModel Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

    public override void Render(DrawingContext context) => context.Custom(new Operation(new Rect(Bounds.Size), Model, ActualThemeVariant == ThemeVariant.Dark, FlowDirection == FlowDirection.RightToLeft));

    private sealed class Operation(Rect area, ConsoleModel model, bool dark, bool onLeft) : ICustomDrawOperation
    {
        public Rect Bounds => area;

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => other is Operation same && same.Bounds == Bounds && same.Key == Key;

        private (ConsoleModel, bool, bool) Key => (model, dark, onLeft);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
            {
                return;
            }

            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var count = canvas.Save();
            canvas.ClipRect(area.ToSKRect());

            // Thẻ rộng: máy đứng trọn trong thẻ. Thẻ hẹp (bốn cột): máy lùi sang phải cho mép thẻ cắt bớt, chừa chỗ cho chữ. Đọc từ phải sang trái thì chữ ở bên phải nên máy đứng bên trái, hình không lật.
            const float scene = 190;
            var inset = area.Width < 340 ? 34 : scene / 2;
            var centre = onLeft ? inset : (float)area.Width - inset;
            canvas.Translate(centre - (scene / 2), 0);
            ConsoleStage.DrawStill(canvas, new Size(scene, area.Height), model, dark);
            canvas.RestoreToCount(count);
        }

        public void Dispose()
        {
        }
    }
}
