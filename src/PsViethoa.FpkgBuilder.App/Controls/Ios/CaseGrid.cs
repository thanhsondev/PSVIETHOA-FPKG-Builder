using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Kệ hộp game nhiều cột chỉ dựng những hàng đang thấy và nửa màn hình trên dưới, nên 300 game cũng nhẹ như 30. Mọi ô cao bằng nhau. Nằm trong trang tự cuộn (không có khung cuộn riêng). Ô đang giữ bàn phím thì không bao giờ bị bỏ.
/// </summary>
public sealed class CaseGrid : VirtualizingPanel
{
    public static readonly StyledProperty<int> ColumnsProperty = AvaloniaProperty.Register<CaseGrid, int>(nameof(Columns), 6);
    public static readonly StyledProperty<double> ColumnSpacingProperty = AvaloniaProperty.Register<CaseGrid, double>(nameof(ColumnSpacing));
    public static readonly StyledProperty<double> RowSpacingProperty = AvaloniaProperty.Register<CaseGrid, double>(nameof(RowSpacing));

    /// <summary>Khi chưa biết phần nào đang thấy (lần bố cục đầu), dựng đủ cho chừng này px.</summary>
    private const double FirstView = 900;

    private readonly SortedDictionary<int, Control> _built = [];
    private Rect _view = new(0, 0, 0, FirstView);
    private double _width;
    private double _height;

    static CaseGrid() => AffectsMeasure<CaseGrid>(ColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);

    public CaseGrid() => EffectiveViewportChanged += OnViewChanged;

    public int Columns { get => GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }

    public double ColumnSpacing { get => GetValue(ColumnSpacingProperty); set => SetValue(ColumnSpacingProperty, value); }

    public double RowSpacing { get => GetValue(RowSpacingProperty); set => SetValue(RowSpacingProperty, value); }

    private double Pitch => _height + RowSpacing;

    private void OnViewChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (e.EffectiveViewport.Height <= 0)
        {
            return;
        }

        var before = Needed();
        _view = e.EffectiveViewport;
        if (Needed() != before)
        {
            InvalidateMeasure();
        }
    }

    /// <summary>Các ô phải có mặt lúc này: phần đang thấy và nửa màn hình mỗi phía.</summary>
    private (int First, int Last) Needed()
    {
        var count = Items.Count;
        if (count == 0 || Pitch <= RowSpacing)
        {
            return (0, Math.Min(count, Columns) - 1);
        }

        var spare = _view.Height / 2;
        var first = Math.Max(0, (int)Math.Floor((_view.Top - spare) / Pitch));
        var last = Math.Max(first, (int)Math.Floor((_view.Bottom + spare) / Pitch));
        return (Math.Min(count - 1, first * Columns), Math.Min(count - 1, ((last + 1) * Columns) - 1));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 1160 : availableSize.Width;
        _width = Math.Max(1, (width - ((Columns - 1) * ColumnSpacing)) / Columns);
        if (Items.Count == 0)
        {
            Drop(_ => true);
            return default;
        }

        // Hàng đầu cho biết một ô cao bao nhiêu; biết rồi mới tính được cần những ô nào.
        for (var pass = 0; pass < 2; pass++)
        {
            var (first, last) = Needed();
            for (var i = first; i <= last; i++)
            {
                Build(i);
            }

            Drop(index => index < first || index > last);
            var tall = 0d;
            foreach (var control in _built.Values)
            {
                control.Measure(new Size(_width, double.PositiveInfinity));
                tall = Math.Max(tall, control.DesiredSize.Height);
            }

            if (Math.Abs(tall - _height) < 0.1)
            {
                break;
            }

            _height = tall;
        }

        var rows = (Items.Count + Columns - 1) / Columns;
        return new Size(width, (rows * Pitch) - RowSpacing);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (index, control) in _built)
        {
            control.Arrange(Place(index));
        }

        return finalSize;
    }

    private Rect Place(int index) => new(index % Columns * (_width + ColumnSpacing), index / Columns * Pitch, _width, _height);

    // ───────── Dựng và bỏ ─────────

    private Control Build(int index)
    {
        if (_built.TryGetValue(index, out var ready))
        {
            return ready;
        }

        var generator = ItemContainerGenerator!;
        var item = Items[index];
        var control = generator.NeedsContainer(item, index, out var key) ? generator.CreateContainer(item, index, key) : (Control)item!;
        generator.PrepareItemContainer(control, item, index);
        AddInternalChild(control);
        generator.ItemContainerPrepared(control, item, index);
        _built[index] = control;
        return control;
    }

    private void Drop(Func<int, bool> which)
    {
        foreach (var index in _built.Keys.Where(which).ToList())
        {
            var control = _built[index];
            if (control.IsKeyboardFocusWithin && index < Items.Count)
            {
                continue;
            }

            _built.Remove(index);
            ItemContainerGenerator?.ClearItemContainer(control);
            RemoveInternalChild(control);
        }
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(items, e);
        foreach (var control in _built.Values)
        {
            ItemContainerGenerator?.ClearItemContainer(control);
            RemoveInternalChild(control);
        }

        _built.Clear();
        InvalidateMeasure();
    }

    // ───────── Bàn phím và cuộn tới ─────────

    protected override Control? ScrollIntoView(int index)
    {
        if (index < 0 || index >= Items.Count || !IsEffectivelyVisible || _width <= 0)
        {
            return null;
        }

        var control = Build(index);
        control.Measure(new Size(_width, double.PositiveInfinity));
        control.Arrange(Place(index));
        control.BringIntoView();
        return control;
    }

    protected override Control? ContainerFromIndex(int index) => _built.GetValueOrDefault(index);

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (index, control) in _built)
        {
            if (ReferenceEquals(control, container))
            {
                return index;
            }
        }

        return -1;
    }

    protected override IEnumerable<Control>? GetRealizedContainers() => _built.Values;

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var count = Items.Count;
        var at = from is Control control ? IndexFromContainer(control) : -1;
        if (count == 0 || (at < 0 && direction is not (NavigationDirection.First or NavigationDirection.Last)))
        {
            return null;
        }

        var page = Math.Max(1, (int)(_view.Height / Math.Max(1, Pitch))) * Columns;
        var to = direction switch
        {
            NavigationDirection.First => 0,
            NavigationDirection.Last => count - 1,
            NavigationDirection.Next or NavigationDirection.Right => at + 1,
            NavigationDirection.Previous or NavigationDirection.Left => at - 1,
            NavigationDirection.Up => at - Columns,
            // Hàng cuối thiếu ô ngay bên dưới thì tới ô cuối cùng.
            NavigationDirection.Down => at / Columns < (count - 1) / Columns ? Math.Min(count - 1, at + Columns) : at,
            NavigationDirection.PageUp => Math.Max(at % Columns, at - page),
            NavigationDirection.PageDown => Math.Min(count - 1, at + page),
            _ => at,
        };
        if (wrap)
        {
            to = (to + count) % count;
        }

        return to < 0 || to >= count || to == at ? null : ScrollIntoView(to);
    }
}
