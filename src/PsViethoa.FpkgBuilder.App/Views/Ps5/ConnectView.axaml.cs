using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Controls.Ios;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Màn hình "Kết nối PS5" (<see cref="ConnectViewModel"/>). Đứng giữa trang khi chưa có PS5 nào trả lời, hoặc thu gọn vào cột phải của Cài game khi hàng chờ đang có mục. Chỉ khi đang được nhìn thấy mới tự tìm và tự hỏi máy.
/// </summary>
public partial class ConnectView : UserControl
{
    public static readonly StyledProperty<bool> IsCompactProperty = AvaloniaProperty.Register<ConnectView, bool>(nameof(IsCompact));

    /// <summary>Một dòng dưới thẻ.</summary>
    public static readonly StyledProperty<string?> NoteProperty = AvaloniaProperty.Register<ConnectView, string?>(nameof(Note));

    /// <summary>Phần thẻ dưới cảnh PS5 cao nhất chừng này: cửa sổ thấp thì cảnh thu lại để nút không bị đẩy ra ngoài.</summary>
    private const double Rest = 470;

    private ConnectViewModel? _model;
    private bool _isWatching;

    public ConnectView()
    {
        InitializeComponent();
        // Tấm báo lỗi nói về trang chứa màn hình này; chưa biết trang nào thì để trống, đừng nhận nhầm ConnectViewModel của phần còn lại.
        Broken.DataContext = null;
        Stage.IsLive = false;
        Card.PointerMoved += (_, e) =>
        {
            var at = e.GetPosition(Card);
            Stage.Look((at.X / Math.Max(1, Card.Bounds.Width)) - 0.5, (at.Y / Math.Max(1, Card.Bounds.Height)) - 0.5);
        };
        Card.PointerExited += (_, _) => Stage.Look(0, 0);
    }

    public bool IsCompact { get => GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }

    public string? Note { get => GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty)
        {
            Watch(false);
            if (_model != null)
            {
                _model.PropertyChanged -= OnModelChanged;
            }

            _model = DataContext as ConnectViewModel;
            if (_model != null)
            {
                _model.PropertyChanged += OnModelChanged;
            }

            Watch();
        }
        else if (change.Property == IsVisibleProperty)
        {
            Watch();
        }
        else if (change.Property == NoteProperty)
        {
            Under.Text = Note;
            Under.IsVisible = !string.IsNullOrEmpty(Note);
        }
        else if (change.Property == IsCompactProperty || change.Property == BoundsProperty)
        {
            Fit();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Fit();
        Watch();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Watch(false);
    }

    /// <summary>Trang chờ dữ liệu quá chừng này mới hiện vòng chờ, để trang mở nhanh không nháy gì.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(450);

    private IDisposable? _waiting;

    /// <summary>Trang đang chờ dữ liệu phía sau màn hình này.</summary>
    private Ps5PageViewModel? _data;

    private void OnDataChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Ps5PageViewModel.HasGateError))
        {
            Wait();
        }
    }

    /// <summary>Hiện vòng chờ nhỏ khi trang chưa có dữ liệu mà màn hình kết nối cũng không mở.</summary>
    private void Wait()
    {
        _waiting?.Dispose();
        _waiting = null;
        Loading.IsVisible = false;
        Broken.IsVisible = _isWatching && _model is { IsOpen: false } && _data is { HasGateError: true };
        if (_isWatching && _model is { IsOpen: false } && !Broken.IsVisible)
        {
            _waiting = DispatcherTimer.RunOnce(() =>
            {
                Loading.IsVisible = _isWatching && _model is { IsOpen: false } && !Broken.IsVisible;
                Choreo.Of(Loading).Fade(0, null).Fade(1, Curves.Dissolve);
            }, Patience);
        }
    }

    private void Watch() => Watch(IsVisible && this.GetVisualRoot() != null);

    private void Watch(bool on)
    {
        if (on == _isWatching || _model is not { } model)
        {
            return;
        }

        _isWatching = on;
        Stage.IsLive = on;
        if (_data != null)
        {
            _data.PropertyChanged -= OnDataChanged;
        }

        _data = on ? this.GetVisualAncestors().OfType<StyledElement>().Select(element => element.DataContext).OfType<Ps5PageViewModel>().FirstOrDefault() : null;
        Broken.DataContext = _data;
        if (_data != null)
        {
            _data.PropertyChanged += OnDataChanged;
        }

        Wait();
        if (_page != null)
        {
            _page.ScrollChanged -= OnPageScrolled;
        }

        _page = on ? this.FindAncestorOfType<ScrollViewer>() : null;
        if (_page != null)
        {
            _page.ScrollChanged += OnPageScrolled;
        }

        Centre();
        if (on)
        {
            model.Show(this);
        }
        else
        {
            model.Hide(this);
        }
    }

    /// <summary>Khung cuộn của trang chứa màn hình này.</summary>
    private ScrollViewer? _page;

    private const double Head = 84;

    private void OnPageScrolled(object? sender, ScrollChangedEventArgs e) => Centre();

    /// <summary>
    /// Mất liên lạc giữa lúc xem một trang dài: thẻ nằm đè lên trang đã mờ, và phải ở giữa phần đang nhìn thấy chứ không phải giữa cả trang. Trang ngắn (hay trang chưa có gì) thì bố cục bình thường đã đúng.
    /// </summary>
    private void Centre()
    {
        if (!IsCompact && _page is { Viewport.Height: > 0 } page && page.Extent.Height > page.Viewport.Height + 1 && (this.GetVisualParent() as Visual)?.TranslatePoint(default, page) is { } place)
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            // Chừa đầu trang (tên trang dừng ngay dưới thanh kính) ra.
            Height = page.Viewport.Height - Head;
            RenderTransform = new Avalonia.Media.TranslateTransform(0, Head - place.Y);
        }
        else if (RenderTransform != null)
        {
            ClearValue(VerticalAlignmentProperty);
            ClearValue(HeightProperty);
            RenderTransform = null;
        }
    }

    private void Fit()
    {
        Classes.Set("compact", IsCompact);
        Card.Width = IsCompact ? double.NaN : 460;
        Frame.HorizontalAlignment = IsCompact ? Avalonia.Layout.HorizontalAlignment.Stretch : Avalonia.Layout.HorizontalAlignment.Center;
        Frame.Margin = IsCompact ? default : new Thickness(20, 92, 20, 52);
        Balanced.SetWidth(Words, IsCompact ? 272 : 372);
        Body.Margin = IsCompact ? new Thickness(20, 6, 20, 20) : new Thickness(28, 10, 28, 24);
        var height = IsCompact ? 170 : Math.Clamp(Bounds.Height - Rest - 92, 150, 256);
        if (Math.Abs(Stage.Height - height) > 0.5)
        {
            Stage.Height = height;
        }
    }

    /// <summary>Chuyển sang trạng thái khác: phần chữ và nút trồi lên thay phần cũ, còn cảnh PS5 tự chuyển động liền mạch.</summary>
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectViewModel.IsOpen))
        {
            Wait();
        }

        if (e.PropertyName == nameof(ConnectViewModel.State) && IsEffectivelyVisible && MotionSettings.Moves)
        {
            Choreo.Of(Body).Fade(0, null).Move(0, 8, null).Fade(1, Curves.Settle).Move(0, 0, Curves.Settle);
        }
    }
}
