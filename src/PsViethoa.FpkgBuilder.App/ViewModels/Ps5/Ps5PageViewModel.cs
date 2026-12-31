using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Trang nào cũng biết khi nào mình được mở và khi nào bị che, để chỉ làm việc lúc có người nhìn.</summary>
public interface IPage
{
    void OnShown();

    void OnHidden();
}

/// <summary>Trạng thái của khung ConsoleGate.</summary>
public enum GateState
{
    NeedsConsole,
    Connecting,
    Failed,
    Ready,
}

/// <summary>
/// Nền của mọi trang làm việc với PS5. Mở trang là nối (tự nạp helper khi chưa chạy) rồi đọc dữ liệu; đổi máy thì đọc lại; lỗi hiện ngay trong trang kèm nút
/// Thử lại. Trang con chỉ viết <see cref="LoadAsync"/> và các thao tác của mình qua <see cref="RunAsync"/>.
/// </summary>
public abstract partial class Ps5PageViewModel : ObservableObject, IPage
{
    private CancellationTokenSource? _opening;
    private ConsoleEntry? _loadedFor;

    protected Ps5PageViewModel(ConsoleHub hub, DialogService dialogs)
    {
        Hub = hub;
        Dialogs = dialogs;
        _gate = hub.HasConsole ? GateState.Connecting : GateState.NeedsConsole;
        hub.CurrentChanged += (_, _) => OnConsoleChanged();
        hub.Connect.Requested += (_, _) =>
        {
            if (IsShown)
            {
                _ = OpenAsync();
            }
        };
        hub.Connect.Stopped += (_, _) =>
        {
            if (IsShown && Gate == GateState.Connecting)
            {
                _opening?.Cancel();
                Gate = GateState.Failed;
            }
        };
        hub.Connect.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectViewModel.IsLost))
            {
                OnPropertyChanged(nameof(IsLost));
                OnPropertyChanged(nameof(ShowConnect));
            }
        };
        Loc.Current.LanguageChanged += (_, _) => RefreshTexts();
    }

    public ConsoleHub Hub { get; }

    protected DialogService Dialogs { get; }

    /// <summary>Trang đang ở trước mắt người dùng.</summary>
    protected bool IsShown { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsConsole), nameof(IsConnecting), nameof(HasGateError), nameof(IsReady), nameof(IsLost), nameof(ShowConnect))]
    private GateState _gate;

    [ObservableProperty] private string _gateTitle = string.Empty;
    [ObservableProperty] private string _gateText = string.Empty;

    public bool NeedsConsole => Gate == GateState.NeedsConsole;

    public bool IsConnecting => Gate == GateState.Connecting;

    public bool HasGateError => Gate == GateState.Failed;

    public bool IsReady => Gate == GateState.Ready;

    /// <summary>Đang dùng trang thì PS5 ngừng trả lời: trang giữ nguyên, mờ đi, màn hình kết nối nằm lên trên tới khi máy trở lại. Đang chạy một thao tác thì để thao tác đó tự báo.</summary>
    public bool IsLost => IsReady && NeedsHelper && !IsBusy && Hub.Connect.IsLost && Hub.SwitchGuard?.Invoke() == null;

    /// <summary>Hiện màn hình kết nối thay cho (hoặc đè lên) nội dung trang.</summary>
    public bool ShowConnect => !IsReady || IsLost;

    partial void OnGateChanged(GateState value) => OnGateUpdated();

    protected virtual void OnGateUpdated()
    {
    }

    // ───────── Thông báo trong trang ─────────

    [ObservableProperty] private string _notice = string.Empty;
    [ObservableProperty] private NoticeKind _noticeKind;

    protected void Say(string text, NoticeKind kind = NoticeKind.Info)
    {
        NoticeKind = kind;
        Notice = text;
    }

    [RelayCommand]
    private void CloseNotice() => Notice = string.Empty;

    // ───────── Mở trang ─────────

    public virtual void OnShown()
    {
        IsShown = true;
        if (_loadedFor == null || _loadedFor != Hub.Current)
        {
            _ = OpenAsync();
        }
    }

    public virtual void OnHidden() => IsShown = false;

    private void OnConsoleChanged()
    {
        _opening?.Cancel();
        _loadedFor = null;
        Notice = string.Empty;
        Clear();
        if (IsShown || !Hub.HasConsole)
        {
            _ = OpenAsync();
        }
    }

    [RelayCommand]
    private Task ReconnectAsync() => OpenAsync();

    /// <summary>Nối rồi đọc dữ liệu của trang. Đang mở dở thì bỏ lượt cũ.</summary>
    protected virtual async Task OpenAsync()
    {
        _opening?.Cancel();
        if (Hub.Current is not { } console)
        {
            Gate = GateState.NeedsConsole;
            return;
        }

        var opening = _opening = new CancellationTokenSource();
        // Trang đang có dữ liệu mà chỉ mất liên lạc: nối lại ở dưới, trang giữ nguyên và mờ đi, thẻ kết nối nằm đè lên.
        var keeps = IsLost && _loadedFor == console;
        GateText = ConsoleHub.StageText(LinkStage.Checking);
        if (!keeps)
        {
            Gate = NeedsHelper ? GateState.Connecting : GateState.Ready;
        }

        LoadError = string.Empty;
        try
        {
            var link = await Hub.EnsureAsync(text => GateText = text, opening.Token);
            GateText = LoadingText;
            await LoadAsync(link, opening.Token);
            await Hub.Connect.FinishAsync(opening.Token);
            if (opening.IsCancellationRequested)
            {
                return;
            }

            _loadedFor = console;
            Gate = GateState.Ready;
            LoadError = string.Empty;
        }
        catch (Exception ex)
        {
            if (opening.IsCancellationRequested)
            {
                return;
            }

            if (!NeedsHelper)
            {
                LoadError = Hub.Describe(ex);
                return;
            }

            if (keeps && IsLost)
            {
                DebugLog.Write(GetType().Name + ": " + ex);
                return;
            }

            Fail(ex);
        }
    }

    /// <summary>Thay nội dung trang bằng lỗi và nút Thử lại.</summary>
    protected void Fail(Exception ex)
    {
        DebugLog.Write(GetType().Name + ": " + ex);
        _loadedFor = null;
        GateTitle = Loc.T(Hub.Current?.Status?.State switch
        {
            ConsoleState.Offline => "Console.Gate.Offline",
            // Máy vẫn trả lời, chỉ dữ liệu của trang này là hỏng: đừng nói "không kết nối được".
            ConsoleState.Ready => "Page.NoData",
            _ => "Console.Gate.Failed",
        });
        GateText = Hub.Describe(ex);
        Gate = GateState.Failed;
    }

    /// <summary>false = trang dùng được một phần khi helper chưa chạy (trang Payload): hiện nội dung ngay, lỗi đọc dữ liệu nằm ở <see cref="LoadError"/>.</summary>
    protected virtual bool NeedsHelper => true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadError))]
    private string _loadError = string.Empty;

    public bool HasLoadError => LoadError.Length > 0;

    /// <summary>Chữ hiện trong lúc đọc dữ liệu lần đầu.</summary>
    protected virtual string LoadingText => Loc.T("Console.Gate.Loading");

    /// <summary>Đọc dữ liệu của trang từ máy đã nối. Chạy trên luồng giao diện, việc nặng thì tự đưa ra nền.</summary>
    protected abstract Task LoadAsync(ConsoleLink link, CancellationToken ct);

    /// <summary>Bỏ dữ liệu của máy cũ.</summary>
    protected virtual void Clear()
    {
    }

    // ───────── Thao tác ─────────

    /// <summary>Trang đang bận một thao tác; các nút khoá theo.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(IsLost), nameof(ShowConnect))]
    private bool _isBusy;

    [ObservableProperty] private string _busyText = string.Empty;

    public bool IsIdle => !IsBusy;

    /// <summary>Chạy một thao tác với máy: nối lại nếu cần, lỗi thành thông báo trong trang. Trả về true khi xong.</summary>
    protected async Task<bool> RunAsync(string busyText, Func<ConsoleLink, CancellationToken, Task> action, CancellationToken ct = default)
    {
        if (IsBusy)
        {
            return false;
        }

        IsBusy = true;
        BusyText = busyText;
        Notice = string.Empty;
        try
        {
            var link = await Hub.EnsureAsync(null, ct);
            await action(link, ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            DebugLog.Write(GetType().Name + ": " + ex);
            Say(Hub.Describe(ex), NoticeKind.Error);
            return false;
        }
        finally
        {
            IsBusy = false;
            BusyText = string.Empty;
        }
    }

    protected virtual void RefreshTexts()
    {
    }
}
