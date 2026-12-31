using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls.Ios;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Màn hình kết nối đang ở đâu.</summary>
public enum ConnectState
{
    /// <summary>Chưa lưu máy nào (hoặc người dùng muốn chọn máy khác): tìm trong mạng, hoặc gõ IP.</summary>
    Find,
    Offline,
    Resting,
    NoHelper,
    Connecting,
    Failed,
    Ready,
}

public enum StepState
{
    Waiting,
    Running,
    Done,
    Failed,
}

/// <summary>Một trong ba bước nối: thấy PS5, gửi helper, helper trả lời.</summary>
public sealed partial class ConnectStep(string nameKey) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaiting), nameof(IsRunning), nameof(IsDone), nameof(IsFailed))]
    private StepState _state;

    [ObservableProperty] private string _note = string.Empty;

    public string Name => Loc.T(nameKey);

    public bool IsWaiting => State == StepState.Waiting;

    public bool IsRunning => State == StepState.Running;

    public bool IsDone => State == StepState.Done;

    public bool IsFailed => State == StepState.Failed;

    public void Set(StepState state, string note)
    {
        State = state;
        Note = note;
    }

    public void RefreshName() => OnPropertyChanged(nameof(Name));
}

/// <summary>Một PS5 vừa trả lời trong mạng.</summary>
public sealed record FoundRow(FoundConsole Console)
{
    public string Name => Console.Name;

    public string Text => Loc.F(Console.IsAwake ? "Connect.Found.Awake" : "Connect.Found.Resting", Console.Host);
}

/// <summary>
/// Màn hình "Kết nối PS5" mà Cài game và mọi trang của Máy PS5 hiện khi chưa có máy nào trả lời. Chỉ kể lại chuyện <see cref="ConsoleHub"/> đang làm và nhận lệnh của người dùng; việc nối vẫn đi qua
/// <see cref="ConsoleHub.EnsureAsync"/> của trang đang mở. Khi màn hình này đang hiện thì tự tìm máy trong mạng, tự hỏi lại máy đang tắt, và tự nối khi máy lên. Cổng 9021 không bao giờ bị mở chỉ để dò.
/// </summary>
public sealed partial class ConnectViewModel : ObservableObject
{
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(3);

    /// <summary>Đã thấy máy rồi thì chỉ cần nhìn lại thưa hơn.</summary>
    private static readonly TimeSpan LookSlowly = TimeSpan.FromSeconds(8);

    /// <summary>Máy đã sẵn sàng thì trang hiện ra luôn, không nháy màn hình này: chỉ hiện khi việc nối kéo dài hơn chừng này.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(350);

    /// <summary>"Đã kết nối" đứng lại đủ cho vệt sáng quét xong.</summary>
    private static readonly TimeSpan Celebration = TimeSpan.FromMilliseconds(1250);

    private readonly HashSet<object> _viewers = [];
    private readonly Dictionary<string, int> _seenAt = new(StringComparer.Ordinal);
    private CancellationTokenSource? _watch;
    private TaskCompletionSource _nudge = new();
    private LinkStage? _stage;
    private LinkStage _failedAt;
    private string _failure = string.Empty;
    private bool _isStuck;
    private bool _choosing;
    private bool _resting;
    private bool _sent;
    private bool _stopped;

    /// <summary>Lượt nối này đã qua bước đầu: máy có trên mạng.</summary>
    private bool _seen;

    /// <summary>Lượt này chỉ là hỏi lại một máy đang nối: trang tự hiện vòng chờ nhỏ, không mở màn hình kết nối.</summary>
    private bool _quiet;
    private long _readyAt;
    private int _misses;
    private int _round;

    public ConnectViewModel(ConsoleHub hub)
    {
        Hub = hub;
        hub.CurrentChanged += (_, _) => Reset();
        Loc.Current.LanguageChanged += (_, _) =>
        {
            foreach (var step in Steps)
            {
                step.RefreshName();
            }

            Update();
        };
        Update();
    }

