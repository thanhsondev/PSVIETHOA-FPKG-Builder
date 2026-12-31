using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Mixins;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Thanh chọn dạng viên: ô nền trượt và đổi bề rộng tới mục đang chọn. Bấm là chọn ngay lúc chạm xuống, giữ rồi kéo ngang thì chọn theo tay; phím mũi tên, Home, End cũng chọn. Đổi trong lúc ô nền
/// còn đang trượt thì nó quay sang chỗ mới từ nơi đang đứng.
/// </summary>
[TemplatePart("PART_Thumb", typeof(PillThumb))]
[TemplatePart("PART_ItemsPresenter", typeof(ItemsPresenter))]
[PseudoClasses(":compact")]
public class PillBar : SelectingItemsControl
{
    public static readonly StyledProperty<bool> CompactProperty = AvaloniaProperty.Register<PillBar, bool>(nameof(Compact));

    public static readonly StyledProperty<bool> AllowsNoneProperty = AvaloniaProperty.Register<PillBar, bool>(nameof(AllowsNone));

    /// <summary>Người dùng vừa chọn một mục bằng chuột, kéo hay phím; không báo khi giá trị đổi từ nơi khác.</summary>
    public event EventHandler? Picked;

    private PillThumb? _thumb;
    private bool _dragging;
    private bool _placed;

    static PillBar()
    {
        SelectionModeProperty.OverrideDefaultValue<PillBar>(SelectionMode.AlwaysSelected);
        KeyboardNavigation.TabNavigationProperty.OverrideDefaultValue<PillBar>(KeyboardNavigationMode.Once);
        SelectedIndexProperty.Changed.AddClassHandler<PillBar>((bar, _) => bar.PlaceThumb(true));
        CompactProperty.Changed.AddClassHandler<PillBar>((bar, change) => bar.OnCompactChanged(change.GetNewValue<bool>()));
        AllowsNoneProperty.Changed.AddClassHandler<PillBar>((bar, change) => bar.SelectionMode = change.GetNewValue<bool>() ? SelectionMode.Single : SelectionMode.AlwaysSelected);
    }

