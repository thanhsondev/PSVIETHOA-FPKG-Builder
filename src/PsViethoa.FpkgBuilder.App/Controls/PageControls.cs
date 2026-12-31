using System.Collections;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls.Ios;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>Khung ứng dụng gắn lên phần tử bao quanh trang: tên mục đang mở và các thẻ của nó. Thừa kế xuống nên trang nằm đâu cũng đọc được.</summary>
public static class PageFrame
{
    public static readonly AttachedProperty<string?> TitleProperty = AvaloniaProperty.RegisterAttached<Control, string?>("Title", typeof(PageFrame), inherits: true);

    public static readonly AttachedProperty<IEnumerable?> TabsProperty = AvaloniaProperty.RegisterAttached<Control, IEnumerable?>("Tabs", typeof(PageFrame), inherits: true);

    public static readonly AttachedProperty<object?> SelectedTabProperty =
        AvaloniaProperty.RegisterAttached<Control, object?>("SelectedTab", typeof(PageFrame), inherits: true, defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Phần đáy cửa sổ đang có thứ khác nổi lên (việc đang chạy thu nhỏ): thanh nổi của trang phải nằm cao hơn.</summary>
    public static readonly AttachedProperty<double> BottomInsetProperty = AvaloniaProperty.RegisterAttached<Control, double>("BottomInset", typeof(PageFrame), inherits: true);

    public static double GetBottomInset(Control control) => control.GetValue(BottomInsetProperty);

    public static void SetBottomInset(Control control, double value) => control.SetValue(BottomInsetProperty, value);

    public static readonly AttachedProperty<System.Windows.Input.ICommand?> BackCommandProperty = AvaloniaProperty.RegisterAttached<Control, System.Windows.Input.ICommand?>("BackCommand", typeof(PageFrame), inherits: true);

    public static System.Windows.Input.ICommand? GetBackCommand(Control control) => control.GetValue(BackCommandProperty);

    public static void SetBackCommand(Control control, System.Windows.Input.ICommand? value) => control.SetValue(BackCommandProperty, value);

    public static string? GetTitle(Control control) => control.GetValue(TitleProperty);

    public static void SetTitle(Control control, string? value) => control.SetValue(TitleProperty, value);

    public static IEnumerable? GetTabs(Control control) => control.GetValue(TabsProperty);

    public static void SetTabs(Control control, IEnumerable? value) => control.SetValue(TabsProperty, value);

    public static object? GetSelectedTab(Control control) => control.GetValue(SelectedTabProperty);

    public static void SetSelectedTab(Control control, object? value) => control.SetValue(SelectedTabProperty, value);
}

/// <summary>
/// Đầu trang dùng chung: tên trang, các thẻ của trang (PS4 PKG, ZSTD, Save) và bên phải là các nút phụ (Content). Nút chính nằm ở chỗ của việc cần làm,
/// không nằm trên đầu trang. Tên và thẻ mà trang không tự đặt thì lấy từ <see cref="PageFrame"/> do khung ứng dụng gắn quanh trang, nên trang không cần biết nó
/// đang nằm trong cửa sổ hay bố cục nào.
/// </summary>
public class PageHeader : ContentControl
{
    public static readonly Avalonia.Data.Converters.IValueConverter TopMargin = new Avalonia.Data.Converters.FuncValueConverter<double, Thickness>(top => new Thickness(40, top, 40, 0));

    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<PageHeader, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DetailProperty = AvaloniaProperty.Register<PageHeader, string?>(nameof(Detail));

    public static readonly StyledProperty<string?> PlatformProperty = AvaloniaProperty.Register<PageHeader, string?>(nameof(Platform));

    public static readonly DirectProperty<PageHeader, string?> ShownTitleProperty = AvaloniaProperty.RegisterDirect<PageHeader, string?>(nameof(ShownTitle), header => header.ShownTitle);

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    private string? _shownTitle;
    private PillBar? _tabs;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_tabs != null)
        {
            _tabs.Picked -= OnTabPicked;
        }

