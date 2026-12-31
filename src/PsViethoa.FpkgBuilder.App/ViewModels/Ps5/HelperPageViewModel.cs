using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Trang của helper ngay trên PS5: icon trong Đa phương tiện, việc mở từ điện thoại, và các phiên bản. Dùng chung cho danh sách máy ở góc trên và trang Máy PS5. Công tắc nói điều người dùng muốn; dòng chữ dưới nó nói máy đang thế nào.
/// </summary>
public sealed partial class HelperPageViewModel : ObservableObject
{
    private static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(1);

    /// <summary>Máy thêm hoặc gỡ icon quá lâu thì thôi hỏi; mở lại bảng sẽ hỏi tiếp.</summary>
    private const int MostAsks = 90;

    private readonly ConsoleHub _hub;
    private readonly DialogService _dialogs;
    private bool _loading;
    private bool _watching;

    public HelperPageViewModel(ConsoleHub hub, DialogService dialogs)
    {
        _hub = hub;
        _dialogs = dialogs;
        hub.CurrentChanged += (_, _) =>
        {
            Page = null;
            Manager = null;
            Error = string.Empty;
            RaiseVersions();
        };
        Loc.Current.LanguageChanged += (_, _) => RaiseTexts();
    }

    /// <summary>Null = chưa hỏi, chưa nối, hoặc helper trên máy chưa có trang này.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKnown), nameof(HasAddress), nameof(Link), nameof(Address))]
    private ConsolePage? _page;

    partial void OnPageChanged(ConsolePage? value)
    {
        _loading = true;
        IsTile = value?.Tile == true;
        IsLan = value?.Lan == true;
        _loading = false;
        RaiseTexts();
    }

    public bool IsKnown => Page != null;

    // ───────── Icon trong Đa phương tiện ─────────

    [ObservableProperty] private bool _isTile;

    partial void OnIsTileChanged(bool value)
    {
        if (!_loading)
        {
            _ = SetAsync(tile: value, lan: null);
        }
    }

    public string TileText => Page switch
    {
        null => string.Empty,
        { TileState: "adding" } => Loc.T("Page.Tile.Adding"),
        { TileState: "removing" } => Loc.T("Page.Tile.Removing"),
        { TileState: "shown" } => Loc.T("Page.Tile.Shown"),
        { TileState: "hidden" } => Loc.T("Page.Tile.Hidden"),
        { TileState: "failed", Reason: { Length: > 0 } reason } => Loc.F("Page.Tile.Failed", reason),
        { TileState: "failed" } => Loc.T("Page.Tile.FailedPlain"),
        _ => Loc.T("Page.Tile.Off"),
    };

    /// <summary>Muốn có icon mà máy không có: gỡ trên máy, hoặc thêm hỏng.</summary>
    public bool CanAgain => Page is { Tile: true, TileState: "hidden" or "failed" };

    public string AgainText => Loc.T(Page is { TileState: "failed" } ? "Common.Retry" : "Page.Tile.Again");

    [RelayCommand]
    private Task AgainAsync() => SetAsync(tile: true, lan: null);

    // ───────── Mở từ điện thoại ─────────

    [ObservableProperty] private bool _isLan;

    partial void OnIsLanChanged(bool value)
    {
        if (!_loading)
        {
            _ = SetAsync(tile: null, lan: value);
        }
    }

    public string Address => Page is { Lan: true } page ? page.Address : string.Empty;

    public bool HasAddress => Address.Length > 0;

    /// <summary>Địa chỉ đủ cả "http://", cho mã QR và nút chép: thiếu nó thì camera của điện thoại coi đây là chữ và đem đi tìm kiếm thay vì mở trang.</summary>
    public string Link => HasAddress ? $"http://{Address}/" : string.Empty;

    [RelayCommand]
    private Task CopyAddressAsync() => _dialogs.SetClipboardAsync(Link);

    // ───────── Tự chạy cùng PS5 (Payload Manager) ─────────

