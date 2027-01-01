using Avalonia.Controls;
using Avalonia.Input;
using Avalonia;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Controls.Ios;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Cửa sổ chính: thanh kính nổi ở trên, một trang ở dưới. Trang được dựng khi mở lần đầu rồi giữ lại, nên mở ứng dụng nhanh và quay lại trang cũ thì mọi thứ còn
/// nguyên. Trang không biết gì về khung quanh nó; tên, thẻ và nút quay lại nó cần thì đọc từ <see cref="PageFrame"/>.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>Dưới bề rộng này viên PS5 trên thanh kính chỉ còn chấm trạng thái, để thanh chọn vẫn nằm giữa.</summary>
    private const double NarrowWidth = 1240;

    private readonly Dictionary<string, Control> _pages = new();
    private bool _closeConfirmed;

    /// <summary>Đang hỏi hoặc đang dọn: bấm đóng lần nữa thì không hỏi chồng lên.</summary>
    private bool _closeAsked;
    private MainViewModel? _attached;

    public MainWindow()
    {
        InitializeComponent();
        // Chụp màn hình tự động: đừng cướp tiêu điểm của người đang dùng máy.
        ShowActivated = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"));
        DataContextChanged += (_, _) => AttachViewModel();
        Opened += OnOpened;
        foreach (var part in new Control[] { this, Consoles, Brand })
        {
            part.SizeChanged += (_, _) => QueueFit();
        }

        SetupTitleBar();
        Closing += OnClosing;
        // Chỉ hỏi trạng thái PS5 khi có người nhìn.
        Activated += (_, _) => ViewModel?.Hub.SetActive(true);
        Deactivated += (_, _) => ViewModel?.Hub.SetActive(false);
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    internal DialogLayer DialogHost => Dialogs;

    internal SheetHost SheetLayer => Sheets;

    private void AttachViewModel()
    {
        if (_attached != null)
        {
            _attached.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _attached = ViewModel;
        if (_attached != null)
        {
            _attached.PropertyChanged += OnViewModelPropertyChanged;
            _attached.OpenHelp = ShowHelp;
            _attached.ShowVersions = () => _ = SheetBody.ShowAsync(this, new VersionSheet { DataContext = _attached });
            _attached.ShowActivityLog = job => _ = SheetBody.ShowAsync(this, new ActivityLogSheet(job));
            _attached.ShowActivity = () => ActivityList.Show(Mini, PlacementMode.Top, _attached);
            JobPanel.OpenSheet = panel => _ = SheetBody.ShowAsync(this, new LogSheet { DataContext = panel });
            ShowPage(_attached.CurrentPage);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage) && ViewModel is { } vm)
        {
            ShowPage(vm.CurrentPage);
        }
        else if (e.PropertyName is nameof(MainViewModel.CurrentZone) or nameof(MainViewModel.CurrentLanguage) or nameof(MainViewModel.VersionTip))
        {
            QueueFit();
        }
    }

    // ───────── Trang ─────────

    private string _shownKey = string.Empty;
    private Visual? _openedFrom;

    private void ShowPage(AppPage page)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var (key, create) = PageOf(page, vm);
        if (key == _shownKey)
        {
            return;
        }

        if (!_pages.TryGetValue(key, out var view))
        {
            view = create();
            view.Bind(PageFrame.BottomInsetProperty, new Avalonia.Data.Binding(nameof(MainViewModel.BottomInset)) { Source = vm });
            view.Bind(PageFrame.TitleProperty, new Avalonia.Data.Binding(nameof(MainViewModel.PageTitle)) { Source = vm });
            view.Bind(PageFrame.TabsProperty, new Avalonia.Data.Binding(nameof(MainViewModel.PageTabs)) { Source = vm });
            view.Bind(PageFrame.SelectedTabProperty, new Avalonia.Data.Binding(nameof(MainViewModel.CurrentTab)) { Source = vm, Mode = Avalonia.Data.BindingMode.TwoWay });
            PageFrame.SetBackCommand(view, page == AppPage.Console ? null : vm.GoHomeCommand);
            _pages[key] = view;
        }

        var (motion, from) = MotionTo(page, _shownKey, vm);
        _shownKey = key;
        _ = Pages.ShowAsync(view, motion, from);
    }

    /// <summary>Từ màn hình chính vào một trang thì trang lớn ra từ biểu tượng vừa bấm, quay lại thì thu về đó; còn lại chỉ mờ dần. Bàn phím thì không có chuyển động.</summary>
    private (PageMotion Motion, Visual? From) MotionTo(AppPage page, string before, MainViewModel vm)
    {
        if (before.Length == 0 || Motion.Suppressed || vm.FromKeyboard)
        {
            return (PageMotion.None, null);
        }

        if (before == nameof(AppPage.Console) && vm.CurrentZone is { Kind: ZoneKind.Manage } && page != AppPage.Console && _pages[before] is ConsoleView home && home.OpenedFrom is { } icon)
        {
            _openedFrom = icon;
            home.OpenedFrom = null;
            return (PageMotion.Open, icon);
        }

        if (page == AppPage.Console && _openedFrom is { } back)
        {
            _openedFrom = null;
            return (PageMotion.Close, back);
        }

        _openedFrom = null;
        return (PageMotion.Fade, null);
    }

    /// <summary>Trang nào dùng view nào. Mỗi vùng đóng gói là một view có thanh chọn nhỏ, tự đổi trang bên trong.</summary>
    private static (string Key, Func<Control> Create) PageOf(AppPage page, MainViewModel vm) => page switch
    {
        AppPage.Install => ("Install", () => new InstallView { DataContext = vm.Install }),
        AppPage.Console => ("Console", () => WithAside(new ConsoleView { DataContext = vm.Console }, vm)),
        AppPage.Storage => ("Storage", () => new StorageView { DataContext = vm.Storage }),
        AppPage.Cleanup => ("Cleanup", () => new CleanupView { DataContext = vm.Storage }),
        AppPage.Saves => ("Saves", () => new SavesView { DataContext = vm.Saves }),
        AppPage.Cheats => ("Cheats", () => new CheatsView { DataContext = vm.Cheats }),
        AppPage.RemotePlay => ("RemotePlay", () => new RemotePlayView { DataContext = vm.RemotePlay }),
        AppPage.Payloads => ("Payloads", () => new PayloadsView { DataContext = vm.Payloads }),
        AppPage.Accounts => ("Accounts", () => new AccountsView { DataContext = vm.Accounts }),
        AppPage.Backup => ("Backup", () => new BackupView { DataContext = vm.Backup }),
        AppPage.Files => ("Files", () => new FilesView { DataContext = vm.Files }),
        AppPage.Games => ("Games", () => new GamesView { DataContext = vm.Games }),
        AppPage.SaveResign => ("SaveResign", () => new SaveView { DataContext = vm.Save }),
        _ => (vm.Zones.First(zone => zone.Contains(page)).Kind.ToString(), () => new PackView(vm, vm.Zones.First(zone => zone.Contains(page)))),
    };

    // ───────── Cửa sổ ─────────

    private bool _fitQueued;
    private object? _fitted;

    /// <summary>Các mức thu gọn, từ rộng tới hẹp: các nơi trên thanh (xem <see cref="NavZone.Squeeze"/>; -1 = máy PS5 còn tên) và phần chữ của phiên bản cạnh logo.</summary>
    private static readonly (int Squeeze, VersionDetail Detail)[] FitOrder =
    [
        (-1, VersionDetail.All), (-1, VersionDetail.News), (-1, VersionDetail.Used),
        (0, VersionDetail.All), (0, VersionDetail.News), (0, VersionDetail.Used),
        (1, VersionDetail.All), (1, VersionDetail.News), (1, VersionDetail.Used),
        (0, VersionDetail.Logo), (1, VersionDetail.Logo),
        (2, VersionDetail.All), (2, VersionDetail.News), (2, VersionDetail.Used), (2, VersionDetail.Logo),
    ];

    /// <summary>Đo lại sau khi lượt bố cục này xong, mỗi lượt một lần.</summary>
    private void QueueFit()
    {
        if (!_fitQueued)
        {
            _fitQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _fitQueued = false;
                FitBar();
            }, DispatcherPriority.Loaded);
        }
    }


    /// <summary>
    /// Thanh trên vừa bề rộng cửa sổ ở mọi ngôn ngữ, đo thật chứ không đoán theo số chữ. Cột "mới nhất" cạnh logo
    /// mất trước, rồi máy PS5 thu về một chấm, rồi hai nơi cần máy chỉ còn biểu tượng; phiên bản đang dùng được giữ lâu nhất có thể, miễn thanh chọn vẫn đứng giữa, sau đó chỉ còn
    /// logo. Sau cùng hai vùng Đóng gói chỉ còn chữ PS5 / PS4.
    /// </summary>
    private void FitBar()
    {
        if (ViewModel is not { } vm || Bar.Child is not BarPanel panel || Bounds.Width <= 0)
        {
            return;
        }

        // Chỉ đo lại khi có gì thật sự đổi: chính việc đo cũng làm các phần đổi cỡ. Phần trăm đang tải chỉ tính theo số chữ số.
        var line = string.Concat(vm.VersionTip.Select(letter => char.IsAsciiDigit(letter) ? '0' : letter));
        var now = (Bounds.Width, vm.CurrentZone, vm.CurrentLanguage, vm.Hub.Current?.CapsuleText, vm.Hub.HasConsole, line);
        if (now.Equals(_fitted))
        {
            return;
        }

        _fitted = now;
        var room = Bounds.Width - panel.Margin.Left - panel.Margin.Right;
        foreach (var (squeeze, detail) in FitOrder)
        {
            if ((squeeze < 0 && ClientSize.Width < NarrowWidth) || (detail == VersionDetail.News && !vm.HasVersionNews))
            {
                continue;
            }

            Consoles.IsCompact = squeeze >= 0;
            foreach (var zone in vm.Zones)
            {
                zone.Squeeze = squeeze;
            }

            Brand.Show(detail);
            UpdateLayout();
            if (panel.Needs <= room && (detail == VersionDetail.Logo || !panel.IsLeftCrowding(room)))
            {
                return;
            }
        }
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (ViewModel == null)
        {
            return;
        }

        PlaceOnScreen(ViewModel.SavedWindowSize);
        RunDevHooks();
        ViewModel.OnWindowOpened();
        ViewModel.Hub.SetActive(true);
        // Hỏi ngay một lượt, đừng đợi nhịp 10 giây đầu tiên: thanh trên cần biết máy nào đang chạy helper bản nào.
        _ = ViewModel.Hub.RefreshAsync();
    }

    /// <summary>
    /// Vừa trọn vùng làm việc của màn hình (trừ thanh menu / Dock / taskbar): màn hình nhỏ hơn mức tối thiểu thì hạ luôn mức tối thiểu, rồi căn giữa. Đổi đơn
    /// vị bằng tỉ lệ CỦA MÀN HÌNH, không phải RenderScaling: macOS báo WorkingArea theo point (Scaling = 1) trong khi RenderScaling của màn Retina là 2.
    /// </summary>
    private void PlaceOnScreen((double Width, double Height) saved)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null)
        {
            return;
        }

        var area = screen.WorkingArea;
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var maxWidth = area.Width / scale - 24;
        var maxHeight = area.Height / scale - 24;
        MinWidth = Math.Min(MinWidth, maxWidth);
        MinHeight = Math.Min(MinHeight, maxHeight);
        Width = Math.Clamp(saved.Width, MinWidth, maxWidth);
        Height = Math.Clamp(saved.Height, MinHeight, maxHeight);
        var x = area.X + (int)Math.Round((area.Width - Width * scale) / 2);
        var y = area.Y + (int)Math.Round((area.Height - Height * scale) / 2);
        Position = new Avalonia.PixelPoint(Math.Max(area.X, x), Math.Max(area.Y, y));
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed || ViewModel == null)
        {
            return;
        }

        e.Cancel = true;
        if (_closeAsked)
        {
            return;
        }

        _closeAsked = true;
        try
        {
            ViewModel.RememberWindowSize(Width, Height);
            _closeConfirmed = await ViewModel.ConfirmCloseAsync();
        }
        catch (Exception ex)
        {
            // Dọn dẹp hỏng thì ghi lại rồi vẫn đóng: không để người dùng mắc kẹt với một cửa sổ không đóng được.
            CrashLog.Write(ex);
            _closeConfirmed = true;
        }

        _closeAsked = false;
        if (_closeConfirmed)
        {
            ExitGuard.Arm();
            Close();
        }
    }

    // ───────── Cửa sổ phụ ─────────

    public void ShowHelp() => _ = SheetBody.ShowAsync(this, new HelpSheet { DataContext = ViewModel });

    /// <summary>Trang chủ của "Máy PS5" khi chưa có máy: hai việc của nhóm này không cần PS5 vẫn mở được, không phải tìm bằng ô tìm kiếm.</summary>
    private static ConsoleView WithAside(ConsoleView home, MainViewModel vm)
    {
        if (home.Content is ConsoleGate gate)
        {
            gate.Aside = new WithoutPs5 { DataContext = vm };
        }

        return home;
    }

    /// <summary>Tấm Cài đặt: mọi lựa chọn áp dụng ngay.</summary>
    public void ShowSettings() => _ = SheetBody.ShowAsync(this, new SettingsSheet { DataContext = ViewModel });

    private void Language_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => LanguageMenu.Show(LanguageButton, ViewModel);

    private void Settings_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ShowSettings();

    private void Minimize_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // Nút "quay lại" của chuột.
        if (e.GetCurrentPoint(this).Properties.IsXButton1Pressed && ViewModel is { IsAppPage: true } vm && !Dialogs.IsOpen && !Sheets.IsOpen)
        {
            e.Handled = true;
            vm.GoHomeCommand.Execute(null);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Dialogs.IsOpen || Sheets.IsOpen)
        {
            return;
        }

        if (e.Key == Key.F1)
        {
            e.Handled = true;
            ShowHelp();
        }
        else if (e.Key == Key.Escape && ViewModel is { } page)
        {
            // Esc: dừng việc của trang đang mở, không có việc thì quay lại màn hình chính của máy PS5.
            e.Handled = true;
            if (!page.CancelActivePage() && page.IsAppPage)
            {
                page.GoHomeCommand.Execute(null);
            }
        }
        else if ((e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) && ViewModel is { } vm)
        {
            if (e.Key == Key.OemComma)
            {
                e.Handled = true;
                ShowSettings();
            }

            if (e.Key == Key.K)
            {
                e.Handled = true;
                vm.IsSearchOpen = true;
            }
            else if (e.Key is >= Key.D1 and <= Key.D5)
            {
                // Ctrl / Cmd 1..5: năm nơi.
                e.Handled = true;
                vm.OpenZone(e.Key - Key.D1);
            }
        }
    }
}
