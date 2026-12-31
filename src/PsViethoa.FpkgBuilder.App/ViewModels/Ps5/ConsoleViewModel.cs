using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Trang Máy PS5: tình trạng máy (đọc lại 5 giây một lần khi trang đang mở), game đang chạy, bộ nhớ, helper, nguồn và quạt.</summary>
public sealed partial class ConsoleViewModel : Ps5PageViewModel
{
    private const int FanMinimum = 45, FanMaximum = 80, Hot = 85;

    private readonly DispatcherTimer _timer;
    private bool _reading;

    public ConsoleViewModel(ConsoleHub hub, DialogService dialogs)
        : base(hub, dialogs)
    {
        _timer = Timers.Idle(5000, () => _ = PollAsync());
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelText), nameof(FirmwareText), nameof(UptimeText), nameof(CpuText), nameof(SocText), nameof(FanText), nameof(IsGameRunning), nameof(GameText), nameof(CpuNumber), nameof(ChipText), nameof(FanNumber), nameof(SystemText), nameof(IsFanChanged), nameof(FactsText), nameof(CpuValue), nameof(SocValue), nameof(FanValue), nameof(IsCpuHot), nameof(IsSocHot),
        nameof(CanSetFan), nameof(FanLimit), nameof(FanDefaultText), nameof(FanLine), nameof(Model), nameof(ModelName), nameof(UpText))]
    private ConsoleInfo? _info;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeColumns), nameof(Widgets))]
    private IReadOnlyList<VolumeRow> _volumes = [];

    /// <summary>Hàng thẻ dưới các biểu tượng: các ổ rồi tới chính máy PS5, các cột bằng nhau.</summary>
    public IReadOnlyList<object> Widgets => Volumes.Count == 0 ? [] : [.. Volumes, this];

    /// <summary>Tối đa bốn thẻ một hàng; năm, sáu thẻ thì ba cột để không có thẻ nào lẻ loi.</summary>
    public int VolumeColumns => Volumes.Count + 1 is var count && count <= 4 ? count : 3;

    public Controls.Ios.ConsoleModel Model => ConnectViewModel.ModelOf(Info?.Model);

    public string ModelName => Info?.ModelName ?? string.Empty;

    /// <summary>"Đã bật 15 giờ 08 phút".</summary>
    public string UpText => Info == null ? string.Empty : Loc.F("Console.Widget.Up", UptimeText.Replace(' ', '\u00A0'));

    [ObservableProperty] private string _helperText = string.Empty;

    public string ModelText => Info is { } i ? Words.Join(i.ModelName, i.Model) : string.Empty;

    public string FirmwareText => Info?.Firmware ?? string.Empty;

    public string UptimeText => Info is { } i ? i.Uptime.TotalDays >= 1 ? Loc.F("Console.Days", (int)i.Uptime.TotalDays, i.Uptime.Hours) : Loc.F("Duration.HoursMinutes", (int)i.Uptime.TotalHours, i.Uptime.Minutes) : string.Empty;

    public string CpuText => Degrees(Info?.CpuTemperature);

    public string SocText => Degrees(Info?.SocTemperature);

    public string FanText => Info?.FanPercent is { } fan ? Formatters.Percent(fan) : "–";

    public bool IsGameRunning => Info?.IsGameRunning == true;

    public string GameText => Info is { IsGameRunning: true } i ? i.RunningName.Length > 0 ? i.RunningName : i.RunningTitleId : Loc.T("Console.NoGame");

    /// <summary>"43°": số lớn giữa đồng hồ.</summary>
    public string CpuNumber => Info?.CpuTemperature is { } cpu ? cpu + "°" : "–";

    /// <summary>"Chip 51°": nhiệt độ thứ hai, chữ nhỏ ở góc thẻ.</summary>
    public string ChipText => Info?.SocTemperature is { } soc ? Loc.F("Console.Chip", soc) : string.Empty;

    public string FanNumber => Info?.FanPercent is { } percent ? percent.ToString(System.Globalization.CultureInfo.InvariantCulture) : "–";

    public string SystemText => Info == null ? string.Empty : Words.Join(Loc.F("Console.FirmwareAt", FirmwareText), Loc.F("Console.UpFor", UptimeText));

    /// <summary>Mở một trang của máy (biểu tượng trên màn hình chính).</summary>
    public Action<Shell.AppPage>? OpenPage { get; set; }

    public double CpuValue => Info?.CpuTemperature ?? 0;

    public double SocValue => Info?.SocTemperature ?? 0;

    public double FanValue => Info?.FanPercent ?? 0;

    /// <summary>Từ 85 °C trở lên thì thang đo chuyển màu cảnh báo.</summary>
    public bool IsCpuHot => Info?.CpuTemperature >= Hot;

    public bool IsSocHot => Info?.SocTemperature >= Hot;

    /// <summary>"PS5 CFI-1215A, firmware 10.20, đã bật 21 giờ 08 phút".</summary>
    public string FactsText => Info == null ? string.Empty : Words.Join(ModelText, Loc.F("Console.FirmwareAt", FirmwareText), Loc.F("Console.UpFor", UptimeText));

    /// <summary>Ảnh của game đang chạy.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGameImage))]
    private Avalonia.Media.Imaging.Bitmap? _gameImage;

    public bool HasGameImage => GameImage != null;

    private string _imageOf = string.Empty;

    /// <summary>Game đổi thì tải ảnh của game mới (ảnh nằm trong thư mục appmeta của máy, có đệm trên đĩa).</summary>
    private async Task LoadGameImageAsync(ConsoleLink link, string titleId)
    {
        if (titleId == _imageOf)
        {
            return;
        }

        _imageOf = titleId;
        GameImage = null;
        if (titleId.Length == 0)
        {
            return;
        }

        // Thẻ "Đang chạy" rộng và ngang: ưu tiên ảnh nền của game, không có thì dùng bìa.
        var image = await RemoteImages.GetAsync(link, $"/user/appmeta/{titleId}/pic0.png", null, 1200) ?? await RemoteImages.GetAsync(link, $"/user/appmeta/{titleId}/icon0.png", null, 1200);
        if (image != null && _imageOf == titleId)
        {
            GameImage = image;
        }
    }

    private static string Degrees(int? value) => value is { } v ? v + " °C" : "–";

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var (info, volumes) = await Task.Run(async () => (await link.Client.InfoAsync(ct), await link.Client.VolumesAsync(ct)), ct);
        // Câu trả lời có thể về đúng lúc vừa đổi máy: không để số của máy cũ hiện lên trang của máy mới.
        ct.ThrowIfCancellationRequested();
        Apply(info, volumes);
        SetFanSilently(Math.Clamp(info.FanTarget ?? FanLimit, FanMinimum, FanLimit));
        ShowHelper();
        UpdateTimer();
        _ = LoadShelfAsync(link, ct);
        _ = Hub.Page.RefreshAsync();
    }

    private void ShowHelper()
    {
        var hello = Hub.Current?.Link.Hello;
        HelperText = Info == null ? string.Empty : Loc.F(hello?.Install == InstallReadiness.Failed ? "Console.Helper.NoInstall" : "Console.Helper.Running", hello?.Version ?? HelperPayload.Version);
    }

    private void Apply(ConsoleInfo info, IReadOnlyList<ConsoleVolume> volumes)
    {
        Info = info;
        if (info.FanTarget is { } reported && _fanTimer?.IsEnabled != true && !IsBusy)
        {
            // Máy tự trả quạt về mặc định khi mở hoặc thoát game: thanh trượt và câu chữ theo đúng điều máy vừa báo.
            _isFanMoved = false;
            SetFanSilently(Math.Clamp(reported, FanMinimum, FanLimit));
            OnPropertyChanged(nameof(FanLine));
        }

        if (Hub.Current?.Link is { } link)
        {
            _ = LoadGameImageAsync(link, info.IsGameRunning ? info.RunningTitleId : string.Empty);
        }

        // Danh sách chỉ thay khi có đổi khác để thanh không vẽ lại mỗi 5 giây.
        if (!volumes.SequenceEqual(Volumes.Select(v => v.Volume)))
        {
            Volumes = volumes.Select(v => new VolumeRow(v)).ToList();
        }
    }

    protected override void Clear()
    {
        // Vừa kéo thanh quạt rồi đổi máy ngay: lệnh đang chờ là của máy cũ, không được gửi sang máy mới.
        _fanTimer?.Stop();
        _isFanMoved = false;
        Info = null;
        Shelf = [];
        ShelfText = string.Empty;
        _gameCount = -1;
        IsShelfLoading = false;
        Volumes = [];
        _imageOf = string.Empty;
        GameImage = null;
        ShowHelper();
        UpdateTimer();
    }

    public override void OnShown()
    {
        base.OnShown();
        UpdateTimer();
        if (GameImage == null)
        {
            // Lần trước không tải được ảnh game đang chạy (máy bận, mất mạng): vào lại trang thì thử lại.
            _imageOf = string.Empty;
        }

        if (IsReady)
        {
            _ = PollAsync();
            _ = Hub.Page.RefreshAsync();
            if (_gameCount < 0 && Hub.Current?.Link is { } link && (!IsShelfLoading || GameShelf.Last(link) != null))
            {
                // Lần trước đọc danh sách game hỏng, hoặc trang khác vừa đọc được trong lúc ở đây còn đợi.
                _ = LoadShelfAsync(link, CancellationToken.None);
            }
        }
    }

    public override void OnHidden()
    {
        base.OnHidden();
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (IsShown && Info != null)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private async Task PollAsync()
    {
        if (_reading || IsBusy || !IsReady || !Hub.IsActive || Hub.Current is not { } console)
        {
            return;
        }

        _reading = true;
        try
        {
            var client = console.Link.Client;
            var (info, volumes) = await Task.Run(async () => (await client.InfoAsync(), await client.VolumesAsync()));
            if (console == Hub.Current && Info != null)
            {
                Apply(info, volumes);
            }
        }
        catch (Exception ex)
        {
            // Một lần hụt có thể do máy đang bận: chỉ đổi sang màn hình lỗi khi máy thật sự không trả lời nữa.
            await Hub.RefreshAsync();
            if (console == Hub.Current && console.Status?.State is ConsoleState.Offline or ConsoleState.NoHelper)
            {
                Clear();
                Fail(ex);
            }
        }
        finally
        {
            _reading = false;
        }
    }

    // ───────── Kệ game ─────────

    /// <summary>Mở một game đã cài (trang Game lo việc hỏi khi có game khác đang chạy).</summary>
    public Func<GameRow, Task>? LaunchGame { get; set; }

    /// <summary>Mở trang Game ở đúng game này.</summary>
    public Action<string>? ShowGame { get; set; }

    private const int ShelfSize = 8;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShelf), nameof(Newest), nameof(ShowShelf), nameof(HasNoGames))]
    private IReadOnlyList<GameRow> _shelf = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowShelf), nameof(HasNoGames))]
    private bool _isShelfLoading;

    /// <summary>Kệ có chỗ sẵn từ lúc đang đọc, nên khi game hiện ra thì phần dưới của trang không nhảy.</summary>
    public bool ShowShelf => HasShelf || IsShelfLoading;

    /// <summary>Máy thật sự chưa có game nào; đọc hỏng thì không được nói thế.</summary>
    public bool HasNoGames => !ShowShelf && _gameCount == 0;

    [ObservableProperty] private string _shelfText = string.Empty;

    private int _gameCount = -1;

    public bool HasShelf => Shelf.Count > 0;

    /// <summary>Game mới cài nhất: mời mở khi máy đang rảnh.</summary>
    public GameRow? Newest => Shelf.FirstOrDefault();

    /// <summary>Game mới cài nhất trước. Đọc sau khi trang đã hiện để không bắt người dùng chờ kệ mới thấy nhiệt độ.</summary>
    private async Task LoadShelfAsync(ConsoleLink link, CancellationToken ct)
    {
        bool IsOld() => ct.IsCancellationRequested || link != Hub.Current?.Link;
        void Take(List<GameRow> games)
        {
            _gameCount = games.Count;
            var shown = games.Take(ShelfSize).ToList();
            if (!shown.SequenceEqual(Shelf))
            {
                Shelf = shown;
            }

            ShelfText = Loc.Count("Console.Shelf.All", _gameCount);
        }

        if (GameShelf.Last(link) is { Count: > 0 } known)
        {
            Take(known);
        }

        IsShelfLoading = Shelf.Count == 0;
        try
        {
            var games = await GameShelf.LoadAsync(link, ct);
            if (!IsOld())
            {
                Take(games);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DebugLog.Write("Shelf: " + ex.Message);
        }
        finally
        {
            // Lượt đã bị bỏ thì kệ là của lượt sau (máy khác): tắt vòng chờ ở đây sẽ báo nhầm "chưa có game nào".
            if (!IsOld())
            {
                IsShelfLoading = false;
                OnPropertyChanged(nameof(HasNoGames));
            }
        }
    }

    [RelayCommand]
    private async Task OpenGameAsync(GameRow? game)
    {
        if (game != null && LaunchGame is { } launch)
        {
            await launch(game);
            await PollAsync();
        }
    }

    [RelayCommand]
    private void SeeGame(GameRow? game) => ShowGame?.Invoke(game?.TitleId ?? string.Empty);

    // ───────── Game đang chạy ─────────

    [RelayCommand]
    private async Task CloseGameAsync()
    {
        if (!await Dialogs.ConfirmAsync(Loc.F("Console.CloseGame.Title", GameText), Loc.T("Console.CloseGame.Text"), Loc.T("Console.CloseGame"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        await RunAsync(string.Empty, async (link, ct) =>
        {
            await Task.Run(() => link.Client.CloseGameAsync(ct), ct);
            Info = await Task.Run(() => link.Client.InfoAsync(ct), ct);
        });
    }

    // ───────── Nguồn ─────────

    [RelayCommand]
    private Task RestartAsync() => PowerAsync(PowerAction.Restart);

    [RelayCommand]
    private Task RestAsync() => PowerAsync(PowerAction.Rest);

    [RelayCommand]
    private Task ShutDownAsync() => PowerAsync(PowerAction.ShutDown);

    private async Task PowerAsync(PowerAction action)
    {
        var key = "Console.Power." + action;
        var text = Hub.SwitchGuard?.Invoke() is { } busy ? busy : Loc.T(IsGameRunning ? "Console.Power.GameRunning" : "Console.Power.Text");
        if (!await Dialogs.ConfirmAsync(Loc.T(key + ".Title"), text, Loc.T(key), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        if (await RunAsync(string.Empty, (link, ct) => Task.Run(() => link.Client.PowerAsync(action, ct), ct)))
        {
            Say(Loc.T(key + ".Sent"), NoticeKind.Success);
        }
    }

    // ───────── Helper ─────────

    [RelayCommand]
    private async Task RestartHelperAsync()
    {
        if (await RunAsync(Loc.T("Console.Stage.Sending"), async (_, _) =>
        {
            if (Hub.Current is { } console && await Hub.ReplaceHelperAsync(console) is { } problem)
            {
                throw new IOException(problem);
            }
        }))
        {
            ShowHelper();
            Say(Loc.T("Console.Helper.Restarted"), NoticeKind.Success);
        }
    }

    // ───────── Quạt ─────────

    /// <summary>Nhiệt độ quạt nhắm tới đang chọn trên thanh trượt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FanTargetText), nameof(FanLine), nameof(IsFanChanged))]
    private double _fanTarget = FanMaximum;

    private Avalonia.Threading.DispatcherTimer? _fanTimer;
    private bool _settingFan;

    private void SetFanSilently(double value)
    {
        _settingFan = true;
        FanTarget = value;
        _settingFan = false;
    }

    /// <summary>Kéo thanh trượt: dừng tay nửa giây thì gửi, không gửi từng nấc trong lúc kéo.</summary>
    partial void OnFanTargetChanged(double value)
    {
        if (_settingFan || Info == null)
        {
            return;
        }

        if (_fanTimer == null)
        {
            _fanTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _fanTimer.Tick += (_, _) =>
            {
                _fanTimer.Stop();
                _ = ApplyFanAsync();
            };
        }

        _isFanMoved = true;
        OnPropertyChanged(nameof(FanLine));
        _fanTimer.Stop();
        _fanTimer.Start();
    }

    /// <summary>Người dùng vừa kéo thanh trượt và máy chưa báo lại.</summary>
    private bool _isFanMoved;

    /// <summary>"Tăng tốc từ 72 °C": mức máy đang dùng (mặc định của Sony có thể cao hơn mức cao nhất đặt được), từ lúc kéo thì là mức đang chọn.</summary>
    public string FanLine => Loc.F("Console.Fan.From", (_isFanMoved ? null : Info?.FanTarget) ?? (int)Math.Round(FanTarget));

    public bool IsFanChanged => CanSetFan && Info?.FanDefault is { } standard && Math.Round(FanTarget) < Math.Min(standard, FanMaximum);

    public string FanTargetText => FanTarget.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " °C";

    public double FanLowest => FanMinimum;

    /// <summary>Không cho đặt cao hơn mức của Sony (khác nhau theo đời máy) và không quá 80 °C.</summary>
    public double FanLimit => Math.Min(FanMaximum, Info?.FanDefault ?? FanMaximum);

    public bool CanSetFan => Info?.FanTarget != null || Info?.FanDefault != null;

    public string FanDefaultText => Info?.FanDefault is { } value ? Loc.F("Console.Fan.DefaultAt", value) : Loc.T("Console.Fan.Default");

    [RelayCommand]
    private async Task ApplyFanAsync()
    {
        var target = (int)Math.Round(FanTarget);
        await RunAsync(string.Empty, (link, ct) => Task.Run(() => link.Client.SetFanTargetAsync(target, ct), ct));
    }

    [RelayCommand]
    private async Task ResetFanAsync()
    {
        if (await RunAsync(string.Empty, (link, ct) => Task.Run(() => link.Client.ResetFanAsync(ct), ct)))
        {
            _isFanMoved = false;
            SetFanSilently(FanLimit);
            Info = Info is { FanDefault: not null } info ? info with { FanTarget = info.FanDefault } : Info;
            Say(Loc.T("Console.Fan.WasReset"), NoticeKind.Success);
        }
    }

    protected override void RefreshTexts()
    {
        foreach (var name in new[] { nameof(ModelText), nameof(ModelName), nameof(UptimeText), nameof(UpText), nameof(SystemText), nameof(FactsText), nameof(GameText), nameof(ChipText), nameof(FanDefaultText), nameof(FanLine) })
        {
            OnPropertyChanged(name);
        }

        ShowHelper();
        ShelfText = _gameCount < 0 ? string.Empty : Loc.Count("Console.Shelf.All", _gameCount);
        Volumes = Volumes.Select(v => new VolumeRow(v.Volume)).ToList();
    }
}