    /// <summary>Máy nào bản này đã xem lại bản lưu trong Payload Manager rồi thì không hỏi lại ở mỗi lần nối.</summary>
    private readonly HashSet<string> _synced = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Helper trong Payload Manager của máy đang dùng; null = chưa hỏi, hoặc máy không có Payload Manager.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManager))]
    private ManagerHelper? _manager;

    partial void OnManagerChanged(ManagerHelper? value)
    {
        _loading = true;
        IsBoot = value?.StartsAtBoot == true;
        _loading = false;
        RaiseTexts();
    }

    public bool HasManager => Manager != null;

    [ObservableProperty] private bool _isBoot;

    partial void OnIsBootChanged(bool value)
    {
        if (!_loading)
        {
            _ = SetBootAsync(value);
        }
    }

    /// <summary>Payload Manager tắt tự chạy thì danh sách của nó không có tác dụng: chỉ còn cho lấy helper ra.</summary>
    public bool CanBoot => IsIdle && Manager is { BootEnabled: true } or { StartsAtBoot: true };

    public string BootText => Manager switch
    {
        null => string.Empty,
        { BootEnabled: false } => Loc.T("Page.Boot.Disabled"),
        { StartsAtBoot: true, Stored: { Length: > 0 } version } => Loc.F("Page.Boot.On", version),
        { StartsAtBoot: true } => Loc.T("Page.Boot.OnPlain"),
        _ => Loc.T("Page.Boot.Off"),
    };

    private async Task SetBootAsync(bool value)
    {
        if (IsBusy || _hub.Current is not { } console)
        {
            OnManagerChanged(Manager);
            return;
        }

        IsBusy = true;
        Error = string.Empty;
        try
        {
            var manager = console.Link.Manager;
            var now = await Task.Run(() => manager.SetBootAsync(value, HelperPayload.Elf(), HelperPayload.Version));
            if (console == _hub.Current)
            {
                Manager = now;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Manager: " + ex);
            Error = console == _hub.Current ? _hub.Describe(ex) : string.Empty;
            // Không ghi được: công tắc quay về đúng điều Payload Manager đang giữ.
            OnManagerChanged(Manager);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Hỏi Payload Manager; máy không có nó thì hàng này không hiện.</summary>
    private async Task LookManagerAsync(ConsoleEntry console)
    {
        try
        {
            var manager = console.Link.Manager;
            var now = await Task.Run(() => manager.LookAsync());
            if (console == _hub.Current && !IsBusy)
            {
                Manager = now;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Manager: " + ex.Message);
        }
    }

    /// <summary>
    /// Vừa nối xong: helper đang tự chạy từ Payload Manager mà bản lưu ở đó cũ hơn bản trong ứng dụng thì thay luôn, không thì sau lần jailbreak tới máy lại chạy bản cũ.
    /// </summary>
    internal void OnConnected(ConsoleEntry console)
    {
        RaiseUpdate();
        if (_synced.Add(console.Host))
        {
            _ = SyncAsync(console);
        }
    }

    private async Task SyncAsync(ConsoleEntry console)
    {
        try
        {
            var manager = console.Link.Manager;
            var isChanged = await Task.Run(async () =>
            {
                if (await manager.LookAsync() is not { StartsAtBoot: true, Stored: { } stored } || stored.Length > 0 && !HelperPayload.IsNewer(HelperPayload.Version, stored))
                {
                    return false;
                }

                await manager.UpdateStoredAsync(HelperPayload.Elf(), HelperPayload.Version);
                return true;
            });
            if (isChanged && console == _hub.Current && Manager != null)
            {
                await LookManagerAsync(console);
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Manager: " + ex.Message);
            _synced.Remove(console.Host);
        }
    }

    // ───────── Helper cũ còn đang chạy ─────────

    /// <summary>Máy đang chạy bản cũ vì lần thay vừa rồi không được; rỗng khi không có gì phải thay.</summary>
    public string UpdateText => _hub.Current?.Link.UpdateProblem is { } problem ? _hub.Describe(problem) : string.Empty;

    public bool HasUpdate => UpdateText.Length > 0;

    public string UpdateTitle => Loc.F("Page.Old", HelperVersion, HelperPayload.Version);

    [RelayCommand]
    private async Task UpdateHelperAsync()
    {
        if (IsBusy || _hub.Current is not { } console)
        {
            return;
        }

        if (_hub.SwitchGuard?.Invoke() is { } busy)
        {
            await _dialogs.ShowInfoAsync(Loc.T("Console.Busy"), busy);
            return;
        }

        IsBusy = true;
        var problem = await _hub.ReplaceHelperAsync(console);
        IsBusy = false;
        RaiseUpdate();
        if (problem != null)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Console.StartFailed"), problem);
        }
    }

    private void RaiseUpdate()
    {
        OnPropertyChanged(nameof(UpdateText));
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateTitle));
        RaiseVersions();
    }

    // ───────── Phiên bản ─────────

    public string HelperVersion => _hub.Current?.Status?.Hello?.Version ?? string.Empty;

    public string Firmware => _hub.Current?.Status?.Hello?.Firmware ?? string.Empty;

    /// <summary>"Helper 1.0.0, firmware 10.20": một dòng, chi tiết nằm ở tấm "Phiên bản".</summary>
    public string VersionsText => IsConnected ? Words.Join(Loc.F("Version.HelperAt", HelperVersion), Loc.F("Console.FirmwareAt", Firmware)) : string.Empty;

    /// <summary>Mở tấm "Phiên bản" của cửa sổ (cửa sổ nối vào).</summary>
    public Action? OpenVersions { get; set; }

    /// <summary>Sắp mở tấm khác: bảng nổi đang chứa hàng này tự đóng.</summary>
    public event EventHandler? Leaving;

    [RelayCommand]
    private void ShowVersions()
    {
        Leaving?.Invoke(this, EventArgs.Empty);
        OpenVersions?.Invoke();
    }

    /// <summary>Helper đang chạy và trả lời.</summary>
    public bool IsConnected => HelperVersion.Length > 0 && _hub.Current?.Status?.State == ConsoleState.Ready;

    // ───────── Hỏi và đặt ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanBoot))]
    private bool _isBusy;

    public bool IsIdle => !IsBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _error = string.Empty;

    public bool HasError => Error.Length > 0;

    /// <summary>Hỏi máy một lượt; gọi khi chỗ hiện các công tắc này vừa mở ra.</summary>
    public async Task RefreshAsync()
    {
        RaiseUpdate();
        if (IsBusy || _hub.Current is not { Status.State: ConsoleState.Ready } console)
        {
            if (!IsBusy)
            {
                Page = null;
                Manager = null;
            }

            return;
        }

        _ = LookManagerAsync(console);
        try
        {
            var client = console.Link.Client;
            var page = await Task.Run(() => client.GetPageAsync());
            if (console == _hub.Current && !IsBusy)
            {
                Page = page;
                _ = WatchAsync();
            }
        }
        catch (HelperException)
        {
            // Helper chưa biết lệnh này: không có gì để bật.
            if (console == _hub.Current)
            {
                Page = null;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Page: " + ex.Message);
        }
    }

    private async Task SetAsync(bool? tile, bool? lan)
    {
        if (IsBusy || _hub.Current is not { } console)
        {
            OnPageChanged(Page);
            return;
        }

        IsBusy = true;
        Error = string.Empty;
        try
        {
            var link = await _hub.EnsureAsync();
            var page = await Task.Run(() => link.Client.SetPageAsync(tile, lan));
            if (console == _hub.Current)
            {
                Page = page;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Page: " + ex);
            Error = console == _hub.Current ? _hub.Describe(ex) : string.Empty;
            // Máy không nhận: công tắc quay về đúng điều máy đang giữ.
            OnPageChanged(Page);
        }
        finally
        {
            IsBusy = false;
        }

        _ = WatchAsync();
    }

    /// <summary>Đang thêm hay đang gỡ thì hỏi lại mỗi giây tới khi có kết quả.</summary>
    private async Task WatchAsync()
    {
        if (_watching)
        {
            return;
        }

        _watching = true;
        try
        {
            for (var i = 0; i < MostAsks && Page is { IsChanging: true } && _hub.Current is { } console; i++)
            {
                await Task.Delay(AskAgain);
                if (IsBusy || console != _hub.Current)
                {
                    continue;
                }

                try
                {
                    var client = console.Link.Client;
                    var page = await Task.Run(() => client.GetPageAsync());
                    if (console == _hub.Current && !IsBusy)
                    {
                        Page = page;
                    }
                }
                catch (Exception ex)
                {
                    // Hụt một nhịp (máy đang bận cài icon): hỏi lại ở nhịp sau, không thì hàng này đứng mãi ở "đang thêm".
                    DebugLog.Write("Page: " + ex.Message);
                }
            }
        }
        finally
        {
            _watching = false;
        }
    }

    private void RaiseTexts()
    {
        OnPropertyChanged(nameof(TileText));
        OnPropertyChanged(nameof(CanAgain));
        OnPropertyChanged(nameof(AgainText));
        OnPropertyChanged(nameof(BootText));
        OnPropertyChanged(nameof(CanBoot));
        OnPropertyChanged(nameof(UpdateTitle));
        OnPropertyChanged(nameof(UpdateText));
    }

    private void RaiseVersions()
    {
        OnPropertyChanged(nameof(HelperVersion));
        OnPropertyChanged(nameof(Firmware));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(VersionsText));
    }
}
