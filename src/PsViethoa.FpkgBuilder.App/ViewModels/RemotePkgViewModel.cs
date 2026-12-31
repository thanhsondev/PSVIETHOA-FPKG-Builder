using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Màu chấm trạng thái ở thanh dưới trang FPKG trên PS5.</summary>
public enum RemoteStatusKind
{
    Idle,
    Info,
    Ok,
    Warn,
    Danger,
}

/// <summary>
/// Tệp bên trong gói của một game đã cài: đọc bảng tệp thẳng trên PS5 qua FTP của helper (chỉ tải phần cần đọc), chọn tệp và trích về máy tính vào
/// "&lt;Tên game&gt; &lt;PPSAxxxxx&gt;". Chỉ đọc, không ghi gì lên PS5. Trang Game mở gói và đóng gói.
/// </summary>
public sealed partial class RemotePkgViewModel : ObservableObject
{
    /// <summary>Số kết nối FTP song song khi quét và khi giải nén (mỗi kênh NAPS một kết nối).</summary>
    private const int Channels = 4;

    private const int LogCapacity = 400;

    private readonly AppSettings _settings;
    private readonly DialogService _dialogs;
    private readonly DispatcherTimer _filterDebounce;
    private List<RemoteFileRow> _rows = new();
    private PackageReader? _reader;
    private RemoteGameRow? _readerGame;
    private CancellationTokenSource? _work;
    private CancellationTokenSource? _session;
    private string _lastOutput = string.Empty;
    private bool _summaryQueued;
    public RemotePkgViewModel(AppSettings settings, DialogService dialogs)
    {
        _settings = settings;
        _dialogs = dialogs;
        _autoFolder = settings.RemotePkgAutoFolder;
        // Ổ gốc đã lưu mà giờ không còn (rút ổ USB / SSD rời) → quay về Màn hình nền thay vì giữ đường dẫn chết.
        _baseFolder = settings.RemotePkgBaseFolder is { Length: > 0 } savedBase && Directory.Exists(savedBase) ? savedBase : string.Empty;
        _outputFolder = settings.RemotePkgOutputFolder ?? string.Empty;
        _filterDebounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _filterDebounce.Tick += (_, _) =>
        {
            _filterDebounce.Stop();
            ApplyFileFilter();
        };
        Loc.Current.LanguageChanged += (_, _) => RefreshTexts();
        _statusText = string.Empty;
        RefreshOutput();
        _ = LoadDrivesAsync();
    }

    // ═══════════════════════════════ Chi tiết + mở gói ═══════════════════════════════

    [ObservableProperty] private RemoteGameRow? _selectedGame;

    private FtpConnectionInfo? _connection;

    /// <summary>Mở gói của một game: đọc bảng tệp ngay trên PS5.</summary>
    public async Task OpenAsync(FtpConnectionInfo connection, RemoteGame game)
    {
        if (IsBusy || (_reader != null && _readerGame?.Game.PkgPath == game.PkgPath))
        {
            return;
        }

        _connection = connection;
        SelectedGame = new RemoteGameRow(game);
        await OpenCommand.ExecuteAsync(null);
    }

    public void Close() => CloseReader();

    partial void OnSelectedGameChanging(RemoteGameRow? oldValue, RemoteGameRow? newValue)
    {
        if (newValue != _readerGame)
        {
            CloseReader();
        }
    }

    partial void OnSelectedGameChanged(RemoteGameRow? value)
    {
        RefreshOutput();
        RefreshFilesEmpty();
        OpenCommand.NotifyCanExecuteChanged();
    }