        _tabs = e.NameScope.Find<PillBar>("PART_Tabs");
        if (_tabs != null)
        {
            _tabs.Picked += OnTabPicked;
        }
    }

    /// <summary>
    /// Thẻ đang mở được thừa kế từ khung xuống đây. Ghi vào chính đầu trang thì chỉ ô sáng đổi chỗ còn trang đứng yên: phải ghi vào phần tử mà khung đã gắn.
    /// </summary>
    private void OnTabPicked(object? sender, EventArgs e)
    {
        if (_tabs?.SelectedItem is { } tab && this.GetVisualAncestors().OfType<Control>().FirstOrDefault(part => part.IsSet(PageFrame.SelectedTabProperty)) is { } frame)
        {
            frame.SetCurrentValue(PageFrame.SelectedTabProperty, tab);
        }
    }

    /// <summary>Tên trang tự đặt, không thì tên mục đang mở của khung.</summary>
    public string? ShownTitle
    {
        get => _shownTitle;
        private set => SetAndRaise(ShownTitleProperty, ref _shownTitle, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleProperty || change.Property == PageFrame.TitleProperty)
        {
            ShownTitle = Title ?? PageFrame.GetTitle(this);
        }
    }

    /// <summary>Chữ mờ cạnh tên trang (số lượng, dung lượng); để trống thì không chiếm chỗ.</summary>
    public string? Detail
    {
        get => GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    /// <summary>"PS5" hoặc "PS4" ở các trang đóng gói, để biết đang làm gói cho máy nào.</summary>
    public string? Platform
    {
        get => GetValue(PlatformProperty);
        set => SetValue(PlatformProperty, value);
    }

}

/// <summary>Chỗ trống của trang hoặc danh sách: icon, một câu nói đang thiếu gì và nút để làm tiếp (Content).</summary>
public class EmptyState : ContentControl
{
    public static readonly StyledProperty<Geometry?> IconProperty = AvaloniaProperty.Register<EmptyState, Geometry?>(nameof(Icon));

    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(Title));

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(Text));

    public Geometry? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }
}

/// <summary>Mức của một thông báo ngắn trong trang.</summary>
public enum NoticeKind
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>Thông báo ngắn nằm trong trang: một câu, một nút làm tiếp (nếu có) và nút đóng. Tự ẩn khi không có chữ.</summary>
public class InfoBar : ContentControl
{
    /// <summary>Nổi trên trang (thông báo chung của cửa sổ) thay vì nằm trong trang.</summary>
    public static readonly StyledProperty<bool> IsFloatingProperty = AvaloniaProperty.Register<InfoBar, bool>(nameof(IsFloating));

    public bool IsFloating
    {
        get => GetValue(IsFloatingProperty);
        set => SetValue(IsFloatingProperty, value);
    }

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<InfoBar, string?>(nameof(Text));

    public static readonly StyledProperty<NoticeKind> KindProperty = AvaloniaProperty.Register<InfoBar, NoticeKind>(nameof(Kind));

    public static readonly StyledProperty<string?> ActionTextProperty = AvaloniaProperty.Register<InfoBar, string?>(nameof(ActionText));

    public static readonly StyledProperty<ICommand?> ActionCommandProperty = AvaloniaProperty.Register<InfoBar, ICommand?>(nameof(ActionCommand));

    public static readonly StyledProperty<ICommand?> CloseCommandProperty = AvaloniaProperty.Register<InfoBar, ICommand?>(nameof(CloseCommand));

    public InfoBar() => UpdateState();

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public NoticeKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public string? ActionText
    {
        get => GetValue(ActionTextProperty);
        set => SetValue(ActionTextProperty, value);
    }

