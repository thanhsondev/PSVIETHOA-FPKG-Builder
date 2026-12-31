using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một nhóm dữ liệu sao lưu được, kèm dung lượng đang có trên máy.</summary>
public sealed partial class BackupGroupRow(BackupGroup group, FolderUsage? usage, Action changed) : ObservableObject
{
    public BackupGroup Group { get; } = group;

    public FolderUsage? Usage { get; } = usage;

    public string Title => NameOf(Group);

    public string Detail => Loc.T("Backup.Group." + Group + ".Detail");

    /// <summary>Nhóm không có gì trên máy thì không chọn được.</summary>
    public bool IsAvailable => Usage is { Files: > 0 } or { Bytes: > 0 };

    public string SizeText => IsAvailable ? (Usage!.Partial ? "≥ " : string.Empty) + Formatters.Size(Usage.Bytes) : Loc.T("Backup.Nothing");

    [ObservableProperty] private bool _isSelected = usage is { Files: > 0 } or { Bytes: > 0 };

    partial void OnIsSelectedChanged(bool value) => changed();

    public static string NameOf(BackupGroup group) => Loc.T("Backup.Group." + group);
}

/// <summary>Một lần sao lưu đã có trên máy tính.</summary>
public sealed class SnapshotRow(ConsoleSnapshot snapshot, BackupViewModel owner)
{
    public ConsoleSnapshot Snapshot { get; } = snapshot;

    public BackupViewModel Owner { get; } = owner;

    public string Title => Words.DateAndTime(Snapshot.CreatedUtc.ToLocalTime());

    public string Detail => Words.Join([.. Snapshot.Groups.Select(BackupGroupRow.NameOf), Formatters.Size(Snapshot.Size)]);

    public string SkippedText => Snapshot.Skipped.Count > 0 ? Loc.F("Backup.Skipped", Snapshot.Skipped.Count) : string.Empty;

    public bool HasSkipped => Snapshot.Skipped.Count > 0;
}

/// <summary>Trang Sao lưu &amp; khôi phục: chọn nhóm dữ liệu, một nút sao lưu, danh sách các lần trước.</summary>
public sealed partial class BackupViewModel : Ps5PageViewModel
{
    private readonly AppSettings _settings;
    private ConsoleBackup _backup;
    private CancellationTokenSource? _stop;

    public BackupViewModel(ConsoleHub hub, DialogService dialogs, AppSettings settings)
        : base(hub, dialogs)
    {
        _settings = settings;
        _backup = new ConsoleBackup(FolderOf(settings));
    }

    private static string FolderOf(AppSettings settings) =>
        settings.ConsoleBackupFolder is { Length: > 0 } custom ? custom : Path.Combine(SettingsService.Directory, "console-backups");

