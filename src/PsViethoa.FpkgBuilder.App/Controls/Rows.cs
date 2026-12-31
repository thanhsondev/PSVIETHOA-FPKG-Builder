using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>Xếp các hàng của một thẻ và kẻ đường 0,5 px giữa hai hàng đang hiện, bắt đầu từ chữ chứ không từ mép thẻ.</summary>
public sealed class RowStack : StackPanel
{
    public static readonly StyledProperty<double> InsetProperty = AvaloniaProperty.Register<RowStack, double>(nameof(Inset), 20);

    public static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<RowStack, IBrush?>(nameof(Line));

    private readonly LineLayer _lines;

    public RowStack()
    {
        Bind(LineProperty, Resources.GetResourceObservable("IosLine"));
        // Panel không cho vẽ đè, nên các đường kẻ nằm ở một lớp riêng, luôn đứng sau cùng trong danh sách con để không lệch thứ tự hàng.
        _lines = new LineLayer(this);
        VisualChildren.Add(_lines);
    }

    /// <summary>Chỗ chữ của hàng bắt đầu.</summary>
    public double Inset
    {
        get => GetValue(InsetProperty);
        set => SetValue(InsetProperty, value);
    }

    public IBrush? Line
    {
        get => GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        _lines.Measure(size);
        _lines.Arrange(new Rect(size));
        _lines.InvalidateVisual();
        return size;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == InsetProperty || change.Property == LineProperty)
        {
            _lines?.InvalidateVisual();
        }
    }

    private sealed class LineLayer : Control
    {
        private readonly RowStack _owner;

        public LineLayer(RowStack owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            var first = true;
            foreach (var child in _owner.Children)
            {
                if (!child.IsVisible)
                {
                    continue;
                }

                if (!first && _owner.Line is { } line)
                {
                    context.FillRectangle(line, new Rect(_owner.Inset, child.Bounds.Top, Math.Max(0, Bounds.Width - _owner.Inset), 0.5));
                }

                first = false;
            }
        }
    }
}

/// <summary>
/// Một hàng thiết lập cao 50: tên ở trái, bên phải là giá trị, công tắc hay nút. Có <see cref="Command"/> thì cả hàng bấm được và có mũi tên. Lời giải thích dài
/// nằm sau nút "i" (<see cref="Info"/>), không nằm dưới từng hàng.
/// </summary>
public class Row : HeaderedContentControl
{
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty)
        {
            PseudoClasses.Set(":value", !string.IsNullOrEmpty(Value));
        }
        else if (change.Property == CommandProperty || change.Property == ContentProperty || change.Property == IsEffectivelyEnabledProperty)
        {
            ShowIdle();
        }
    }

    private Control? _lead;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _lead = e.NameScope.Find<Control>("PART_Lead");
        _whole = e.NameScope.Find<Button>("PART_Whole");
        ShowIdle();
        if (_whole != null)
        {
            _whole.PropertyChanged += (_, change) =>
            {
                if (change.Property == IsEffectivelyEnabledProperty)
                {
                    ShowIdle();
                }
            };
        }
    }

    private Button? _whole;

    /// <summary>Hàng chỉ có lệnh mà lệnh chưa chạy được thì mờ đi, như một nút: để sáng thì bấm mãi không thấy gì.</summary>
    private void ShowIdle() => PseudoClasses.Set(":idle", IsEffectivelyEnabled && Content == null && Command != null && _whole is { IsEffectivelyEnabled: false });

    /// <summary>Ngôn ngữ nào cũng vừa: tên chiếm nhiều nhất hai phần ba hàng rồi xuống dòng, thanh chọn hay hộp chọn rộng quá thì nằm ở hàng dưới.</summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (_lead != null && !double.IsInfinity(availableSize.Width))
        {
            var room = availableSize.Width - Padding.Left - Padding.Right;
            _lead.MaxWidth = Math.Max(120, Content == null && string.IsNullOrEmpty(Value) ? room - 40 : room * 0.66);
            if (Content is Ios.PillBar or ComboBox or Panel { Children: [.., Ios.PillBar] } && Content is Control pill)
            {
                pill.Measure(Size.Infinity);
                _lead.Measure(Size.Infinity);
                PseudoClasses.Set(":stacked", _lead.DesiredSize.Width + (string.IsNullOrEmpty(Info) ? 0 : 36) + 16 + pill.DesiredSize.Width > room);
            }
            else if (Content is Control content and not Grid)
            {
                // Nút và ô số không co lại được: tên và dòng phụ xuống dòng nhường chỗ, nếu không nút cuối bị đẩy ra khỏi thẻ.
                content.Measure(Size.Infinity);
                var wanted = content is TextBox ? content.MinWidth + content.Margin.Left + content.Margin.Right : content.DesiredSize.Width;
                _lead.MaxWidth = Math.Max(room * 0.3, Math.Min(_lead.MaxWidth, room - wanted - (string.IsNullOrEmpty(Info) ? 0 : 36) - 16));
            }
        }

        return base.MeasureOverride(availableSize);
    }

    /// <summary>Dòng phụ dưới tên, chỉ khi thiếu nó thì hiểu sai.</summary>
    public static readonly StyledProperty<string?> DetailProperty = AvaloniaProperty.Register<Row, string?>(nameof(Detail));

    public static readonly StyledProperty<string?> InfoProperty = AvaloniaProperty.Register<Row, string?>(nameof(Info));

    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<Row, string?>(nameof(Value));

    public static readonly StyledProperty<ICommand?> CommandProperty = AvaloniaProperty.Register<Row, ICommand?>(nameof(Command));

    public static readonly StyledProperty<object?> CommandParameterProperty = AvaloniaProperty.Register<Row, object?>(nameof(CommandParameter));

    public static readonly StyledProperty<Geometry?> IconProperty = AvaloniaProperty.Register<Row, Geometry?>(nameof(Icon));

    public string? Detail
    {
        get => GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    public string? Info
    {
        get => GetValue(InfoProperty);
        set => SetValue(InfoProperty, value);
    }

    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    public Geometry? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }
}

