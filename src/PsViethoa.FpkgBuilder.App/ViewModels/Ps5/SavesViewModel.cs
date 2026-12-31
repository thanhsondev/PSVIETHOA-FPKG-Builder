using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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

/// <summary>Save của một game ở một người dùng. Ảnh chỉ được tải khi hàng hiện ra (lần đầu giao diện đọc <see cref="Image"/>).</summary>
public sealed partial class SaveRow(ConsoleSave save, ConsoleUser user, SavesViewModel owner, ConsoleLink link) : ObservableObject
{
    private Bitmap? _image;
    private bool _asked;

    public ConsoleSave Save { get; } = save;

    public ConsoleUser User { get; } = user;

    public SavesViewModel Owner { get; } = owner;

    public string Title => Save.DisplayName;

    public string Meta => Words.Join(Save.TitleId, Save.Platform == SavePlatform.Ps4 ? "PS4" : "PS5", Formatters.Size(Save.Size), Save.Parts.Count > 1 ? Loc.F("SavePage.Parts", Save.Parts.Count) : null);

    /// <summary>Tên của hàng cho trình đọc màn hình.</summary>
    public override string ToString() => Words.Join(Title, Meta);

    /// <summary>Nền của ô ảnh khi save lẫn game đều không có ảnh.</summary>
    public Avalonia.Media.IBrush Tone => Controls.Ios.GameCase.ToneOf(Title);

    public string UserName => User.Name;

