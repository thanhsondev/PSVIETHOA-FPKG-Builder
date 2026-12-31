using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Phiên bản cạnh logo và tấm Phiên bản: ứng dụng (đang dùng, mới nhất trên GitHub) và helper (đang chạy trên PS5, có sẵn trong ứng dụng).</summary>
public sealed partial class MainViewModel
{
    // ───────── Ứng dụng ─────────

    /// <summary>Bản đang chạy, giữ cả hậu tố của bản thử ("4.1.0-test1").</summary>
    public string AppInUse => AppInfo.Version;

    /// <summary>"mới nhất 4.0.0", "có bản 4.1.0", "đang kiểm tra", "42%"…; trống khi chưa hỏi lần nào.</summary>
    public string AppNewest => UpdateStep switch
    {
        UpdateStep.Available or UpdateStep.Ready => Loc.F("Version.Newer", UpdateLabel.TrimStart('v')),
        UpdateStep.Downloading => ((int)UpdatePercent).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%",
        UpdateStep.Checking => Loc.T("Version.Asking"),
        UpdateStep.Installing => Loc.T("Version.Installing"),
        _ when IsCheckingUpdate => Loc.T("Version.Asking"),
        _ when UpdateProblem.Length > 0 => Loc.T("Version.NoAnswer"),
        _ => LatestVersion.Length > 0 ? Loc.F("Version.Latest", LatestVersion) : string.Empty,
    };

    /// <summary>Có bản mới, kể cả khi đang tải hay chờ cài.</summary>
    public bool IsAppNews => UpdateStep is not (UpdateStep.None or UpdateStep.Updated);

    public double UpdatePercent => UpdateStep switch { UpdateStep.Downloading => _updateProgress?.Percent ?? 0, UpdateStep.Checking or UpdateStep.Ready or UpdateStep.Installing => 100, _ => 0 };

    public double UpdateRing => UpdatePercent / 100;

    public bool IsUpdateMoving => UpdateStep is UpdateStep.Downloading or UpdateStep.Checking or UpdateStep.Installing;

    // ───────── Helper ─────────

    private HelperHello? CurrentHello => Hub.Current?.Status?.Hello;

    public bool HasHelper => CurrentHello != null;

    /// <summary>Bản đang chạy trên PS5, hoặc "chưa kết nối".</summary>
    public string HelperInUse => CurrentHello?.Version ?? Loc.T("Version.NotConnected");

    public string HelperInside => HelperPayload.Version;

    public string HelperNewest => !HasHelper ? string.Empty : Loc.F(IsHelperNews ? "Version.Newer" : "Version.Latest", HelperPayload.Version);

    /// <summary>Bản tiện ích được ứng dụng xuất ra và số mà từng trình duyệt đã báo.</summary>
    public string BrowserExtensionInUse => Browser?.ExtensionVersion ?? AppInfo.Version;

    public string BrowserConnectedVersions => Browser?.PairedVersions ?? Loc.T("Version.NotConnected");

    /// <summary>Helper trên PS5 cũ hơn bản trong ứng dụng: lần nối tới sẽ tự thay.</summary>
    public bool IsHelperNews => CurrentHello is { } hello && HelperPayload.IsNewer(HelperPayload.Version, hello.Version);

    // ───────── Cả hai ─────────

    public bool HasVersionNews => IsAppNews || IsHelperNews;

    /// <summary>Chú thích và lời cho trình đọc màn hình: đủ cả khi cửa sổ hẹp chỉ còn logo.</summary>
    public string VersionTip => string.Join('\n', new[]
    {
        Words.Join(Loc.T("Version.App") + " " + AppInUse, AppNewest),
        Words.Join(Loc.T("Version.Helper") + " " + HelperInUse, HelperNewest),
        Loc.T("Version.BrowserExtension") + " " + BrowserExtensionInUse + " · " + BrowserConnectedVersions,
        UpdateProblem.Length > 0 ? Loc.F("Update.Failed", UpdateProblem) : string.Empty,
    }.Where(line => line.Length > 0));

    // ───────── Tấm Phiên bản ─────────

    /// <summary>Dòng nhỏ dưới "Đang dùng": vừa cập nhật lên bản nào.</summary>
    public string? AppInUseDetail => UpdateStep == UpdateStep.Updated ? UpdateBannerText : null;

    public string LatestText => IsCheckingUpdate ? Loc.T("Version.Asking") : LatestVersion.Length > 0 ? LatestVersion : UpdateProblem.Length > 0 ? Loc.T("Version.NoAnswer") : Loc.T("Version.NotAsked");

