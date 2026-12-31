using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Shell;

public enum StepState
{
    Waiting,
    Running,
    Done,
    Failed,
}

/// <summary>Một bước của việc đang chạy: xong thì có thời gian, đang chạy thì có phần trăm.</summary>
/// <param name="key">Khoá chữ của bước đã lên kế hoạch; bước do việc tự báo thì không có.</param>
public sealed partial class JobStep(string name, string? key = null) : ObservableObject
{
    internal readonly Stopwatch Watch = new();

    [ObservableProperty] private string _name = name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaiting), nameof(IsRunning), nameof(IsDone), nameof(IsFailed), nameof(Side), nameof(HasNote))]
    private StepState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    private string? _note;

    public bool HasNote => IsRunning && !string.IsNullOrEmpty(Note);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Side), nameof(Ratio))]
    private double? _percent;

    public bool IsWaiting => State == StepState.Waiting;

    public bool IsRunning => State == StepState.Running;

    public bool IsDone => State == StepState.Done;

    public bool IsFailed => State == StepState.Failed;

    public double Ratio => Math.Clamp((Percent ?? 0) / 100, 0, 1);

    public string Side => State switch
    {
        StepState.Running when Percent is { } percent => Math.Floor(percent).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%",
        StepState.Done or StepState.Failed => Formatters.Clock(Watch.Elapsed) is ['0', '0', ':', .. var rest] && rest.Contains(':') ? rest : Formatters.Clock(Watch.Elapsed),
        _ => string.Empty,
    };

    /// <summary>Đổi ngôn ngữ giữa chừng: tên theo ngôn ngữ mới, nếu không thì bước đang chạy không còn khớp với tên mà trang báo.</summary>
    public void RefreshTexts()
    {
        if (key != null)
        {
            Name = Loc.T(key);
        }

        OnPropertyChanged(nameof(Side));
    }
}

/// <summary>Trạng thái đọc từ trang đang chạy việc.</summary>
/// <param name="Step">Tên bước hiện tại, không kèm con số.</param>
/// <param name="Error">Câu nói hỏng ở đâu và làm gì tiếp, khi việc hỏng.</param>
/// <param name="Note">Dòng nhỏ dưới tên bước đang chạy.</param>
public sealed record JobSnapshot(bool IsRunning, string Step, double? Percent, bool IsFailed, bool IsStopped, string Title, string? Error = null, string? Note = null);

/// <summary>
/// Phần bên trái của trang đóng gói trong lúc một việc chạy: các bước và nhật ký sống thế chỗ cho các tuỳ chọn, và ở lại sau khi xong tới khi người dùng quay lại hoặc
/// chạy lượt mới. Nhật ký của mỗi lượt được lưu để xem lại (<see cref="LogHistory"/>). Trang chỉ cần cho biết đang ở bước nào; ở đây lo phần còn lại.
/// </summary>
public sealed partial class JobPanel : ObservableObject
{
    private readonly string _page;
    private readonly Func<JobSnapshot> _read;
    private readonly Func<IReadOnlyList<string>?>? _plan;
    private bool _isPlanned;
    private readonly Stopwatch _watch = new();
    private DispatcherTimer? _tick;
    private bool _wasRunning;
    private int _firstLine;

    /// <param name="page">Tên thư mục nhật ký của trang.</param>
    /// <param name="plan">Khoá tên các bước biết trước của lượt sắp chạy; null thì bước nào tới mới hiện.</param>
    public JobPanel(string page, INotifyPropertyChanged owner, Func<JobSnapshot> read, IReadOnlyList<LogEntry> log, Func<IReadOnlyList<string>?>? plan = null)
    {
        _page = page;
        _read = read;
        _plan = plan;
        Log = log;
        if (log is INotifyCollectionChanged lines)
        {
            // Nhật ký của trang giữ cả các lượt trước: nhớ lượt này bắt đầu từ dòng nào để bản lưu không chép lại chúng.
            lines.CollectionChanged += (_, e) => _firstLine = e.Action switch
            {
                NotifyCollectionChangedAction.Reset => 0,
                NotifyCollectionChangedAction.Remove when e.OldStartingIndex < _firstLine => Math.Max(0, _firstLine - (e.OldItems?.Count ?? 0)),
                _ => _firstLine,
            };
        }

        owner.PropertyChanged += (_, _) => Sync();
        LoadHistory();
        Loc.Current.LanguageChanged += (_, _) => Refresh();
    }

