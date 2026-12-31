using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Bắt link từ trình duyệt: tiện ích của PSVIETHOA gửi link tải PKG sang trang Cài PKG. Ở đây lo việc bật / tắt, trạng thái nối, ghép đôi và các bước cài tiện ích.
/// Địa chỉ và header của link có thể mang khoá riêng nên không bao giờ ghi ra nhật ký hay cài đặt.
/// </summary>
public sealed partial class BrowserViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly DialogService _dialogs;
    private bool _hooked;

    public BrowserViewModel(AppSettings settings, DialogService dialogs)
    {
        _settings = settings;
        _dialogs = dialogs;
        _isEnabled = settings.CatchBrowserLinks;
        Loc.Current.LanguageChanged += (_, _) => Refresh();
    }

    /// <summary>Link vừa tới; trang Cài PKG thêm hàng ngay.</summary>
    public Action<CaughtLink>? Caught { get; set; }

    [ObservableProperty] private bool _isEnabled;

    [ObservableProperty] private bool _isConnected;

    /// <summary>"Đã nối với Chrome", "Chưa nối trình duyệt nào", "Đang tắt".</summary>
    [ObservableProperty] private string _stateText = string.Empty;

    [ObservableProperty] private IReadOnlyList<PairedBrowser> _browsers = [];

    [ObservableProperty] private IReadOnlyList<InstalledBrowser> _installed = [];

    [ObservableProperty] private InstalledBrowser? _selected;

    /// <summary>Bản tiện ích mà ứng dụng đang xuất ra, giữ cả hậu tố bản thử.</summary>
    public string ExtensionVersion => BrowserBridge.Current?.Version ?? AppInfo.Version;

    /// <summary>Các trình duyệt đã ghép đôi cùng số tiện ích cuối cùng chúng báo về.</summary>
    public string PairedVersions => Browsers.Count == 0
        ? Loc.T("Version.NotConnected")
        : string.Join(", ", Browsers.Select(browser => string.IsNullOrWhiteSpace(browser.Version)
            ? browser.Name
            : $"{browser.Name} {browser.Version}"));

    partial void OnIsEnabledChanged(bool value)
    {
        _settings.CatchBrowserLinks = value;
        SettingsService.Save(_settings);
        Run();
    }

    /// <summary>Cửa sổ đã mở: bắt đầu nghe nếu đang bật.</summary>
    public void Start() => Run();

    /// <summary>Đưa cửa sổ ứng dụng ra trước để người dùng thấy hộp hỏi link vừa bắt.</summary>
    public void BringToFront()
    {
        var owner = _dialogs.Owner;
        if (owner.WindowState == Avalonia.Controls.WindowState.Minimized)
        {
            owner.WindowState = Avalonia.Controls.WindowState.Normal;
        }

        if (!owner.IsVisible)
        {
            owner.Show();
        }

        // Windows có thể từ chối Activate khi app đang ở nền. Nhấp Topmost một
        // nhịp rồi tắt lại là cách Avalonia dùng để đưa cửa sổ lên mà không ghim.
        owner.Topmost = true;
        owner.Topmost = false;
        owner.Activate();
    }

    private void Run()
    {
        try
        {
            if (BrowserBridge.Current == null)
            {
                BrowserBridge.Initialize(SettingsService.Directory, AppInfo.Version);
            }

            var bridge = BrowserBridge.Current!;
            if (!_hooked)
            {
                _hooked = true;
                bridge.StateChanged += () => Dispatcher.UIThread.Post(Refresh);
                bridge.LinkCaught += link => Dispatcher.UIThread.Post(() => Caught?.Invoke(link));
                bridge.PairingRequested += request => Dispatcher.UIThread.Post(() => _ = AskAsync(request));
                foreach (var link in bridge.DrainPendingLinks())
                {
                    Caught?.Invoke(link);
                }
            }

            if (IsEnabled)
            {
                bridge.Start();
            }
            else
            {
                bridge.Stop();
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Browser: " + ex.GetType().Name);
        }

        Refresh();
    }

    private void Refresh()
    {
        var bridge = BrowserBridge.Current;
        var state = bridge?.State ?? BrowserBridgeState.Off;
        Browsers = bridge?.Browsers ?? [];
        OnPropertyChanged(nameof(ExtensionVersion));
        OnPropertyChanged(nameof(PairedVersions));
        IsConnected = state == BrowserBridgeState.Connected;
        StateText = !IsEnabled || state == BrowserBridgeState.Off ? Loc.T("BrowserPage.Off")
            : IsConnected ? Loc.F("BrowserPage.Connected", string.Join(", ", Browsers.OrderByDescending(browser => browser.LastContact).Take(2).Select(browser => browser.Name)))
            : Loc.T("BrowserPage.Waiting");
    }

    /// <summary>Trình duyệt mới xin nối: hỏi một lần, tên trình duyệt nằm trong câu hỏi.</summary>
    private async Task AskAsync(PairingRequest request)
    {
        if (await _dialogs.ConfirmAsync(Loc.F("BrowserPage.Pair.Title", request.BrowserName), Loc.T("BrowserPage.Pair.Text"), Loc.T("BrowserPage.Pair.Allow"), Loc.T("BrowserPage.Pair.Deny")))
        {
            request.Allow();
        }
        else
        {
            request.Deny();
        }
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        try
        {
            var extension = BrowserBridge.Current!.Extension;
            Installed = await Task.Run(() =>
            {
                extension.Extract();
                return extension.InstalledBrowsers();
            });
            Selected = Installed.FirstOrDefault(browser => browser.Supported) ?? Installed.FirstOrDefault();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Browser: " + ex.GetType().Name);
            Installed = [];
        }

        Refresh();
        await Views.BrowserDialog.ShowAsync(_dialogs.Owner, this);
    }

    [RelayCommand]
    private Task OpenFolderAsync() => Selected is { } browser ? _dialogs.OpenFolderAsync(browser.Folder) : Task.CompletedTask;

    [RelayCommand]
    private void Forget(PairedBrowser? browser)
    {
        if (browser != null)
        {
            BrowserBridge.Current?.Revoke(browser.Id);
            Refresh();
        }
    }

    public void Shutdown() => BrowserBridge.Current?.Dispose();
}