    [ObservableProperty] private IReadOnlyList<BackupGroupRow> _groups = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSnapshots))]
    private IReadOnlyList<SnapshotRow> _snapshots = [];

    public bool HasSnapshots => Snapshots.Count > 0;

    public string Folder => _backup.Root;

    public bool CanBackup => Groups.Any(group => group is { IsSelected: true, IsAvailable: true });

    /// <summary>Tổng dung lượng các nhóm đang chọn: con số lớn ở cột phải.</summary>
    public string TotalSize => Formatters.Size(Groups.Where(group => group is { IsSelected: true, IsAvailable: true }).Sum(group => group.Usage!.Bytes));

    public string BackupText => Loc.T(CanBackup ? "Backup.StartNow" : "Backup.StartNone");


    protected override string LoadingText => Loc.T("Backup.Measuring");

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var usage = await Task.Run(() => _backup.MeasureAsync(link, ct), ct);
        ct.ThrowIfCancellationRequested();
        Groups = Enum.GetValues<BackupGroup>().Select(group => new BackupGroupRow(group, usage.GetValueOrDefault(group), RaiseSelection)).ToList();
        RaiseSelection();
        await ReloadSnapshotsAsync();
    }

    private async Task ReloadSnapshotsAsync()
    {
        var backup = _backup;
        Snapshots = (await Task.Run(() => backup.List())).Select(snapshot => new SnapshotRow(snapshot, this)).ToList();
    }

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(CanBackup));
        OnPropertyChanged(nameof(BackupText));
        OnPropertyChanged(nameof(TotalSize));
    }

    protected override void Clear()
    {
        Groups = [];
        RaiseSelection();
    }

    // ───────── Tiến độ ─────────

    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _progressText = string.Empty;

    private IProgress<CopyProgress> Report() => new Progress<CopyProgress>(p =>
    {
        Percent = p.Total > 0 ? Math.Clamp(p.Bytes * 100.0 / p.Total, 0, 100) : 0;
        ProgressText = Words.Join(Formatters.Percent(Percent), p.BytesPerSecond > 0 ? Formatters.Rate(p.BytesPerSecond) : null,
            p.BytesPerSecond > 0 ? Words.Left(TimeSpan.FromSeconds(Math.Min(1e6, (p.Total - p.Bytes) / p.BytesPerSecond))) : null);
    });

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    private async Task<bool> WorkAsync(string text, Func<ConsoleLink, CancellationToken, Task> action)
    {
        if (IsBusy)
        {
            // Việc trước chưa xong: thay _stop ở đây thì nút Dừng không còn dừng được việc đó.
            return false;
        }

        Percent = 0;
        ProgressText = string.Empty;
        var stop = _stop = new CancellationTokenSource();
        var ok = await RunAsync(text, (link, ct) => Task.Run(() => action(link, ct), ct), stop.Token);
        if (!ok && stop.IsCancellationRequested)
        {
            Say(Loc.T("Common.Stopped"));
        }

        return ok;
    }

    // ───────── Sao lưu và khôi phục ─────────

    [RelayCommand]
    private async Task BackupAsync()
    {
        var groups = Groups.Where(group => group is { IsSelected: true, IsAvailable: true }).Select(group => group.Group).ToList();
        if (groups.Count == 0)
        {
            return;
        }

        ConsoleSnapshot? made = null;
        var report = Report();
        if (await WorkAsync(Loc.T("Backup.Running"), async (link, ct) => made = await _backup.BackupAsync(link, groups, report, ct)))
        {
            Problems = made!.Skipped;
            Say(Problems.Count > 0 ? Loc.F("Backup.DoneSkipped", Formatters.Size(made.Size), Problems.Count) : Loc.F("Backup.Done", Formatters.Size(made.Size)), Problems.Count > 0 ? NoticeKind.Warning : NoticeKind.Success);
        }

        await ReloadSnapshotsAsync();
    }

    [RelayCommand]
    private async Task RestoreAsync(SnapshotRow? row)
    {
        if (row == null)
        {
            return;
        }

        var all = row.Snapshot.Groups;
        var picked = await PickDialog.ShowAsync(Dialogs.Owner, Loc.F("Backup.Restore.Title", row.Title), Loc.T("Backup.Restore.Text"),
            all.Select(group => new PickOption(BackupGroupRow.NameOf(group), Loc.T("Backup.Group." + group + ".Detail"))).ToList(), Loc.T("Common.Restore"), multiple: true);
        if (picked is not { Count: > 0 })
        {
            return;
        }

        var report = Report();
        IReadOnlyList<BackupProblem> problems = [];
        if (await WorkAsync(Loc.T("Backup.Restoring"), async (link, ct) => problems = await _backup.RestoreAsync(link, row.Snapshot, picked.Select(index => all[index]).ToList(), report, ct)))
        {
            Problems = problems;
            Say(problems.Count > 0 ? Loc.F("Backup.RestoredExcept", problems.Count) : Loc.T("Backup.Restored"), problems.Count > 0 ? NoticeKind.Warning : NoticeKind.Success);
        }
    }

    /// <summary>Những mục bị bỏ qua ở lượt vừa rồi; thông báo có nút xem danh sách.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProblemsAction))]
    private IReadOnlyList<BackupProblem> _problems = [];

    public string? ProblemsAction => Problems.Count > 0 && Notice.Length > 0 ? Loc.T("Common.ShowList") : null;

    partial void OnProblemsChanged(IReadOnlyList<BackupProblem> value) => Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(ProblemsAction)));

    [RelayCommand]
    private Task ShowProblemsAsync() => ShowListAsync(Problems);

    [RelayCommand]
    private Task ShowSkippedAsync(SnapshotRow? row) => row == null ? Task.CompletedTask : ShowListAsync(row.Snapshot.Skipped);

    private Task ShowListAsync(IReadOnlyList<BackupProblem> problems) =>
        Dialogs.ShowListAsync(Loc.T("Backup.Problems.Title"), problems.Select(problem => new DialogRow(problem.Item, problem.Reason)).ToList());

    // ───────── Thư mục ─────────

    [RelayCommand]
    private async Task OpenFolderAsync(SnapshotRow? row)
    {
        var folder = row?.Snapshot.Folder ?? Folder;
        Directory.CreateDirectory(Folder);
        await Dialogs.OpenFolderAsync(folder);
    }

    [RelayCommand]
    private async Task ChangeFolderAsync()
    {
        if (await Dialogs.PickFolderAsync(Loc.T("Backup.PickFolder"), Folder) is { } folder)
        {
            _settings.ConsoleBackupFolder = folder;
            SettingsService.Save(_settings);
            _backup = new ConsoleBackup(folder);
            OnPropertyChanged(nameof(Folder));
            await ReloadSnapshotsAsync();
        }
    }

    protected override void RefreshTexts()
    {
        Groups = Groups.Select(row => new BackupGroupRow(row.Group, row.Usage, RaiseSelection) { IsSelected = row.IsSelected }).ToList();
        Snapshots = Snapshots.Select(row => new SnapshotRow(row.Snapshot, this)).ToList();
        RaiseSelection();
    }
}
