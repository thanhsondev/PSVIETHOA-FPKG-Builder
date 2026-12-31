using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Saves;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Màu trạng thái dùng trên trang Save (chấm trạng thái, chữ trạng thái của từng save).</summary>
public enum SaveTone
{
    Muted,
    Info,
    Ok,
    Warn,
    Danger,
}

/// <summary>Một dòng của hàng đợi resign: loại save (nhận theo nội dung), tên, vị trí và trạng thái.</summary>
public sealed partial class SaveJobRow : ObservableObject
{
    public SaveJobRow(string path, SaveKind kind, bool missingKey)
    {
        Path = path;
        Kind = kind;
        var trimmed = path.TrimEnd('\\', '/');
        Name = System.IO.Path.GetFileName(trimmed) is { Length: > 0 } name ? name : path;
        Folder = System.IO.Path.GetDirectoryName(trimmed) ?? path;
        MissingKey = missingKey;
        _stateKey = missingKey ? "Save.State.MissingBin" : "Save.State.Ready";
        _tone = missingKey ? SaveTone.Warn : SaveTone.Muted;
    }

    public string Path { get; }

    public SaveKind Kind { get; }

    public string Name { get; }

    public string Folder { get; }

    public bool MissingKey { get; }

    public string KindLabel => Loc.T("Save.Kind." + Kind);

    [ObservableProperty] private string _stateKey;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Dot))]
    private SaveTone _tone;

    [ObservableProperty] private bool _isSelected;

    public string StateText => Loc.T(StateKey);

    public DotKind Dot => Tone switch { SaveTone.Info => DotKind.Busy, SaveTone.Ok => DotKind.Ok, SaveTone.Warn => DotKind.Warn, SaveTone.Danger => DotKind.Bad, _ => DotKind.None };

    partial void OnStateKeyChanged(string value) => OnPropertyChanged(nameof(StateText));

    public void SetState(string key, SaveTone tone)
    {
        StateKey = key;
        Tone = tone;
    }

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(StateText));
    }
}

/// <summary>
/// Thẻ Resign save PS4 / PS5: đổi chủ save sang Account ID của bạn rồi (nếu muốn) chép thẳng vào PS5. Hàng đợi nhận thư mục save, tệp .zip, save PS5 mã hoá, cặp ảnh save
/// PS4 + .bin và param.sfo — tự nhận loại. Cách làm theo PSVIETHOA STUDIO (Ngô Phi Phương).
/// </summary>
public sealed partial class SaveViewModel : ObservableObject
{
    private static readonly Regex TitlePattern = new("^(CUSA|PPSA)[0-9]{5}$", RegexOptions.Compiled);

    private readonly AppSettings _settings;
    private readonly DialogService _dialogs;
    private int _logCount;

    public SaveViewModel(ConsoleHub hub, AppSettings settings, DialogService dialogs)
    {
        _hub = hub;
        _settings = settings;
        _dialogs = dialogs;
        _accountId = settings.SaveAccountId ?? string.Empty;
        _userId = settings.SaveUserId ?? string.Empty;
        _titleId = settings.SaveTitleId ?? string.Empty;
        _install = settings.SaveInstall;
        _statusKey = "Save.Status.Ready";
        Jobs.CollectionChanged += (_, _) => RefreshQueue();
        Loc.Current.LanguageChanged += (_, _) => RefreshTexts();
        // Chuỗi rỗng = mọi thuộc tính: các câu ghép lúc đọc (tên nút, chú thích, trạng thái) đều theo ngôn ngữ mới.
        Loc.Current.LanguageChanged += (_, _) => OnPropertyChanged(string.Empty);
        RefreshQueue();
    }

    // ── Tài khoản & máy PS5 ─────────────────────────────────────────────────────────────────────────────────────────
    [ObservableProperty] private string _accountId;
    [ObservableProperty] private string _userId;
    [ObservableProperty] private string _titleId;
    [ObservableProperty] private bool _install;
    [ObservableProperty] private string _formError = string.Empty;
    [ObservableProperty] private string? _errorField;

