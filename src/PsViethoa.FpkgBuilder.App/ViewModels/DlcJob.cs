using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Tạo riêng những gói DLC chọn trong tấm "Chọn DLC" của trang Tạo PKG, không động tới gói game. Lượt chạy, nhật ký và kết quả là của riêng nó, để thẻ của gói game không lẫn với nó; trong lúc
/// chạy thì các bước của nó thế chỗ cho cả trang (Views/DlcJobView.axaml).
/// </summary>
public sealed partial class DlcJob : ObservableObject
{
    /// <summary>Gói chỉ mở khoá thì chỉ có phần đầu gói và ảnh bìa.</summary>
    private const long EmptyPackageBytes = 1_400_000;

    private readonly AppSettings _settings;
    private readonly DialogService _dialogs;
    private readonly Stopwatch _watch = new();
    private CancellationTokenSource? _stop, _estimating;
    private IReadOnlyList<string> _planned = [];
    private DlcProgress _last;
    private string _expectedFor = string.Empty;
    private long _madeBytes;

    public DlcJob(MainViewModel build, AppSettings settings, DialogService dialogs)
    {
        (Build, _settings, _dialogs) = (build, settings, dialogs);
        // Chung một ngăn nhật ký với gói game: hàng "Nhật ký" của trang kể cả hai.
        Job = new JobPanel("ps5-build", this, ReadJob, LogEntries, () => _planned) { CopyCommand = CopyLogCommand, ClearCommand = ClearLogCommand, ShownChanged = Raise, Saved = () => build.BuildJob.RefreshHistory() };
        Loc.Current.LanguageChanged += (_, _) => OnPropertyChanged(string.Empty);
    }

    public MainViewModel Build { get; }

    public JobPanel Job { get; }

    public LogCollection LogEntries { get; } = [];

    // ───────── Lượt đang chạy ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetCoresNow))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isBusy;

    /// <summary>Đang chạy vẫn đổi được số nhân, như gói game.</summary>
    public bool CanSetCoresNow => IsBusy && FastNative.IsAvailable;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isStopping;

    [ObservableProperty] private StatusKind _status = StatusKind.Ready;

    [ObservableProperty] private double _percent;

    /// <summary>"DLC 1 trên 3".</summary>
    [ObservableProperty] private string _line = string.Empty;

    /// <summary>"Đã đóng 4,2 / 15,3 GB".</summary>
    [ObservableProperty] private string _packedText = string.Empty;

    /// <summary>Tốc độ và thời gian còn lại.</summary>
    [ObservableProperty] private string _metricsText = string.Empty;

    [ObservableProperty] private string? _error;

    /// <summary>Các gói lượt vừa rồi tạo được, kể cả khi nó bị dừng giữa chừng.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPackages), nameof(InstallText))]
    private IReadOnlyList<string> _packages = [];

    public bool HasPackages => !IsBusy && Packages.Count > 0;

    public string InstallText => Loc.Count("Dlc.InstallOnly", Packages.Count);

    private JobSnapshot ReadJob() => new(IsBusy, _last.ContentId is { Length: > 0 } id ? LabelOf(id) : string.Empty, _last.Percent, Status == StatusKind.Error, Status == StatusKind.Canceled, Build.MetaTitle + " DLC", Error,
        _last.WrittenBytes > 0 ? Loc.F("Build.SoFar", Formatters.Size(_last.WrittenBytes)) : null);

    private static string LabelOf(string contentId) => contentId.Length > 20 ? contentId[20..] : contentId;

