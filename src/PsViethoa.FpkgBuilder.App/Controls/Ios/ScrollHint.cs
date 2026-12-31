using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Dải màu nền tan dần ở mép dưới trang, báo rằng bên dưới còn nữa. Cuộn gần tới cuối thì nhạt đi rồi mất. Đặt cạnh trang cuộn, trong cùng một Panel; tự tìm khung cuộn đầu tiên bên cạnh.
/// </summary>
public sealed class ScrollHint : Control
{
    public static readonly StyledProperty<IBrush?> GroundProperty = AvaloniaProperty.Register<ScrollHint, IBrush?>(nameof(Ground));

    private ScrollViewer? _scroll;
    private IBrush? _fade;

    static ScrollHint()
    {
        AffectsRender<ScrollHint>(GroundProperty);
        HeightProperty.OverrideDefaultValue<ScrollHint>(44);
        VerticalAlignmentProperty.OverrideDefaultValue<ScrollHint>(VerticalAlignment.Bottom);
        IsHitTestVisibleProperty.OverrideDefaultValue<ScrollHint>(false);
        OpacityProperty.OverrideDefaultValue<ScrollHint>(0);
    }

    public IBrush? Ground { get => GetValue(GroundProperty); set => SetValue(GroundProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LayoutUpdated += OnLaidOut;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        LayoutUpdated -= OnLaidOut;
        Follow(null);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GroundProperty)
        {
            var color = (Ground as ISolidColorBrush)?.Color ?? default;
            _fade = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(new Color(0, color.R, color.G, color.B), 0), new GradientStop(new Color(70, color.R, color.G, color.B), 0.5), new GradientStop(new Color(205, color.R, color.G, color.B), 1) },
            }.ToImmutable();
        }
    }

    private void OnLaidOut(object? sender, EventArgs e)
    {
        if (_scroll == null && (this.GetVisualParent() as Panel)?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } found)
        {
            Follow(found);
        }
    }

    private void Follow(ScrollViewer? scroll)
    {
        if (_scroll != null)
        {
            _scroll.ScrollChanged -= OnScrolled;
        }

        _scroll = scroll;
        if (_scroll != null)
        {
            _scroll.ScrollChanged += OnScrolled;
            OnScrolled(null, null);
        }
    }

    private void OnScrolled(object? sender, ScrollChangedEventArgs? e)
    {
        var left = _scroll is { } scroll ? scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y : 0;
        // Phần đệm trống ở cuối trang (90 px) không tính là "còn nữa".
        Opacity = Math.Clamp((left - 60) / 60, 0, 1);
    }

    public override void Render(DrawingContext context) => context.FillRectangle(_fade ?? Brushes.Transparent, new Rect(Bounds.Size));
}
