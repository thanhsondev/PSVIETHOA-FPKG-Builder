using System.Globalization;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Trang Tệp: duyệt PS5 qua helper trong một khung, hoặc hai khung cạnh nhau (PS5 với máy tính này, hay PS5 với PS5). Việc lâu (tải, chép, xoá…) xếp hàng chạy lần
/// lượt và hiện ở dải hoạt động của cửa sổ nên rời trang vẫn theo dõi được. Máy chủ FTP khác mở bằng trình quản lý cũ trong <see cref="FtpViewModel"/>.
/// </summary>
public sealed partial class FilesViewModel : Ps5PageViewModel
{
    private const int MaxRecents = 8, TextPreview = 512 * 1024, ImagePreview = 24 * 1024 * 1024, MaxPayload = 64 * 1024 * 1024;

    private readonly AppSettings _settings;
    private readonly ActivityCenter _activity;
    private readonly SemaphoreSlim _queue = new(1, 1);
    private ConsoleFiles? _files;

    public FilesViewModel(ConsoleHub hub, DialogService dialogs, FtpViewModel ftp, AppSettings settings, ActivityCenter activity)
        : base(hub, dialogs)
    {
        _settings = settings;
        _activity = activity;
        Ftp = ftp;
        _isDual = settings.FilesTwoPanes;
        _rightIsConsole = settings.FilesRightIsConsole;
        Left = Attach(new FilePane(new ConsoleSource(ConnectAsync, DrivesAsync), hub.Describe));
        _right = CreateRight();
        _active = Left;
        Left.ShowHidden = _right.ShowHidden = settings.FilesShowHidden;
    }

    public FtpViewModel Ftp { get; }

    protected override string LoadingText => Loc.T("Files.Opening");

    private async Task<ConsoleFiles> ConnectAsync()
    {
        var link = await Hub.EnsureAsync();
        return _files is { } files && files.Link == link ? files : _files = new ConsoleFiles(link);
    }

    // ───────── Hai khung ─────────

    public FilePane Left { get; }

    [ObservableProperty] private FilePane _right;

    /// <summary>Khung đang làm việc.</summary>
    [ObservableProperty] private FilePane _active;

    [ObservableProperty] private bool _isDual;

    [ObservableProperty] private bool _rightIsConsole;

    private FilePane Other => Active == Left ? Right : Left;

    private FilePane CreateRight() => Attach(new FilePane(RightIsConsole ? new ConsoleSource(ConnectAsync, DrivesAsync) : new LocalSource(), Hub.Describe));

    private FilePane Attach(FilePane pane)
    {
        pane.SelectionChanged += (_, _) => RaiseTray();
        pane.Opened += (sender, folder) => OnOpened((FilePane)sender!, folder);
        return pane;
    }

    public void Activate(FilePane pane)
    {
        if (Active != pane)
        {
            Active = pane;
            RaiseTray();
        }
    }

    partial void OnIsDualChanged(bool value)
    {
        _settings.FilesTwoPanes = value;
        if (value)
        {
            _ = OpenRightAsync();
        }
        else
        {
            Activate(Left);
        }

        RaiseTray();
    }

    partial void OnRightIsConsoleChanged(bool value)
    {
        _settings.FilesRightIsConsole = value;
        var wasActive = Active == Right;
        Right = CreateRight();
        Right.ShowHidden = ShowHidden;
        if (wasActive)
        {
            Active = Right;
        }

        _ = OpenRightAsync();
        RaiseTray();
    }

    private Task OpenRightAsync()
    {
        if (!IsDual || (RightIsConsole && !IsReady))
        {
            return Task.CompletedTask;
        }

        var folder = RightIsConsole ? Left.Path : _settings.FilesLocalFolder is { Length: > 0 } saved && Directory.Exists(saved) ? saved : Right.Source.Home;
        return Right.GoAsync(folder);
    }

    // ───────── Mở trang ─────────