/// <summary>Các hàng ít dùng, gấp sau một hàng "Nâng cao" và mở ngay tại chỗ.</summary>
public class MoreRows : HeaderedContentControl
{
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<MoreRows, bool>(nameof(IsOpen), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    /// <summary>Bao nhiêu mục bên trong đang khác mặc định, hoặc một câu tóm tắt.</summary>
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<MoreRows, string?>(nameof(Value));

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }
}

/// <summary>Thẻ có nhãn nằm ngoài phía trên; ở đầu kia của nhãn là một giá trị (<see cref="Note"/>) hoặc một nút (<see cref="Action"/>).</summary>
public class Group : HeaderedContentControl
{
    public static readonly StyledProperty<string?> NoteProperty = AvaloniaProperty.Register<Group, string?>(nameof(Note));

    public static readonly StyledProperty<object?> ActionProperty = AvaloniaProperty.Register<Group, object?>(nameof(Action));

    public string? Note
    {
        get => GetValue(NoteProperty);
        set => SetValue(NoteProperty, value);
    }

    public object? Action
    {
        get => GetValue(ActionProperty);
        set => SetValue(ActionProperty, value);
    }
}

/// <summary>Giữ cột kết quả đứng yên trong lúc cột bên trái cuộn: cột trượt theo vùng cuộn tới hết chiều cao của khung chứa nó.</summary>
public static class Sticky
{
    public static readonly AttachedProperty<bool> IsOnProperty = AvaloniaProperty.RegisterAttached<Control, bool>("IsOn", typeof(Sticky));

    static Sticky() => IsOnProperty.Changed.AddClassHandler<Control>((control, change) =>
    {
        if (change.GetNewValue<bool>())
        {
            control.AttachedToVisualTree += (_, _) => Attach(control);
        }
    });

    public static bool GetIsOn(Control control) => control.GetValue(IsOnProperty);

    public static void SetIsOn(Control control, bool value) => control.SetValue(IsOnProperty, value);

    private static void Attach(Control control)
    {
        PageScroll? page = null;
        for (var parent = control.Parent; parent != null && page == null; parent = parent.Parent)
        {
            page = parent as PageScroll;
        }

        if (page?.Scroll is not { } scroll)
        {
            return;
        }

        void Move(object? sender, EventArgs e)
        {
            if (control.Parent is not Control frame || frame.TranslatePoint(default, scroll) is not { } top)
            {
                return;
            }

            // Khung chứa đã trôi lên quá lề trên của trang bao nhiêu thì cột đi xuống bấy nhiêu.
            var gone = Math.Max(0, page.ContentTop - top.Y);
            var y = Math.Min(gone, Math.Max(0, frame.Bounds.Height - control.Bounds.Height));
            if (control.RenderTransform is TranslateTransform move)
            {
                move.Y = y;
            }
            else if (y > 0)
            {
                control.RenderTransform = new TranslateTransform(0, y);
            }
        }

        scroll.ScrollChanged += Move;
        control.DetachedFromVisualTree += Off;

        void Off(object? sender, VisualTreeAttachmentEventArgs e)
        {
            scroll.ScrollChanged -= Move;
            control.DetachedFromVisualTree -= Off;
        }
    }
}

/// <summary>
/// Thanh trên cùng: phần giữa nằm đúng giữa cửa sổ khi còn đủ chỗ; cửa sổ hẹp thì nó né sang bên trống thay vì đè lên hai đầu.
/// </summary>
public sealed class BarPanel : Panel
{
    private const double Gap = 12;

    /// <summary>Bề rộng cần có để không phần nào đè lên phần nào, theo lượt bố cục vừa rồi.</summary>
    public double Needs => Children.Sum(child => child.DesiredSize.Width) + Gap * (Children.Count - 1);

    /// <summary>Phần bên trái dài tới mức đẩy phần giữa lệch sang phải.</summary>
    public bool IsLeftCrowding(double width) =>
        Children is [var left, var middle, var right] && left.DesiredSize.Width + Gap > Math.Min((width - middle.DesiredSize.Width) / 2, width - right.DesiredSize.Width - Gap - middle.DesiredSize.Width) + 0.5;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        }

        return new Size(double.IsInfinity(availableSize.Width) ? Children.Sum(child => child.DesiredSize.Width) : availableSize.Width, Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [var left, var middle, var right])
        {
            return base.ArrangeOverride(finalSize);
        }

        Place(left, 0, left.DesiredSize.Width);
        Place(right, finalSize.Width - right.DesiredSize.Width, right.DesiredSize.Width);
        var width = middle.DesiredSize.Width;
        var x = Math.Max(left.DesiredSize.Width + Gap, Math.Min((finalSize.Width - width) / 2, finalSize.Width - right.DesiredSize.Width - Gap - width));
        Place(middle, x, width);
        return finalSize;

        void Place(Control child, double at, double size) => child.Arrange(new Rect(at, (finalSize.Height - child.DesiredSize.Height) / 2, size, child.DesiredSize.Height));
    }
}