    /// <summary>Dòng nhỏ dưới "Mới nhất": đang tải tới đâu, hoặc vì sao chưa kiểm tra được.</summary>
    public string? LatestDetail => IsUpdateMoving || UpdateStep == UpdateStep.Ready ? UpdateBannerText : UpdateProblem.Length > 0 ? UpdateProblem : null;

    public string CheckedText => _settings.LastUpdateCheckUtc is { } at ? Words.When(at.ToLocalTime()) : Loc.T("Version.NotAsked");

    public bool CanCheckAgain => !IsCheckingUpdate && !IsUpdateMoving && UpdateStep != UpdateStep.Ready;

    public string UpdateActionText => Loc.T(UpdateStep switch
    {
        UpdateStep.Downloading or UpdateStep.Checking => "Common.Cancel",
        UpdateStep.Ready => "Updater.Ready.Restart",
        _ => "Updater.Ask.Now",
    });

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResendHelperCommand))]
    private bool _isResendingHelper;

    /// <summary>Đang gửi lại helper thì hàng đó nói đang ở bước nào.</summary>
    public string? ResendText => IsResendingHelper ? Hub.Current?.BusyText : null;

    /// <summary>View gắn vào: mở tấm Phiên bản.</summary>
    public Action? ShowVersions { get; set; }

    [RelayCommand]
    private void OpenVersions() => ShowVersions?.Invoke();

    [RelayCommand(CanExecute = nameof(CanCheckAgain))]
    private Task CheckAgainAsync() => CheckUpdatesCoreAsync(manual: false, quiet: true);

    [RelayCommand]
    private Task OpenReleaseNotesAsync() => OpenPageAsync(_updateInfo?.ReleaseUrl ?? UpdateChecker.ReleasesPage);

    private bool CanResendHelper => Hub.HasConsole && !IsResendingHelper;

    /// <summary>Dừng helper đang chạy rồi gửi lại bản trong ứng dụng. Đang cài gói thì không cắt ngang.</summary>
    [RelayCommand(CanExecute = nameof(CanResendHelper))]
    private async Task ResendHelperAsync()
    {
        if (Hub.Current is not { } console)
        {
            return;
        }

        if (Hub.SwitchGuard?.Invoke() is { } busy)
        {
            await _dialogs.ShowInfoAsync(Loc.T("Console.Busy"), busy);
            return;
        }

        IsResendingHelper = true;
        var problem = await Hub.ReplaceHelperAsync(console);
        IsResendingHelper = false;
        if (problem != null)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Console.StartFailed"), problem);
        }
    }

    // ───────── Theo dõi ─────────

    private ConsoleEntry? _versionConsole;

    private void WatchVersions()
    {
        Hub.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConsoleHub.Current))
            {
                WatchConsole();
            }
        };
        if (Browser != null)
        {
            Browser.PropertyChanged += OnBrowserVersionChanged;
        }
        WatchConsole();
    }

    private void OnBrowserVersionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BrowserViewModel.ExtensionVersion) or nameof(BrowserViewModel.PairedVersions)
            or nameof(BrowserViewModel.Browsers))
        {
            NotifyVersions();
        }
    }

    private void WatchConsole()
    {
        if (_versionConsole != null)
        {
            _versionConsole.PropertyChanged -= OnVersionConsoleChanged;
        }

        _versionConsole = Hub.Current;
        if (_versionConsole != null)
        {
            _versionConsole.PropertyChanged += OnVersionConsoleChanged;
        }

        NotifyVersions();
        _ = AskConsoleAsync();
    }

    private void OnVersionConsoleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConsoleEntry.Status) or nameof(ConsoleEntry.BusyText))
        {
            NotifyVersions();
        }

        if (e.PropertyName == nameof(ConsoleEntry.Status))
        {
            // Máy vừa nối xong: trang Bản update nói được nó đang có gì của game này.
            _ = AskConsoleAsync();
        }
    }

    private void NotifyVersions()
    {
        foreach (var name in VersionProperties)
        {
            OnPropertyChanged(name);
        }

        CheckAgainCommand.NotifyCanExecuteChanged();
        ResendHelperCommand.NotifyCanExecuteChanged();
    }

    private static readonly string[] VersionProperties =
    [
        nameof(AppNewest), nameof(IsAppNews), nameof(UpdatePercent), nameof(UpdateRing), nameof(IsUpdateMoving), nameof(HasHelper), nameof(HelperInUse), nameof(HelperNewest), nameof(IsHelperNews),
        nameof(HasVersionNews), nameof(VersionTip), nameof(BrowserExtensionInUse), nameof(BrowserConnectedVersions), nameof(AppInUseDetail), nameof(LatestText), nameof(LatestDetail), nameof(CheckedText), nameof(ResendText), nameof(CanCheckAgain), nameof(UpdateActionText),
    ];
}