    protected override async Task OpenAsync()
    {
        if (UseOther)
        {
            Gate = GateState.Ready;
            return;
        }

        await base.OpenAsync();
    }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        _files = new ConsoleFiles(link);
        await ReadDrivesAsync(link, ct);
        _ = Left.GoAsync(_wanted ?? _settings.FileRecents.FirstOrDefault() ?? Left.Source.Home);
        _wanted = null;
        _ = OpenRightAsync();
    }

    private string? _wanted;

    /// <summary>Trang khác mở trang này ở đúng một thư mục của PS5.</summary>
    public async Task ShowAsync(string folder)
    {
        _wanted = folder;
        if (UseOther)
        {
            await SwitchBackAsync();
            if (UseOther)
            {
                return;
            }
        }

        Activate(Left);
        if (IsReady && _wanted != null)
        {
            _wanted = null;
            await Left.GoAsync(folder);
        }
    }

    protected override void OnGateUpdated()
    {
        if (IsReady && IsDual && RightIsConsole && Right.Items.Count == 0)
        {
            _ = OpenRightAsync();
        }
    }

    protected override void Clear()
    {
        _files = null;
        _volumes = [];
        Drives = [];
        RaisePlaces();
        Left.Reset();
        if (RightIsConsole)
        {
            Right.Reset();
        }

        if (Clip is { FromConsole: true })
        {
            Clip = null;
        }
    }

    // ───────── Nơi: ổ, ghim, gần đây ─────────

    private IReadOnlyList<ConsoleVolume> _volumes = [];

    [ObservableProperty] private IReadOnlyList<FilePlace> _drives = [];

    [ObservableProperty] private IReadOnlyList<FilePlace> _localDrives = [];

    public IReadOnlyList<FilePlace> Pins => _settings.FilePins.Select(ToPlace).ToList();

    public IReadOnlyList<FilePlace> Recents => _settings.FileRecents.Where(path => !_settings.FilePins.Contains(path)).Select(ToPlace).ToList();

    private static FilePlace ToPlace(string path) => new(path.TrimEnd('/').Split('/')[^1] is { Length: > 0 } name ? name : path, path, path, null);

    private async Task ReadDrivesAsync(ConsoleLink link, CancellationToken ct)
    {
        _volumes = await Task.Run(() => link.Client.VolumesAsync(ct), ct);
        NameDrives();
        RaisePlaces();
    }

    /// <summary>Các ổ đang gắn, cho danh sách tệp. Hỏi lại máy mà không được thì dùng danh sách đã có: thiếu một dòng chú thích còn hơn không mở được thư mục.</summary>
    private async Task<IReadOnlyList<ConsoleVolume>> DrivesAsync(bool again, CancellationToken ct)
    {
        if (again && Hub.Current is { } console)
        {
            try
            {
                await ReadDrivesAsync(console.Link, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DebugLog.Write("Files: " + ex.Message);
            }
        }

        return _volumes;
    }

    /// <summary>Hàng ổ dưới tên trang: tên ổ và chỗ trống.</summary>
    public IReadOnlyList<DriveChip> DriveChips
    {
        get
        {
            // Ở thư mục gốc hay /mnt thì chưa vào ổ nào cả.
            var current = ConsolePane.Path is "/" or "/mnt" ? null : VolumeOf(ConsolePane.Path);
            return _volumes.Select(volume => new DriveChip(FilePlace.Of(volume) with { Detail = Formatters.Size(volume.Free) }, volume == current)).ToList();
        }
    }

    /// <summary>Khung đang xem PS5: khung đang dùng nếu nó là PS5, không thì khung kia.</summary>
    private FilePane ConsolePane => Active.IsConsole ? Active : Left.IsConsole ? Left : Right;

    /// <summary>Ổ chứa thư mục này; null với một cổng USB đang trống.</summary>
    private ConsoleVolume? VolumeOf(string path) => _volumes.Where(v => (path + "/").StartsWith(v.Path.TrimEnd('/') + "/", StringComparison.Ordinal)).OrderByDescending(v => v.Path.Length).FirstOrDefault()
        ?? (path.StartsWith("/mnt/", StringComparison.Ordinal) ? null : _volumes.FirstOrDefault(v => v.Kind == VolumeKind.Internal));

    /// <summary>Mở một ổ hoặc một chỗ đã ghim ở khung PS5.</summary>
    [RelayCommand]
    private void OpenPlace(string? path)
    {
        if (path != null)
        {
            Activate(ConsolePane);
            ConsolePane.GoCommand.Execute(path);
        }
    }

    [RelayCommand]
    private void TypePath()
    {
        Activate(ConsolePane);
        ConsolePane.EditCommand.Execute(null);
    }

    /// <summary>"Ổ trong, còn 215 GB": nút Nơi ở đầu thanh đường dẫn của khung PS5.</summary>
    public string LeftPlace => PlaceOf(Left);

    public string RightPlace => PlaceOf(Right);

    private string PlaceOf(FilePane pane)
    {
        if (!pane.IsConsole)
        {
            return Loc.T("Files.ThisComputer");
        }

        var volume = VolumeOf(pane.Path);
        return volume == null ? "PS5" : Words.Join(VolumeRow.NameOf(volume), Loc.F("Files.Free", Formatters.Size(volume.Free)));
    }

    private void OnOpened(FilePane pane, string folder)
    {
        if (pane.IsConsole)
        {
            _settings.FileRecents.Remove(folder);
            _settings.FileRecents.Insert(0, folder);
            if (_settings.FileRecents.Count > MaxRecents)
            {
                _settings.FileRecents.RemoveRange(MaxRecents, _settings.FileRecents.Count - MaxRecents);
            }
        }
        else
        {
            _settings.FilesLocalFolder = folder;
        }

        RaisePlaces();
        RaiseTray();
    }

    private void RaisePlaces()
    {
        OnPropertyChanged(nameof(LeftPlace));
        OnPropertyChanged(nameof(DriveChips));
        OnPropertyChanged(nameof(RightPlace));
        OnPropertyChanged(nameof(Pins));
        OnPropertyChanged(nameof(Recents));
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinText));
    }

    /// <summary>Thư mục PS5 đang mở đã được ghim.</summary>
    public bool IsPinned => Active.IsConsole && _settings.FilePins.Contains(Active.Path);

    public string PinText => Loc.T(IsPinned ? "Files.Unpin" : "Files.Pin");

    [RelayCommand]
    private void TogglePin()
    {
        if (!Active.IsConsole)
        {
            return;
        }

        if (!_settings.FilePins.Remove(Active.Path))
        {
            _settings.FilePins.Add(Active.Path);
        }

        SettingsService.Save(_settings);
        RaisePlaces();
    }

    public async Task ReadLocalDrivesAsync() => LocalDrives = await LocalSource.DrivesAsync();

    // ───────── Khay ở đáy trang ─────────

    /// <param name="FromConsole">Lấy từ PS5 (false = từ máy tính này).</param>
    public sealed record Clipped(bool FromConsole, string Folder, IReadOnlyList<FileItem> Items, bool IsCut);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClip), nameof(ClipText), nameof(PasteText), nameof(CanPaste))]
    private Clipped? _clip;

    public bool HasClip => Clip != null;

    public string PasteText => Clip is { } clip ? Loc.F(clip.IsCut ? "Files.PasteMove" : "Files.PasteCopy", clip.Items.Count) : string.Empty;

    /// <summary>Dán được vào khung đang làm việc (chép trong máy tính thì để hệ điều hành lo).</summary>
    public bool CanPaste => Clip is { } clip && (clip.FromConsole || Active.IsConsole) && !Active.IsSearching;

    public bool HasSelection => Active.HasSelection;

    public bool IsConsoleActive => Active.IsConsole;

    public bool HasOne => Active.SelectedCount == 1;

    /// <summary>Có khung kia để chép thẳng sang.</summary>
    public bool CanSendAcross => IsDual && HasSelection && (Active.IsConsole || Other.IsConsole);

    public string AcrossText => Loc.T(Active.IsConsole ? Other.IsConsole ? "Files.ToOther" : "Files.ToComputer" : "Files.ToPs5");

    public bool CanDownload => HasSelection && Active.IsConsole && !CanSendAcross;

    /// <summary>"2 mục": đầu thanh của những gì đang chọn.</summary>
    public string SelectionText => Loc.Count("Files.Count", Active.SelectedCount);

    /// <summary>"3 mục để dán".</summary>
    public string ClipText => Clip is { } clip ? Loc.F("Files.ToPaste", clip.Items.Count) : string.Empty;

    /// <summary>Tải về là nút chính khi không có khung kia để chép sang.</summary>
    public bool DownloadIsMain => CanDownload && !CanSendAcross;

    public bool CanSendPayload => HasOne && Active is { IsConsole: true, Selected: [{ IsPayload: true }] };

    private void RaiseTray()
    {
        foreach (var name in new[] { nameof(HasSelection), nameof(IsConsoleActive), nameof(HasOne), nameof(CanSendAcross), nameof(AcrossText), nameof(CanDownload), nameof(CanPaste),
                     nameof(SelectionText), nameof(ClipText), nameof(DownloadIsMain), nameof(CanInstall), nameof(CanAddGame), nameof(CanUnpack), nameof(CanRenameMany), nameof(CanSendPayload), nameof(IsPinned), nameof(PinText) })
        {
            OnPropertyChanged(name);
        }
    }

    [RelayCommand]
    private void Copy() => Take(cut: false);

    [RelayCommand]
    private void Cut() => Take(cut: true);

    private void Take(bool cut)
    {
        // Cắt tệp của máy tính sang PS5 rồi xoá bản gốc là quá dễ mất dữ liệu: từ máy tính thì luôn là chép.
        if (Active.HasSelection)
        {
            Clip = new Clipped(Active.IsConsole, Active.IsSearching ? string.Empty : Active.Path, Active.Selected, cut && Active.IsConsole);
        }
    }

    [RelayCommand]
    private void DropClip() => Clip = null;

    [RelayCommand]
    private async Task PasteAsync()
    {
        if (Clip is not { } clip || !CanPaste)
        {
            return;
        }

        if (await TransferAsync(clip.Items, clip.FromConsole, clip.Folder, Active, Active.Path, clip.IsCut) && clip.IsCut)
        {
            Clip = null;
        }
    }

    /// <summary>Chép mục đang chọn sang khung kia.</summary>
    [RelayCommand]
    private Task SendAcrossAsync() => CanSendAcross ? TransferAsync(Active.Selected, Active.IsConsole, Active.Path, Other, Other.Path, move: false) : Task.CompletedTask;

    /// <summary>Kéo từ khung này thả vào thư mục của khung kia (hoặc của chính nó). Cùng ở trên PS5 thì là di chuyển như trong mọi trình quản lý tệp.</summary>
    public Task DropAsync(FilePane from, FilePane to, string folder) =>
        TransferAsync(from.Selected, from.IsConsole, from.Path, to, folder, move: from.IsConsole && to.IsConsole);

    // ───────── Chép, di chuyển, tải ─────────

    private static bool IsInside(string path, string folder) => path == folder || folder.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>Đưa một loạt mục tới thư mục đích: hỏi một lần về mục trùng tên rồi xếp vào hàng. false = không làm gì.</summary>
    private async Task<bool> TransferAsync(IReadOnlyList<FileItem> items, bool fromConsole, string fromFolder, FilePane to, string folder, bool move)
    {
        if (items.Count == 0 || (!fromConsole && !to.IsConsole))
        {
            return false;
        }

        if (fromConsole && to.IsConsole)
        {
            if (items.FirstOrDefault(item => item.IsFolder && IsInside(item.Path, folder)) is { } inside)
            {
                Say(Loc.F("Files.IntoItself", inside.Name), NoticeKind.Warning);
                return false;
            }

            if (move && fromFolder == folder)
            {
                return false;
            }
        }

        // Chép ngay trong thư mục đó: ý là nhân đôi, không phải hỏi.
        var conflict = fromConsole && to.IsConsole && fromFolder == folder ? ConflictChoice.KeepBoth : await AskConflictAsync(to.IsConsole, folder, items.Select(item => item.Name).ToList());
        if (conflict is not { } choice)
        {
            return false;
        }

        var target = System.IO.Path.GetFileName(folder.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : folder;
        var paths = items.Select(item => item.Path).ToList();
        var what = items.Count == 1 ? items[0].Name : Loc.Count("Files.Count", items.Count);
        if (!fromConsole)
        {
            Enqueue(Loc.F("Files.Job.Upload", what, target), (files, progress, ct) => files.UploadAsync(paths, folder, choice, progress, ct), Arriving, to);
        }
        else if (!to.IsConsole)
        {
            var entries = items.Select(item => item.Remote!).ToList();
            Enqueue(Loc.F("Files.Job.Download", what, target), (files, progress, ct) => files.DownloadAsync(entries, folder, choice, progress, ct), Arriving, to);
        }
        else if (move)
        {
            Enqueue(Loc.F("Files.Job.Move", what, target), (files, progress, ct) => files.MoveAsync(paths, folder, choice, progress, ct));
        }
        else
        {
            Enqueue(Loc.F("Files.Job.Copy", what, target), (files, progress, ct) => files.CopyAsync(paths, folder, choice, progress, ct), Arriving, to);
        }

        return true;

        // Chỉ hiện trước khi khung đang mở đúng thư mục đích và tên đó chưa có.
        IReadOnlyList<FileItem> Arriving() => to.IsSearching || to.Path != folder || fromFolder == folder ? []
            : items.Where(item => to.Items.All(other => other.Name != item.Name)).Select(item => new FileItem(item.Name, FilePaths.Combine(folder, item.Name), item.IsFolder, item.Size)).ToList();
    }

    /// <summary>Hỏi một câu cho mọi mục trùng tên, trước khi ghi gì. null = thôi.</summary>
    private async Task<ConflictChoice?> AskConflictAsync(bool onConsole, string folder, IReadOnlyCollection<string> names)
    {
        IReadOnlyList<string> existing;
        try
        {
            // Nối ở luồng giao diện: nối xong thì các trang khác được báo tin ngay trên luồng đó.
            var files = onConsole ? await ConnectAsync() : null;
            existing = files != null
                ? await Task.Run(() => files.ExistingAsync(folder, names))
                : await Task.Run(() => names.Where(name => System.IO.Path.Exists(System.IO.Path.Combine(folder, name))).ToList());
        }
        catch (Exception ex)
        {
            Say(Hub.Describe(ex), NoticeKind.Error);
            return null;
        }

        if (existing.Count == 0)
        {
            return ConflictChoice.Skip;
        }

        PickOption[] options =
        [
            new(Loc.T("Files.Conflict.Replace"), Loc.T("Files.Conflict.Replace.Text")),
            new(Loc.T("Files.Conflict.Skip"), Loc.T("Files.Conflict.Skip.Text")),
            new(Loc.T("Files.Conflict.Both"), Loc.T("Files.Conflict.Both.Text")),
        ];
        var title = existing.Count == 1 ? Loc.F("Files.Conflict.One", existing[0]) : Loc.F("Files.Conflict.Many", existing.Count);
        return await PickDialog.ShowAsync(Dialogs.Owner, title, string.Empty, options, Loc.T("Common.Continue")) is { Count: 1 } picked
            ? picked[0] switch { 0 => ConflictChoice.Replace, 1 => ConflictChoice.Skip, _ => ConflictChoice.KeepBoth }
            : null;
    }

    [RelayCommand]
    private async Task UploadFilesAsync() => await UploadAsync(await Dialogs.PickFilesAsync(Loc.T("Files.UploadFiles"), null), TargetPane, TargetPane.Path);

    [RelayCommand]
    private async Task UploadFolderAsync() => await UploadAsync(await Dialogs.PickFoldersAsync(Loc.T("Files.UploadFolder"), null), TargetPane, TargetPane.Path);

    /// <summary>Khung nhận tệp tải lên: khung đang làm việc nếu là PS5, không thì khung PS5 bên trái.</summary>
    private FilePane TargetPane => Active.IsConsole ? Active : Left;

    /// <summary>Tệp / thư mục của máy tính (chọn hoặc kéo từ ngoài vào) lên một thư mục của PS5.</summary>
    public async Task UploadAsync(IReadOnlyList<string> paths, FilePane pane, string folder)
    {
        if (paths.Count > 0 && pane.IsConsole)
        {
            var items = paths.Select(path => new FileItem(Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path))).ToList();
            await TransferAsync(items, fromConsole: false, string.Empty, pane, folder, move: false);
        }
    }

    [RelayCommand]
    private async Task DownloadAsync(FileItem? item)
    {
        var items = item != null ? [item] : Active.Selected;
        if (items.Count == 0 || !Active.IsConsole)
        {
            return;
        }

        if (await Dialogs.PickFolderAsync(Loc.T("Files.DownloadTo"), _settings.FilesLocalFolder) is { } folder)
        {
            _settings.FilesLocalFolder = folder;
            await TransferAsync(items, fromConsole: true, Active.Path, new FilePane(new LocalSource(), Hub.Describe), folder, move: false);
        }
    }

    [RelayCommand]
    private Task MoveToAsync() => ToFolderAsync(move: true);

    [RelayCommand]
    private Task CopyToAsync() => ToFolderAsync(move: false);

    private async Task ToFolderAsync(bool move)
    {
        if (!Active.HasSelection || !Active.IsConsole)
        {
            return;
        }

        var items = Active.Selected;
        var folder = await FolderPickSheet.ShowAsync(Dialogs.Owner, Loc.T(move ? "Files.MoveTo.Title" : "Files.CopyTo.Title"), Loc.T(move ? "Files.MoveHere" : "Files.CopyHere"),
            new FilePane(new ConsoleSource(ConnectAsync, DrivesAsync), Hub.Describe), Active.Path, Drives);
        if (folder != null)
        {
            await TransferAsync(items, fromConsole: true, Active.IsSearching ? string.Empty : Active.Path, Active, folder, move);
        }
    }

    // ───────── Sửa tại chỗ ─────────

    private static string? CheckName(string name) => name.Contains('/') || name.Contains('\\') || name is "." or ".." ? Loc.T("Files.BadName") : null;

    [RelayCommand]
    private async Task NewFolderAsync()
    {
        var pane = Active;
        if (await InputDialog.ShowAsync(Dialogs.Owner, Loc.T("Files.NewFolder"), string.Empty, string.Empty, Loc.T("Files.Create"), CheckName) is { } name)
        {
            await EditAsync(pane, () => pane.Source.CreateFolderAsync(pane.Path, name));
        }
    }

    [RelayCommand]
    private async Task RenameAsync(FileItem? item)
    {
        var pane = Active;
        item ??= pane.Selected is [var only] ? only : null;
        if (item != null && await InputDialog.ShowAsync(Dialogs.Owner, Loc.T("Files.Rename"), string.Empty, item.Name, Loc.T("Files.Rename"), CheckName) is { } name && name != item.Name)
        {
            await EditAsync(pane, () => pane.Source.RenameAsync(item, name));
        }
    }

    /// <summary>Đặt tên thư mục (hoặc ảnh đĩa) theo tên game bên trong: "Night Harbor [PPSA40404]".</summary>
    [RelayCommand]
    private async Task NameFromGameAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item?.Remote == null)
        {
            return;
        }

        GameCheck? game = null;
        if (!await RunAsync(Loc.T("Files.Game.Reading"), async (link, ct) => game = await Task.Run(() => new ConsoleGames(link).CheckAsync(item.Path, ct), ct)))
        {
            return;
        }

        if (game is not { Name.Length: > 0 })
        {
            Say(Loc.F("Files.Game.NoName", item.Name), NoticeKind.Warning);
            return;
        }

        var name = new string($"{game.Name} [{game.TitleId}]".Where(c => !"/\\:*?\"<>|".Contains(c) && !char.IsControl(c)).ToArray()).Trim() + (item.IsFolder ? string.Empty : System.IO.Path.GetExtension(item.Name));
        if (await InputDialog.ShowAsync(Dialogs.Owner, Loc.T("Files.NameFromGame"), string.Empty, name, Loc.T("Files.Rename"), CheckName) is { } chosen && chosen != item.Name)
        {
            var pane = Active;
            await EditAsync(pane, () => pane.Source.RenameAsync(item, chosen));
        }
    }

    // ───────── Tệp ẩn ─────────

    public bool ShowHidden
    {
        get => _settings.FilesShowHidden;
        set
        {
            _settings.FilesShowHidden = value;
            Left.ShowHidden = Right.ShowHidden = value;
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void OpenStorage() => ShowPage?.Invoke(AppPage.Storage);

    public Action<AppPage>? ShowPage { get; init; }

    private async Task EditAsync(FilePane pane, Func<Task> action)
    {
        Notice = string.Empty;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Say(Hub.Describe(ex), NoticeKind.Error);
        }

        await RefreshPanesAsync(pane.IsConsole);
    }

    [RelayCommand]
    private async Task DeleteAsync(FileItem? item)
    {
        var items = item != null ? [item] : Active.Selected;
        if (items.Count == 0 || !Active.IsConsole)
        {
            return;
        }

        var title = items.Count == 1 ? Loc.F("Files.Delete.One", items[0].Name) : Loc.F("Files.Delete.Many", items.Count);
        var text = Loc.T(items.Any(i => i.IsFolder) ? "Files.Delete.FolderText" : "Files.Delete.Text");
        if (!await Dialogs.ConfirmAsync(title, text, Loc.T("Common.Delete"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        var paths = items.Select(i => i.Path).ToList();
        Enqueue(Loc.F("Files.Job.Delete", items.Count == 1 ? items[0].Name : Loc.Count("Files.Count", items.Count)), (files, progress, ct) => files.DeleteAsync(paths, progress, ct));
    }

    [RelayCommand]
    private async Task PermissionsAsync()
    {
        if (!Active.HasSelection || !Active.IsConsole)
        {
            return;
        }

        var items = Active.Selected;
        if (await PermissionsWindow.ShowAsync(Dialogs.Owner, items) is not { } choice)
        {
            return;
        }

        var paths = items.Select(item => item.Path).ToList();
        Enqueue(Loc.F("Files.Job.Permissions", items.Count == 1 ? items[0].Name : Loc.Count("Files.Count", items.Count)), (files, progress, ct) => files.SetPermissionsAsync(paths, choice.Mode, choice.Recursive, progress, ct));
    }

    [RelayCommand]
    private async Task PropertiesAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item == null)
        {
            return;
        }

        var window = new PropertiesViewModel(item, ConnectAsync, Hub, async () => await Dialogs.PickFilesAsync(Loc.T("Files.Hash.WithFile"), null) is [var path, ..] ? path : null);
        if (await PropertiesWindow.ShowAsync(Dialogs.Owner, window) is { } mode)
        {
            Enqueue(Loc.F("Files.Job.Permissions", item.Name), (files, progress, ct) => files.SetPermissionsAsync([item.Path], mode.Mode, mode.Recursive, progress, ct));
        }
    }

    // ───────── Mở ─────────

    /// <summary>Nháy đúp hoặc Enter: mở thư mục, xem trước ảnh và chữ, còn lại thì xem thuộc tính.</summary>
    public async Task OpenItemAsync(FilePane pane, FileItem item)
    {
        if (item.IsFolder)
        {
            await pane.GoAsync(item.Path);
        }
        else if (item.CanPreview)
        {
            await PreviewAsync(item);
        }
        else if (!pane.IsConsole)
        {
            await Dialogs.OpenFileAsync(item.Path);
        }
        else
        {
            await PropertiesAsync(item);
        }
    }

    [RelayCommand]
    private Task PreviewAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item is not { CanPreview: true })
        {
            return Task.CompletedTask;
        }

        var limit = item.IsImage ? ImagePreview : TextPreview;
        return PreviewSheet.ShowAsync(Dialogs.Owner, item, async ct =>
        {
            if (item.Remote == null)
            {
                await using var stream = File.OpenRead(item.Path);
                var bytes = new byte[(int)Math.Min(limit, stream.Length)];
                await stream.ReadExactlyAsync(bytes, ct);
                return bytes;
            }

            var files = await ConnectAsync();
            return await Task.Run(() => files.ReadHeadAsync(item.Path, limit, ct), ct);
        }, Hub.Describe, item.Size > limit);
    }

    /// <summary>Thư mục (hoặc thư mục chứa) của mục, mở trong khung PS5: dùng cho kết quả tìm.</summary>
    [RelayCommand]
    private Task ShowInFolderAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        return item == null ? Task.CompletedTask : Active.GoAsync(FilePaths.Parent(item.Path));
    }

    [RelayCommand]
    private Task RevealAsync() => Dialogs.OpenFolderAsync(Active.Path);

    [RelayCommand]
    private async Task CopyPathAsync()
    {
        if (Active.HasSelection)
        {
            await Dialogs.SetClipboardAsync(string.Join(Environment.NewLine, Active.Selected.Select(item => item.Path)));
        }
    }

    [RelayCommand]
    private async Task SendPayloadAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item is not { IsPayload: true } || item.Remote == null || !await Dialogs.ConfirmAsync(Loc.F("Files.Payload.Ask", item.Name), Loc.T("Files.Payload.Text"), Loc.T("Payload.Send"), Loc.T("Common.Cancel")))
        {
            return;
        }

        if (await RunAsync(Loc.F("Payload.Sending", item.Name), (link, ct) => Task.Run(async () =>
            await ElfLoader.SendAsync(link.Host, link.LoaderPort, await new ConsoleFiles(link).ReadHeadAsync(item.Path, MaxPayload, ct), null, ct), ct)))
        {
            Say(Loc.F("Payload.Sent", item.Name), NoticeKind.Success);
        }
    }

    // ───────── Cài gói, đưa game ra màn hình chính ─────────

    /// <summary>Mở trang Cài PKG với một gói đang nằm trên PS5.</summary>
    public Action<string>? InstallPackage { get; init; }

    public bool CanInstall => HasOne && Active is { IsConsole: true, Selected: [{ IsPackage: true }] };

    /// <summary>Một thư mục hoặc ảnh .exfat trên PS5: có thể là game.</summary>
    public bool CanAddGame => HasOne && Active is { IsConsole: true, Selected: [{ IsFolder: true } or { IsGameImage: true }] };

    [RelayCommand]
    private void InstallItem(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item is { IsPackage: true, Remote: not null })
        {
            InstallPackage?.Invoke(item.Path);
        }
    }

    /// <summary>Kiểm tra trước, nói rõ điều gì cản trở, rồi mới đưa game ra màn hình chính. Thư mục nằm nguyên chỗ cũ.</summary>
    [RelayCommand]
    private async Task AddGameAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item?.Remote == null)
        {
            return;
        }

        GameCheck? check = null;
        if (!await RunAsync(Loc.T("Files.Game.Checking"), async (link, ct) => check = await Task.Run(() => new ConsoleGames(link).CheckAsync(item.Path, ct), ct)) || check is not { } found)
        {
            return;
        }

        var name = found.Name.Length > 0 ? found.Name : item.Name;
        var rows = found.Problems.Select(problem => new DialogRow(problem.Text, string.Empty)).ToList();
        if (!found.CanAdd)
        {
            await Dialogs.ShowListAsync(Loc.F("Files.Game.Cannot", name), rows);
            return;
        }

        if (rows.Count > 0 && !await Dialogs.ConfirmListAsync(Loc.F("Files.Game.Ask", name), string.Empty, rows, Loc.T("Files.Game.Add"), Loc.T("Common.Cancel")))
        {
            return;
        }

        if (await RunAsync(Loc.T("Files.Game.Adding"), (link, ct) => Task.Run(() => new ConsoleGames(link).AddAsync(item.Path, ct), ct)))
        {
            Say(Loc.F("Files.Game.Added", name), NoticeKind.Success);
        }
    }

    // ───────── Tìm ─────────

    [ObservableProperty] private string _query = string.Empty;

    /// <summary>Tìm trên mọi ổ; tắt = chỉ trong thư mục đang mở.</summary>
    [ObservableProperty] private bool _searchEverywhere = true;

    /// <summary>Nút trong ô tìm: chỉ tìm trong thư mục đang mở.</summary>
    public bool SearchHere
    {
        get => !SearchEverywhere;
        set => SearchEverywhere = !value;
    }

    public string SearchHint => Loc.T(SearchEverywhere ? "Files.SearchHint" : "Files.SearchHereHint");

    partial void OnSearchEverywhereChanged(bool value)
    {
        OnPropertyChanged(nameof(SearchHere));
        OnPropertyChanged(nameof(SearchHint));
        if (TargetPane.IsSearching)
        {
            _ = FindAsync();
        }
    }

    [RelayCommand]
    private Task FindAsync()
    {
        var text = Query.Trim();
        var pane = TargetPane;
        if (text.Length == 0)
        {
            return pane.IsSearching ? pane.CloseSearchCommand.ExecuteAsync(null) : Task.CompletedTask;
        }

        Activate(pane);
        var root = SearchEverywhere ? null : pane.Path;
        return pane.SearchAsync(Loc.F("Files.Results", text), ct => FindItemsAsync(root, text, ct));
    }

    private async IAsyncEnumerable<FileItem> FindItemsAsync(string? root, string pattern, [EnumeratorCancellation] CancellationToken ct)
    {
        var files = await ConnectAsync();
        await foreach (var entry in files.SearchAsync(root, pattern, ct))
        {
            yield return new FileItem(entry, isHit: true);
        }
    }

    // ───────── Hàng việc ─────────

    private delegate Task<FileJobResult> FileWork(ConsoleFiles files, IProgress<FileJobProgress> progress, CancellationToken ct);

    /// <summary>Còn việc đang chạy hoặc đang chờ: đóng cửa sổ phải hỏi, chưa đổi được PS5.</summary>
    public bool HasJobs => _running > 0;

    private int _running;
    private readonly CancellationTokenSource _shutdown = new();

    public void Shutdown() => _shutdown.Cancel();

    /// <summary>Xếp một việc vào hàng (chạy lần lượt) và đưa nó lên dải hoạt động.</summary>
    private void Enqueue(string name, FileWork work, Func<IReadOnlyList<FileItem>>? arrive = null, FilePane? to = null)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var job = new ActivityJob(AppPage.Files, name, stop.Cancel) { State = ActivityState.Waiting, Detail = Loc.T("Activity.Waiting") };
        _activity.Add(job);
        _ = RunJobAsync(job, work, stop.Token, arrive?.Invoke() ?? [], to);
    }

    private async Task RunJobAsync(ActivityJob job, FileWork work, CancellationToken ct, IReadOnlyList<FileItem> arriving, FilePane? to)
    {
        if (arriving.Count > 0)
        {
            to!.AddIncoming(arriving);
        }

        _running++;
        OnPropertyChanged(nameof(HasJobs));
        var entered = false;
        try
        {
            await _queue.WaitAsync(ct);
            entered = true;
            job.State = ActivityState.Running;
            job.Detail = Loc.T("Console.Stage.Checking");
            var files = await ConnectAsync();
            var progress = new Progress<FileJobProgress>(p =>
            {
                Report(job, p);
                foreach (var row in arriving)
                {
                    row.IncomingPercent = p.TotalBytes > 0 ? p.Bytes * 100.0 / p.TotalBytes : 0;
                }
            });
            var result = await Task.Run(() => work(files, progress, ct), ct);
            job.Percent = 100;
            job.Problems = result.Failed.Select(problem => new DialogRow(problem.Item, problem.Reason)).ToList();
            job.Detail = Words.Join(Loc.Count("Files.Job.Done", result.Files), result.Bytes > 0 ? Formatters.Size(result.Bytes) : null, result.Skipped > 0 ? Loc.F("Files.Job.Skipped", result.Skipped) : null,
                result.Failed.Count > 0 ? Loc.F("Files.Job.Failed", result.Failed.Count) : null);
            job.State = result.Failed.Count > 0 ? ActivityState.Problems : ActivityState.Done;
            if (result.Failed.Count > 0)
            {
                SayTroubled(job, Loc.F("Files.Job.SomeFailed", job.Name, result.Failed.Count), NoticeKind.Warning);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.Detail = Loc.T("Activity.Stopped");
            job.State = ActivityState.Stopped;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Files: " + ex);
            job.Problems = [new DialogRow(job.Name, Hub.Describe(ex))];
            job.Detail = Hub.Describe(ex);
            job.State = ActivityState.Problems;
            Say(Hub.Describe(ex), NoticeKind.Error);
        }
        finally
        {
            if (entered)
            {
                _queue.Release();
            }

            _running--;
            OnPropertyChanged(nameof(HasJobs));
            if (arriving.Count > 0)
            {
                to!.RemoveIncoming(arriving);
            }
        }

        await RefreshPanesAsync(onConsole: true);
        if (!RightIsConsole)
        {
            await RefreshPanesAsync(onConsole: false);
        }

        if (Hub.Current?.Link is { } link && IsReady)
        {
            try
            {
                await ReadDrivesAsync(link, CancellationToken.None);
            }
            catch (Exception ex)
            {
                DebugLog.Write("Files: " + ex.Message);
            }
        }
    }

    private ActivityJob? _troubled;

    /// <summary>Nút trên dải báo sau một việc có mục hỏng.</summary>
    public string? ProblemText => _troubled is { HasProblems: true } && Notice.Length > 0 ? Loc.T("Activity.See") : null;

    [RelayCommand]
    private Task ShowProblemsAsync() => _troubled is { HasProblems: true } job ? Dialogs.ShowListAsync(job.Name, job.Problems) : Task.CompletedTask;

    private void SayTroubled(ActivityJob job, string text, NoticeKind kind)
    {
        _troubled = job;
        Say(text, kind);
        OnPropertyChanged(nameof(ProblemText));
    }

    private static void Report(ActivityJob job, FileJobProgress p)
    {
        if (job.State != ActivityState.Running)
        {
            return;
        }

        job.Write(p.Current);

        if (p.Scanning && p.Bytes == 0)
        {
            job.Percent = null;
            job.Detail = Loc.F("Files.Job.Counting", p.TotalFiles);
            return;
        }

        job.Percent = p.TotalBytes > 0 ? Math.Clamp(p.Bytes * 100.0 / p.TotalBytes, 0, 100) : p.TotalFiles > 0 ? Math.Clamp(p.Files * 100.0 / p.TotalFiles, 0, 100) : null;
        job.Detail = Words.Join(job.Percent is { } percent ? percent.ToString("0", CultureInfo.InvariantCulture) + "%" : null,
            p.BytesPerSecond > 0 ? Formatters.Rate(p.BytesPerSecond) : Loc.F("Files.Job.Files", p.Files, p.TotalFiles), Words.Left(p.Remaining));
    }

    private async Task RefreshPanesAsync(bool onConsole)
    {
        if (!onConsole || IsReady)
        {
            await Task.WhenAll(new[] { Left, Right }.Where(pane => pane.IsConsole == onConsole && (pane == Left || IsDual)).Select(pane => pane.RefreshAsync()));
        }
    }

    [RelayCommand]
    private Task RefreshAllAsync() => Task.WhenAll(DrivesAsync(IsReady, CancellationToken.None), RefreshPanesAsync(onConsole: true), RefreshPanesAsync(onConsole: false));

    /// <summary>Tên ổ là chữ của ứng dụng ("Ổ trong"), nên làm lại khi đổi ngôn ngữ.</summary>
    private void NameDrives() =>
            Drives = _volumes.Select(FilePlace.Of).ToList();

    protected override void RefreshTexts()
    {
        NameDrives();
        Left.RefreshTexts();
        Right.RefreshTexts();
        RaisePlaces();
        RaiseTray();
        OnPropertyChanged(string.Empty);
    }

    // ───────── Máy chủ FTP khác ─────────

    /// <summary>Đang dùng máy chủ FTP nhập tay thay cho helper.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseHelper))]
    private bool _useOther;

    public bool UseHelper => !UseOther;

    [RelayCommand]
    private void SwitchToOther()
    {
        Ftp.EnsureLoaded();
        UseOther = true;
        Gate = GateState.Ready;
    }

    [RelayCommand]
    private Task SwitchBackAsync()
    {
        if (Ftp.IsBusy)
        {
            Say(Loc.T("Ftp.Status.BusyReconnect"), NoticeKind.Warning);
            return Task.CompletedTask;
        }

        Ftp.Disconnect();
        UseOther = false;
        return OpenAsync();
    }
}