    public string ChangedText => Loc.F("SavePage.ChangedAt", Words.Ago(Save.ModifiedUtc));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackupText), nameof(NeedsBackup))]
    private DateTime? _lastBackupUtc;

    public void RefreshAges()
    {
        OnPropertyChanged(nameof(ChangedText));
        OnPropertyChanged(nameof(BackupText));
    }

    public string BackupText => LastBackupUtc is { } date ? Loc.F("SavePage.BackedUpAt", Words.Ago(date)) : Loc.T("SavePage.NoBackup");

    /// <summary>Chưa sao lưu, hoặc save đã đổi sau lần sao lưu cuối.</summary>
    public bool NeedsBackup => LastBackupUtc is not { } date || date < Save.ModifiedUtc;


    public Bitmap? Image
    {
        get
        {
            if (!_asked)
            {
                _asked = true;
                _ = LoadImageAsync();
            }

            return _image;
        }
    }

    private async Task LoadImageAsync()
    {
        // Save chưa có ảnh riêng thì mượn bìa của game.
        var image = await RemoteImages.GetAsync(link, Save.IconPath, Save.ModifiedUtc, 168) ?? await RemoteImages.GetAsync(link, $"/user/appmeta/{Save.TitleId}/icon0.png", null, 168);
        if (_isGone)
        {
            image?.Dispose();
        }
        else if (image != null)
        {
            _image = image;
            OnPropertyChanged(nameof(Image));
        }
    }

    private bool _isGone;

    /// <summary>Đọc lại mà save này không đổi gì: giữ hàng cũ cùng ảnh đã tải.</summary>
    internal bool IsSame(SaveRow other) => link == other.From && !_isGone && User == other.User && Save.Path == other.Save.Path && Save.ModifiedUtc == other.Save.ModifiedUtc && Save.Size == other.Save.Size
        && Save.Parts.Count == other.Save.Parts.Count && Save.DisplayName == other.Save.DisplayName;

    private ConsoleLink From => link;

    /// <summary>Hàng đã bị bỏ khỏi danh sách: trả ảnh sau khi hàng rời màn hình (đang vẽ mà trả ngay thì ứng dụng văng).</summary>
    public void Leave()
    {
        _isGone = true;
        if (_image is { } image)
        {
            _image = null;
            DispatcherTimer.RunOnce(image.Dispose, TimeSpan.FromSeconds(1.5));
        }
    }

    public bool Matches(string filter) =>
        filter.Length == 0 || Save.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) || Save.Label.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
        || Save.TitleId.Contains(filter, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Thẻ "Trên PS5" của trang Save: save của mọi người dùng, sao lưu về máy tính, khôi phục, chép sang người khác, xuất và nhập. Trước mọi thao tác ghi đè, SaveVault
/// tự sao lưu save đang có.
/// </summary>
public sealed partial class SavesViewModel : Ps5PageViewModel
{
    private readonly AppSettings _settings;
    private SaveVault _vault;
    private CancellationTokenSource? _stop;
    private IReadOnlyList<ConsoleUser> _users = [];
    private List<SaveRow> _all = [];

    public SavesViewModel(ConsoleHub hub, DialogService dialogs, AppSettings settings)
        : base(hub, dialogs)
    {
        _settings = settings;
        _vault = new SaveVault(FolderOf(settings));
    }

    private static string FolderOf(AppSettings settings) =>
        settings.SaveVaultFolder is { Length: > 0 } custom ? custom : Path.Combine(SettingsService.Directory, "saves");

    public string Folder => _vault.Root;

    // ───────── Danh sách ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows), nameof(IsEmpty), nameof(EmptyText), nameof(Summary))]
    private IReadOnlyList<SaveRow> _rows = [];

    [ObservableProperty] private IReadOnlyList<string> _userOptions = [Loc.T("SavePage.AllUsers")];
    [ObservableProperty] private int _userIndex;
    [ObservableProperty] private string _filter = string.Empty;
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private IReadOnlyList<string> _sortOptions = SortNames();

    public bool HasRows => Rows.Count > 0;

    public bool IsEmpty => Rows.Count == 0;

    public string EmptyText => Loc.T(_all.Count == 0 ? "SavePage.Empty" : "SavePage.NoMatch");

    public string Summary => Rows.Count == 0 ? string.Empty : Words.Join(Loc.Count("SavePage.Count", Rows.Count), Formatters.Size(Rows.Sum(row => row.Save.Size)));

    /// <summary>Cột người dùng chỉ cần khi đang xem save của nhiều người.</summary>
    public bool ShowUser => UserIndex <= 0 && _users.Count > 1;

    private static string[] SortNames() => [Loc.T("SavePage.Sort.Changed"), Loc.T("SavePage.Sort.Name"), Loc.T("SavePage.Sort.Size")];

    partial void OnFilterChanged(string value) => Apply();

    partial void OnSortIndexChanged(int value) => Apply();

    partial void OnUserIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowUser));
        Apply();
    }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var vault = _vault;
        var (users, saves, backups, open) = await Task.Run(async () =>
            (await link.Client.UsersAsync(ct), await link.Client.SavesAsync(null, ct), vault.List(ct), await link.Client.OpenedSaveAsync(ct)), ct);
        ct.ThrowIfCancellationRequested();
        var known = users.ToDictionary(user => user.Id);
        _users = users;
        // Save của người dùng đã xoá khỏi máy vẫn còn trong thư mục: hiện theo mã.
        var before = _all.ToDictionary(row => row.Save.Path);
        _all = saves.Select(save => new SaveRow(save, known.GetValueOrDefault(save.UserId) ?? new ConsoleUser(save.UserId, save.UserId.ToString("x8"), 0, false), this, link))
            .Select(row => before.TryGetValue(row.Save.Path, out var old) && old.IsSame(row) ? old : row).ToList();
        foreach (var row in _all)
        {
            // Hàng cũ được giữ lại vẫn phải nói lại "bao lâu trước".
            row.RefreshAges();
        }

        ShowUsers();
        ShowBackups(backups);
        ShowOpen(open);
        Apply();
        foreach (var gone in before.Values.Except(_all))
        {
            gone.Leave();
        }
    }

    private void ShowUsers()
    {
        var index = UserIndex;
        UserOptions = [Loc.T("SavePage.AllUsers"), .. _users.Select(user => user.Name)];
        // Ô chọn bỏ mục đang chọn khi danh sách đổi: đặt lại sau khi nó nhận danh sách mới.
        Dispatcher.UIThread.Post(() =>
        {
            UserIndex = Math.Clamp(index, 0, UserOptions.Count - 1);
            OnPropertyChanged(nameof(UserIndex));
        });
        OnPropertyChanged(nameof(ShowUser));
    }

    private void ShowBackups(IReadOnlyList<SaveBackup> backups)
    {
        var latest = backups.GroupBy(backup => (backup.TitleId, backup.Platform, backup.UserId)).ToDictionary(group => group.Key, group => group.Max(backup => backup.CreatedUtc));
        foreach (var row in _all)
        {
            row.LastBackupUtc = latest.TryGetValue((row.Save.TitleId, row.Save.Platform, row.Save.UserId), out var date) ? date : null;
        }

        HasBackups = backups.Count > 0;
    }

    [ObservableProperty] private bool _hasBackups;

    private void Apply()
    {
        var filter = Filter.Trim();
        var user = UserIndex > 0 && UserIndex <= _users.Count ? _users[UserIndex - 1] : null;
        var rows = _all.Where(row => (user == null || row.Save.UserId == user.Id) && row.Matches(filter));
        Rows = (SortIndex switch
        {
            1 => rows.OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase),
            2 => rows.OrderByDescending(row => row.Save.Size),
            _ => rows.OrderByDescending(row => row.Save.ModifiedUtc),
        }).ToList();
    }

    protected override void Clear()
    {
        var gone = _all;
        _all = [];
        _users = [];
        // Người dùng thứ hai của máy cũ không phải là người dùng thứ hai của máy mới.
        UserIndex = 0;
        OpenSaveText = string.Empty;
        Apply();
        gone.ForEach(row => row.Leave());
    }

    [RelayCommand]
    private Task RefreshAsync() => OpenAsync();

    // ───────── Save đang mở dở hoặc bản sửa còn nợ ─────────

    [ObservableProperty] private string _openSaveText = string.Empty;

    private void ShowOpen(OpenSave? open)
    {
        if (open == null)
        {
            OpenSaveText = string.Empty;
            return;
        }

        var name = _all.FirstOrDefault(row => open.ImagePath.StartsWith(row.Save.Path + "/", StringComparison.Ordinal))?.Title ?? open.ImagePath;
        OpenSaveText = Loc.F(open.Pending ? "SavePage.Pending" : "SavePage.LeftOpen", name);
    }

    [RelayCommand]
    private async Task CloseOpenSaveAsync()
    {
        if (await RunAsync(string.Empty, async (link, ct) => await Task.Run(() => link.Client.CloseSaveAsync(ct), ct)))
        {
            OpenSaveText = string.Empty;
            Say(Loc.T("SavePage.PendingWritten"), NoticeKind.Success);
        }
    }

    [RelayCommand]
    private async Task DiscardOpenSaveAsync()
    {
        if (await Dialogs.ConfirmAsync(Loc.T("SavePage.Discard.Title"), Loc.T("SavePage.Discard.Text"), Loc.T("SavePage.Discard"), Loc.T("Common.Cancel"), destructive: true)
            && await RunAsync(string.Empty, (link, ct) => Task.Run(() => link.Client.DiscardSaveAsync(ct), ct)))
        {
            OpenSaveText = string.Empty;
        }
    }

    // ───────── Tiến độ ─────────

    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _progressText = string.Empty;

    private IProgress<CopyProgress> Report() => new Progress<CopyProgress>(p =>
    {
        Percent = p.Total > 0 ? Math.Clamp(p.Bytes * 100.0 / p.Total, 0, 100) : 0;
        ProgressText = p.BytesPerSecond > 0 ? Formatters.Rate(p.BytesPerSecond) : string.Empty;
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

    private async Task ReloadBackupsAsync()
    {
        var vault = _vault;
        ShowBackups(await Task.Run(() => vault.List()));
    }

    /// <summary>Đọc lại danh sách sau một thao tác ghi lên máy, giữ nguyên thông báo đang hiện.</summary>
    private Task ReloadAsync() => Hub.Current is { } console ? LoadAsync(console.Link, CancellationToken.None) : Task.CompletedTask;

    // ───────── Thao tác với một save ─────────

    [RelayCommand]
    private async Task BackupAsync(SaveRow? row)
    {
        if (row == null)
        {
            return;
        }

        var report = Report();
        if (await WorkAsync(Loc.F("SavePage.BackingUp", row.Title), (link, ct) => _vault.BackupAsync(link, row.Save, row.User, BackupReason.Manual, report, ct)))
        {
            Say(Loc.F("SavePage.BackedUp", row.Title), NoticeKind.Success);
        }

        await ReloadBackupsAsync();
    }

    /// <summary>Sao lưu mọi save đang hiện (theo bộ lọc); save nào lỗi thì ghi lại rồi làm tiếp save sau.</summary>
    [RelayCommand]
    private async Task BackupAllAsync()
    {
        var rows = Rows.ToList();
        if (rows.Count == 0)
        {
            return;
        }

        // Đổi thư mục giữa chừng thì lượt này vẫn vào trọn một nơi.
        var vault = _vault;
        var failed = new List<DialogRow>();
        var done = 0;
        var ok = await WorkAsync(string.Empty, async (link, ct) =>
        {
            foreach (var row in rows)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    BusyText = Loc.F("SavePage.BackingUpMany", done + failed.Count + 1, rows.Count, row.Title);
                    Percent = (done + failed.Count) * 100.0 / rows.Count;
                });
                try
                {
                    await vault.BackupAsync(link, row.Save, row.User, BackupReason.Manual, null, ct);
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(new DialogRow(row.Title, Hub.Describe(ex)));
                }
            }
        });
        await ReloadBackupsAsync();
        if (ok)
        {
            Failures = failed;
            Say(failed.Count == 0 ? Loc.F("SavePage.BackedUpMany", done) : Loc.F("SavePage.BackedUpExcept", done, failed.Count), failed.Count == 0 ? NoticeKind.Success : NoticeKind.Warning);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FailuresAction))]
    private IReadOnlyList<DialogRow> _failures = [];

    public string? FailuresAction => Failures.Count > 0 ? Loc.T("Common.ShowList") : null;

    [RelayCommand]
    private Task ShowFailuresAsync() => Dialogs.ShowListAsync(Loc.T("SavePage.Failures"), Failures);

    /// <summary>Mở kho sao lưu: của một game, hoặc của mọi game khi <paramref name="row"/> trống.</summary>
    [RelayCommand]
    private async Task RestoreAsync(SaveRow? row)
    {
        var vault = _vault;
        var backups = await Task.Run(() => vault.List());
        if (row != null)
        {
            backups = backups.Where(backup => backup.TitleId == row.Save.TitleId && backup.Platform == row.Save.Platform).ToList();
        }

        if (backups.Count == 0)
        {
            await Dialogs.ShowInfoAsync(row?.Title ?? Loc.T("SavePage.Restore"), Loc.T("SavePage.NoBackupYet"));
            return;
        }

        var choice = await SaveBackupsSheet.ShowAsync(Dialogs, vault, backups, _users, row?.User);
        await ReloadBackupsAsync();
        if (choice is not { } picked)
        {
            return;
        }

        var report = Report();
        if (await WorkAsync(Loc.F("SavePage.Restoring", picked.Backup.Name), (link, ct) => vault.RestoreAsync(link, picked.Backup, picked.User, report, ct)))
        {
            Say(Loc.F("SavePage.Restored", picked.Backup.Name, picked.User.Name), NoticeKind.Success);
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task CopyAsync(SaveRow? row)
    {
        if (row == null)
        {
            return;
        }

        var others = _users.Where(user => user.Id != row.Save.UserId).ToList();
        if (others.Count == 0)
        {
            await Dialogs.ShowInfoAsync(row.Title, Loc.T("SavePage.NoOtherUser"));
            return;
        }

        var options = others.Select(user => new PickOption(user.Name, user.AccountId == 0 ? Loc.T("SavePage.UserInactive") : user.AccountHex, user.AccountId != 0)).ToList();
        if (await PickDialog.ShowAsync(Dialogs.Owner, Loc.F("SavePage.Copy.Title", row.Title), Loc.T("SavePage.Copy.Text"), options, Loc.T("SavePage.Copy")) is not { Count: 1 } picked)
        {
            return;
        }

        var target = others[picked[0]];
        var report = Report();
        if (await WorkAsync(Loc.F("SavePage.Copying", row.Title), (link, ct) => _vault.CopyToUserAsync(link, row.Save, row.User, target, report, ct)))
        {
            Say(Loc.F("SavePage.Copied", row.Title, target.Name), NoticeKind.Success);
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task ExportAsync(SaveRow? row)
    {
        if (row == null || await Dialogs.SaveFileAsync(Loc.T("SavePage.Export"), FileNameOf(row) + ".zip", "zip", ZipFilter()) is not { } file)
        {
            return;
        }

        var report = Report();
        if (await WorkAsync(Loc.F("SavePage.Exporting", row.Title), (link, ct) => _vault.ExportAsync(link, row.Save, file, report, ct)))
        {
            Say(Loc.F("SavePage.Exported", Path.GetFileName(file)), NoticeKind.Success);
        }
    }

    [RelayCommand]
    private async Task ImportAsync(SaveRow? row)
    {
        if (row == null || await Dialogs.PickFileAsync(Loc.T("SavePage.Import"), null, ZipFilter()) is not { } file
            || !await Dialogs.ConfirmAsync(Loc.F("SavePage.Import.Title", row.Title), Loc.T("SavePage.Import.Text"), Loc.T("SavePage.Import.Yes"), Loc.T("Common.Cancel")))
        {
            return;
        }

        var report = Report();
        if (await WorkAsync(Loc.F("SavePage.Importing", row.Title), (link, ct) => _vault.ImportAsync(link, file, row.Save, row.User, report, ct)))
        {
            Say(Loc.F("SavePage.Imported", row.Title), NoticeKind.Success);
        }

        await ReloadAsync();
    }

    private static FilePickerFileType ZipFilter() => new(Loc.T("SavePage.ZipFilter")) { Patterns = ["*.zip"] };

    private static string FileNameOf(SaveRow row) => string.Concat((row.Title + " " + row.Save.TitleId).Select(c => "<>:\"/\\|?*".Contains(c) || c < ' ' ? ' ' : c)).Trim();

    // ───────── Thư mục ─────────

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        Directory.CreateDirectory(Folder);
        await Dialogs.OpenFolderAsync(Folder);
    }

    [RelayCommand]
    private async Task ChangeFolderAsync()
    {
        if (await Dialogs.PickFolderAsync(Loc.T("SavePage.PickFolder"), Folder) is { } folder)
        {
            _settings.SaveVaultFolder = folder;
            SettingsService.Save(_settings);
            _vault = new SaveVault(folder);
            OnPropertyChanged(nameof(Folder));
            await ReloadBackupsAsync();
        }
    }

    protected override void RefreshTexts()
    {
        var sort = SortIndex;
        SortOptions = SortNames();
        Dispatcher.UIThread.Post(() =>
        {
            SortIndex = Math.Max(0, sort);
            OnPropertyChanged(nameof(SortIndex));
        });
        ShowUsers();
        Rows = [];
        Apply();
    }
}