    /// <summary>Cỡ nhỏ (32 px, chữ 13) đặt trong trang và trong thẻ.</summary>
    public bool Compact
    {
        get => GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    /// <summary>
    /// Có thể không mục nào sáng, khi giá trị thật nằm ngoài các mục (mức nén tự đặt). Mặc định thanh luôn giữ một mục được chọn: đưa -1 vào thì nó nhảy về mục đầu
    /// và ghi ngược giá trị đó vào nơi nó buộc tới. Đặt thuộc tính này TRƯỚC SelectedIndex trong AXAML.
    /// </summary>
    public bool AllowsNone
    {
        get => GetValue(AllowsNoneProperty);
        set => SetValue(AllowsNoneProperty, value);
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new PillItem();

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey) => NeedsContainer<PillItem>(item, out recycleKey);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);
        if (container is PillItem pill)
        {
            pill.SetCompact(Compact);
            if (item is not Control && !pill.IsSet(PillItem.HeaderProperty))
            {
                pill.SetCurrentValue(PillItem.HeaderProperty, item);
            }
        }
    }

    private void OnCompactChanged(bool compact)
    {
        PseudoClasses.Set(":compact", compact);
        foreach (var item in GetRealizedContainers().OfType<PillItem>())
        {
            item.SetCompact(compact);
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _thumb = e.NameScope.Find<PillThumb>("PART_Thumb");
        _placed = false;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _placed = false;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Chữ hay bề rộng vừa đổi (đổi tiếng, đổi cỡ): ô nền tới ngay chỗ mới. Đang trượt thì đích đổi mà không dừng.
        var size = base.ArrangeOverride(finalSize);
        PlaceThumb(false);
        return size;
    }

    /// <summary>Đặt ô nền sau mục đang chọn.</summary>
    private void PlaceThumb(bool animate)
    {
        if (_thumb == null)
        {
            return;
        }

        if (ContainerFromIndex(SelectedIndex) is not Control { IsVisible: true, Bounds.Width: > 0 } item || item.TranslatePoint(default, _thumb) is not { } at)
        {
            _thumb.Hide();
            _placed = false;
            return;
        }

        _thumb.GoTo(new Rect(at, item.Bounds.Size), animate && _placed);
        _placed = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.Handled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && ItemAt(e.GetPosition(this)) is { } item)
        {
            e.Handled = true;
            e.PreventGestureRecognition();
            Pick(item, false);
            _dragging = true;
            e.Pointer.Capture(this);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging && ItemAt(e.GetPosition(this)) is { } item)
        {
            Pick(item, false);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndDrag(e.Pointer);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag(null);
    }

    private void EndDrag(IPointer? pointer)
    {
        if (_dragging)
        {
            _dragging = false;
            pointer?.Capture(null);
        }
    }

    /// <summary>Mục nằm dưới hoặc gần nhất theo chiều ngang, để kéo lệch lên xuống vẫn chọn được.</summary>
    private PillItem? ItemAt(Point point)
    {
        PillItem? best = null;
        var nearest = double.MaxValue;
        foreach (var item in GetRealizedContainers().OfType<PillItem>())
        {
            if (item is { IsEffectivelyEnabled: true, IsVisible: true } && item.TranslatePoint(default, this) is { } at)
            {
                var distance = point.X < at.X ? at.X - point.X : Math.Max(0, point.X - at.X - item.Bounds.Width);
                if (distance < nearest)
                {
                    (nearest, best) = (distance, item);
                }
            }
        }

        return best;
    }

    private void Pick(PillItem item, bool focus)
    {
        var index = IndexFromContainer(item);
        if (index >= 0 && index != SelectedIndex)
        {
            SelectedIndex = index;
            Picked?.Invoke(this, EventArgs.Empty);
        }

        if (focus)
        {
            item.Focus(NavigationMethod.Directional);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None && ItemCount > 0)
        {
            var step = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Home => int.MinValue, Key.End => int.MaxValue, _ => 0 };
            if (step is 1 or -1 && FlowDirection == Avalonia.Media.FlowDirection.RightToLeft)
            {
                step = -step;
            }

            if (step != 0)
            {
                var all = Enumerable.Range(0, ItemCount).Select(ContainerFromIndex).OfType<PillItem>().Where(i => i is { IsEffectivelyEnabled: true, IsVisible: true }).ToList();
                var at = all.FindIndex(i => i.IsSelected);
                var next = step switch { int.MinValue => 0, int.MaxValue => all.Count - 1, _ when at < 0 => step > 0 ? 0 : all.Count - 1, _ => (at + step + all.Count) % Math.Max(1, all.Count) };
                if (all.Count > 0)
                {
                    Pick(all[next], true);
                    e.Handled = true;
                }
            }
        }

        base.OnKeyDown(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(PillBar owner) : SelectingItemsControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tab;
    }
}

/// <summary>Một mục của <see cref="PillBar"/>.</summary>
[PseudoClasses(":selected", ":pressed", ":compact", ":glyph", ":divider")]
public class PillItem : ContentControl, ISelectable
{
    public static readonly StyledProperty<object?> HeaderProperty = AvaloniaProperty.Register<PillItem, object?>(nameof(Header));

    public static readonly StyledProperty<Geometry?> IconProperty = AvaloniaProperty.Register<PillItem, Geometry?>(nameof(Icon));

    public static readonly StyledProperty<double> IconHeightProperty = AvaloniaProperty.Register<PillItem, double>(nameof(IconHeight), 11);

    public static readonly StyledProperty<Geometry?> GlyphProperty = AvaloniaProperty.Register<PillItem, Geometry?>(nameof(Glyph));

    public static readonly StyledProperty<bool> HasDividerProperty = AvaloniaProperty.Register<PillItem, bool>(nameof(HasDivider));

    public static readonly StyledProperty<bool> IsSelectedProperty = SelectingItemsControl.IsSelectedProperty.AddOwner<PillItem>();

    static PillItem()
    {
        SelectableMixin.Attach<PillItem>(IsSelectedProperty);
        PressedMixin.Attach<PillItem>();
        FocusableProperty.OverrideDefaultValue<PillItem>(true);
        IsSelectedProperty.Changed.AddClassHandler<PillItem>((item, _) => item.UpdateTabStop());
    }

    public PillItem() => UpdateTabStop();

    public object? Header
    {
        get => GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>Hình tô đặc đứng trước chữ (chữ PS5, PS4).</summary>
    public Geometry? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public double IconHeight
    {
        get => GetValue(IconHeightProperty);
        set => SetValue(IconHeightProperty, value);
    }