    // ── Trạng thái ──────────────────────────────────────────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusKey;
    [ObservableProperty] private object?[] _statusArgs = Array.Empty<object?>();
    [ObservableProperty] private string _runText = string.Empty;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private double _progressMaximum = 1;
    [ObservableProperty] private string _logFilter = string.Empty;

    public ObservableCollection<SaveJobRow> Jobs { get; } = new();

    public LogCollection Log { get; } = new();

    public ObservableCollection<LogEntry> VisibleLog { get; } = new();

    public string StatusText => Loc.F(StatusKey, StatusArgs);

    public bool HasJobs => Jobs.Count > 0;

    public bool CanStart => !IsBusy && Jobs.Count > 0;

    public string StartText => Loc.T("Save.Start");

    public bool AccountError => ErrorField == nameof(AccountId);

    public bool UserError => ErrorField == nameof(UserId);

    public bool TitleError => ErrorField == nameof(TitleId);

    partial void OnAccountIdChanged(string value) => ClearError(nameof(AccountId));

    partial void OnUserIdChanged(string value) => ClearError(nameof(UserId));

    partial void OnTitleIdChanged(string value) => ClearError(nameof(TitleId));

    partial void OnInstallChanged(bool value) => _settings.SaveInstall = value;

    partial void OnStatusKeyChanged(string value) => OnPropertyChanged(nameof(StatusText));

