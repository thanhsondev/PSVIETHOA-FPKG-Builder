using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Khung ứng dụng: năm nơi trên thanh chọn đầu cửa sổ (Cài game, PS5 Đóng gói, PS5 ZSTD, PS4 Đóng gói, Máy PS5), trang đang mở và các việc đang chạy. Bốn trang PS5 PKG vẫn là bốn chế độ cũ (Tạo gói, Tạo
/// gói Update, Giải nén gói, Hàng chờ): mở trang chỉ bật đúng chế độ đó, cơ chế tạo gói giữ nguyên.
/// </summary>
public partial class MainViewModel
{
    private bool _syncingPage;
    private bool _isWindowOpen;
    private AppPage? _buildPage;

    public IReadOnlyList<NavZone> Zones { get; private set; } = [];

    private IEnumerable<NavItem> NavItems => Zones.SelectMany(zone => zone.Items);

    /// <summary>Vùng của trang đang mở.</summary>
    [ObservableProperty] private NavZone? _currentZone;

    /// <summary>PS5 đang dùng, chung cho thanh bên và mọi trang.</summary>
    public ConsoleHub Hub { get; private set; } = null!;

    public BrowserViewModel Browser { get; private set; } = null!;

    public InstallViewModel Install { get; private set; } = null!;

    public ConsoleViewModel Console { get; private set; } = null!;

    public StorageViewModel Storage { get; private set; } = null!;

    /// <summary>Thẻ "Trên PS5" của trang Save.</summary>
    public SavesViewModel Saves { get; private set; } = null!;

    public CheatsViewModel Cheats { get; private set; } = null!;

    /// <summary>Trang Setup Remote Play: mã PIN ghép thiết bị và mã tài khoản PSN của từng người dùng.</summary>
    public RemotePlayViewModel RemotePlay { get; private set; } = null!;

    public PayloadsViewModel Payloads { get; private set; } = null!;

    public AccountsViewModel Accounts { get; private set; } = null!;

    public BackupViewModel Backup { get; private set; } = null!;

    /// <summary>Trang PS4 PKG: xả, đóng base / update / DLC, gộp base + update.</summary>
    public Ps4ViewModel Ps4 { get; private set; } = null!;

    /// <summary>Trang ZSTD PS5 (beta): đóng / giải / vá gói ampr_zstd.</summary>
    public ZstdViewModel Zstd { get; private set; } = null!;

    /// <summary>Trang Tệp: nối qua helper hoặc máy chủ FTP nhập tay.</summary>
    public FilesViewModel Files { get; private set; } = null!;

    /// <summary>Trình quản lý FTP cho máy chủ nhập tay, mở từ menu của trang Tệp.</summary>
    public FtpViewModel Ftp { get; private set; } = null!;

    /// <summary>Trang Game: kệ game đã cài trên PS5, mở và gỡ.</summary>
    public GamesViewModel Games { get; private set; } = null!;

    /// <summary>Tệp bên trong gói của một game trên PS5 (nằm trong trang Game).</summary>
    public RemotePkgViewModel RemotePkg { get; private set; } = null!;

    /// <summary>Thẻ Resign của trang Save.</summary>
    public SaveViewModel Save { get; private set; } = null!;

    [ObservableProperty] private AppPage _currentPage = AppPage.Ps5Build;

    private void InitShell()
    {
        InitBuildPage();
        UiMigration.Apply(_settings);
        LinkDownloads.Connections = Math.Clamp(_settings.LinkConnections, 1, LinkDownloads.Most);
        Hub = new ConsoleHub(_settings, _dialogs) { SwitchGuard = ConsoleWork };
        Hub.Page.OpenVersions = OpenVersions;
        Browser = new BrowserViewModel(_settings, _dialogs);
        Install = new InstallViewModel(Hub, _dialogs) { Browser = Browser, BringToFront = Browser.BringToFront, ShowPage = () => CurrentPage = AppPage.Install };
        Browser.Caught = link => _ = Install.AddCaughtAsync(link);
        Console = new ConsoleViewModel(Hub, _dialogs);
        Storage = new StorageViewModel(Hub, _dialogs) { OpenCleanup = () => CurrentPage = AppPage.Cleanup };
        Saves = new SavesViewModel(Hub, _dialogs, _settings);
        Cheats = new CheatsViewModel(Hub, _dialogs);
        RemotePlay = new RemotePlayViewModel(Hub, _dialogs) { OpenAccounts = () => CurrentPage = AppPage.Accounts };
        Payloads = new PayloadsViewModel(Hub, _dialogs, _settings);
        Accounts = new AccountsViewModel(Hub, _dialogs) { UseForResign = UseForResign };
        Backup = new BackupViewModel(Hub, _dialogs, _settings);
        Ps4 = new Ps4ViewModel(_settings, _dialogs);
        Ftp = new FtpViewModel(_settings, _dialogs);
        RemotePkg = new RemotePkgViewModel(_settings, _dialogs);
        Files = new FilesViewModel(Hub, _dialogs, Ftp, _settings, Activity)
        {
            Package = RemotePkg,
            InstallPackage = path =>
            {
                CurrentPage = AppPage.Install;
                _ = Install.AddConsolePathAsync(path);
            },
            ShowPage = page => CurrentPage = page,
        };
        Games = new GamesViewModel(Hub, _dialogs, RemotePkg, _settings, Activity);
        Hub.Connected = Games.Dump.OnConnected;
        Games.Dump.ShowOnConsole = path =>
        {
            CurrentPage = AppPage.Files;
            _ = Files.ShowAsync(path);
        };
        Games.Dump.Pack = folder =>
        {
            CurrentPage = AppPage.Ps5Build;
            SourcePath = folder;
        };
        Games.Dump.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DumpViewModel.IsRunning))
            {
                UpdateBusyBadges();
            }
        };
        Console.OpenPage = page => CurrentPage = page;
        Console.LaunchGame = Games.LaunchAsync;
        Console.ShowGame = title =>
        {
            Games.Show(title);
            CurrentPage = AppPage.Games;
        };
        Zstd = new ZstdViewModel(_settings, _dialogs);
        Save = new SaveViewModel(Hub, _settings, _dialogs);

        Install.DescribeGame = async (path, _) => await Queue.DescribeAsync(path);
        Install.BuildPackage = BuildForInstallAsync;
        Install.ReadLinkConnections = () => LinkConnections;
        Install.WriteLinkConnections = value => LinkConnections = value;
        Extraction.BelongsElsewhere = path => BelongsElsewhereAsync(path, SavePlatform.Ps5);
        // Gói gốc của trang Update và thư mục xuất: hai nơi hay có gói gốc của một bản update vừa mở để giải nén.
        Extraction.KnownFolders = () => new[] { Path.GetDirectoryName(ReferencePackagePath.Trim()), OutputFolder.Trim() }.OfType<string>().Where(Path.IsPathRooted);
        Queue.BelongsElsewhere = path => BelongsElsewhereAsync(path, SavePlatform.Ps5);
        Ps4.ReadInstallWhenDone = Queue.ReadInstallWhenDone = () => InstallWhenDone;
        Ps4.WriteInstallWhenDone = Queue.WriteInstallWhenDone = value => InstallWhenDone = value;
        Shell.JobPanel.AutoScrollSetting = (() => AutoScrollLog, value => AutoScrollLog = value);
        Queue.Build = this;
        Ps4.PackageDone = Queue.PackageDone = OfferInstallAsync;
        Ps4.BelongsElsewhere = path => BelongsElsewhereAsync(path, SavePlatform.Ps4);
        Ps4.OpenElsewhere = Extraction.OpenElsewhere = Zstd.OpenElsewhere = OpenAt;

        Zones =
        [
            new NavZone(ZoneKind.Ps5,
                new NavItem(AppPage.Ps5Build, "Nav.Ps5Build", "IosIconBox"),
                new NavItem(AppPage.Ps5Extract, "Nav.Ps5Extract", "IosIconUnbox"),
                new NavItem(AppPage.Ps5Update, "Nav.Ps5Update", "IosIconUpdate"),
                new NavItem(AppPage.Ps5Queue, "Nav.Ps5Queue", "IosIconQueue")),
            new NavZone(ZoneKind.Zstd,
                new NavItem(AppPage.ZstdPack, "Nav.ZstdPack", "IosIconZip"),
                new NavItem(AppPage.ZstdUnpack, "Nav.ZstdUnpack", "IosIconUnzip"),
                new NavItem(AppPage.ZstdPatch, "Nav.ZstdPatch", "IosIconPencil")),
            new NavZone(ZoneKind.Ps4,
                new NavItem(AppPage.Ps4Base, "Nav.Ps4Base", "IosIconBox"),
                new NavItem(AppPage.Ps4Extract, "Nav.Ps4Extract", "IosIconUnbox"),
                new NavItem(AppPage.Ps4Patch, "Nav.Ps4Patch", "IosIconUpdate"),
                new NavItem(AppPage.Ps4Dlc, "Nav.Ps4Dlc", "IosIconDlc"),
                new NavItem(AppPage.Ps4Merge, "Nav.Ps4Merge", "IosIconMerge")),
            new NavZone(ZoneKind.Install, new NavItem(AppPage.Install, "Nav.Install", "IosIconInstall")),
            new NavZone(ZoneKind.Manage,
                new NavItem(AppPage.Console, "Nav.Console", "IconConsole"),
                new NavItem(AppPage.Games, "Nav.Games", "IosIconGamepad"),
                new NavItem(AppPage.Files, "Nav.Files", "IconFolder"),
                new NavItem("Nav.Saves", "IconSave", new PageTab(AppPage.Saves, "Nav.Saves.OnPs5"), new PageTab(AppPage.SaveResign, "Nav.SaveResign")),
                new NavItem(AppPage.Cheats, "Nav.Cheats", "IconCheat"),
                new NavItem(AppPage.RemotePlay, "Nav.RemotePlay", "IconRemotePlay"),
                new NavItem(AppPage.Payloads, "Nav.Payloads", "IconBolt"),
                new NavItem(AppPage.Accounts, "Nav.Accounts", "IconAccount"),
                new NavItem(AppPage.Backup, "Nav.Backup", "IconBackup"),
                new NavItem(AppPage.Cleanup, "Nav.Cleanup", "IconBroom"),
                new NavItem(AppPage.Storage, "Nav.Storage", "IconDisk")),
        ];

        foreach (var zone in Zones)
        {
            zone.PropertyChanged += OnZoneChanged;
            if (_settings.ZonePages.TryGetValue(zone.Kind.ToString(), out var last) && AppPages.TryParse(last, out var page) && zone.Contains(page))
            {
                zone.LastPage = page;
            }

            foreach (var item in zone.Items)
            {
                item.PropertyChanged += OnNavItemChanged;
            }
        }

        Activity.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ActivityCenter.HasLead))
            {
                OnPropertyChanged(nameof(BottomInset));
            }
        };
        foreach (INotifyPropertyChanged source in new INotifyPropertyChanged[] { this, Extraction, DlcJob, Queue, Install, Files, Saves, Backup, Ps4, Ftp, RemotePkg, Games, Zstd, Save })
        {
            source.PropertyChanged += OnShellSourceChanged;
        }

        ApplyPageSelection();
    }

    /// <summary>Đặt trang đã mở lần trước (cài đặt), sau khi các chế độ PS5 đã nạp xong.</summary>
    private void RestorePage(string? lastPage)
    {
        if (AppPages.TryParse(lastPage, out var page))
        {
            CurrentPage = page;
        }

        LoadAppearance();
    }

    /// <summary>Cửa sổ đã mở: từ đây trang đang mở mới được nối tới PS5.</summary>
    public void OnWindowOpened()
    {
        _isWindowOpen = true;
        PageOf(CurrentPage)?.OnShown();
        Browser.Start();
    }

    // ───────── Đổi nơi, đổi trang ─────────

    /// <summary>Mục đang chọn trên thanh chọn nhỏ của vùng đóng gói.</summary>
    public NavItem? CurrentItem
    {
        get => CurrentNav;
        set
        {
            if (value != null && !value.Contains(CurrentPage))
            {
                CurrentPage = value.LastPage;
            }
        }
    }

    partial void OnCurrentZoneChanged(NavZone? value)
    {
        // Thanh chọn đổi mục: mở trang dùng gần nhất của nơi đó.
        if (value != null && !value.Contains(CurrentPage))
        {
            CurrentPage = value.LastPage;
        }
    }

    /// <summary>Trang mở từ màn hình chính của máy PS5: có nút quay lại.</summary>
    public bool IsAppPage => CurrentZone is { Kind: ZoneKind.Manage } && CurrentPage != AppPage.Console;

    [RelayCommand]
    private void GoHome() => CurrentPage = AppPage.Console;

    public string SearchTip => Loc.T("Shell.Search") + "  " + (OperatingSystem.IsMacOS() ? "⌘K" : "Ctrl K");

    /// <summary>Bấm một ô vùng: mở trang dùng gần nhất của vùng đó.</summary>
    private void OnZoneChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NavZone.IsSelected) && sender is NavZone { IsSelected: true } zone && !zone.Contains(CurrentPage))
        {
            CurrentPage = zone.LastPage;
        }
    }

    /// <summary>Lần đổi trang này đến từ bàn phím: không trượt, không mờ.</summary>
    public bool FromKeyboard { get; private set; }

    /// <summary>Ctrl / Cmd 1..5.</summary>
    public void OpenZone(int index)
    {
        FromKeyboard = true;
        Dispatcher.UIThread.Post(() => FromKeyboard = false, DispatcherPriority.Background);
        if (index >= 0 && index < Zones.Count)
        {
            Zones[index].IsSelected = true;
        }
    }

    // ───────── Tìm trang (Ctrl+K) ─────────

    [ObservableProperty] private bool _isSearchOpen;

    [ObservableProperty] private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoHits))]
    private IReadOnlyList<PageHit> _searchHits = [];

    [ObservableProperty] private int _searchIndex;

    public bool HasNoHits => SearchHits.Count == 0;

    partial void OnSearchTextChanged(string value) => FindPages();

    partial void OnIsSearchOpenChanged(bool value)
    {
        SearchText = string.Empty;
        FindPages();
    }

    /// <summary>Trang ở mọi vùng khớp chữ đang gõ (tên trang, tên thẻ, từ khoá, tên vùng). Ô trống thì liệt kê mọi trang.</summary>
    private void FindPages()
    {
        var text = NavItem.Fold(SearchText.Trim());
        SearchHits = Zones.SelectMany(zone => zone.VisibleItems.Select(item => (Zone: zone, Item: item)))
            .Select(pair => (pair.Zone, pair.Item, Page: pair.Item.Match(SearchText) ?? (NavItem.Fold(pair.Zone.Title).Contains(text, StringComparison.Ordinal) ? pair.Item.LastPage : null)))
            .Where(hit => hit.Page != null)
            .Select(hit => new PageHit(hit.Page!.Value, hit.Item.TitleOf(hit.Page.Value), hit.Zone, hit.Item.Icon))
            .ToList();
        SearchIndex = 0;
    }

    [RelayCommand]
    private void OpenHit(PageHit? hit)
    {
        hit ??= SearchIndex >= 0 && SearchIndex < SearchHits.Count ? SearchHits[SearchIndex] : null;
        if (hit != null)
        {
            FromKeyboard = true;
            Dispatcher.UIThread.Post(() => FromKeyboard = false, DispatcherPriority.Background);
            IsSearchOpen = false;
            CurrentPage = hit.Page;
        }
    }

    [RelayCommand]
    private void OpenSearch() => IsSearchOpen = true;

    // ───────── Trang đang mở ─────────

    public bool IsPs5Page => CurrentPage is AppPage.Ps5Build or AppPage.Ps5Update or AppPage.Ps5Extract or AppPage.Ps5Queue;

    private NavItem? CurrentNav => NavItems.FirstOrDefault(item => item.Contains(CurrentPage));

    /// <summary>Tên trang đang mở, cho các view dùng chung nhiều mục (PS4 PKG, Tạo PKG / Tạo update).</summary>
    public string PageTitle => CurrentNav?.Title ?? string.Empty;

    /// <summary>Các thẻ của mục đang mở (trang có một thẻ thì không dùng tới).</summary>
    public IReadOnlyList<PageTab>? PageTabs => CurrentNav is { HasTabs: true } item ? item.VisibleTabs : null;

    public PageTab? CurrentTab
    {
        get => CurrentNav?.Tabs.FirstOrDefault(tab => tab.Page == CurrentPage);
        set
        {
            if (value != null && value.Page != CurrentPage)
            {
                CurrentPage = value.Page;
            }
        }
    }

    private IPage? PageOf(AppPage page) => page switch
    {
        AppPage.Install => Install,
        AppPage.Console => Console,
        AppPage.Games => Games,
        AppPage.Files => Files,
        AppPage.Storage or AppPage.Cleanup => Storage,
        AppPage.Saves => Saves,
        AppPage.SaveResign => Save,
        AppPage.Cheats => Cheats,
        AppPage.RemotePlay => RemotePlay,
        AppPage.Payloads => Payloads,
        AppPage.Accounts => Accounts,
        AppPage.Backup => Backup,
        _ => null,
    };

    partial void OnCurrentPageChanged(AppPage oldValue, AppPage newValue)
    {
        DebugLog.Write("Page: " + newValue + (Environment.GetEnvironmentVariable("PSVIETHOA_TRACE_PAGE") == "1" ? Environment.NewLine + Environment.StackTrace : string.Empty));
        if (RedirectOf(newValue) is { } redirect)
        {
            CurrentPage = redirect;
            return;
        }

        _settings.LastPage = newValue.ToString();
        if (!_syncingPage)
        {
            _syncingPage = true;
            try
            {
                ApplyPageMode(newValue);
            }
            finally
            {
                _syncingPage = false;
            }
        }

        ApplyPageSelection();
        BuildCommand.NotifyCanExecuteChanged();
        if (_isWindowOpen && PageOf(oldValue) is var before && PageOf(newValue) is var after && before != after)
        {
            before?.OnHidden();
            after?.OnShown();
        }
    }

    /// <summary>Trang không mở được lúc này thì mở trang nào thay, null khi mở được.</summary>
    private AppPage? RedirectOf(AppPage page)
    {
        if (page is not (AppPage.ZstdPack or AppPage.ZstdUnpack or AppPage.ZstdPatch))
        {
            return null;
        }

        return page == AppPage.ZstdPatch && !Zstd.IsBusy && Loc.Current.Language != Loc.Vietnamese ? AppPage.ZstdPack : null;
    }

    private static AppPage ZstdPageOf(ZstdMode mode) => mode switch { ZstdMode.Unpack => AppPage.ZstdUnpack, ZstdMode.Patch => AppPage.ZstdPatch, _ => AppPage.ZstdPack };

    private static ZstdMode ZstdModeOf(AppPage page) => page switch { AppPage.ZstdUnpack => ZstdMode.Unpack, AppPage.ZstdPatch => ZstdMode.Patch, _ => ZstdMode.Pack };

    private static Ps4Mode? Ps4ModeOf(AppPage page) => page switch
    {
        AppPage.Ps4Extract => Ps4Mode.Extract,
        AppPage.Ps4Base => Ps4Mode.Base,
        AppPage.Ps4Patch => Ps4Mode.Patch,
        AppPage.Ps4Dlc => Ps4Mode.Dlc,
        AppPage.Ps4Merge => Ps4Mode.Merge,
        _ => null,
    };

    private void ApplyPageMode(AppPage page)
    {
        switch (page)
        {
            case AppPage.Ps5Build:
                IsBuildMode = true;
                // Gói DLC có thể vừa được đổi tên, tạo thêm hay xoá ở nơi khác.
                RefreshReadyDlc();
                break;
            case AppPage.Ps5Update:
                IsUpdateMode = true;
                break;
            case AppPage.Ps5Extract:
                IsExtractMode = true;
                break;
            case AppPage.Ps5Queue:
                IsQueueMode = true;
                break;
            case AppPage.ZstdPack or AppPage.ZstdUnpack or AppPage.ZstdPatch:
                Zstd.Mode = ZstdModeOf(page);
                break;
            default:
                if (Ps4ModeOf(page) is { } mode)
                {
                    Ps4.Mode = mode;
                }

                break;
        }
    }

    /// <summary>Gọi khi một chế độ PS5 được bật từ nơi khác (cài đặt, phím tắt, móc kiểm thử): mở trang PS5 tương ứng.</summary>
    private void SyncPageFromPs5Mode()
    {
        if (_syncingPage || Zones.Count == 0)
        {
            return;
        }

        _syncingPage = true;
        try
        {
            CurrentPage = IsUpdateMode ? AppPage.Ps5Update : IsExtractMode ? AppPage.Ps5Extract : IsQueueMode ? AppPage.Ps5Queue : AppPage.Ps5Build;
        }
        finally
        {
            _syncingPage = false;
        }
    }

    private void ApplyPageSelection()
    {
        foreach (var zone in Zones)
        {
            foreach (var item in zone.Items)
            {
                item.Select(CurrentPage);
            }

            zone.IsSelected = zone.Contains(CurrentPage);
            if (zone.IsSelected)
            {
                zone.LastPage = CurrentPage;
                _settings.ZonePages[zone.Kind.ToString()] = CurrentPage.ToString();
                CurrentZone = zone;
            }
        }

        // Tạo PKG và Bản update chung một khung: việc đang chạy hiện ở cả hai nên không nhắc lại ở dải.
        Activity.SetPage(CurrentPage is AppPage.Ps5Build or AppPage.Ps5Update ? _buildPage ?? CurrentPage : CurrentPage);

        OnPropertyChanged(nameof(IsPs5Page));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageTabs));
        OnPropertyChanged(nameof(CurrentTab));
        OnPropertyChanged(nameof(CurrentItem));
        OnPropertyChanged(nameof(IsAppPage));
    }

    /// <summary>Bấm một mục trên thanh bên → mở thẻ dùng gần nhất của mục đó; các mục khác được bỏ chọn qua <see cref="ApplyPageSelection"/>.</summary>
    private void OnNavItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NavItem.IsSelected) && sender is NavItem { IsSelected: true } item && !item.Contains(CurrentPage))
        {
            CurrentPage = item.LastPage;
        }
    }

    // ───────── Việc đang chạy nền ─────────

    private void OnShellSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsBuilding) or nameof(OverallPercent) or nameof(ExtractionViewModel.IsBusy) or nameof(ExtractionViewModel.IsLoading)
            or nameof(ExtractionViewModel.IsExtracting) or nameof(ExtractionViewModel.IsHashing) or nameof(ExtractionViewModel.IsVerifying)
            or nameof(ExtractionViewModel.ProgressPercent) or nameof(QueueViewModel.IsRunning) or nameof(FtpViewModel.TotalPercent) or nameof(Ps4ViewModel.Percent) or nameof(Ps4ViewModel.BusyMode)
            or nameof(InstallViewModel.IsInstalling) or nameof(FilesViewModel.HasJobs))
        {
            UpdateBusyBadges();
        }
    }

    /// <summary>Gọi từ OnIsBuildingChanged: nhớ trang nào đã bắt đầu lượt tạo gói để chỉ mục đó báo đang chạy.</summary>
    private void TrackBuildPage(bool building)
    {
        _buildPage = building ? (IsUpdateMode ? AppPage.Ps5Update : AppPage.Ps5Build) : null;
        if (building)
        {
            _jobIsUpdate = IsUpdateMode;
            _jobTakesCores = SdkActive;
            _isJobPutAway = false;
        }
        else
        {
            PlaceJob();
        }

        UpdateBusyBadges();
    }

    private void UpdateBusyBadges()
    {
        foreach (var item in NavItems)
        {
            item.IsBusy = BusyOf(item.Tabs[0].Page).Item1;
        }

        foreach (var zone in Zones)
        {
            zone.IsBusy = zone.Items.Any(item => item.IsBusy);
        }

        OnPropertyChanged(nameof(HasActivity));
        SyncActivity();
    }

    /// <summary>Mục có trang đầu là <paramref name="page"/> đang chạy việc nền không, và tới đâu (null = không biết).</summary>
    private (bool Busy, double? Percent) BusyOf(AppPage page) => page switch
    {
        AppPage.Install => (Install.IsInstalling, Install.TotalPercent),
        AppPage.Ps5Build when DlcJob.IsBusy => (true, DlcJob.Percent),
        AppPage.Ps5Build or AppPage.Ps5Update => (IsBuilding && _buildPage == page, OverallPercent),
        AppPage.Ps5Extract => (Extraction.IsBusy, Extraction.IsExtracting ? Extraction.ProgressPercent : null),
        AppPage.Ps5Queue => (Queue.IsBusy, Queue.OverallPercent),
        AppPage.Ps4Base or AppPage.Ps4Extract or AppPage.Ps4Patch or AppPage.Ps4Dlc or AppPage.Ps4Merge => (Ps4.IsBusy && Ps4.BusyMode == Ps4ModeOf(page), Ps4.Percent),
        AppPage.ZstdPack or AppPage.ZstdUnpack or AppPage.ZstdPatch => (Zstd.IsBusy && Zstd.JobMode == ZstdModeOf(page), Zstd.Percent),
        AppPage.Files => (Ftp.IsBusy || Files.HasJobs, Ftp.IsBusy ? Ftp.TotalPercent : null),
        AppPage.Games => (RemotePkg.IsBusy || Games.IsBusy || Games.Dump.IsRunning, RemotePkg.IsBusy && RemotePkg.Progress > 0 ? RemotePkg.Progress : Games.Dump.IsRunning ? Games.Dump.Percent : null),
        AppPage.Saves => (Save.IsBusy || Saves.IsBusy, Saves.IsBusy ? Saves.Percent : null),
        AppPage.Backup => (Backup.IsBusy, Backup.Percent),
        _ => (false, null),
    };

    /// <summary>"Dùng cho Resign" ở trang Tài khoản: điền sẵn mã tài khoản và người dùng rồi mở thẻ Resign.</summary>
    private void UseForResign(Core.Ps5.ConsoleUser user)
    {
        Save.AccountId = user.AccountHex;
        Save.UserId = user.IdHex;
        CurrentPage = AppPage.SaveResign;
    }

    /// <summary>Mọi việc đang chạy, cho dải ở đáy cửa sổ và nút Hoạt động.</summary>
    public ActivityCenter Activity { get; } = new();

    /// <summary>Chỗ thanh việc thu nhỏ chiếm ở đáy cửa sổ.</summary>
    public double BottomInset => Activity.HasLead ? 72 : 0;

    /// <summary>Có việc nền ở bất kỳ vùng nào: chấm vàng trên nút Hoạt động.</summary>
    public bool HasActivity => Zones.Any(zone => zone.IsBusy);

    private readonly Dictionary<string, ActivityJob> _pageJobs = [];
    private DispatcherTimer? _activityTimer;

    /// <summary>Một việc của trang: tên, dòng số liệu, phần trăm và cách dừng. Trang tự lo tiến độ của mình, ở đây chỉ đọc lại.</summary>
    private sealed record PageWork(string Key, AppPage Page, bool IsRunning, Func<string> Name, Func<string> Detail, Func<double?> Percent, Action? Stop)
    {
        /// <summary>Game của việc và động từ đứng trước phần trăm, cho thanh thu nhỏ.</summary>
        public Func<(string Name, Avalonia.Media.IImage? Cover, bool IsPs4)>? Game { get; init; }

        public string Verb { get; init; } = string.Empty;

        /// <summary>Đang sửa thẳng dữ liệu của người dùng (game đã đóng, save): đã báo dừng thì phải đợi nó dừng hẳn, đóng ứng dụng giữa chừng là để lại dữ liệu hỏng.</summary>
        public bool MustFinish { get; init; }
    }

    private IEnumerable<PageWork> PageWorks()
    {
        yield return new("install", AppPage.Install, Install.IsInstalling, () => Loc.F("Activity.Install", Install.Featured?.Title ?? string.Empty), () => Words.Join(PercentOf(Install.TotalPercent), Install.FlowText), () => Install.TotalPercent,
            () => Install.StopCommand.Execute(null)) { Verb = "Activity.Verb.Install", Game = () => (Install.Featured?.Title ?? string.Empty, Install.Featured?.Icon, Install.Featured?.IsPs4 == true) };
        yield return new("build", _buildPage ?? AppPage.Ps5Build, IsBuilding, () => Loc.F("Activity.Build", Title.Length > 0 ? Title : "PKG"), () => BuildMetrics, () => OverallPercent, () => CancelCommand.Execute(null)) { Verb = "Activity.Verb.Build", Game = () => (Title, IconImage, false) };
        yield return new("extract", AppPage.Ps5Extract, Extraction.IsExtracting, () => Loc.F("Activity.Extract", Extraction.MetaTitle), () => Extraction.MetricsText, () => Extraction.ProgressPercent, () => Extraction.CancelWorkCommand.Execute(null)) { Verb = "Activity.Verb.Extract", Game = () => (Extraction.MetaTitle, Extraction.IconImage, false) };
        yield return new("dlc", AppPage.Ps5Build, DlcJob.IsBusy, () => Loc.F("Activity.Build", MetaTitle + " DLC"), () => DlcJob.MetricsText, () => DlcJob.Percent, () => DlcJob.StopCommand.Execute(null)) { Verb = "Activity.Verb.Build", Game = () => (MetaTitle, IconImage, false) };
        yield return new("queue", AppPage.Ps5Queue, Queue.IsRunning, () => Loc.T("Nav.Ps5Queue"), () => Queue.HeadlineText, () => Queue.OverallPercent, () => Queue.CancelAllCommand.Execute(null));
        yield return new("ps4", Ps4PageOf(Ps4.BusyMode ?? Ps4.Mode), Ps4.IsBusy, () => "PS4: " + Ps4.PhaseText, () => Ps4.MetricsText, () => Ps4.Percent, () => Ps4.StopCommand.Execute(null));
        yield return new("zstd", ZstdPageOf(Zstd.JobMode), Zstd.IsBusy, () => "ZSTD", () => Zstd.MetricsText, () => Zstd.Percent, () => Zstd.StopCommand.Execute(null)) { MustFinish = Zstd.ChangesGame };
        yield return new("saves", AppPage.Saves, Saves.IsBusy, () => Saves.BusyText, () => PercentOf(Saves.Percent), () => Saves.Percent, () => Saves.StopCommand.Execute(null)) { MustFinish = true };
        yield return new("backup", AppPage.Backup, Backup.IsBusy, () => Backup.BusyText, () => PercentOf(Backup.Percent), () => Backup.Percent, () => Backup.StopCommand.Execute(null)) { MustFinish = true };
        yield return new("resign", AppPage.SaveResign, Save.IsBusy, () => Loc.T("Save.Start"), () => Save.DetailText, () => Save.Percent, () => Save.StopCommand.Execute(null)) { MustFinish = true };
        yield return new("ftp", AppPage.Files, Ftp.IsBusy, () => Ftp.TransferText, () => PercentOf(Ftp.TotalPercent), () => Ftp.TotalPercent, () => Ftp.StopTransfersCommand.Execute(null));
        yield return new("games", AppPage.Games, RemotePkg.IsBusy, () => Loc.F("Activity.Extract", RemotePkg.SelectedGame?.Title ?? string.Empty), () => PercentOf(RemotePkg.Progress), () => RemotePkg.Progress > 0 ? RemotePkg.Progress : null, () => RemotePkg.CancelCommand.Execute(null));
    }

    /// <summary>Mọi việc đang chạy hoặc đang chờ, kể cả việc với tệp trên PS5, để hỏi trước khi đóng. Lượt dump mà PS5 tự chép ra ổ của nó thì không tính: đóng ứng dụng không
    /// cắt ngang nó.</summary>
    private List<DialogRow> RunningWork() => WorkRows(_ => true, job => !Games.Dump.IsJob(job) || Games.Dump.EndsWithApp);

    private List<DialogRow> WorkRows(Func<AppPage, bool> where, Func<ActivityJob, bool>? counts = null)
    {
        SyncActivity();
        var rows = Activity.Jobs.Where(job => job.IsActive && where(job.Page) && counts?.Invoke(job) != false).Select(job => new DialogRow(job.Name, job.Detail)).ToList();
        // Thao tác ngắn với PS5 (thêm người dùng, gửi payload, xoá game…) không lên dải hoạt động nhưng cắt ngang thì vẫn hỏng việc.
        (AppPage Page, Ps5PageViewModel Model)[] pages = [(AppPage.Games, Games), (AppPage.Files, Files), (AppPage.Storage, Storage), (AppPage.Cheats, Cheats), (AppPage.RemotePlay, RemotePlay), (AppPage.Payloads, Payloads), (AppPage.Accounts, Accounts)];
        rows.AddRange(pages.Where(page => page.Model.IsBusy && where(page.Page)).Select(page => new DialogRow(page.Model.BusyText.Length > 0 ? page.Model.BusyText : NavItems.First(item => item.Contains(page.Page)).TitleOf(page.Page), string.Empty)));
        return rows;
    }

    /// <summary>Đang có việc dùng PS5 hiện tại: chưa đổi máy, khởi động lại hay tắt máy được. Trả về câu giải thích, hoặc null khi rảnh.</summary>
    private string? ConsoleWork()
    {
        var rows = WorkRows(page => page is AppPage.Install or AppPage.Files or AppPage.Games or AppPage.Saves or AppPage.SaveResign or AppPage.Backup or AppPage.Cheats or AppPage.RemotePlay or AppPage.Payloads or AppPage.Storage or AppPage.Accounts);
        return rows.Count == 0 ? null : Loc.F("Console.BusyWith", rows[0].Title);
    }

    /// <summary>Đóng ứng dụng: báo dừng cho mọi việc rồi đợi tối đa vài giây để chúng dọn tệp dở dang, sau đó mới tắt máy chủ gửi gói.</summary>
    private async Task StopEverythingAsync()
    {
        // Lượt cài dừng trước và không hỏi lại: người dùng vừa trả lời "Dừng và đóng" rồi.
        Install.StopNow();
        foreach (var work in PageWorks().Where(work => work.IsRunning))
        {
            work.Stop?.Invoke();
        }

        Files.Shutdown();
        Games.Dump.Shutdown();
        Extraction.Shutdown();
        Queue.Shutdown();
        RemotePkg.Shutdown();
        // Việc thường: vài giây để dọn tệp dở dang. Việc đang sửa dữ liệu của người dùng thì đợi tới khi xong đoạn không cắt được (hai phút là quá đủ, trừ khi ổ đĩa hay máy PS5 đã chết).
        var now = DateTime.UtcNow;
        var (until, patience) = (now.AddSeconds(4), now.AddMinutes(2));
        while (PageWorks().Any(work => work.IsRunning && (DateTime.UtcNow < until || (work.MustFinish && DateTime.UtcNow < patience))) || ((Files.HasJobs || Games.Dump.EndsWithApp) && DateTime.UtcNow < until))
        {
            await Task.Delay(50);
        }

        try
        {
            await Install.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            // Đang đóng: máy chủ không dừng kịp thì tiến trình kết thúc sẽ đóng nó.
            DebugLog.Write("Shutdown: " + ex.GetType().Name);
        }

        Browser.Shutdown();
    }

    private static string PercentOf(double value) => value > 0 ? value.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%" : string.Empty;

    private static AppPage Ps4PageOf(Ps4Mode mode) => mode switch { Ps4Mode.Extract => AppPage.Ps4Extract, Ps4Mode.Merge => AppPage.Ps4Merge, Ps4Mode.Patch => AppPage.Ps4Patch, Ps4Mode.Dlc => AppPage.Ps4Dlc, _ => AppPage.Ps4Base };

    /// <summary>Thêm / bớt việc của các trang và đọc lại số liệu nửa giây một lần, chỉ trong lúc có việc chạy.</summary>
    private void SyncActivity()
    {
        var running = false;
        foreach (var work in PageWorks())
        {
            if (!work.IsRunning)
            {
                if (_pageJobs.Remove(work.Key, out var finished))
                {
                    Activity.Jobs.Remove(finished);
                }

                continue;
            }

            running = true;
            if (!_pageJobs.TryGetValue(work.Key, out var job))
            {
                job = _pageJobs[work.Key] = new ActivityJob(work.Page, work.Name(), work.Stop);
                Activity.Add(job);
            }

            job.Name = work.Name();
            job.Detail = work.Detail();
            job.Percent = work.Percent();
            job.Verb = work.Verb.Length > 0 ? Loc.T(work.Verb) : string.Empty;
            if (work.Game?.Invoke() is { Name.Length: > 0 } game)
            {
                job.Game = game.Name;
                job.Cover = game.Cover;
                job.Platform = game.IsPs4 ? "PS4" : "PS5";
            }
            else
            {
                job.Platform = work.Page is AppPage.Ps4Base or AppPage.Ps4Patch or AppPage.Ps4Dlc or AppPage.Ps4Merge or AppPage.Ps4Extract ? "PS4" : "PS5";
            }
        }

        Activity.RefreshLead();
        if (running)
        {
            _activityTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => SyncActivity());
            _activityTimer.Start();
        }
        else
        {
            _activityTimer?.Stop();
        }
    }

    [RelayCommand]
    private void OpenJob(ActivityJob? job)
    {
        if (job != null)
        {
            CurrentPage = job.Page;
            job.Open?.Invoke();
        }
    }

    /// <summary>Bấm thanh thu nhỏ: một việc thì mở trang của nó, nhiều việc thì mở danh sách.</summary>
    [RelayCommand]
    private void OpenLead()
    {
        if (Activity.HasMany)
        {
            ShowActivity?.Invoke();
        }
        else
        {
            OpenJob(Activity.Lead);
        }
    }

    /// <summary>Cửa sổ mở danh sách việc trên thanh thu nhỏ.</summary>
    public Action? ShowActivity { get; set; }

    /// <summary>Tấm nhật ký của một việc; cửa sổ gắn vào.</summary>
    public Action<ActivityJob>? ShowActivityLog { get; set; }

    /// <summary>Trang đóng gói có nhật ký ngay trên trang nên mở trang đó; việc với tệp và lượt cài thì mở tấm nhật ký.</summary>
    [RelayCommand]
    private void OpenActivityLog(ActivityJob? job)
    {
        job ??= Activity.Lead;
        if (job is { Page: AppPage.Files or AppPage.Install or AppPage.Backup or AppPage.Saves or AppPage.Games })
        {
            ShowActivityLog?.Invoke(job);
        }
        else
        {
            OpenJob(job);
        }
    }

    [RelayCommand]
    private Task ShowProblemsAsync(ActivityJob? job) => job is { HasProblems: true } ? _dialogs.ShowListAsync(job.Name, job.Problems) : Task.CompletedTask;

    // ───────── Thông báo chung của cửa sổ ─────────

    /// <summary>Lỗi bất ngờ hoặc tin không thuộc trang nào: hiện ở đầu vùng trang tới khi đóng.</summary>
    [ObservableProperty] private string _shellNotice = string.Empty;

    [RelayCommand]
    private void CloseShellNotice() => ShellNotice = string.Empty;

    private void RefreshShellTexts()
    {
        foreach (var zone in Zones)
        {
            zone.RefreshTexts();
        }

        if (RedirectOf(CurrentPage) is { } redirect)
        {
            CurrentPage = redirect;
        }

        ApplyPageSelection();
    }
}
