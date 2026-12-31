using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Trang cuộn: nội dung nằm giữa cửa sổ và cuộn dưới thanh kính, đầu trang (thanh chọn nhỏ hoặc tên trang) không cuộn theo mà dừng lại ngay dưới thanh kính. Giữa hai
/// lớp là một dải màu nền nên không có gì lộ ra khi trôi qua dưới thanh.
/// </summary>
public class PageScroll : HeaderedContentControl
{
    /// <summary>Đầu trang nằm ở đây khi chưa cuộn, và dừng ở <see cref="StickTopProperty"/> khi cuộn.</summary>
    public static readonly StyledProperty<double> HeaderTopProperty = AvaloniaProperty.Register<PageScroll, double>(nameof(HeaderTop), 98);

    public static readonly StyledProperty<double> StickTopProperty = AvaloniaProperty.Register<PageScroll, double>(nameof(StickTop), 74);

    /// <summary>Khoảng trống giữa đầu trang và nội dung.</summary>
    public static readonly StyledProperty<double> GapProperty = AvaloniaProperty.Register<PageScroll, double>(nameof(Gap), 24);

    private ScrollViewer? _scroll;
    private Control? _body;
    private Control? _header;
    private Ios.ScrollEdge? _fade;
    private readonly TranslateTransform _move = new();

    public double HeaderTop
    {
        get => GetValue(HeaderTopProperty);
        set => SetValue(HeaderTopProperty, value);
    }

    public double StickTop
    {
        get => GetValue(StickTopProperty);
        set => SetValue(StickTopProperty, value);
    }

    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public ScrollViewer? Scroll => _scroll;

    /// <summary>Nội dung bắt đầu từ đây khi chưa cuộn.</summary>
    public double ContentTop { get; private set; } = 100;

    public static readonly DirectProperty<PageScroll, double> ListHeightProperty = AvaloniaProperty.RegisterDirect<PageScroll, double>(nameof(ListHeight), page => page.ListHeight);

    private double _listHeight = 480;

    /// <summary>Chiều cao tối đa của một danh sách dài trong trang: vừa khung nhìn để nó tự cuộn và chỉ dựng những hàng đang thấy.</summary>
    public double ListHeight
    {
        get => _listHeight;
        private set => SetAndRaise(ListHeightProperty, ref _listHeight, value);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        ListHeight = Math.Max(280, finalSize.Height - ContentTop - 130);
        return base.ArrangeOverride(finalSize);
    }

    public void ToTop()
    {
        if (_scroll != null)
        {
            _scroll.Offset = default;
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _scroll = e.NameScope.Find<ScrollViewer>("PART_Scroll");
        _header = e.NameScope.Find<Control>("PART_Header");
        _body = e.NameScope.Find<Control>("PART_ContentPresenter");
        _fade = e.NameScope.Find<Ios.ScrollEdge>("PART_Fade");
        if (_header != null)
        {
            _header.RenderTransform = _move;
            _header.SizeChanged += (_, _) => Fit();
        }

        if (_scroll != null)
        {
            _scroll.ScrollChanged += (_, _) => _move.Y = -Math.Min(Math.Max(0, HeaderTop - StickTop), _scroll.Offset.Y);
        }

        Fit();
    }

    private void Fit()
    {
        if (_body == null || _fade == null)
        {
            return;
        }

        var height = Header == null ? 0 : _header?.Bounds.Height ?? 0;
        ContentTop = height > 0 ? HeaderTop + height + Gap : 100;
        _body.Margin = new Thickness(40, ContentTop, 40, 90);
        _fade.Height = height > 0 ? StickTop + height + 46 : 104;
        _fade.SolidTo = height > 0 ? StickTop + height + 8 : 60;
    }
}