    /// <summary>Hình nét đứng trước chữ (Styles/Ios/IosIcons.axaml): 18 px, ở cỡ nhỏ 17 px; mục đang chọn thì hình có màu nhấn.</summary>
    public Geometry? Glyph
    {
        get => GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>Kẻ một vạch mảnh trước mục này, tách nhóm mà không đổi số thứ tự của các mục.</summary>
    public bool HasDivider
    {
        get => GetValue(HasDividerProperty);
        set => SetValue(HasDividerProperty, value);
    }

    public bool IsSelected
    {
        get => GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GlyphProperty)
        {
            PseudoClasses.Set(":glyph", Glyph != null);
        }
        else if (change.Property == HasDividerProperty)
        {
            PseudoClasses.Set(":divider", HasDivider);
        }
    }

    /// <summary>Tab chỉ dừng ở mục đang chọn; giữa các mục thì dùng phím mũi tên.</summary>
    private void UpdateTabStop() => SetCurrentValue(IsTabStopProperty, IsSelected);

    internal void SetCompact(bool compact) => PseudoClasses.Set(":compact", compact);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(PillItem owner) : ContentControlAutomationPeer(owner), ISelectionItemProvider
    {
        private PillBar? Bar => owner.FindLogicalAncestorOfType<PillBar>();

        public bool IsSelected => owner.IsSelected;

        public ISelectionProvider? SelectionContainer => Bar is { } bar ? ControlAutomationPeer.CreatePeerForElement(bar).GetProvider<ISelectionProvider>() : null;

        public void AddToSelection() => Select();

        public void RemoveFromSelection()
        {
        }

        public void Select()
        {
            if (Bar is { } bar && bar.IndexFromContainer(owner) is >= 0 and var index)
            {
                bar.SelectedIndex = index;
            }
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;

        /// <summary>Tên đặt sẵn, không có thì là chữ của mục; mục chỉ có hình thì phải đặt AutomationProperties.Name.</summary>
        protected override string? GetNameCore() => AutomationProperties.GetName(owner) is { Length: > 0 } name ? name : owner.Header as string ?? base.GetNameCore();
    }
}

/// <summary>
/// Ô nền của <see cref="PillBar"/>, vẽ trên luồng dựng hình. Hai mép trái phải là hai lò xo riêng: mép ở phía đang đi tới dẫn trước, mép kia theo sau, nên ô nền giãn ra một chút rồi gọn lại. (Ý của mép dẫn
/// trước lấy từ segmented-control của affectui, giấy phép MIT.)
/// </summary>
public sealed class PillThumb : LiveControl
{
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<PillThumb, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<BoxShadows> ShadowProperty = AvaloniaProperty.Register<PillThumb, BoxShadows>(nameof(Shadow));

    private const int Left = 0, Right = 1, Top = 2, Bottom = 3, Shown = 4;

    // Mép dẫn trước nhanh hơn, mép theo sau chậm hơn một chút so với Curves.Glide (0,37).
    private static readonly Curve Leading = new Spring(0.33);
    private static readonly Curve Trailing = new Spring(0.40);

    public PillThumb()
        : base(5)
    {
    }

    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public BoxShadows Shadow { get => GetValue(ShadowProperty); set => SetValue(ShadowProperty, value); }

    private Rect _at;

    internal void GoTo(Rect place, bool animate)
    {
        if (place == _at && TargetOf(Shown) > 0)
        {
            return;
        }

        var right = place.X + place.Width > _at.Right;
        _at = place;
        Retarget(Left, place.X, animate ? right ? Trailing : Leading : null);
        Retarget(Right, place.Right, animate ? right ? Leading : Trailing : null);
        Retarget(Top, place.Y, null);
        Retarget(Bottom, place.Bottom, null);
        Retarget(Shown, 1, null);
    }

    internal void Hide() => Retarget(Shown, 0, null);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FillProperty || change.Property == ShadowProperty)
        {
            Repaint();
        }
    }

    private protected override LivePainter CreatePainter() => new Painter(Fill.ToSk(), Shadow.ToArray(), Shadow.Reach());

    private sealed record Painter(SKColor Fill, BoxShadow[] Shadows, double Reach) : LivePainter
    {
        public override double Overflow => Reach;

        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
            if (values[Shown] <= 0 || values[Right] <= values[Left])
            {
                return;
            }

            var rect = new SKRect((float)values[Left], (float)values[Top], (float)values[Right], (float)values[Bottom]);
            using var shape = new SKRoundRect(rect, Math.Min(rect.Width, rect.Height) / 2);
            SkiaTools.Shadow(canvas, shape, Shadows);
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            paint.Color = Fill;
            canvas.DrawRoundRect(shape, paint);
        }
    }
}