    public async Task StartAsync(IReadOnlyList<DlcItem> wanted)
    {
        if (IsBusy || Build.IsBuilding || wanted.Count == 0)
        {
            return;
        }

        var options = DlcBuildOptions.For(Build.NewRequest());
        if (options.OutputFolder.Trim().Length == 0)
        {
            Build.AskForOutput();
            return;
        }

        // Dữ liệu chưa nén là mức cao nhất gói có thể cần.
        var data = wanted.Sum(item => item.Bytes);
        var disk = await Task.Run(() => DiskSpaceAdvisor.Check(options.OutputFolder, options.TemporaryFolder, data, 0, true, data + wanted.Count * EmptyPackageBytes));
        if (!disk.Sufficient && !await _dialogs.ConfirmAsync(Loc.T("Build.DiskTitle"), Loc.F("Build.DiskBody", disk.Summary), Loc.T("Build.DiskYes"), Loc.T("Common.Cancel")))
        {
            return;
        }

        SettingsService.Save(_settings);
        var (source, meter, made) = (Build.SourcePath.Trim(), new ByteRate(), new List<string>());
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _planned = wanted.Select(item => item.Entry.Label).ToList();
        _last = default;
        LogEntries.Clear();
        (Error, Packages, Percent) = (null, [], 0);
        (Line, PackedText, MetricsText) = (Loc.T("Status.Building"), string.Empty, string.Empty);
        _watch.Restart();
        SetStatus(StatusKind.Working, "Status.Building");
        IsStopping = false;
        IsBusy = true;
        Build.IsLastJobDlc = true;
        try
        {
            using var awake = Build.PreventSleep ? SleepInhibitor.TryAcquire() : null;
            var results = await Task.Run(() => DlcPackageBuilder.BuildAll(wanted.Select(item => item.Entry), options with
            {
                DiskFull = Build.AskDiskFullRetry,
                OutputConflict = Build.AskOutputConflict,
                Progress = now => Dispatcher.UIThread.Post(() => Show(now, meter)),
                Finished = result => Dispatcher.UIThread.Post(() => Keep(result, wanted, options, made)),
            }, Write, token), token);
            // Các gói vừa xong được cất ở luồng giao diện, sau lượt này một nhịp.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var failed = results.Where(result => !result.Success && !result.IsSkipped).ToList();
            if (failed.Count == 0)
            {
                Write(new LogEntry(LogLevel.Success, Loc.F("Cli.DlcSummary", made.Count, made.Count, options.OutputFolder)));
                SetStatus(StatusKind.Success, made.Count == 1 ? "Dlc.Done.One" : "Dlc.Done", made.Count);
            }
            else
            {
                Error = Explain(failed);
                SetStatus(StatusKind.Error, "Dlc.DoneSome", made.Count, made.Count + failed.Count);
            }
        }
        catch (OperationCanceledException)
        {
            Write(new LogEntry(LogLevel.Warning, Loc.T("Build.UserCanceled")));
            SetStatus(StatusKind.Canceled, "Status.Canceled");
        }
        catch (Exception ex)
        {
            Write(new LogEntry(LogLevel.Error, Loc.F("Build.Error", ex.Message)));
            DebugLog.Write("Dlc: " + ex);
            Error = Faults.Say(ex, source);
            SetStatus(StatusKind.Error, "Status.Failed");
        }

        _watch.Stop();
        _stop.Dispose();
        _stop = null;
        _madeBytes = made.Where(File.Exists).Sum(path => new FileInfo(path).Length);
        Packages = made;
        IsBusy = false;
        Raise();
        if (Status == StatusKind.Success)
        {
            _ = Build.OfferInstallAsync(Packages);
        }
    }

    /// <summary>"GOWRDLCCONTENT00: hết chỗ trống", mỗi gói hỏng một dòng.</summary>
    internal static string Explain(IEnumerable<DlcBuildResult> failed) => string.Join("\n", failed.Take(4).Select(result => result.Entry.Label + ": " + result.Error));

    private void Keep(DlcBuildResult result, IReadOnlyList<DlcItem> wanted, DlcBuildOptions options, List<string> made)
    {
        if (result.OutputPath is { } path && wanted.FirstOrDefault(item => item.Entry.ContentId == result.Entry.ContentId) is { } item)
        {
            made.Add(path);
            Build.DlcShelf.Put(item, options, path);
        }
        else if (!result.IsSkipped)
        {
            Job.Fail(result.Entry.Label);
        }
    }

    private void Show(DlcProgress now, ByteRate meter)
    {
        if (!IsBusy || now.Done >= now.Total)
        {
            return;
        }

        _last = now;
        meter.Add(_watch.Elapsed.TotalSeconds, now.ReadBytes);
        if (!IsStopping)
        {
            Line = Loc.F("Dlc.Now", now.Done + 1, now.Total);
        }

        PackedText = Loc.F("Build.Packed", Formatters.Pair(now.ReadBytes, now.TotalBytes));
        MetricsText = Words.Join(meter.PerSecond > 0 ? Formatters.Rate(meter.PerSecond) : null, meter.Left(now.TotalBytes - now.ReadBytes) is { } left ? Loc.F("Eta.Remaining", Formatters.Duration(left)) : null);
        // Đổi sau cùng: các bước đọc lại mọi con số mỗi khi nó đổi.
        Percent = now.ReadBytes * 100.0 / Math.Max(1, now.TotalBytes);
    }