    public ICommand? ActionCommand
    {
        get => GetValue(ActionCommandProperty);
        set => SetValue(ActionCommandProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == KindProperty)
        {
            UpdateState();
        }

        if (change.Property == TextProperty && Kind == NoticeKind.Error && !IsFloating && !string.IsNullOrEmpty(Text))
        {
            // Trang đang cuộn xuống dưới mà lỗi hiện ở trên thì không ai thấy: đợi bố cục xong rồi đưa nó vào tầm nhìn.
            Avalonia.Threading.Dispatcher.UIThread.Post(Reveal, Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>Chỗ hai thanh kính trên cùng che mất khi trang đã cuộn.</summary>
    private const double UnderBars = 150;

    private void Reveal()
    {
        if (IsEffectivelyVisible && this.FindAncestorOfType<ScrollViewer>() is { } scroll && this.TranslatePoint(default, scroll) is { } at && (at.Y < UnderBars || at.Y + Bounds.Height > scroll.Viewport.Height))
        {
            scroll.Offset = scroll.Offset.WithY(Math.Max(0, scroll.Offset.Y + at.Y - UnderBars));
        }
    }

    private void UpdateState()
    {
        IsVisible = !string.IsNullOrEmpty(Text);
        PseudoClasses.Set(":success", Kind == NoticeKind.Success);
        PseudoClasses.Set(":warning", Kind == NoticeKind.Warning);
        PseudoClasses.Set(":error", Kind == NoticeKind.Error);
    }
}

/// <summary>
/// Khung của mọi trang cần PS5. DataContext là một Ps5PageViewModel: chưa có máy thì hiện bước thêm PS5, đang nối thì hiện đang làm gì, lỗi thì hiện lỗi và
/// nút Thử lại, nối xong mới hiện nội dung trang (Content).
/// </summary>
public class ConsoleGate : ContentControl
{
    /// <summary>Nội dung vẫn dùng được khi chưa nối (Cài game đang có hàng chờ): giữ nguyên nội dung, màn hình kết nối do trang tự đặt.</summary>
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<ConsoleGate, bool>(nameof(IsOpen));

    /// <summary>Một dòng dưới thẻ kết nối, vd "Vẫn thả game vào đây được".</summary>
    public static readonly StyledProperty<string?> NoteProperty = AvaloniaProperty.Register<ConsoleGate, string?>(nameof(Note));

    /// <summary>Lối tới những việc không cần PS5, nằm sát đáy khi trang chỉ có màn hình kết nối. Trống thì không hiện gì.</summary>
    public static readonly StyledProperty<object?> AsideProperty = AvaloniaProperty.Register<ConsoleGate, object?>(nameof(Aside));

    private ViewModels.Ps5PageViewModel? _page;

    public object? Aside { get => GetValue(AsideProperty); set => SetValue(AsideProperty, value); }

    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    public string? Note { get => GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty)
        {
            if (_page != null)
            {
                _page.PropertyChanged -= OnPageChanged;
            }

            _page = DataContext as ViewModels.Ps5PageViewModel;
            if (_page != null)
            {
                _page.PropertyChanged += OnPageChanged;
            }

            Refresh();
        }
        else if (change.Property == IsOpenProperty)
        {
            Refresh();
        }
    }

    private void OnPageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModels.Ps5PageViewModel.IsReady) or nameof(ViewModels.Ps5PageViewModel.ShowConnect))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        PseudoClasses.Set(":closed", _page is { IsReady: false } && !IsOpen);
        PseudoClasses.Set(":connect", _page is { ShowConnect: true } && !IsOpen);
        PseudoClasses.Set(":lost", _page is { IsLost: true } && !IsOpen);
    }
}

/// <summary>Chấm nói PS5 có nối được không: chỗ duy nhất trong ứng dụng dùng chấm màu.</summary>
public class ConsoleBadge : Avalonia.Controls.Primitives.TemplatedControl
{
    public static readonly StyledProperty<ViewModels.DotKind> DotProperty = AvaloniaProperty.Register<ConsoleBadge, ViewModels.DotKind>(nameof(Dot));

    public ViewModels.DotKind Dot
    {
        get => GetValue(DotProperty);
        set => SetValue(DotProperty, value);
    }
}

/// <summary>Chấm trạng thái: xanh = tốt, vàng = cần chú ý, đỏ = lỗi, màu nhấn = đang chạy, xám = chưa biết.</summary>
public class StatusDot : Avalonia.Controls.Primitives.TemplatedControl
{
    public static readonly StyledProperty<ViewModels.DotKind> KindProperty = AvaloniaProperty.Register<StatusDot, ViewModels.DotKind>(nameof(Kind));

    public ViewModels.DotKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KindProperty)
        {
            PseudoClasses.Set(":ok", Kind == ViewModels.DotKind.Ok);
            PseudoClasses.Set(":warn", Kind == ViewModels.DotKind.Warn);
            PseudoClasses.Set(":bad", Kind == ViewModels.DotKind.Bad);
            PseudoClasses.Set(":busy", Kind == ViewModels.DotKind.Busy);
        }
    }
}
