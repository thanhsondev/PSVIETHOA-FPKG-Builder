using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Trạng thái PS5 dùng chung của cả ứng dụng: danh sách máy đã lưu, máy đang dùng, helper đã chạy chưa. Mọi trang PS5 và thanh bên cùng nhìn vào một đối
/// tượng này. Chỉ hỏi máy đang dùng, 10 giây một lần, khi cửa sổ đang được dùng; không bao giờ mở cổng 9021 để dò.
/// </summary>
public sealed partial class ConsoleHub : ObservableObject
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly AppSettings _settings;
    private readonly DialogService _dialogs;
    private readonly DispatcherTimer _poll;
    private bool _polling;

    public ConsoleHub(AppSettings settings, DialogService dialogs)
    {
        _settings = settings;
        _dialogs = dialogs;
        foreach (var console in settings.Consoles)
        {
            Consoles.Add(new ConsoleEntry(this, console, Consoles.Count, settings.LoaderPort));
        }

        Consoles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasConsole));
        SetCurrent(Consoles.FirstOrDefault(c => c.Host.Equals(settings.CurrentConsole, StringComparison.OrdinalIgnoreCase)) ?? Consoles.FirstOrDefault());
        // Hàm tạo nhận sẵn việc phải làm thì tự chạy đồng hồ ngay; ở đây chỉ chạy khi cửa sổ đang được dùng.
        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = PollInterval };
        _poll.Tick += (_, _) => _ = RefreshAsync();
        Loc.Current.LanguageChanged += (_, _) =>
        {
            foreach (var console in Consoles)
            {
                console.RefreshTexts();
            }
        };
    }

    public ObservableCollection<ConsoleEntry> Consoles { get; } = new();

    private HelperPageViewModel? _page;

    /// <summary>Trang của helper trên chính PS5 đang dùng.</summary>
    public HelperPageViewModel Page => _page ??= new HelperPageViewModel(this, _dialogs);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConsole))]
    private ConsoleEntry? _current;

    public bool HasConsole => Current != null;

    /// <summary>Đổi sang máy khác (hoặc không còn máy nào): các trang bỏ dữ liệu của máy cũ.</summary>
    public event EventHandler? CurrentChanged;

    /// <summary>Có việc không được bỏ dở với máy đang dùng (đang cài gói) thì trả về câu giải thích, null khi đổi máy hoặc tắt máy được.</summary>
    public Func<string?>? SwitchGuard { get; set; }

    // ───────── Hỏi trạng thái ─────────

    /// <summary>Cửa sổ đang được dùng.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Cửa sổ được dùng / bị bỏ xuống nền: chỉ hỏi máy khi có người nhìn. Vừa được dùng lại thì hỏi ngay, không đợi hết một nhịp.</summary>
    public void SetActive(bool active)
    {
        if (active == IsActive)
        {
            return;
        }

        IsActive = active;
        if (active)
        {
            _poll.Start();
            _ = RefreshAsync();
        }
        else
        {
            _poll.Stop();
        }
    }

    public async Task RefreshAsync()
    {
        if (_polling || Current is not { BusyText.Length: 0 } console)
        {
            return;
        }

        _polling = true;
        try
        {
            await ProbeAsync(console);
            // Đổi máy trong lúc đang đợi máy cũ trả lời (máy tắt thì đợi vài giây): hỏi luôn máy mới, không bắt nó chờ nhịp sau.
            while (Current is { BusyText.Length: 0 } next && next != console)
            {
                console = next;
                await ProbeAsync(console);
            }
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>Hỏi mọi máy một lượt khi mở danh sách.</summary>
    public Task RefreshAllAsync() => Task.WhenAll(Consoles.Where(c => c.BusyText.Length == 0).Select(ProbeAsync));

    private async Task ProbeAsync(ConsoleEntry console)
    {
        var link = console.Link;
        var status = await Task.Run(() => link.ProbeAsync());
        if (ReferenceEquals(link, console.Link))
        {
            if (console.Status != status)
            {
                console.Status = status;
            }

            Connect.OnProbed(console);
        }
    }

    // ───────── Nối ─────────

    /// <summary>Gọi sau mỗi lần nối được tới máy đang dùng (mỗi thao tác đều nối lại một lần).</summary>
    public Action<ConsoleLink>? Connected { get; set; }

    /// <summary>
    /// Nối tới máy đang dùng, tự nạp helper khi chưa chạy. <paramref name="report"/> nhận từng chữ ngắn nói đang làm gì. Ném lỗi đã dịch khi không được.
    /// </summary>
    public async Task<ConsoleLink> EnsureAsync(Action<string>? report = null, CancellationToken ct = default)
    {
        var console = Current ?? throw new InvalidOperationException(Loc.T("Console.Add.Title"));
        var link = console.Link;
        console.Ensuring++;
        var progress = new Progress<LinkStage>(stage =>
        {
            if (ct.IsCancellationRequested)
            {
                // Bước này xếp hàng từ trước khi bị dừng: báo nữa thì màn hình quay lại "đang kết nối" mà không còn gì chạy.
                return;
            }

            Connect.OnStage(console, stage);
            var text = StageText(stage);
            // Bước "đang kiểm tra" xảy ra ở mỗi lần dùng: chỉ hiện ở thanh bên khi thật sự phải nạp helper.
            console.BusyText = stage is LinkStage.Checking or LinkStage.Ready ? string.Empty : text;
            if (text.Length > 0)
            {
                report?.Invoke(text);
            }
        });
        try
        {
            var hello = await Task.Run(() => link.EnsureAsync(progress, ct), ct);
            console.Status = new ConsoleStatus(ConsoleState.Ready, hello);
            Connect.OnConnected(console);
            Page.OnConnected(console);
            Connected?.Invoke(link);
            return link;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            console.BusyText = string.Empty;
            await ProbeAsync(console);
            Connect.OnFailed(console, ex);
            throw;
        }
        finally
        {
            // Báo cáo tiến độ chạy qua hàng đợi của giao diện nên có thể đến sau: dọn dòng "đang…" ở lượt kế tiếp.
            // Lượt khác đang nối cùng máy này thì chữ trên thanh là của lượt đó, không được xoá.
            Dispatcher.UIThread.Post(() =>
            {
                if (--console.Ensuring == 0)
                {
                    console.BusyText = string.Empty;
                }
            }, DispatcherPriority.Background);
        }
    }

    public static string StageText(LinkStage stage) => stage switch
    {
        LinkStage.Checking => Loc.T("Console.Stage.Checking"),
        LinkStage.StoppingOld => Loc.T("Console.Stage.StoppingOld"),
        LinkStage.Sending => Loc.T("Console.Stage.Sending"),
        LinkStage.SendingByManager => Loc.T("Console.Stage.SendingByManager"),
        LinkStage.Waiting => Loc.T("Console.Stage.Waiting"),
        _ => string.Empty,
    };

    /// <summary>Câu lỗi cho người dùng: các lớp Core/Ps5 đã dịch sẵn, lỗi mạng thô thì nói theo cách của ứng dụng.</summary>
    public string Describe(Exception ex) => ex switch
    {
        System.Net.Sockets.SocketException => Loc.F("Ps5.Error.NoAnswer", Current?.Host ?? string.Empty),
        AggregateException { InnerException: { } inner } => Describe(inner),
        // Câu của hệ thống là tiếng Anh; đường dẫn nằm giữa hai dấu nháy của nó.
        UnauthorizedAccessException when ex.Message.IndexOf('\'') is >= 0 and var from && ex.Message.LastIndexOf('\'') is var to && to > from + 1 => Loc.F("Ps5.Error.NoAccess", ex.Message[(from + 1)..to]),
        _ => ex.Message,
    };

    [RelayCommand]
    private async Task StartHelperAsync(ConsoleEntry? console)
    {
        if ((console ?? Current) is not { } target)
        {
            return;
        }

        if (target != Current)
        {
            Use(target);
        }

        try
        {
            await EnsureAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync(Loc.T("Console.StartFailed"), Describe(ex));
        }
    }

    /// <summary>
    /// Thay helper đang chạy bằng bản trong ứng dụng theo lệnh của người dùng. Trả về câu lỗi, null khi xong. Loader không nhận thì helper cũ vẫn chạy và câu lỗi nói thêm điều đó.
    /// </summary>
    public async Task<string?> ReplaceHelperAsync(ConsoleEntry console)
    {
        var link = console.Link;
        var isRunning = true;
        var progress = new Progress<LinkStage>(stage => console.BusyText = isRunning ? StageText(stage) : string.Empty);
        try
        {
            var hello = await Task.Run(() => link.RestartAsync(progress));
            console.Status = new ConsoleStatus(ConsoleState.Ready, hello);
            Page.OnConnected(console);
            return null;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Helper: " + ex);
            await ProbeAsync(console);
            return console.Status?.Hello is { } old ? Describe(ex) + " " + Loc.F("Console.Helper.Kept", old.Version) : Describe(ex);
        }
        finally
        {
            isRunning = false;
            console.BusyText = string.Empty;
            _ = RefreshAsync();
        }
    }

    /// <summary>Đổi cổng ELF loader (trang Payload): dùng cho cả việc nạp helper.</summary>
    public void SetLoaderPort(int port)
    {
        _settings.LoaderPort = port;
        foreach (var console in Consoles)
        {
            console.UseLoaderPort(port);
        }

        SettingsService.Save(_settings);
    }

    // ───────── Danh sách máy ─────────

    [RelayCommand]
    private void Use(ConsoleEntry? console)
    {
        if (console == null || console == Current)
        {
            return;
        }

        if (SwitchGuard?.Invoke() is { } busy)
        {
            _ = _dialogs.ShowInfoAsync(Loc.T("Console.Busy"), busy);
            return;
        }

        SetCurrent(console);
        _settings.CurrentConsole = console.Host;
        SettingsService.Save(_settings);
        CurrentChanged?.Invoke(this, EventArgs.Empty);
        _ = RefreshAsync();
    }

    private void SetCurrent(ConsoleEntry? console)
    {
        Current = console;
        foreach (var entry in Consoles)
        {
            entry.IsCurrent = entry == console;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddAnyway))]
    private string _newHost = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddAnyway))]
    private bool _isAdding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddError), nameof(CanAddAnyway))]
    private string _addError = string.Empty;

    private string _unreachableHost = string.Empty;

    public bool HasAddError => AddError.Length > 0;

    /// <summary>Máy đang tắt hoặc nghỉ thì không trả lời: vẫn cho lưu địa chỉ để dùng sau.</summary>
    public bool CanAddAnyway => !IsAdding && _unreachableHost.Length > 0 && NewHost.Trim() == _unreachableHost;

    partial void OnNewHostChanged(string value) => AddError = string.Empty;

    /// <summary>Thêm máy theo địa chỉ đang gõ: hỏi thử một lần, có trả lời mới lưu và chuyển sang máy đó.</summary>
    [RelayCommand]
    private async Task AddConsoleAsync()
    {
        var host = NewHost.Trim();
        if (IsAdding)
        {
            return;
        }

        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            AddError = Loc.T("Console.Add.BadHost");
            return;
        }

        IsAdding = true;
        AddError = string.Empty;
        try
        {
            var probe = new ConsoleEntry(this, new ConsoleSetting { Host = host }, 0, _settings.LoaderPort);
            await ProbeAsync(probe);
            if (probe.Status is not { State: not ConsoleState.Offline })
            {
                _unreachableHost = host;
                AddError = Loc.F("Ps5.Error.NoAnswer", host);
                return;
            }

            Save(host);
        }
        finally
        {
            IsAdding = false;
        }
    }

    [RelayCommand]
    private void AddAnyway() => Save(NewHost.Trim());

    private void Save(string host)
    {
        var entry = Consoles.FirstOrDefault(c => c.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            var setting = new ConsoleSetting { Host = host };
            _settings.Consoles.Add(setting);
            entry = new ConsoleEntry(this, setting, Consoles.Count, _settings.LoaderPort);
            Consoles.Add(entry);
        }

        _unreachableHost = string.Empty;
        NewHost = string.Empty;
        Added?.Invoke(this, EventArgs.Empty);
        if (entry == Current)
        {
            SettingsService.Save(_settings);
            return;
        }

        Use(entry);
    }

    /// <summary>Vừa thêm xong một máy (bảng chọn máy tự đóng).</summary>
    public event EventHandler? Added;

    [RelayCommand]
    private async Task RenameAsync(ConsoleEntry? console)
    {
        if (console == null)
        {
            return;
        }

        var name = await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Console.Rename.Title"), string.Empty, console.DisplayName, Loc.T("Common.Save"));
        if (name != null)
        {
            console.Rename(name);
            SettingsService.Save(_settings);
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(ConsoleEntry? console)
    {
        if (console != null && console == Current && SwitchGuard?.Invoke() is { } busy)
        {
            await _dialogs.ShowInfoAsync(Loc.T("Console.Busy"), busy);
            return;
        }

        if (console == null || !await _dialogs.ConfirmAsync(Loc.F("Console.Remove.Title", console.DisplayName), Loc.T("Console.Remove.Text"), Loc.T("Common.Remove"), Loc.T("Common.Cancel")))
        {
            return;
        }

        Consoles.Remove(console);
        _settings.Consoles.Remove(console.Setting);
        if (console == Current)
        {
            SetCurrent(Consoles.FirstOrDefault());
            _settings.CurrentConsole = Current?.Host ?? string.Empty;
            CurrentChanged?.Invoke(this, EventArgs.Empty);
            _ = RefreshAsync();
        }

        SettingsService.Save(_settings);
    }
}