    partial void OnStatusArgsChanged(object?[] value) => OnPropertyChanged(nameof(StatusText));

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(StatusText));
        RemoveSelectedCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        if (!value)
        {
            RefreshQueue();
        }
    }

    partial void OnErrorFieldChanged(string? value)
    {
        OnPropertyChanged(nameof(AccountError));
        OnPropertyChanged(nameof(UserError));
        OnPropertyChanged(nameof(TitleError));
    }

    private void RefreshTexts()
    {
        foreach (var job in Jobs)
        {
            job.RefreshTexts();
        }

        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StartText));
        if (!IsBusy)
        {
            RefreshQueue();
        }
    }

    private void RefreshQueue()
    {
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(CanStart));
        StartCommand.NotifyCanExecuteChanged();
        if (!IsBusy)
        {
            RunText = Jobs.Count > 0 ? Loc.F("Save.Run.Waiting", Jobs.Count) : Loc.T("Save.Run.None");
        }
    }

    private void SetStatus(string key, SaveTone tone, params object?[] args)
    {
        StatusArgs = args;
        StatusKey = key;
    }

    // ── Nhật ký ─────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Ghi một dòng nhật ký (gọi được từ luồng nền).</summary>
    private void WriteLog(string line)
    {
        var level = line.Contains("[!]", StringComparison.Ordinal) ? LogLevel.Warning : line.Contains("[OK]", StringComparison.Ordinal) ? LogLevel.Success : LogLevel.Info;
        var entry = new LogEntry(level, "[RESIGN] " + line);
        Dispatcher.UIThread.Post(() =>
        {
            Log.AddBatch([entry]);
            _logCount++;
            if (Matches(entry))
            {
                VisibleLog.Add(entry);
            }
        });
    }

    private bool Matches(LogEntry entry) =>
        string.IsNullOrWhiteSpace(LogFilter) || entry.Message.Contains(LogFilter.Trim(), StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void ClearLog()
    {
        Log.Clear();
        VisibleLog.Clear();
        _logCount = 0;
    }

    [RelayCommand]
    private async Task CopyLogAsync() =>
        await _dialogs.SetClipboardAsync(string.Join(Environment.NewLine, VisibleLog.Select(entry => $"{entry.Time:HH:mm:ss} {entry.Message}")));

    // ── Kiểm tra ô nhập (lỗi hiện ngay ở ô và ở khung lỗi trên cùng) ───────────────────────────────────────────────

    private void ClearError(string field)
    {
        if (ErrorField == field)
        {
            ErrorField = null;
            FormError = string.Empty;
        }
    }

    private void ShowFieldError(string field, string message)
    {
        ErrorField = field;
        FormError = message;
        SetStatus("Save.Status.CheckFields", SaveTone.Warn);
    }

    private ResignOptions? ReadOptions()
    {
        var aid = SaveResigner.NormalizeHex(AccountId, 8);
        if (aid == null)
        {
            ShowFieldError(nameof(AccountId), Loc.T("Save.Error.Account"));
            return null;
        }

        uint user = 0;
        if (UserId.Trim().Length > 0)
        {
            var uid = SaveResigner.NormalizeHex(UserId, 4);
            if (uid == null)
            {
                ShowFieldError(nameof(UserId), Loc.T("Save.Error.User"));
                return null;
            }

            user = Convert.ToUInt32(uid, 16);
        }

        if (Install && user == 0)
        {
            ShowFieldError(nameof(UserId), Loc.T("Save.Error.UserForInstall"));
            return null;
        }

        var title = TitleId.Trim().ToUpperInvariant();
        if (title.Length > 0 && !TitlePattern.IsMatch(title))
        {
            ShowFieldError(nameof(TitleId), Loc.T("Save.Error.Title"));
            return null;
        }

        ErrorField = null;
        FormError = string.Empty;
        SaveSettings();
        return new ResignOptions(Convert.ToUInt64(aid, 16), user, _console, Install, title.Length > 0 ? title : null);
    }

    private void SaveSettings()
    {
        _settings.SaveAccountId = AccountId.Trim();
        _settings.SaveUserId = UserId.Trim();
        _settings.SaveTitleId = TitleId.Trim();
        _settings.SaveInstall = Install;
        SettingsService.Save(_settings);
    }

    // ── Hàng đợi ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Thêm tệp / thư mục vào hàng đợi (kéo thả hoặc chọn). Tệp .bin sealed key được thay bằng ảnh save đi kèm.</summary>
    public void AddPaths(IEnumerable<string> paths)
    {
        if (IsBusy)
        {
            return;
        }

        var added = 0;
        foreach (var raw in paths)
        {
            string path;
            try
            {
                path = System.IO.Path.GetFullPath(raw.Trim().Trim('"'));
            }
            catch (Exception)
            {
                continue;
            }

            if (!File.Exists(path) && !Directory.Exists(path))
            {
                continue;
            }

            if (File.Exists(path) && SaveResigner.IsPs4SealedKey(path))
            {
                var image = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, System.IO.Path.GetFileNameWithoutExtension(path));
                if (!File.Exists(image))
                {
                    WriteLog("[!] " + Loc.F("Save.Log.KeyWithoutImage", System.IO.Path.GetFileName(path)));
                    continue;
                }

                path = image;
            }

            if (Jobs.Any(job => job.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var kind = SaveResigner.Classify(path);
            Jobs.Add(new SaveJobRow(path, kind, kind == SaveKind.Ps4Encrypted && SaveResigner.FindPs4KeyForImage(path) == null));
            added++;
        }

        if (added == 0)
        {
            SetStatus("Save.Status.NothingNew", SaveTone.Warn);
            return;
        }

        WriteLog("[+] " + Loc.F("Save.Log.Added", added));
        SetStatus("Save.Status.Queued", SaveTone.Ok, Jobs.Count);
    }

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        var files = await _dialogs.PickFilesAsync(Loc.T("Save.PickFilesTitle"), null);
        AddPaths(files);
    }

    [RelayCommand]
    private async Task AddFoldersAsync()
    {
        var folders = await _dialogs.PickFoldersAsync(Loc.T("Save.PickFoldersTitle"), null);
        AddPaths(folders);
    }

    private bool CanEditQueue() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanEditQueue))]
    private void RemoveSelected()
    {
        foreach (var job in Jobs.Where(job => job.IsSelected).ToList())
        {
            Jobs.Remove(job);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditQueue))]
    private void Clear()
    {
        if (Jobs.Count == 0)
        {
            return;
        }

        Jobs.Clear();
        SetStatus("Save.Status.Ready", SaveTone.Ok);
    }

    [RelayCommand]
    private async Task OpenLocationAsync()
    {
        if (Jobs.FirstOrDefault(job => job.IsSelected) is not { } job)
        {
            SetStatus("Save.Status.PickToOpen", SaveTone.Warn);
            return;
        }

        await _dialogs.OpenFolderAsync(Directory.Exists(job.Path) ? job.Path : job.Folder);
    }

    // ── Việc với máy PS5 ────────────────────────────────────────────────────────────────────────────────────────────

    private CancellationTokenSource? _stop;

    /// <summary>Dừng: save đang làm dở được làm xong hoặc trả lại như cũ rồi mới dừng, bản .bak ở lại.</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Stop() => _stop?.Cancel();

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (Jobs.Count == 0)
        {
            SetStatus("Save.Status.AddFirst", SaveTone.Warn);
            return;
        }

        var items = Jobs.ToList();
        var install = Install;
        var needsConsole = await Task.Run(() => items.Any(item => SaveResigner.NeedsConsole(item.Path, install)));
        if ((needsConsole && !await PrepareConsoleAsync()) || ReadOptions() is not { } options)
        {
            return;
        }

        var stop = _stop = new CancellationTokenSource();
        IsBusy = true;
        ProgressMaximum = items.Count;
        Progress = 0;
        SetStatus("Save.Status.Resigning", SaveTone.Info);
        foreach (var item in items)
        {
            item.SetState("Save.State.Waiting", SaveTone.Muted);
        }

        int ok = 0;
        int fail = 0;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                item.SetState("Save.State.Running", SaveTone.Info);
                RunText = Loc.F("Save.Run.Item", i + 1, items.Count, item.Name);
                WriteLog($"=== {item.Name} ===");
                try
                {
                    var result = await Task.Run(() => SaveResigner.ProcessAnyAsync(item.Path, options, WriteLog, stop.Token));
                    ok += result.Ok;
                    fail += result.Fail;
                    if (result.Fail > 0)
                    {
                        item.SetState(result.Ok > 0 ? "Save.State.Partial" : "Save.State.Failed", SaveTone.Danger);
                    }
                    else if (result.Ok == 0)
                    {
                        item.SetState("Save.State.Skipped", SaveTone.Muted);
                    }
                    else
                    {
                        item.SetState("Save.State.Done", SaveTone.Ok);
                    }
                }
                catch (OperationCanceledException ex) when (stop.IsCancellationRequested)
                {
                    if (ex is ResignStoppedException { Done: var done })
                    {
                        ok += done.Ok;
                        fail += done.Fail;
                    }

                    // Save đang làm dở đã được làm xong hoặc trả lại như cũ; các save sau chưa ai chạm vào.
                    item.SetState("Activity.Stopped", SaveTone.Warn);
                    foreach (var rest in items.Skip(i + 1))
                    {
                        rest.SetState(rest.MissingKey ? "Save.State.MissingBin" : "Save.State.Ready", rest.MissingKey ? SaveTone.Warn : SaveTone.Muted);
                    }

                    break;
                }
                catch (Exception ex)
                {
                    fail++;
                    item.SetState("Save.State.Failed", SaveTone.Danger);
                    WriteLog("[!] " + ex.Message);
                }

                Progress = i + 1;
            }
        }
        finally
        {
            var stopped = stop.IsCancellationRequested;
            _stop = null;
            stop.Dispose();
            WriteLog("== " + Loc.F("Save.Log.Summary", ok, fail) + " ==");
            IsBusy = false;
            if (stopped)
            {
                WriteLog(Loc.T("Common.Stopped"));
                SetStatus("Activity.Stopped", SaveTone.Warn);
            }
            else
            {
                SetStatus("Save.Status.Summary", fail == 0 ? SaveTone.Ok : SaveTone.Warn, ok, fail);
            }

            RunText = StatusText;
        }
    }
}