    public ObservableCollection<JobStep> Steps { get; } = [];

    /// <summary>Mọi dòng của lượt đang chạy (ô nhật ký tự lọc).</summary>
    public IReadOnlyList<LogEntry> Log { get; }

    /// <summary>Hiện các bước và nhật ký thay cho tuỳ chọn.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOptions), nameof(CanGoBack))]
    [NotifyCanExecuteChangedFor(nameof(GoBackCommand))]
    private bool _isShown;

    partial void OnIsShownChanged(bool value) => ShownChanged?.Invoke();

    /// <summary>Vừa vào hay vừa rời màn các bước: thẻ kết quả của trang nói về lượt vừa chạy, hay về lượt sắp tới.</summary>
    public Action? ShownChanged { get; init; }

    /// <summary>Nhật ký của lượt vừa xong đã nằm trên đĩa.</summary>
    public Action? Saved { get; init; }

    public bool ShowOptions => !IsShown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyCanExecuteChangedFor(nameof(GoBackCommand))]
    private bool _isRunning;

    /// <summary>Đang chạy thì nút Quay lại hiện mờ; xong, hỏng hay đã dừng thì bấm được.</summary>
    public bool CanGoBack => IsShown && !IsRunning;

    [ObservableProperty] private string? _error;

    [ObservableProperty] private string _elapsedText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHistory), nameof(LastText))]
    private IReadOnlyList<SavedLog> _history = [];

    public bool HasHistory => History.Count > 0;

    /// <summary>Hàng "Nhật ký": lần gần nhất chạy lúc nào, và có hỏng không.</summary>
    public string LastText => History is [var last, ..] ? Words.Join(last.TimeText, last.IsProblem ? Loc.T("Job.Outcome." + last.Outcome) : null) : Loc.T("Job.NoLog");

    /// <summary>Nhật ký tự cuộn theo dòng mới: một lựa chọn chung cho mọi trang, lưu trong cài đặt.</summary>
    public static (Func<bool> Read, Action<bool> Write)? AutoScrollSetting { get; set; }

    public bool AutoScroll
    {
        get => AutoScrollSetting?.Read() ?? true;
        set
        {
            AutoScrollSetting?.Write(value);
            OnPropertyChanged();
        }
    }

    /// <summary>Lệnh của trang trên nhật ký đang chạy.</summary>
    public System.Windows.Input.ICommand? CopyCommand { get; init; }

    public System.Windows.Input.ICommand? SaveCommand { get; init; }

    public System.Windows.Input.ICommand? ClearCommand { get; init; }

    /// <summary>Mở tấm nhật ký; cửa sổ gắn vào.</summary>
    public static Action<JobPanel>? OpenSheet { get; set; }

    /// <summary>Hàng "Nhật ký". Đã quay lại tuỳ chọn thì mở lại màn các bước và nhật ký của lượt vừa chạy; đang ở màn đó, hay phiên này chưa chạy gì, thì mở các lượt đã lưu.</summary>
    [RelayCommand]
    private void OpenHistory()
    {
        if (!IsShown && Steps.Count > 0)
        {
            IsShown = true;
            return;
        }

        LoadHistory();
        OpenSheet?.Invoke(this);
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => IsShown = false;

    /// <summary>Đổi nguồn: các bước của lượt trước không còn liên quan, hàng "Nhật ký" không được mở lại chúng. Bản lưu của lượt đó vẫn nằm trong lịch sử.</summary>
    public void Clear()
    {
        if (!IsRunning)
        {
            IsShown = false;
            Steps.Clear();
        }
    }

    /// <summary>Một việc khác ghi vào cùng ngăn nhật ký.</summary>
    public void RefreshHistory() => LoadHistory();

    private void LoadHistory() => _ = Task.Run(() => LogHistory.List(_page)).ContinueWith(task => History = task.Result, TaskScheduler.FromCurrentSynchronizationContext());

    private void Sync()
    {
        var now = _read();
        if (now.IsRunning && !_wasRunning)
        {
            Begin();
        }

        if (now.IsRunning)
        {
            Move(now.Step, now.Percent, now.Note);
        }

        if (!now.IsRunning && _wasRunning)
        {
            _wasRunning = false;
            // Trang còn đặt nốt kết quả sau khi báo hết chạy: đợi nó xong rồi mới chốt.
            Dispatcher.UIThread.Post(() => End(_read()), DispatcherPriority.Background);
        }
    }

    /// <summary>Bước này hỏng mà việc vẫn đi tiếp (một DLC trong nhiều DLC): dấu lỗi phải nằm đúng ở nó, không ở bước chạy sau cùng.</summary>
    public void Fail(string name)
    {
        if (Steps.FirstOrDefault(step => step.Name == name && (step.State is StepState.Running or StepState.Waiting)) is { } step)
        {
            step.Watch.Stop();
            step.State = StepState.Failed;
            _hasFailedStep = true;
        }
    }

    private bool _hasFailedStep;

    private void Begin()
    {
        _wasRunning = true;
        _hasFailedStep = false;
        Steps.Clear();
        var plan = _plan?.Invoke();
        _isPlanned = plan != null;
        foreach (var key in plan ?? [])
        {
            Steps.Add(new JobStep(Loc.T(key), key));
        }

        Error = null;
        _firstLine = Log.Count;
        _watch.Restart();
        IsRunning = true;
        IsShown = true;
        ElapsedText = Loc.F("Job.Elapsed", "0:00");
        _tick ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ElapsedText = Loc.F("Job.Elapsed", Short(_watch.Elapsed)));
        _tick.Start();
    }

    private static string Short(TimeSpan time) => time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture) : time.ToString(@"m\:ss", System.Globalization.CultureInfo.InvariantCulture);

    private void Move(string name, double? percent, string? note)
    {
        if (name.Length == 0)
        {
            return;
        }

        var current = Steps.FirstOrDefault(step => step.IsRunning);
        if (current?.Name == name)
        {
            current.Percent = percent;
            current.Note = note;
            return;
        }

        var next = Steps.FirstOrDefault(step => step.IsWaiting && step.Name == name);
        if (next == null)
        {
            if (_isPlanned)
            {
                return;
            }

            next = new JobStep(name);
            Steps.Add(next);
        }

        // Bước nào nằm trước bước mới mà chưa chạy thì lượt này không cần tới nó: coi như đã qua.
        foreach (var step in Steps.TakeWhile(step => step != next).Where(step => step.State is StepState.Running or StepState.Waiting))
        {
            step.Watch.Stop();
            step.State = StepState.Done;
        }

        next.Watch.Restart();
        next.Percent = percent;
        next.Note = note;
        next.State = StepState.Running;
    }

    private void End(JobSnapshot now)
    {
        _watch.Stop();
        _tick?.Stop();
        var failed = now.IsFailed || now.IsStopped;
        if (failed && Steps.Count == 0)
        {
            // Hỏng trước cả bước đầu tiên: vẫn phải có một hàng mang dấu lỗi.
            Steps.Add(new JobStep(Loc.T("Ps4.Status.Starting"), "Ps4.Status.Starting") { State = StepState.Running });
        }

        foreach (var step in Steps.Where(step => step.IsRunning || (!failed && step.IsWaiting)).ToList())
        {
            step.Watch.Stop();
            step.State = failed && (now.IsStopped || !_hasFailedStep) ? StepState.Failed : StepState.Done;
        }

        ElapsedText = Loc.F("Job.Took", Short(_watch.Elapsed));
        Error = now.IsFailed ? now.Error : null;
        IsRunning = false;
        var entries = Log.Skip(_firstLine).ToList();
        var outcome = now.IsStopped ? JobOutcome.Stopped : now.IsFailed ? JobOutcome.Failed : JobOutcome.Done;
        _ = Task.Run(() => LogHistory.Save(_page, now.Title, outcome, entries)).ContinueWith(_ =>
        {
            LoadHistory();
            Saved?.Invoke();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Refresh()
    {
        foreach (var step in Steps)
        {
            step.RefreshTexts();
        }

        if (Steps.Count > 0)
        {
            ElapsedText = Loc.F(IsRunning ? "Job.Elapsed" : "Job.Took", Short(_watch.Elapsed));
        }

        OnPropertyChanged(nameof(LastText));
    }
}