    public bool CanOpen => !IsBusy && SelectedGame is { IsRetail: false } && _reader == null;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenAsync()
    {
        if (!CanOpen || SelectedGame is not { } row || _connection is not { } info)
        {
            return;
        }

        CloseReader();
        _work = new CancellationTokenSource();
        _session = new CancellationTokenSource();
        SetBusy(true);
        IsIndeterminate = true;
        SetStatus(Loc.F("Remote.Status.Opening", row.Game.PkgPath), RemoteStatusKind.Info);
        FilesEmptyText = Loc.T("Remote.Files.Reading");
        var clock = Stopwatch.StartNew();
        var before = FtpRangeStream.BytesDownloaded;
        try
        {
            var token = _session.Token;
            var game = row.Game;
            var opened = await Task.Run(() => RemotePkgScanner.OpenPackage(info, game, Channels, token), _work.Token);
            if (SelectedGame != row)
            {
                opened.Dispose();
                return;
            }

            _reader = opened;
            _readerGame = row;
            var list = await Task.Run(() =>
            {
                var files = opened.Entries.Where(e => !e.IsDirectory);
                var sorted = SortBySize ? files.OrderByDescending(e => e.Size) : files.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase);
                return sorted.Select(e => new RemoteFileRow(e, this)).ToList();
            });
            _rows = list;
            OnPropertyChanged(nameof(HasReader));
            ApplyFileFilter();
            var mb = ((FtpRangeStream.BytesDownloaded - before) / 1e6).ToString("0.#", CultureInfo.CurrentCulture);
            var seconds = clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture);
            Log(LogLevel.Success, Loc.F("Remote.Log.Opened", row.Title, Formatters.Count(opened.FileCount), Formatters.Size(opened.TotalBytes), seconds, mb));
            SetStatus(Loc.F("Remote.Status.Opened", Formatters.Count(opened.FileCount), Formatters.Size(opened.TotalBytes)), RemoteStatusKind.Ok);
        }
        catch (OperationCanceledException)
        {
            CloseReader();
            SetStatus(Loc.T("Remote.Status.Stopped"), RemoteStatusKind.Idle);
        }
        catch (Exception ex)
        {
            CloseReader();
            SetStatus(Loc.F("Remote.Status.OpenFailed", Describe(ex)), RemoteStatusKind.Danger);
            Log(LogLevel.Error, Loc.F("Remote.Log.OpenFailed", Describe(ex)));
        }
        finally
        {
            IsIndeterminate = false;
            _work?.Dispose();
            _work = null;
            SetBusy(false);
        }
    }

    private void CloseReader()
    {
        _session?.Cancel();
        _session?.Dispose();
        _session = null;
        var reader = _reader;
        _reader = null;
        _readerGame = null;
        try
        {
            reader?.Dispose();
        }
        catch (Exception)
        {
        }

        _rows = new List<RemoteFileRow>();
        VisibleFiles = Array.Empty<RemoteFileRow>();
        OnPropertyChanged(nameof(HasReader));
        RefreshFilesEmpty();
        QueueSummary();
        OpenCommand.NotifyCanExecuteChanged();
        ExtractCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Gọi khi đóng ứng dụng: dừng việc đang chạy và đóng các kết nối FTP của gói đang mở.</summary>
    public void Shutdown()
    {
        _work?.Cancel();
        CloseReader();
    }

    [ObservableProperty] private IReadOnlyList<RemoteFileRow> _visibleFiles = Array.Empty<RemoteFileRow>();
    [ObservableProperty] private string _fileFilter = string.Empty;
    [ObservableProperty] private string _filesEmptyText = string.Empty;
    [ObservableProperty] private string _fileSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortText))]
    private bool _sortBySize;

    public bool HasReader => _reader != null;

    public bool HasVisibleFiles => VisibleFiles.Count > 0;

    public string SortText => Loc.T(SortBySize ? "Remote.Sort.Size" : "Remote.Sort.Name");

    partial void OnVisibleFilesChanged(IReadOnlyList<RemoteFileRow> value) => OnPropertyChanged(nameof(HasVisibleFiles));

    partial void OnFileFilterChanged(string value)
    {
        _filterDebounce.Stop();
        _filterDebounce.Start();
    }

    /// <summary>Enter trong ô lọc: lọc ngay, không chờ.</summary>
    public void ApplyFileFilter()
    {
        _filterDebounce.Stop();
        if (_reader == null)
        {
            return;
        }

        var shown = Filtered().ToList();
        VisibleFiles = shown;
        FilesEmptyText = Loc.T("Remote.Files.NoMatch");
        QueueSummary();
    }

    private IEnumerable<RemoteFileRow> Filtered()
    {
        var q = FileFilter.Trim();
        return q.Length == 0 ? _rows : _rows.Where(r => r.Path.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshFilesEmpty()
    {
        if (_reader != null)
        {
            return;
        }

        FilesEmptyText = SelectedGame == null ? Loc.T("Remote.Files.NoGame")
            : SelectedGame.IsRetail ? Loc.T("Remote.Files.Retail")
            : Loc.T("Remote.Files.PressOpen");
    }

    [RelayCommand]
    private async Task CheckFilteredAsync()
    {
        var shown = Filtered().ToList();
        if (shown.Count > 5000)
        {
            var bytes = Formatters.Size(shown.Sum(r => r.Entry.Size));
            if (!await _dialogs.ConfirmAsync(Loc.T("Remote.CheckMany.Title"), Loc.F("Remote.CheckMany.Body", Formatters.Count(shown.Count), bytes), Loc.T("Remote.CheckMany.Yes"), Loc.T("Common.Cancel")))
            {
                return;
            }
        }

        foreach (var row in shown)
        {
            row.SetCheckedQuiet(true);
        }

        QueueSummary();
    }

    [RelayCommand]
    private void UncheckAll()
    {
        foreach (var row in _rows)
        {
            row.SetCheckedQuiet(false);
        }

        QueueSummary();
    }

    [RelayCommand]
    private void ToggleSort()
    {
        SortBySize = !SortBySize;
        _rows = SortBySize
            ? _rows.OrderByDescending(r => r.Entry.Size).ToList()
            : _rows.OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
        ApplyFileFilter();
    }

    /// <summary>Space / nháy đúp: đảo ô tích của các dòng đang chọn (có dòng chưa tích thì tích hết).</summary>
    public void ToggleChecked(IReadOnlyList<RemoteFileRow> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var on = rows.Any(r => !r.IsChecked);
        foreach (var row in rows)
        {
            row.SetCheckedQuiet(on);
        }

        QueueSummary();
    }

    internal void OnFileCheckedChanged() => QueueSummary();

    /// <summary>Đếm lại số tệp đã chọn một lần cho cả loạt thay đổi (tích 240 000 dòng không đếm 240 000 lần).</summary>
    private void QueueSummary()
    {
        if (_summaryQueued)
        {
            return;
        }

        _summaryQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _summaryQueued = false;
            if (_reader == null)
            {
                FileSummary = string.Empty;
            }
            else
            {
                long bytes = 0;
                var count = 0;
                foreach (var row in _rows)
                {
                    if (row.IsChecked)
                    {
                        count++;
                        bytes += row.Entry.Size;
                    }
                }

                FileSummary = Loc.F("Remote.Files.Summary", Formatters.Count(count), Formatters.Size(bytes), Formatters.Count(VisibleFiles.Count), Formatters.Count(_rows.Count), Formatters.Size(_reader.TotalBytes));
            }

            ExtractCommand.NotifyCanExecuteChanged();
        }, DispatcherPriority.Background);
    }

    // ═══════════════════════════════ Thư mục xuất ═══════════════════════════════

    private string _baseFolder;

    public ObservableCollection<DriveChoice> Drives { get; } = new();

    [ObservableProperty]
    private bool _autoFolder;

    [ObservableProperty] private string _outputFolder;
    [ObservableProperty] private string _outputPlanText = string.Empty;

    /// <summary>Ổ / thư mục gốc; chưa chọn thì Màn hình nền.</summary>
    public string BaseFolder => _baseFolder.Length > 0 && Directory.Exists(_baseFolder) ? _baseFolder : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    private string GameFolder(RemoteGameRow row) => GameFolderName.For(row.Game.Title.Length > 0 ? row.Game.Title : row.Title, row.TitleId);

    /// <summary>Lượt trích đã dừng hay hỏng giữa chừng: chạy lại đúng các tệp đó thì ghi tiếp vào chỗ cũ.</summary>
    private sealed record UnfinishedRun(string Chosen, int Files, long Bytes, string Folder);

    private UnfinishedRun? _unfinished;

    partial void OnAutoFolderChanged(bool value)
    {
        _settings.RemotePkgAutoFolder = value;
        RefreshOutput();
    }

    partial void OnOutputFolderChanged(string value)
    {
        if (!AutoFolder)
        {
            _settings.RemotePkgOutputFolder = value.Trim();
        }
    }

    [RelayCommand]
    private void PickDrive(DriveChoice? drive)
    {
        if (drive != null && !IsBusy)
        {
            UseBase(drive.Root);
        }
    }

    private async Task LoadDrivesAsync()
    {
        var found = await DriveChoice.ListAsync();
        Drives.Clear();
        foreach (var drive in found)
        {
            Drives.Add(drive);
        }

        SyncDrives();
    }

    private void SyncDrives()
    {
        foreach (var drive in Drives)
        {
            drive.IsSelected = AutoFolder && drive.Matches(_baseFolder);
        }
    }

    /// <summary>Đặt gốc và bật lại tự tạo thư mục "&lt;Tên game&gt; &lt;ID&gt;".</summary>
    public void UseBase(string folder)
    {
        _baseFolder = folder.Trim();
        _settings.RemotePkgBaseFolder = _baseFolder;
        if (!AutoFolder)
        {
            AutoFolder = true; // OnAutoFolderChanged → RefreshOutput
        }
        else
        {
            RefreshOutput();
        }

        SettingsService.Save(_settings);
    }

    private void RefreshOutput()
    {
        if (AutoFolder)
        {
            OutputFolder = SelectedGame == null ? BaseFolder : Path.Combine(BaseFolder, GameFolder(SelectedGame));
            OutputPlanText = SelectedGame == null
                ? Loc.F("Remote.Out.PlanNoGame", BaseFolder)
                : Loc.F("Remote.Out.Plan", GameFolder(SelectedGame), BaseFolder);
        }
        else
        {
            if (OutputFolder.Trim().Length == 0)
            {
                OutputFolder = _settings.RemotePkgOutputFolder is { Length: > 0 } manual ? manual : BaseFolder;
            }

            OutputPlanText = Loc.T("Remote.Out.PlanDirect");
        }

        SyncDrives();
    }

    [RelayCommand]
    private async Task BrowseOutputAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var current = OutputFolder.Trim();
        var folder = await _dialogs.PickFolderAsync(Loc.T("Remote.Out.Pick"), Directory.Exists(current) ? current : BaseFolder);
        if (folder == null)
        {
            return;
        }

        if (AutoFolder)
        {
            // Chọn trúng đúng thư mục game đó thì lấy thư mục cha làm gốc (không lồng hai lần).
            var picked = folder.Length > 1 ? folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : folder;
            if (SelectedGame != null && string.Equals(Path.GetFileName(picked), GameFolder(SelectedGame), StringComparison.OrdinalIgnoreCase))
            {
                picked = Path.GetDirectoryName(picked) ?? picked;
            }

            if (OperatingSystem.IsWindows() && picked.Length == 2 && picked[1] == ':')
            {
                picked += Path.DirectorySeparatorChar;
            }

            UseBase(picked);
        }
        else
        {
            OutputFolder = folder;
        }
    }

    [RelayCommand]
    private async Task OpenOutputAsync()
    {
        var target = Directory.Exists(_lastOutput) ? _lastOutput : Directory.Exists(OutputFolder.Trim()) ? OutputFolder.Trim() : BaseFolder;
        if (!await _dialogs.OpenFolderAsync(target))
        {
            await _dialogs.ShowErrorAsync(Loc.T("Build.OpenFailed"), target);
        }
    }

    // ═══════════════════════════════ Trích ═══════════════════════════════

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListOpacity), nameof(IsIdle))]
    private bool _isBusy;

    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _statusText;

    public bool IsIdle => !IsBusy;

    /// <summary>Bìa của game đang xem, trang Game đưa sang.</summary>
    [ObservableProperty] private Avalonia.Media.IImage? _cover;

    /// <summary>Đang bận: danh sách mờ đi (không dùng IsEnabled để nền danh sách không đổi màu).</summary>
    public double ListOpacity => IsBusy ? 0.6 : 1;

    public LogCollection LogEntries { get; } = new();

    private bool CanExtract => !IsBusy && _reader != null && _rows.Any(r => r.IsChecked);

    [RelayCommand(CanExecute = nameof(CanExtract))]
    private async Task ExtractAsync()
    {
        if (IsBusy || _reader == null || SelectedGame is not { } row)
        {
            return;
        }

        var picked = _rows.Where(r => r.IsChecked).Select(r => r.Entry).ToList();
        if (picked.Count == 0)
        {
            SetStatus(Loc.T("Remote.Status.NothingChecked"), RemoteStatusKind.Warn);
            return;
        }

        var folder = OutputFolder.Trim();
        if (folder.Length == 0)
        {
            SetStatus(Loc.T("Remote.Status.NoOutput"), RemoteStatusKind.Warn);
            return;
        }

        var bytes = picked.Sum(e => e.Size);
        var chosen = folder;
        if (_unfinished is { } last && last == new UnfinishedRun(chosen, picked.Count, bytes, last.Folder))
        {
            folder = last.Folder;
        }
        else if (await Task.Run(() => PackageReader.AnyExists(picked, chosen)))
        {
            // Trích thêm tệp khác của cùng game thì vào chung một thư mục; trùng tệp đã có thì để yên bản cũ.
            if (AutoFolder)
            {
                folder = GameFolderName.Free(folder);
            }
            else
            {
                var own = GameFolderName.Free(Path.Combine(folder, GameFolder(row)));
                var choice = await _dialogs.AskFolderConflictAsync(folder, Path.GetFileName(own));
                if (choice == OutputConflictChoice.Cancel)
                {
                    return;
                }

                folder = choice == OutputConflictChoice.KeepExisting ? own : folder;
            }
        }

        _unfinished = new UnfinishedRun(chosen, picked.Count, bytes, folder);
        try
        {
            Directory.CreateDirectory(folder);
            if (DiskSpaceAdvisor.Probe(folder) is { } volume && volume.FreeBytes < bytes + (256L << 20))
            {
                SetStatus(Loc.F("Remote.Status.NoSpace", volume.MountPoint, Formatters.Size(volume.FreeBytes), Formatters.Size(bytes)), RemoteStatusKind.Danger);
                return;
            }
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Remote.Status.FolderFailed", ex.Message), RemoteStatusKind.Danger);
            return;
        }

        _work = new CancellationTokenSource();
        var ct = _work.Token;
        SetBusy(true);
        Progress = 0;
        var clock = Stopwatch.StartNew();
        var before = FtpRangeStream.BytesDownloaded;
        Log(LogLevel.Info, Loc.F("Remote.Log.Extracting", Formatters.Count(picked.Count), Formatters.Size(bytes), row.Title, folder));
        var report = new Progress<ExtractProgress>(p =>
        {
            var pct = p.TotalBytes <= 0 ? 100 : p.DoneBytes * 100.0 / p.TotalBytes;
            Progress = Math.Clamp(pct, 0, 100);
            var sec = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            var net = (FtpRangeStream.BytesDownloaded - before) / sec;
            SetStatus(Loc.F("Remote.Status.Extracting", pct.ToString("0", CultureInfo.CurrentCulture), Formatters.Count(p.DoneFiles), Formatters.Count(p.TotalFiles),
                Formatters.Size(p.DoneBytes), Formatters.Size(p.TotalBytes), Formatters.Rate(net), p.CurrentFile ?? string.Empty), RemoteStatusKind.Info);
        });
        var reader = _reader;
        try
        {
            var result = await Task.Run(() => reader.Extract(picked, folder, report, ct, 0, true), ct);
            foreach (var warning in result.Warnings)
            {
                Log(LogLevel.Warning, warning);
            }

            _lastOutput = folder;
            _unfinished = null;
            Progress = 100;
            var sec = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            var mb = ((FtpRangeStream.BytesDownloaded - before) / 1e6).ToString("0.#", CultureInfo.CurrentCulture);
            SetStatus(Loc.F("Remote.Status.Done", Formatters.Count(result.FileCount), Formatters.Size(result.TotalBytes), Formatters.Duration(clock.Elapsed),
                Formatters.Rate(result.TotalBytes / sec), folder), RemoteStatusKind.Ok);
            Log(LogLevel.Success, Loc.F("Remote.Log.Done", Formatters.Count(result.FileCount), Formatters.Size(result.TotalBytes),
                clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture), mb));
        }
        catch (OperationCanceledException)
        {
            SetStatus(Loc.T("Remote.Status.ExtractStopped"), RemoteStatusKind.Warn);
            Log(LogLevel.Warning, Loc.T("Remote.Status.ExtractStopped"));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Remote.Status.ExtractFailed", Describe(ex)), RemoteStatusKind.Danger);
            Log(LogLevel.Error, Loc.F("Remote.Log.ExtractFailed", Describe(ex)));
        }
        finally
        {
            _work?.Dispose();
            _work = null;
            SetBusy(false);
        }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _work?.Cancel();

    // ═══════════════════════════════ Trạng thái ═══════════════════════════════

    /// <summary>Máy tắt hay rớt mạng giữa chừng thì hệ thống chỉ nói "Connection refused": nói lại là PS5 nào không trả lời và phải làm gì.</summary>
    private string Describe(Exception ex)
    {
        for (var inner = ex; inner != null; inner = inner.InnerException)
        {
            if (inner is System.Net.Sockets.SocketException or TimeoutException)
            {
                return Loc.F("Ps5.Error.NoAnswer", _connection?.Host ?? string.Empty);
            }
        }

        return ex.Message;
    }

    private void SetBusy(bool busy)
    {
        IsBusy = busy;
        OpenCommand.NotifyCanExecuteChanged();
        ExtractCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private void SetStatus(string text, RemoteStatusKind kind)
    {
        StatusText = text;
    }

    private void Log(LogLevel level, string message)
    {
        LogEntries.Add(new LogEntry(level, message));
        if (LogEntries.Count > LogCapacity)
        {
            LogEntries.RemoveAt(0);
        }
    }

    private void RefreshTexts()
    {
        OnPropertyChanged(nameof(SortText));
        RefreshOutput();
        RefreshFilesEmpty();
        QueueSummary();
        _ = LoadDrivesAsync();
    }
}