    public ConsoleHub Hub { get; }

    /// <summary>Trang đang mở hãy nối (lại).</summary>
    public event EventHandler? Requested;

    /// <summary>Người dùng bấm Dừng trong lúc nối.</summary>
    public event EventHandler? Stopped;

    public IReadOnlyList<ConnectStep> Steps { get; } = [new("Connect.Step.See"), new("Connect.Step.Send"), new("Connect.Step.Answer")];

    public ObservableCollection<FoundRow> Found { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mood), nameof(ShowSteps), nameof(ShowFind), nameof(ShowAddress), nameof(HasButton), nameof(IsButtonPrimary), nameof(ButtonText), nameof(AddressButton), nameof(CanGoBack), nameof(ShowOther), nameof(HasLinks))]
    private ConnectState _state;

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _text = string.Empty;

    /// <summary>Đời máy của PS5 đang dùng, để hiện đúng ảnh; chưa nối lần nào thì chưa biết.</summary>
    [ObservableProperty] private ConsoleModel _model;

    /// <summary>false trong khoảnh khắc đầu của một lượt nối: phần lớn các lần mở trang xong trước đó nên không cần hiện gì.</summary>
    [ObservableProperty] private bool _isOpen;

    /// <summary>Máy đang dùng đã hai lần liền không trả lời: trang đang mở mờ đi và màn hình này nằm lên trên.</summary>
    [ObservableProperty] private bool _isLost;

    public StageMood Mood => State switch
    {
        ConnectState.Find => StageMood.Searching,
        ConnectState.Offline => StageMood.Offline,
        ConnectState.Resting => StageMood.Resting,
        ConnectState.NoHelper => StageMood.Waiting,
        ConnectState.Connecting => StageMood.Connecting,
        ConnectState.Failed => StageMood.Failed,
        _ => StageMood.Ready,
    };

    public bool ShowSteps => State != ConnectState.Find;

    public bool ShowFind => State == ConnectState.Find;

    public bool ShowAddress => State is ConnectState.Find or ConnectState.Offline;

    /// <summary>Đang đứng ở một máy đã lưu thì có lối sang máy khác.</summary>
    public bool ShowOther => State is ConnectState.Offline or ConnectState.Failed or ConnectState.NoHelper;

    /// <summary>Đang chọn máy khác nhưng vẫn còn máy cũ để quay về.</summary>
    public bool CanGoBack => State == ConnectState.Find && Hub.HasConsole;

    /// <summary>Hàng liên kết nhỏ dưới cùng có gì để hiện không.</summary>
    public bool HasLinks => ShowAddress || ShowOther || CanGoBack;

    public bool HasButton => State is ConnectState.Resting or ConnectState.NoHelper or ConnectState.Connecting or ConnectState.Failed;

    public bool IsButtonPrimary => State is ConnectState.NoHelper or ConnectState.Failed;

    public string ButtonText => State switch
    {
        ConnectState.Resting => Loc.T("Connect.Other"),
        ConnectState.NoHelper => Loc.T("Connect.Helper.Start"),
        ConnectState.Connecting => Loc.T("Common.Stop"),
        _ => Loc.T("Common.Retry"),
    };

    public string AddressButton => Loc.T(State == ConnectState.Offline ? "Common.Retry" : "Console.Add.Connect");

    // ───────── Hub kể chuyện ─────────

    /// <summary>Một bước của việc nối vừa bắt đầu.</summary>
    internal void OnStage(ConsoleEntry console, LinkStage stage)
    {
        if (console != Hub.Current)
        {
            return;
        }

        if (stage == LinkStage.Checking)
        {
            _sent = false;
            _seen = false;

            // Máy vẫn đang nối tốt (mở thêm một trang): chỉ hỏi lại cho chắc, không diễn lại màn hình kết nối.
            _quiet = !IsOpen && console.Status?.State == ConsoleState.Ready;
        }
        else if (stage != LinkStage.Ready)
        {
            _quiet = false;
        }

        _seen |= stage != LinkStage.Checking;

        _sent |= stage is LinkStage.Sending or LinkStage.SendingByManager or LinkStage.StoppingOld;
        _failure = string.Empty;
        _choosing = false;
        _readyAt = 0;
        _stage = stage == LinkStage.Ready ? _stage : stage;
        Update();
    }

    internal void OnConnected(ConsoleEntry console)
    {
        if (console != Hub.Current)
        {
            return;
        }

        _stage = null;
        _failure = string.Empty;
        _stopped = false;
        _resting = false;
        _misses = 0;
        IsLost = false;
        Moved = null;
        _readyAt = Stopwatch.GetTimestamp();
        Update();
        _ = LearnAsync(console);
    }

    internal void OnFailed(ConsoleEntry console, Exception ex)
    {
        if (console != Hub.Current)
        {
            return;
        }

        _failedAt = _stage ?? LinkStage.Checking;
        _stage = null;
        _readyAt = 0;
        _isStuck = ex is LoaderException { Problem: LoaderProblem.Stuck };
        _failure = ex switch
        {
            // Loader đứng: payload nào cũng không vào được, bấm Thử lại bao nhiêu lần cũng vậy. Nói đúng việc phải làm.
            LoaderException { Problem: LoaderProblem.Stuck } => Loc.T("Connect.Failed.StuckText"),
            // Cổng nhận helper không mở: nói ngắn việc cần làm, địa chỉ máy đã nằm ở hàng "Thấy PS5".
            LoaderException { Problem: LoaderProblem.Closed, InnerException: System.Net.Sockets.SocketException or OperationCanceledException } => Loc.F("Connect.Failed.Closed", Hub.LoaderPort),
            _ => Hub.Describe(ex),
        };
        Update();
        Nudge();
    }

    /// <summary>Vừa hỏi máy một lượt (10 giây một lần, và dày hơn khi màn hình này đang hiện).</summary>
    internal void OnProbed(ConsoleEntry console)
    {
        if (console != Hub.Current)
        {
            return;
        }

        // Mất liên lạc: máy không trả lời, hoặc trả lời mà helper không còn chạy (máy vừa khởi động lại).
        _misses = console.Status?.State is ConsoleState.Offline or ConsoleState.NoHelper ? _misses + 1 : 0;
        var lost = _misses >= 2;
        if (lost && IsLost)
        {
            // Việc đang chạy có thể vừa xong: để các trang xét lại.
            OnPropertyChanged(nameof(IsLost));
        }

        IsLost = lost;
        if (_stage != null)
        {
            return;
        }

        if (console.Status?.State == ConsoleState.Ready)
        {
            // Helper đã chạy (nạp tay, hoặc máy vừa trở lại): lỗi cũ không còn đúng nữa.
            _failure = string.Empty;
        }
        else
        {
            _readyAt = 0;
        }

        if (_readyAt == 0)
        {
            Update();
        }
    }

    private void Reset()
    {
        _stage = null;
        _failure = string.Empty;
        _choosing = false;
        _resting = false;
        _stopped = false;
        _readyAt = 0;
        _misses = 0;
        IsLost = false;
        Moved = null;
        AddressError = string.Empty;
        Update();
        Nudge();
    }

    /// <summary>
    /// Trang đã đọc xong dữ liệu và sắp hiện ra: nếu người dùng đang nhìn màn hình này thì cho họ thấy "Đã kết nối" trước, không thì hiện trang ngay.
    /// </summary>
    public async Task FinishAsync(CancellationToken ct)
    {
        var left = _readyAt == 0 || !IsOpen || _viewers.Count == 0 || !MotionSettings.Moves ? TimeSpan.Zero : Celebration - Stopwatch.GetElapsedTime(_readyAt);
        if (left > TimeSpan.Zero)
        {
            await Task.Delay(left, ct);
        }

        _readyAt = 0;
    }

    private void Update()
    {
        var current = Hub.Current;
        var status = current?.Status;
        State = _choosing || current == null ? ConnectState.Find
            : _stage != null ? ConnectState.Connecting
            : _readyAt != 0 ? ConnectState.Ready
            : _failure.Length > 0 && _failedAt != LinkStage.Checking && status?.State != ConsoleState.Offline ? ConnectState.Failed
            : status?.State switch
            {
                // Chưa hỏi máy lần nào: đang nối, trừ khi người dùng vừa bấm Dừng.
                null => !_stopped ? ConnectState.Connecting : _seen ? ConnectState.NoHelper : ConnectState.Offline,
                ConsoleState.Offline => _resting ? ConnectState.Resting : ConnectState.Offline,
                ConsoleState.Ready => ConnectState.Ready,
                _ => ConnectState.NoHelper,
            };
        Model = ModelOf(current?.Setting.Model);
        if (State == ConnectState.Offline && Address.Length == 0 && current != null)
        {
            Address = current.Host;
        }

        var host = current?.Host ?? string.Empty;
        (Title, Text) = State switch
        {
            ConnectState.Find => (Loc.T("Connect.Find.Title"), Loc.T("Connect.Find.Text")),
            ConnectState.Offline => (Loc.T("Connect.Offline.Title"), Loc.F("Connect.Offline.Text", host)),
            ConnectState.Resting => (Loc.T("Connect.Resting.Title"), Loc.T("Connect.Resting.Text")),
            ConnectState.NoHelper => (Loc.T("Connect.Helper.Title"), Loc.T("Connect.Helper.Text")),
            ConnectState.Connecting => (Loc.T("Console.Capsule.Connecting"), Loc.T("Connect.Busy.Text")),
            ConnectState.Failed => (Loc.T(_failedAt == LinkStage.Waiting ? "Connect.Failed.Silent" : _isStuck ? "Connect.Failed.Stuck" : "Connect.Failed.Refused"), _failure),
            _ => (Loc.T("Console.State.Ready"), current is { Status.Hello.Firmware: { Length: > 0 } firmware } ? Loc.F("Connect.Ready.Text", current.DisplayName, firmware) : current?.DisplayName ?? string.Empty),
        };

        var size = Loc.F("Connect.Note.Size", Math.Round(ElfSize.Value / 1e6, 1));
        var (see, send, answer) = State switch
        {
            ConnectState.Offline => ((StepState.Failed, Loc.T("Console.State.Offline")), Idle, Idle),
            ConnectState.Resting => ((StepState.Running, Loc.T("Connect.Note.Resting")), Idle, Idle),
            ConnectState.NoHelper => ((StepState.Done, host), Idle, (StepState.Waiting, status is { State: ConsoleState.OtherHelper, Hello: { } old } ? Loc.F("Connect.Note.Old", old.Version) : Loc.T("Connect.Note.NotRunning"))),
            ConnectState.Connecting => _stage switch
            {
                LinkStage.StoppingOld => ((StepState.Done, host), (StepState.Running, Loc.T("Connect.Note.Replacing")), Idle),
                LinkStage.Sending => ((StepState.Done, host), (StepState.Running, Loc.T("Connect.Note.Sending")), Idle),
                LinkStage.SendingByManager => ((StepState.Done, host), (StepState.Running, Loc.T("Connect.Note.ByManager")), Idle),
                LinkStage.Waiting => ((StepState.Done, host), (StepState.Done, size), (StepState.Running, Loc.T("Connect.Note.Waiting"))),
                _ => ((StepState.Running, host), Idle, Idle),
            },
            ConnectState.Failed => _failedAt == LinkStage.Waiting
                ? ((StepState.Done, host), (StepState.Done, size), (StepState.Failed, Loc.T("Console.State.Offline")))
                : ((StepState.Done, host), (StepState.Failed, Loc.T(_isStuck ? "Console.State.Offline" : "Connect.Note.Refused")), Idle),
            ConnectState.Ready => ((StepState.Done, host), (StepState.Done, _sent ? size : Loc.T("Connect.Note.Already")), (StepState.Done, Loc.F("Connect.Note.Version", status?.Hello?.Version ?? HelperPayload.Version))),
            _ => (Idle, Idle, Idle),
        };
        Steps[0].Set(see.Item1, see.Item2);
        Steps[1].Set(send.Item1, send.Item2);
        Steps[2].Set(answer.Item1, answer.Item2);
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(AddressButton));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(HasLinks));
        Open();
    }

    private static readonly (StepState, string) Idle = (StepState.Waiting, string.Empty);

    private static readonly Lazy<int> ElfSize = new(() => HelperPayload.Elf().Length);

    private CancellationTokenSource? _opening;

    /// <summary>Mọi trạng thái hiện ngay, trừ "đang kết nối" chưa đủ lâu.</summary>
    private void Open()
    {
        if (State is not (ConnectState.Connecting or ConnectState.Ready))
        {
            _opening?.Cancel();
            _opening = null;
            IsOpen = true;
        }
        else if (State == ConnectState.Connecting && !_quiet && !IsOpen && _opening == null)
        {
            var opening = _opening = new CancellationTokenSource();
            DispatcherTimer.RunOnce(() =>
            {
                if (!opening.IsCancellationRequested && !_quiet && State == ConnectState.Connecting)
                {
                    IsOpen = true;
                }

                if (_opening == opening)
                {
                    _opening = null;
                }
            }, Patience);
        }
    }

    public static ConsoleModel ModelOf(string? model) => model switch
    {
        null or "" => ConsoleModel.Unknown,
        _ when model.StartsWith("CFI-7", StringComparison.OrdinalIgnoreCase) => ConsoleModel.Pro,
        _ when model.StartsWith("CFI-2", StringComparison.OrdinalIgnoreCase) => ConsoleModel.Slim,
        _ => ConsoleModel.Original,
    };

    /// <summary>Nối xong thì ghi nhớ đời máy và dấu nhận ra máy, để lần sau hiện đúng ảnh và tìm lại được khi địa chỉ đổi.</summary>
    private async Task LearnAsync(ConsoleEntry console)
    {
        if (console.Setting is { Model.Length: > 0, Id.Length: > 0 })
        {
            return;
        }

        try
        {
            var link = console.Link;
            var info = await Task.Run(() => link.Client.InfoAsync());
            var asked = await Task.Run(() => Finder.AskAsync(console.Host));
            Hub.Remember(console, info.Model, asked);
            Update();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Connect.Learn: " + ex.Message);
        }
    }

    // ───────── Tự tìm, tự hỏi lại ─────────

    /// <summary>Một màn hình kết nối vừa hiện ra (mỗi trang có một cái, chỉ một cái được nhìn thấy).</summary>
    public void Show(object viewer)
    {
        if (_viewers.Add(viewer) && _watch == null)
        {
            var watch = _watch = new CancellationTokenSource();
            _ = WatchAsync(watch.Token);
        }
    }

    public void Hide(object viewer)
    {
        if (_viewers.Remove(viewer) && _viewers.Count == 0)
        {
            _watch?.Cancel();
            _watch = null;
            _stopped = false;
            if (State is ConnectState.Ready or ConnectState.Connecting)
            {
                // Lượt nối sau bắt đầu lại từ đầu, không nháy màn hình này.
                IsOpen = false;
            }
        }
    }

    private void Nudge()
    {
        var waiting = _nudge;
        _nudge = new TaskCompletionSource();
        waiting.TrySetResult();
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var nudge = _nudge.Task;
            try
            {
                _round++;
                if (State == ConnectState.Find)
                {
                    await SearchAsync(ct);
                }
                else if (State is ConnectState.Offline or ConnectState.Resting)
                {
                    await AskAgainAsync(ct);
                }
                else if (State == ConnectState.Ready && _readyAt == 0)
                {
                    // Helper đã chạy mà trang còn đóng (bấm Dừng muộn, helper được nạp bằng cách khác, máy vừa trở lại): mở trang.
                    Request();
                }
                else if (State == ConnectState.NoHelper && !_stopped && _failure.Length == 0)
                {
                    // Máy đã lên nhưng chưa có helper: tự nạp một lần, hỏng thì dừng và nói vì sao.
                    Request();
                }
                else if (State is ConnectState.NoHelper or ConnectState.Failed)
                {
                    // Không tự gửi lại (máy có thể đang chạy jailbreak), chỉ nhìn xem helper đã lên bằng cách khác chưa.
                    await Hub.RefreshAsync();
                }

                await Task.WhenAny(nudge, Task.Delay(State == ConnectState.Find && Found.Count > 0 ? LookSlowly : LookAgain, ct));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                DebugLog.Write("Connect.Watch: " + ex);
                await Task.Delay(LookAgain, CancellationToken.None);
            }
        }
    }

    /// <summary>Đã tìm trọn một lượt mà chưa ai trả lời: nói để người dùng gõ IP.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchText), nameof(ShowSearchText))]
    private bool _hasSearched;

    /// <summary>macOS chưa cho ứng dụng dùng mạng cục bộ.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchText))]
    private bool _isBlocked;

    public bool ShowSearchText => Found.Count == 0;

    public string SearchText => Loc.T(IsBlocked ? "Connect.Blocked" : HasSearched ? "Connect.NoneFound" : "Connect.Searching");

    private async Task SearchAsync(CancellationToken ct)
    {
        var round = _round;
        var search = await Finder.FindAsync(console => Dispatcher.UIThread.Post(() => Add(console, round)), ct);
        foreach (var console in search.Consoles)
        {
            Add(console, round);
        }

        // Máy không trả lời ba lượt liền thì bỏ khỏi danh sách.
        foreach (var gone in Found.Where(row => _seenAt.GetValueOrDefault(row.Console.Host) < round - 2).ToList())
        {
            Found.Remove(gone);
        }

        IsBlocked = search.IsBlocked;
        HasSearched = true;
        OnPropertyChanged(nameof(ShowSearchText));
    }

    private void Add(FoundConsole console, int round)
    {
        _seenAt[console.Host] = round;
        var old = Found.FirstOrDefault(row => row.Console.Host == console.Host);
        if (old == null)
        {
            Found.Add(new FoundRow(console));
        }
        else if (old.Console != console)
        {
            Found[Found.IndexOf(old)] = new FoundRow(console);
        }

        OnPropertyChanged(nameof(ShowSearchText));
    }

    /// <summary>Máy đang dùng giờ ở địa chỉ khác (bộ phát vừa cấp lại IP).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMoved), nameof(MovedText))]
    private FoundConsole? _moved;

    public bool HasMoved => Moved != null;

    public string MovedText => Moved is { } moved ? Loc.F("Connect.Moved", moved.Host) : string.Empty;

    private async Task AskAgainAsync(CancellationToken ct)
    {
        if (Hub.Current is not { } console)
        {
            return;
        }

        await Hub.RefreshAsync();
        if (console != Hub.Current || ct.IsCancellationRequested)
        {
            return;
        }

        if (console.Status is { State: not ConsoleState.Offline })
        {
            _resting = false;
            Request();
            return;
        }

        var asked = await Finder.AskAsync(console.Host, ct);
        if (console != Hub.Current)
        {
            return;
        }

        _resting = asked is { IsAwake: false };
        if (_round % 3 == 0 && console.Setting.Id.Length > 0)
        {
            var search = await Finder.FindAsync(null, ct);
            if (console != Hub.Current)
            {
                // Địa chỉ vừa tìm được là của máy cũ: nhận nó thì nút "Dùng địa chỉ mới" sẽ ghi đè địa chỉ của máy vừa chọn.
                return;
            }

            Moved = search.Consoles.FirstOrDefault(other => other.Id == console.Setting.Id && other.Host != console.Host);
        }

        if (_stage == null)
        {
            Update();
        }
    }

    // ───────── Lệnh của người dùng ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddress))]
    private string _address = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddressError))]
    private string _addressError = string.Empty;

    public bool HasAddress => Address.Trim().Length > 0;

    public bool HasAddressError => AddressError.Length > 0;

    partial void OnAddressChanged(string value) => AddressError = string.Empty;

    [ObservableProperty] private bool _showsHelp;

    [RelayCommand]
    private void ToggleHelp() => ShowsHelp = !ShowsHelp;

    private void Request()
    {
        _failure = string.Empty;
        _stopped = false;
        Requested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void UseFound(FoundRow row) => Choose(row.Console.Host, row.Console);

    [RelayCommand]
    private void UseMoved()
    {
        if (Moved is { } moved && Hub.Current is { } console)
        {
            Hub.MoveTo(console, moved);
            Address = string.Empty;
        }
    }

    [RelayCommand]
    private void UseAddress()
    {
        var host = Address.Trim();
        if (host.Length == 0)
        {
            return;
        }

        // "192.168.1" cũng là một địa chỉ hợp lệ với hệ thống nhưng chắc chắn là gõ thiếu.
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || (host.All(c => char.IsAsciiDigit(c) || c == '.') && (host.Count(c => c == '.') != 3 || !IPAddress.TryParse(host, out _))))
        {
            AddressError = Loc.T("Console.Add.BadHost");
            return;
        }

        Choose(host, Found.FirstOrDefault(row => row.Console.Host == host)?.Console);
    }

    private void Choose(string host, FoundConsole? found)
    {
        _choosing = false;
        Address = string.Empty;
        if (!Hub.Choose(host, found))
        {
            Update();
            Request();
        }
    }

    [RelayCommand]
    private void Press()
    {
        switch (State)
        {
            case ConnectState.Resting:
                ChooseOther();
                break;
            case ConnectState.Connecting:
                _stopped = true;
                _stage = null;
                Stopped?.Invoke(this, EventArgs.Empty);
                Update();
                break;
            default:
                Request();
                break;
        }
    }

    /// <summary>Quên máy đang dùng một lúc để tìm máy khác trong mạng; máy cũ vẫn còn trong danh sách.</summary>
    [RelayCommand]
    private void ChooseOther()
    {
        _choosing = true;
        Address = string.Empty;
        Update();
        Nudge();
    }

    [RelayCommand]
    private void GoBack()
    {
        _choosing = false;
        Address = string.Empty;
        Update();
        Request();
    }

    [RelayCommand]
    private void OpenNetworkSettings() => Hub.OpenLink("x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork");

    /// <summary>
    /// Hỏi mạng. Đang chạy thử với helper trên máy tính (PSVIETHOA_PS5_PORT) thì không gửi gì ra mạng thật: chỉ hỏi máy giả ở cổng PSVIETHOA_PS5_FIND của 127.0.0.1, nếu có.
    /// </summary>
    private static class Finder
    {
        private static readonly bool Trial = Environment.GetEnvironmentVariable("PSVIETHOA_PS5_PORT") is { Length: > 0 };

        private static readonly IPEndPoint? Stand = int.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_PS5_FIND"), out var port) ? new IPEndPoint(IPAddress.Loopback, port) : null;

        public static async Task<ConsoleSearch> FindAsync(Action<FoundConsole>? found, CancellationToken ct = default)
        {
            if (!Trial)
            {
                return await Task.Run(() => ConsoleFinder.FindAsync(found: found, ct: ct), ct);
            }

            var one = Stand == null ? null : await ConsoleFinder.AskAsync(Stand, ct: ct);
            return new ConsoleSearch(one == null ? [] : [one], false);
        }

        public static Task<FoundConsole?> AskAsync(string host, CancellationToken ct = default) =>
            !Trial ? Task.Run(() => ConsoleFinder.AskAsync(host, ct: ct), ct) : Stand == null ? Task.FromResult<FoundConsole?>(null) : ConsoleFinder.AskAsync(Stand, ct: ct);
    }
}