    private bool CanStop => IsBusy && !IsStopping;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        IsStopping = true;
        Line = Loc.T("Status.Canceling");
        Write(new LogEntry(LogLevel.Warning, Loc.T("Build.CancelRequested")));
        _stop?.Cancel();
    }

    /// <summary>Đổi game: gói của game trước không còn liên quan.</summary>
    public void Forget()
    {
        if (!IsBusy)
        {
            Packages = [];
            Job.Clear();
            SetStatus(StatusKind.Ready, "Status.Ready");
        }
    }

    // ───────── Thẻ kết quả ─────────

    private string _statusKey = "Status.Ready";
    private object?[] _statusArgs = [];

    private void SetStatus(StatusKind kind, string key, params object?[] args)
    {
        (_statusKey, _statusArgs) = (key, args);
        Status = kind;
        Raise();
    }

    public bool IsDone => !IsBusy && Status == StatusKind.Success;

    public bool IsFailed => !IsBusy && Status == StatusKind.Error;

    public string ResultLabel => Loc.T(IsBusy ? "Build.Now.Dlc" : "Common.Result");

    public string ResultCaption => IsBusy ? string.Empty : Loc.F(_statusKey, _statusArgs);

    public string ResultAmount => IsDone ? Formatters.Size(_madeBytes) : string.Empty;

    public string ResultNote => IsDone ? Loc.T("Dlc.InstallNote") : string.Empty;

    private void Raise()
    {
        foreach (var name in new[] { nameof(IsDone), nameof(IsFailed), nameof(HasPackages), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote) })
        {
            OnPropertyChanged(name);
        }

        Build.RaiseDlcJob();
    }

    [RelayCommand]
    private Task InstallAsync() => Build.InstallPackagesAsync(Packages);

    [RelayCommand]
    private async Task OpenOutputAsync()
    {
        if (Packages is [var first, ..] && Path.GetDirectoryName(first) is { } folder && !await _dialogs.OpenFolderAsync(folder))
        {
            await _dialogs.ShowErrorAsync(Loc.T("Build.OpenFailed"), folder);
        }
    }

    // ───────── Các gói đang chọn sẽ lớn chừng nào ─────────

    /// <summary>Phần dữ liệu riêng của các DLC đang chọn; gói chỉ mở khoá thì cộng thêm sau.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpectedText))]
    private PackageEstimate? _estimate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpectedText))]
    private bool _isEstimating;

    /// <summary>"Dung lượng gói dự kiến: 7,9 GB", ở đáy tấm chọn.</summary>
    public string ExpectedText => !Build.Dlc.HasChosen ? string.Empty : IsEstimating && Estimate == null ? Loc.T("Build.Estimating")
        : Loc.T("Build.Expected") + ": " + Formatters.Size((Estimate?.Bytes ?? 0) + Build.Dlc.Chosen.Count() * EmptyPackageBytes);

    /// <summary>Tấm chọn vừa mở, hay người dùng vừa đổi lựa chọn. Cùng những DLC đó thì không nén thử lại.</summary>
    public void RefreshExpected()
    {
        var (source, level) = (Build.SourcePath.Trim(), DlcBuildOptions.For(Build.NewRequest()).Level);
        var folders = Build.Dlc.Chosen.Select(item => item.Folder).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var wanted = string.Join('|', [source, level.ToString(), .. folders]);
        if (wanted != _expectedFor)
        {
            _expectedFor = wanted;
            _estimating?.Cancel();
            _estimating = null;
            Estimate = null;
            IsEstimating = folders.Count > 0;
            if (IsEstimating)
            {
                _ = EstimateAsync(source, level, folders, (_estimating = new CancellationTokenSource()).Token);
            }
        }

        OnPropertyChanged(nameof(ExpectedText));
    }

    private async Task EstimateAsync(string source, int level, IReadOnlyCollection<string> folders, CancellationToken token)
    {
        try
        {
            var shown = new Progress<PackageEstimate>(Use);
            Use(await Task.Run(() => PackageSizeEstimator.Estimate(source, level, ((IProgress<PackageEstimate>)shown).Report, token, null, folders), token));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Dlc estimate: " + ex.Message);
        }

        if (!token.IsCancellationRequested)
        {
            IsEstimating = false;
        }

        void Use(PackageEstimate? estimate)
        {
            if (!token.IsCancellationRequested && estimate != null && Estimate is not { IsFinal: true })
            {
                Estimate = estimate;
            }
        }
    }

    // ───────── Nhật ký ─────────

    /// <summary>Gọi từ luồng nào cũng được.</summary>
    private void Write(LogEntry entry)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            LogEntries.AddBatch([entry]);
        }
        else
        {
            Dispatcher.UIThread.Post(() => LogEntries.AddBatch([entry]));
        }
    }

    [RelayCommand]
    private Task CopyLogAsync() => _dialogs.SetClipboardAsync(string.Join(Environment.NewLine, LogEntries.Select(entry => $"[{entry.TimeText}] {entry.Message}")));

    [RelayCommand]
    private void ClearLog() => LogEntries.Clear();
}
