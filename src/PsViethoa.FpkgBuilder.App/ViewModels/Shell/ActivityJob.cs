using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Shell;

public enum ActivityState
{
    Waiting,
    Running,
    Done,
    Problems,
    Stopped,
}

/// <summary>Một việc đang chạy ở bất kỳ trang nào, cho dải hoạt động ở đáy cửa sổ và danh sách của nó.</summary>
public sealed partial class ActivityJob(AppPage page, string name, Action? stop) : ObservableObject
{
    /// <summary>Bấm vào việc thì mở trang này.</summary>
    public AppPage Page { get; } = page;

    /// <summary>Việc có tấm riêng thì mở luôn tấm đó, sau khi trang đã hiện.</summary>
    public Action? Open { get; init; }

    [ObservableProperty] private string _name = name;

    /// <summary>Tên game của việc; việc không có game thì là tên việc.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private string _game = string.Empty;

    public string Title => Game.Length > 0 ? Game : Name;

    /// <summary>"Đang cài", "Đang tạo": đứng trước phần trăm khi việc có tên game.</summary>
    public string Verb { get; set; } = string.Empty;

    [ObservableProperty] private Avalonia.Media.IImage? _cover;

    /// <summary>"PS5" hoặc "PS4": màu dải trên của hộp game.</summary>
    [ObservableProperty] private string _platform = "PS5";

    /// <summary>Vòng tiến độ của thanh thu nhỏ, 0..1.</summary>
    public double Ring => (Percent ?? 0) / 100;

    /// <summary>"37%, 104 MB/s, còn 4 phút".</summary>
    [ObservableProperty] private string _detail = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KnowsPercent), nameof(Ring))]
    private double? _percent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsSettled), nameof(Dot), nameof(CanStop), nameof(HasProblems))]
    private ActivityState _state = ActivityState.Running;

    private const int MaxLog = 4000;

    /// <summary>Đã làm tới đâu, từng dòng một: tệp nào, lúc nào, hỏng ở đâu.</summary>
    public ObservableCollection<LogEntry> Log { get; } = [];

    /// <summary>Thêm một dòng; giống dòng cuối thì thôi.</summary>
    public void Write(string text, LogLevel level = LogLevel.Info)
    {
        if (text.Length == 0 || (Log.Count > 0 && Log[^1].Message == text))
        {
            return;
        }

        if (Log.Count >= MaxLog)
        {
            Log.RemoveAt(0);
        }

        Log.Add(new LogEntry(level, text));
    }

    partial void OnNameChanged(string value) => Write(value);

    partial void OnStateChanged(ActivityState value)
    {
        switch (value)
        {
            case ActivityState.Running:
                Write(Name);
                break;
            case ActivityState.Done:
                Write(Words.Join(Loc.T("Phase.Done"), Detail), LogLevel.Success);
                break;
            case ActivityState.Stopped:
                Write(Loc.T("Activity.Stopped"), LogLevel.Warning);
                break;
            case ActivityState.Problems:
                foreach (var problem in Problems)
                {
                    Write(problem.Title + ": " + problem.Detail, LogLevel.Error);
                }

                break;
        }
    }

    /// <summary>Những mục không làm được, hiện khi bấm "Xem".</summary>
    public IReadOnlyList<DialogRow> Problems { get; set; } = [];

    public bool KnowsPercent => Percent != null;

    public bool IsActive => State is ActivityState.Waiting or ActivityState.Running;

    public bool IsSettled => !IsActive;

    public bool HasProblems => State == ActivityState.Problems && Problems.Count > 0;

    public bool CanStop => stop != null && IsActive;

    public DotKind Dot => State switch { ActivityState.Done => DotKind.Ok, ActivityState.Problems => DotKind.Warn, ActivityState.Running => DotKind.Busy, _ => DotKind.None };

    [RelayCommand]
    private void Stop() => stop?.Invoke();
}

/// <summary>Mọi việc đang chạy của ứng dụng. Trang tự lo tiến độ của mình; ở đây chỉ gom lại để nhìn được từ trang khác.</summary>
public sealed partial class ActivityCenter : ObservableObject
{
    private const int KeepSettled = 6;

    public ActivityCenter() => Jobs.CollectionChanged += (_, _) => Refresh();

    public ObservableCollection<ActivityJob> Jobs { get; } = [];

    /// <summary>Việc hiện trên dải: việc đang chạy đầu tiên không thuộc trang đang mở.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLead))]
    private ActivityJob? _lead;

    /// <summary>Dòng thứ hai của thanh thu nhỏ: trạng thái của việc đầu, hoặc "và 2 việc khác" khi có nhiều việc.</summary>
    [ObservableProperty] private string _leadText = string.Empty;

    private int _others;

    /// <summary>Nhiều việc cùng chạy: bấm thanh thu nhỏ thì mở danh sách thay vì mở thẳng một trang.</summary>
    public bool HasMany => _others > 0;

    public bool HasLead => Lead != null;

    public bool HasJobs => Jobs.Count > 0;

    public bool HasSettled => Jobs.Any(job => job.IsSettled);

    private AppPage _page;

    /// <summary>Trang vừa đổi: việc của trang đang mở không cần nhắc lại ở dải (trừ việc với tệp, trang Tệp không có tiến độ riêng).</summary>
    public void SetPage(AppPage page)
    {
        _page = page;
        Refresh();
    }

    public void Add(ActivityJob job)
    {
        job.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ActivityJob.State))
            {
                Refresh();
            }
            else if (job == Lead && e.PropertyName is nameof(ActivityJob.Detail) or nameof(ActivityJob.Percent))
            {
                RefreshLead();
            }
        };
        Jobs.Insert(0, job);
        foreach (var old in Jobs.Where(item => item.IsSettled).Skip(KeepSettled).ToList())
        {
            Jobs.Remove(old);
        }
    }

    [RelayCommand]
    private void Remove(ActivityJob? job)
    {
        if (job is { IsSettled: true })
        {
            Jobs.Remove(job);
        }
    }

    [RelayCommand]
    private void ClearSettled()
    {
        foreach (var job in Jobs.Where(job => job.IsSettled).ToList())
        {
            Jobs.Remove(job);
        }
    }

    /// <summary>Đọc lại dòng thứ hai của thanh thu nhỏ; gọi khi số liệu của việc đầu đổi.</summary>
    public void RefreshLead() => LeadText = Lead is not { } lead ? string.Empty
        : _others > 0 ? Loc.F("Activity.AndMore", _others)
        : lead.Game.Length > 0 && lead.Verb.Length > 0 ? Words.Join(lead.Verb, lead.KnowsPercent ? Math.Floor(lead.Percent ?? 0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%" : null) : lead.Detail;

    private void Refresh()
    {
        var visible = Jobs.Where(job => job.IsActive && (job.Page != _page || job.Page == AppPage.Files)).ToList();
        Lead = visible.FirstOrDefault(job => job.State == ActivityState.Running) ?? visible.FirstOrDefault();
        _others = Math.Max(0, visible.Count - 1);
        OnPropertyChanged(nameof(HasMany));
        RefreshLead();
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasSettled));
    }
}
