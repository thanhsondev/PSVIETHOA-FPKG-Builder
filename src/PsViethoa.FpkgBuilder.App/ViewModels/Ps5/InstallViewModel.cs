using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Trang Cài PKG: thả gì vào cũng được. Gói và liên kết thì cài; thư mục game và ảnh đĩa thì tạo PKG rồi cài hoặc chép nguyên; tệp khác thì chép vào PS5. Danh sách
/// luôn theo thứ tự cài (game gốc, update, DLC), chỉ hỏi trước khi cài khi máy có điều cần hỏi, và game gốc lỗi thì giữ lại update và DLC của nó.
/// </summary>
public sealed partial class InstallViewModel : Ps5PageViewModel
{
    private const int MaxLinks = 40;

    private PkgInstaller? _installer;
    private CancellationTokenSource? _stop;
    private readonly SemaphoreSlim _caughtDialogs = new(1, 1);

    public InstallViewModel(ConsoleHub hub, DialogService dialogs)
        : base(hub, dialogs)
    {
        Items.CollectionChanged += (_, _) => RaiseList();
    }

    public ObservableCollection<InstallItem> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    public bool IsEmpty => Items.Count == 0;

    /// <summary>"4 gói, 38,2 GB".</summary>
    public string Summary => Items.Count == 0 ? string.Empty : Words.Join(Loc.Count("InstallPage.Count", Items.Count), Items.Sum(item => item.Package?.Size ?? item.Size) is > 0 and var bytes ? Formatters.Size(bytes) : null);

    /// <summary>Hàng đang chọn trong danh sách.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Featured))]
    private InstallItem? _selectedItem;

    /// <summary>Gói ở hộp lớn bên phải: đang cài, không thì gói đang chọn, không thì gói sắp cài hoặc vừa cài xong.</summary>
    public InstallItem? Featured => Items.FirstOrDefault(item => item.IsInstalling) ?? (SelectedItem != null && Items.Contains(SelectedItem) ? SelectedItem : null)
        ?? Items.FirstOrDefault(item => item.State == InstallState.Waiting) ?? Items.LastOrDefault();

    /// <summary>Chữ trên đường truyền từ máy tính tới PS5: đang cài thì là tốc độ và thời gian còn lại, không thì là sẽ gửi những gì.</summary>
    public string FlowText => IsInstalling
        ? Featured switch
        {
            { Progress: { Stage: InstallStage.Streaming, BytesPerSecond: > 0 } p } => Flow(p.BytesPerSecond, p.Remaining),
            { IsCopy: true } when _copyRate > 0 => Flow(_copyRate, _copyLeft),
            _ => string.Empty,
        }
        : string.Empty;

    /// <summary>"78 MB/s, còn 2 phút"; còn nhiều mục thì thời gian là của cả hàng: "78 MB/s, cả hàng còn 6 phút".</summary>
    private string Flow(double rate, TimeSpan? left)
    {
        var rest = Items.Where(item => item.State == InstallState.Waiting).Sum(item => item.Package?.Size ?? item.Size);
        return rest == 0
            ? Words.Join(Formatters.Rate(rate), Words.Left(left))
            : Words.Join(Formatters.Rate(rate), left is { } own ? Loc.F("InstallPage.QueueLeft", Words.Left(own + TimeSpan.FromSeconds(rest / rate))) : null);
    }

    /// <summary>Cài từ liên kết: PS5 lấy dữ liệu qua máy tính này nên máy tính phải bật và có mạng tới khi xong.</summary>
    public bool NeedsComputer => Items.Any(item => item.Kind == DropKind.Link && !item.IsDone);

    // ───────── Cột bên phải ─────────

    /// <summary>Ba hộp xoè ở trang trống: ba game mới nhất trên PS5 đang nối, không có thì hộp trơn.</summary>
    [ObservableProperty] private IReadOnlyList<Controls.Ios.FanCover> _fanCovers = Blank;

    private static IReadOnlyList<Controls.Ios.FanCover> Blank => [new(null), new(null, true), new(null)];

    /// <summary>Đợi đủ ảnh rồi mới đổi một lượt; game mới nhất nằm giữa.</summary>
    private async Task LoadFanAsync(ConsoleLink link, CancellationToken ct)
    {
        try
        {
            var games = (GameShelf.Last(link) ?? await GameShelf.LoadAsync(link, ct)).Take(3).ToList();
            var covers = await Task.WhenAll(games.Select(game => game.KeepCoverAsync()));
            if (games.Count > 0 && !ct.IsCancellationRequested)
            {
                Controls.Ios.FanCover Of(int index, bool ps4) => index < games.Count ? new(covers[index], games[index].IsPs4, games[index].Name) : new(null, ps4);
                FanCovers = [Of(1, false), Of(2, true), Of(0, false)];
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Fan: " + ex.Message);
        }
    }

    public bool ShowBrowserLink => !IsBadLink && !IsReading;

    /// <summary>Mọi mục đã xong: thẻ bên phải báo kết quả.</summary>
    public bool IsAllDone => !IsInstalling && Items.Count > 0 && Items.All(item => item.IsDone);

    public string StageLabel => Loc.T(IsInstalling ? Featured is { IsCopy: true } ? "InstallPage.Stage.Copying" : "InstallPage.Stage.Now" : IsAllDone ? "InstallPage.Stage.Done" : "InstallPage.Stage.Ready");

    /// <summary>"1 trong 5" khi đang chạy.</summary>
    public string StageNote => IsInstalling && Items.Count > 1 && Featured is { } item ? Loc.F("InstallPage.Stage.Of", Items.Count(other => other.State is InstallState.Done or InstallState.Failed) + 1, Items.Count(other => !IsLeftOut(other))) : string.Empty;

    /// <summary>Mục không vào lượt chạy (chưa đọc được, còn khoá mật khẩu): không tính vào "1 trong 5".</summary>
    private static bool IsLeftOut(InstallItem item) => item.State is InstallState.Unreadable or InstallState.Locked or InstallState.Reading;

    /// <summary>Con số lớn: tổng dung lượng sắp gửi, hoặc đã gửi khi xong.</summary>
    public string StageAmount => Formatters.Size((IsAllDone ? Items : Items.Where(item => item.State is InstallState.Waiting or InstallState.Stopped)).Sum(item => item.Package?.Size ?? item.Size)) is var size && size != Formatters.Size(0) ? size : string.Empty;

    /// <summary>Nút chính của thẻ: cài; mọi mục xong rồi thì mở game vừa cài (không có gì để mở thì không có nút).</summary>
    public string StageButton => !IsAllDone ? InstallText : _launchable != null ? Loc.T("Common.Launch") : string.Empty;

    public System.Windows.Input.ICommand StageCommand => IsAllDone ? LaunchLatestCommand : InstallCommand;

    public string StageCaption => IsAllDone ? Loc.T("InstallPage.Stage.Sent") : PendingCount == 0 ? string.Empty : Loc.T("InstallPage.Stage.WillSend");

    /// <summary>Dưới nút chính: ổ trong còn bao nhiêu, và lời nhắc khi cài từ link.</summary>
    public string StageHint => IsAllDone ? string.Empty : NeedsComputer ? Loc.T("InstallPage.KeepOn") : SpaceText;

    /// <summary>Dưới mặt số: tốc độ, hoặc bước đang làm.</summary>
    public string StageLine => Featured switch
    {
        { Progress: { Stage: InstallStage.Streaming, BytesPerSecond: > 0 } p } => Formatters.Rate(p.BytesPerSecond),
        { IsCopy: true } when _copyRate > 0 => Formatters.Rate(_copyRate),
        { } item => item.StatusText,
        _ => string.Empty,
    };

    /// <summary>"6.4 trong 18.7 GB, còn 3 phút".</summary>
    public string StageDetail => Featured is not { Total: > 0 } item ? string.Empty
        : Words.Join(Loc.F("InstallPage.Stage.Amount", Formatters.Size(item.Bytes), Formatters.Size(item.Total)), item.Progress is { Stage: InstallStage.Streaming } p ? Words.Left(p.Remaining) : item.IsCopy ? Words.Left(_copyLeft) : null);

    private void RaiseStage()
    {
        foreach (var name in new[] { nameof(IsAllDone), nameof(StageLabel), nameof(StageNote), nameof(StageAmount), nameof(StageButton), nameof(StageCommand), nameof(StageCaption), nameof(StageHint), nameof(StageLine), nameof(StageDetail) })
        {
            OnPropertyChanged(name);
        }
    }

    partial void OnIsReadingChanged(bool value) => OnPropertyChanged(nameof(ShowBrowserLink));

    partial void OnSpaceTextChanged(string value) => OnPropertyChanged(nameof(StageHint));

    [ObservableProperty] private string _spaceText = string.Empty;

    /// <summary>Đang đọc các gói vừa thêm.</summary>
    [ObservableProperty] private bool _isReading;

    public bool HasFinished => Items.Any(item => item.IsDone);

    /// <summary>Có mục đã xong để dọn. Còn mục lỗi nằm lại thì vẫn dọn được, không phải bỏ từng hàng.</summary>
    public bool CanClear => HasFinished && !IsInstalling;

    private int PendingCount => Items.Count(item => item.State is InstallState.Waiting or InstallState.Stopped);

    /// <summary>"Cài 3 gói", "Chép 2 mục" hoặc "Bắt đầu 4 mục" khi trong danh sách có cả hai.</summary>
    public string InstallText
    {
        get
        {
            var pending = Items.Where(item => item.State is InstallState.Waiting or InstallState.Stopped).ToList();
            var copies = pending.Count(item => item.IsCopy);
            // Khoá viết đủ chữ, không ghép lúc chạy, để tìm khoá thừa không xoá nhầm.
            return pending.Count switch
            {
                <= 1 => Loc.T(copies == 0 ? "InstallPage.Start" : "InstallPage.CopyOne"),
                var many when copies == 0 => Loc.F("InstallPage.StartMany", many),
                var many when copies == many => Loc.F("InstallPage.CopyMany", many),
                var many => Loc.F("InstallPage.MixedMany", many),
            };
        }
    }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var volumes = await Task.Run(() => link.Client.VolumesAsync(ct), ct);
        ct.ThrowIfCancellationRequested();
        _ = LoadFanAsync(link, ct);
        _ = ResumeAsync(link, ct);
        SpaceText = volumes.FirstOrDefault(v => v.Kind == VolumeKind.Internal) is { } disk ? Loc.F("InstallPage.Space", Formatters.Size(disk.Free)) : string.Empty;
        // Người dùng đã bấm "Cài lên PS5" trong hộp hỏi lúc chưa có PS5: nối được là làm luôn, không bắt họ bấm lần nữa.
        if (!IsInstalling && Items.Any(item => item is { IsWanted: true, IsParked: false, State: InstallState.Waiting }))
        {
            _ = RunQueueAsync(_ => false);
        }
    }

    protected override void Clear()
    {
        SpaceText = string.Empty;
        FanCovers = Blank;
    }

    // ───────── Danh sách ─────────

    [RelayCommand]
    private async Task PickFilesAsync()
    {
        var files = await Dialogs.PickFilesAsync(Loc.T("InstallPage.Pick"), null,
            new FilePickerFileType(Loc.T("InstallPage.PickFilter")) { Patterns = ["*.pkg", "*.fpkg"] }, new FilePickerFileType(Loc.T("Pick.AllFiles")) { Patterns = ["*"] });
        if (files.Count > 0)
        {
            await AddPathsAsync(files);
        }
    }

    [RelayCommand]
    private async Task PickFolderAsync()
    {
        var folders = await Dialogs.PickFoldersAsync(Loc.T("InstallPage.PickFolder"), null);
        if (folders.Count > 0)
        {
            await AddPathsAsync(folders);
        }
    }

    public static bool Accepts(IReadOnlyList<string> paths) => paths.Any(Path.Exists);

    /// <summary>Đọc tên, ảnh và dung lượng của thư mục game / ảnh đĩa (khung chính đưa vào, cùng bộ đọc với Hàng chờ).</summary>
    public Func<string, CancellationToken, Task<QueueItemViewModel>>? DescribeGame { get; set; }

    /// <summary>Tạo PKG từ thư mục game / ảnh đĩa bằng thiết lập của trang Tạo PKG; trả về đường dẫn gói.</summary>
    public Func<QueueItemViewModel, IProgress<Core.Models.BuildProgress>, CancellationToken, Task<string>>? BuildPackage { get; set; }

    private readonly Dictionary<InstallItem, QueueItemViewModel> _games = [];

    /// <summary>Thêm tệp hoặc thư mục. Hàng hiện ngay, đọc ở nền; thư mục chứa nhiều gói thì thêm từng gói.</summary>
    public async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        Notice = string.Empty;
        NoticeAction = null;
        IsReading = true;
        var known = Items.Select(item => item.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> all, found;
        try
        {
            all = await Task.Run(() => paths.SelectMany(Expand).ToList());
            found = all.Where(known.Add).ToList();
        }
        catch (Exception ex)
        {
            // Ổ rời bị rút, ổ mạng rớt giữa lúc đang dò: nói ra, và trang không đứng mãi ở "đang đọc".
            DebugLog.Write("Install.Add: " + ex);
            Say(ex.Message, NoticeKind.Error);
            return;
        }
        finally
        {
            IsReading = false;
        }

        if (found.Count == 0)
        {
            if (all.Count > 0)
            {
                await AgainAsync(all);
            }
            else
            {
                Say(Loc.T("InstallPage.NoPackage"), NoticeKind.Warning);
            }

            return;
        }

        var added = found.Select(path => new InstallItem(path, InstallItem.KindOf(path)) { IsQueued = IsInstalling }).ToList();
        foreach (var item in added)
        {
            Add(item);
        }

        await Task.WhenAll([.. added.Select(item => ReadAsync(item)), AgainAsync(all.Except(found))]);
        ReleaseHeld();
        Sort();
        RaiseList();
    }

    /// <summary>
    /// Đưa vào lần nữa thứ đã có trong danh sách. Mục đã xong, đã dừng hay bị lỗi thì đọc lại và chờ chạy lại (gói vừa được tạo lại dưới cùng tên cũng vào
    /// đây); mục đang chờ hay đang cài thì để yên.
    /// </summary>
    private async Task AgainAsync(IEnumerable<string> sources)
    {
        var wanted = sources.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var again = Items.Where(item => item.State is InstallState.Done or InstallState.Stopped or InstallState.Failed or InstallState.Unreadable && wanted.Contains(item.Source)).ToList();
        if (again.Count == 0)
        {
            return;
        }

        foreach (var item in again)
        {
            item.Reset();
            item.IsChecked = false;
            item.IsQueued = IsInstalling;
            item.CopiedTo = string.Empty;
            if (item.Kind is DropKind.GameFolder or DropKind.DiskImage)
            {
                // Gói tạo từ lần trước có thể đã cũ so với thư mục.
                item.Package = null;
            }
        }

        await Task.WhenAll(again.Select(item => ReadAsync(item)));
        ReleaseHeld();
        Sort();
        RaiseList();
    }

    /// <summary>Update và DLC chờ một game gốc bị lỗi: game gốc đó được chạy lại hoặc đã bỏ khỏi danh sách thì chúng cài được như thường.</summary>
    private void ReleaseHeld()
    {
        foreach (var held in Items.Where(item => item.State == InstallState.Held).ToList())
        {
            if (!Items.Any(other => other is { State: InstallState.Failed, Package.Role: PackageRole.Base } && other.Package?.TitleId == held.Package?.TitleId))
            {
                held.Reset();
                // Câu trả lời lần trước dựa vào game gốc có trong danh sách: hỏi máy lại.
                held.IsChecked = false;
            }
        }
    }

    private void Add(InstallItem item)
    {
        Watch(item);
        Items.Add(item);
    }

    private void Watch(InstallItem item) =>
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(InstallItem.Action))
            {
                RaiseList();
            }
        };

    /// <summary>Dán hoặc gõ liên kết: mỗi dòng một liên kết. Trả về false khi trong chữ không có liên kết nào.</summary>
    public async Task<bool> AddLinksAsync(string text)
    {
        var known = Items.Select(item => item.Source).ToHashSet(StringComparer.Ordinal);
        var links = PkgProbe.LinksIn(text).Distinct(StringComparer.Ordinal).Take(MaxLinks).ToList();
        if (links.Count == 0)
        {
            return false;
        }

        var added = links.Where(known.Add).Select(link => new InstallItem(link, DropKind.Link) { IsQueued = IsInstalling }).ToList();
        foreach (var item in added)
        {
            Add(item);
        }

        await Task.WhenAll([.. added.Select(item => ReadAsync(item)), AgainAsync(links.Except(added.Select(item => item.Source)))]);
        ReleaseHeld();
        Sort();
        RaiseList();
        return true;
    }

    /// <summary>Chữ dán hoặc kéo thả vào trang: là liên kết thì thêm, không thì đặt vào ô link kèm lời báo để người dùng thấy mình vừa đưa gì vào.</summary>
    public async Task AddTextAsync(string text)
    {
        if (!await AddLinksAsync(text) && text.Trim() is { Length: > 0 } wrong)
        {
            LinkText = wrong.Length > 300 ? wrong[..300] : wrong;
            IsBadLink = true;
        }
    }

    /// <summary>Hộp hỏi link vừa bắt sắp hiện: đưa cửa sổ lên trước trình duyệt.</summary>
    public Action? BringToFront { get; set; }

    /// <summary>Người dùng nhận gói vừa bắt: mở trang này để thấy nó.</summary>
    public Action? ShowPage { get; set; }

    /// <summary>
    /// Gói trình duyệt vừa bắt, hoặc link gửi tay từ tiện ích: đọc phần đầu của gói rồi hỏi, không bao giờ tự cài. Nhiều link tới liền nhau thì hỏi lần lượt, không đợi
    /// gói trước cài xong. Tệp .pkg không phải gói PlayStation (bộ cài của macOS) thì trả lại cho trình duyệt, không hiện gì.
    /// </summary>
    public async Task AddCaughtAsync(CaughtLink link)
    {
        if (Items.Any(item => item.Source == link.Url))
        {
            BrowserBridge.Current?.SetLinkResult(link, true);
            await AgainAsync([link.Url]);
            return;
        }

        var item = new InstallItem(link.Url, DropKind.Link) { Caught = link, IsParked = true, Size = link.Size ?? 0 };
        Add(item);
        RaiseList();
        using var stop = new CancellationTokenSource();
        var reading = ReadAsync(item, stop.Token);
        var choice = BrowserPackageChoice.Keep;
        var asked = false;
        await _caughtDialogs.WaitAsync();
        try
        {
            await Task.WhenAny(reading, Task.Delay(700));
            if (item.State != InstallState.Unreadable)
            {
                asked = true;
                BringToFront?.Invoke();
                choice = await BrowserPackageDialog.ShowAsync(Dialogs.Owner, item);
            }
        }
        finally
        {
            _caughtDialogs.Release();
        }

        if (choice == BrowserPackageChoice.Download)
        {
            await stop.CancelAsync();
        }
        else if (asked && item.State != InstallState.Unreadable)
        {
            ShowPage?.Invoke();
        }

        await reading;
        if (choice == BrowserPackageChoice.Download || item.State == InstallState.Unreadable)
        {
            // Trả lại cho trình duyệt: nó tải tệp như thường.
            BrowserBridge.Current?.SetLinkResult(link, false);
            Items.Remove(item);
            RaiseList();
            if (item.Error.Length > 0 && (asked || !item.IsNotPackage || !link.Automatic))
            {
                Say($"{item.Title}: {item.Error}" + (link.Automatic ? " " + Loc.T("BrowserBridge.GivenBack") : string.Empty), NoticeKind.Error);
                ShowPage?.Invoke();
            }

            return;
        }

        BrowserBridge.Current?.SetLinkResult(link, true);
        ReleaseHeld();
        Sort();
        RaiseList();
        if (choice == BrowserPackageChoice.Install)
        {
            (item.IsParked, item.IsWanted, item.IsQueued) = (false, true, IsInstalling);
            await RunQueueAsync(candidate => ReferenceEquals(candidate, item));
        }
    }

    /// <summary>Gói đang nằm trên PS5 hoặc ổ USB của nó: chọn trong danh sách tìm được.</summary>
    [RelayCommand]
    private async Task PickOnConsoleAsync()
    {
        if (!Hub.HasConsole)
        {
            return;
        }

        var picked = await ConsolePackagesDialog.ShowAsync(Dialogs.Owner, () => Hub.EnsureAsync(), Hub.Describe);
        foreach (var item in picked.Where(item => Items.All(known => known.Source != item.Source)))
        {
            item.IsQueued = IsInstalling;
            Add(item);
        }

        await AgainAsync(picked.Select(item => item.Source));
        ReleaseHeld();
        Sort();
        RaiseList();
    }

    /// <summary>Trang Tệp bấm Cài một .pkg đang nằm trên PS5.</summary>
    public async Task AddConsolePathAsync(string path)
    {
        if (Items.Any(item => item.Source == path))
        {
            await AgainAsync([path]);
            return;
        }

        var item = new InstallItem(path, DropKind.ConsolePackage) { IsQueued = IsInstalling };
        Add(item);
        await ReadAsync(item);
        Sort();
        RaiseList();
    }

    /// <summary>Bắt link từ trình duyệt.</summary>
    public BrowserViewModel? Browser { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLinkText))]
    private string _linkText = string.Empty;

    /// <summary>Ô link đang có chữ: nút Thêm bên cạnh là để thêm nó, không mở danh sách nguồn.</summary>
    public bool HasLinkText => LinkText.Trim().Length > 0;

    /// <summary>Chữ dán vào không phải liên kết.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBrowserLink))]
    private bool _isBadLink;

    partial void OnLinkTextChanged(string value) => IsBadLink = false;

    [RelayCommand]
    private async Task AddLinkAsync()
    {
        var text = LinkText;
        if (text.Trim().Length == 0)
        {
            text = await Dialogs.GetClipboardAsync() ?? string.Empty;
        }

        var adding = AddLinksAsync(text);
        // Chỉ xoá ô khi đúng là liên kết; chữ sai thì để người dùng sửa.
        if (adding.IsCompleted && !await adding)
        {
            IsBadLink = text.Trim().Length > 0;
            return;
        }

        LinkText = string.Empty;
        await adding;
    }

    private async Task ReadAsync(InstallItem item, CancellationToken ct = default)
    {
        item.Error = string.Empty;
        item.State = InstallState.Reading;
        try
        {
            ct.ThrowIfCancellationRequested();
            switch (item.Kind)
            {
                case DropKind.Package:
                    item.SetPackage(await Task.Run(() => PkgProbe.Read(item.Source, ct), ct));
                    break;
                case DropKind.Link:
                    item.SetPackage(await Task.Run(() => item.Caught is { } caught ? PkgProbe.ReadLinkAsync(caught, ct) : PkgProbe.ReadLinkAsync(item.Source, ct), ct));
                    break;
                case DropKind.ConsolePackage:
                    var console = await Hub.EnsureAsync();
                    item.SetPackage(await Task.Run(() => PkgProbe.ReadConsoleAsync(console, item.Source, ct), ct));
                    break;
                case DropKind.GameFolder or DropKind.DiskImage when DescribeGame is { } describe:
                    var game = await describe(item.Source, CancellationToken.None);
                    if (!Items.Contains(item))
                    {
                        // Đã bị bỏ khỏi danh sách trong lúc đọc.
                        break;
                    }

                    if (game.ErrorText.Length > 0)
                    {
                        // Ảnh đĩa hỏng, thư mục không quyền đọc: nói ngay, đừng để tới lúc chạy mới biết.
                        item.SetUnreadable(game.ErrorText);
                        break;
                    }

                    _games[item] = game;
                    item.Name = game.Title;
                    item.Icon = game.Icon;
                    item.Size = game.Bytes;
                    item.State = InstallState.Waiting;
                    break;
                case DropKind.Archive:
                    var archive = (await IntakeScanner.InspectAsync([item.Source]))[0];
                    item.SetArchive(archive);
                    break;
                default:
                    item.Size = await Task.Run(() => SizeOf(item.Source));
                    item.State = InstallState.Waiting;
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Người dùng chọn tải bằng trình duyệt, hàng được bỏ mà không để lại trạng thái đang đọc.
        }
        catch (InvalidDataException ex) when (item.Kind == DropKind.Link && PkgProbe.IsNotAPackage(ex))
        {
            item.IsNotPackage = true;
            item.SetUnreadable(Loc.T("BrowserBridge.NotPkg"));
        }
        catch (Exception ex)
        {
            item.SetUnreadable(Hub.Describe(ex));
        }
    }

    /// <summary>Nhập mật khẩu ngay trên hàng: đọc lại tệp nén bằng mật khẩu đó.</summary>
    [RelayCommand]
    private async Task UnlockAsync(InstallItem? item)
    {
        if (item is not { IsLocked: true, Archive: { } archive, Password.Length: > 0 })
        {
            return;
        }

        item.State = InstallState.Reading;
        try
        {
            item.SetArchive(await IntakeScanner.ReinspectArchiveAsync(archive, item.Password));
        }
        catch (ArchivePasswordException)
        {
            item.SetWrongPassword();
        }
        catch (Exception ex)
        {
            item.SetUnreadable(Hub.Describe(ex));
        }

        RaiseList();
    }

    private static long SizeOf(string path) => File.Exists(path)
        ? new FileInfo(path).Length
        : new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Sum(file => file.Length);

    /// <summary>Thư mục game, hoặc thư mục không có gói nào, thì là một mục; thư mục gom nhiều gói hay nhiều game thì là từng thứ bên trong.</summary>
    private static IEnumerable<string> Expand(string path)
    {
        if (Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal))
        {
            return [];
        }

        if (!Directory.Exists(path) || Directory.Exists(Path.Combine(path, "sce_sys")))
        {
            // Tệp nén nhiều phần là một mục, tính theo phần đầu.
            return !Path.Exists(path) ? [] : File.Exists(path) && ArchiveInspector.IsArchivePath(path) ? [ArchiveInspector.ResolveVolumes(path).PrimaryPath] : [path];
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var packages = Directory.EnumerateFiles(path, "*", options).Where(file => InstallItem.IsPackage(file) && !Path.GetFileName(file).StartsWith("._", StringComparison.Ordinal)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (packages.Count > 0)
        {
            return packages;
        }

        // Bản dump hay nằm trong một, hai lớp thư mục bọc ngoài.
        var level = Directory.EnumerateDirectories(path, "*", new EnumerationOptions { IgnoreInaccessible = true }).ToList();
        var games = level.Concat(level.SelectMany(folder => Directory.EnumerateDirectories(folder, "*", new EnumerationOptions { IgnoreInaccessible = true })))
            .Where(folder => Directory.Exists(Path.Combine(folder, "sce_sys"))).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return games.Count > 0 ? games : [path];
    }

    /// <summary>Đổi thư mục đích của một mục chép nguyên.</summary>
    [RelayCommand]
    private async Task ChooseTargetAsync(InstallItem? item)
    {
        if (item is not { CanEdit: true } || Hub.Current == null)
        {
            return;
        }

        var source = Files.ConsoleSource.For(Hub);
        var drives = await source.DrivesAsync(CancellationToken.None);
        if (await FolderPickSheet.ShowAsync(Dialogs.Owner, Loc.T("Files.CopyTo.Title"), Loc.T("Files.CopyHere"), new Files.FilePane(source, Hub.Describe), "/data", drives.Select(Files.FilePlace.Of).ToList()) is { } folder)
        {
            item.TargetFolder = folder;
        }
    }

    /// <summary>Gói đã cài và đang cài đứng yên ở trên; phần còn lại theo thứ tự cài.</summary>
    private void Sort()
    {
        var settled = Items.Where(item => item.State is InstallState.Done or InstallState.Installing).ToList();
        var rest = Items.Except(settled).ToList();
        // Gói xếp theo thứ tự cài, rồi tới mục khác theo thứ tự thả vào.
        var packages = rest.Where(item => item.Package != null).ToList();
        var order = PkgProbe.Order(packages.Select(item => item.Package!)).Select(package => packages.First(item => ReferenceEquals(item.Package, package))).Concat(rest.Where(item => item.Package == null));
        var index = 0;
        foreach (var item in settled.Concat(order).ToList())
        {
            var from = Items.IndexOf(item);
            if (from != index)
            {
                Items.Move(from, index);
            }

            index++;
        }
    }

    [RelayCommand]
    private void Remove(InstallItem? item)
    {
        if (item is { CanRemove: true })
        {
            _games.Remove(item);
            Items.Remove(item);
            ReleaseHeld();
            RaiseList();
        }
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var item in Items.Where(item => item.IsDone).ToList())
        {
            _games.Remove(item);
            Items.Remove(item);
        }

        CloseNoticeCommand.Execute(null);
    }

    /// <summary>Hàng có gói tới từ một liên kết: hiện ô chọn số luồng.</summary>
    public bool HasLinks => Items.Any(item => item.Kind == DropKind.Link);

    /// <summary>Số luồng tải link là một thiết lập chung; khung chính gắn vào.</summary>
    public Func<decimal?>? ReadLinkConnections { get; set; }

    public Action<decimal?>? WriteLinkConnections { get; set; }

    public decimal? LinkConnections
    {
        get => ReadLinkConnections?.Invoke() ?? 1;
        set => WriteLinkConnections?.Invoke(value);
    }

    public void RaiseLinkConnections() => OnPropertyChanged(nameof(LinkConnections));

    private void RaiseList()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Featured));
        OnPropertyChanged(nameof(FlowText));
        OnPropertyChanged(nameof(NeedsComputer));
        OnPropertyChanged(nameof(HasLinks));
        OnPropertyChanged(nameof(HasFinished));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(InstallText));
        OnPropertyChanged(nameof(CanInstall));
        InstallCommand.NotifyCanExecuteChanged();
        RaiseStage();
    }

    // ───────── Cài ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    private bool _isInstalling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    private bool _isStopping;

    public bool CanStop => IsInstalling && !IsStopping;

    /// <summary>Phần trăm của cả lượt, tính theo dung lượng.</summary>
    [ObservableProperty] private double _totalPercent;

    [ObservableProperty] private string _totalText = string.Empty;

    public bool CanInstall => !IsInstalling && PendingCount > 0;

    partial void OnIsInstallingChanged(bool value)
    {
        foreach (var item in Items)
        {
            item.IsQueued = value;
        }

        RaiseList();
    }

    partial void OnTotalTextChanged(string value)
    {
        OnPropertyChanged(nameof(FlowText));
        OnPropertyChanged(nameof(StageLine));
        OnPropertyChanged(nameof(StageDetail));
    }

    /// <summary>Các gói vừa tạo xong ở trang đóng gói: cài riêng chúng, các mục đang chờ khác giữ nguyên. Đang cài dở thì chúng tự nối vào hàng.</summary>
    public void StartFor(IReadOnlyCollection<string> paths)
    {
        if (!IsInstalling && Items.Any(item => item.State == InstallState.Waiting && paths.Contains(item.Source)))
        {
            _ = RunQueueAsync(item => paths.Contains(item.Source));
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        foreach (var item in Items)
        {
            item.IsParked = false;
        }

        foreach (var item in Items.Where(item => item.State == InstallState.Stopped).ToList())
        {
            await RearmAsync(item);
        }

        await RunQueueAsync();
    }

    [RelayCommand]
    private async Task RetryAsync(InstallItem? item)
    {
        if (item is not { CanRetry: true })
        {
            return;
        }

        if (item.State == InstallState.Unreadable)
        {
            await ReadAsync(item);
            Sort();
            RaiseList();
            return;
        }

        await RearmAsync(item);
        ReleaseHeld();
        RaiseList();
        if (!IsInstalling)
        {
            await RunQueueAsync();
        }
    }

    /// <summary>Đưa một mục về chờ. Lượt cài nối lại từ lần mở ứng dụng trước chưa từng đọc gói: đọc ở đây, không thì tới lượt nó không biết phải cài gì.</summary>
    private async Task RearmAsync(InstallItem item)
    {
        item.Reset();
        item.IsParked = false;
        if (item is { Kind: DropKind.ConsolePackage, Package: null })
        {
            await ReadAsync(item);
        }
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (!CanStop || !await Dialogs.ConfirmAsync(Loc.T("InstallPage.Stop.Title"), Loc.T("InstallPage.Stop.Text"), Loc.T("InstallPage.Stop.Yes"), Loc.T("InstallPage.Stop.No"), destructive: true))
        {
            return;
        }

        StopNow();
    }

    /// <summary>Dừng ngay, không hỏi: người dùng vừa trả lời "Dừng và đóng" ở hộp thoại đóng cửa sổ rồi.</summary>
    public void StopNow()
    {
        if (IsInstalling)
        {
            IsStopping = true;
            _stop?.Cancel();
        }
    }

    /// <param name="only">Chỉ chạy những mục này; null = mọi mục đang chờ.</param>
    private async Task RunQueueAsync(Func<InstallItem, bool>? only = null)
    {
        InstallItem? Next() => Items.FirstOrDefault(item => item is { State: InstallState.Waiting, IsParked: false } && (only == null || item.IsWanted || only(item)));
        if (IsInstalling)
        {
            return;
        }

        Notice = string.Empty;
        NoticeAction = null;
        _launchable = null;
        var stop = _stop = new CancellationTokenSource();
        IsInstalling = true;
        var batch = new List<InstallItem>();
        try
        {
            if (Next() == null)
            {
                return;
            }

            TotalText = Loc.T("Console.Stage.Checking");
            var link = await Hub.EnsureAsync(text => TotalText = text, stop.Token);
            _installer ??= new PkgInstaller();
            while (Next() is { } item)
            {
                if (item is { IsChecked: false, Packages.Count: > 0 } && !await AskAsync(link, stop.Token))
                {
                    return;
                }

                batch.Add(item);
                await InstallOneAsync(link, item, batch, stop.Token);
                RaiseList();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            foreach (var item in Items)
            {
                item.IsWanted = false;
            }
        }
        catch (Exception ex)
        {
            Say(Hub.Describe(ex), NoticeKind.Error);
        }
        finally
        {
            IsInstalling = false;
            IsStopping = false;
            TotalPercent = 0;
            TotalText = string.Empty;
            RaiseList();
            Summarize(batch);
        }
    }

    /// <summary>
    /// Gói nằm sẵn trên PS5 vẫn cài tiếp khi ứng dụng đã tắt. Mở lại ứng dụng thì lượt cài đó hiện ra trong hàng chờ như mọi lượt khác: có tiến độ, dừng được, xong thì báo.
    /// </summary>
    private async Task ResumeAsync(ConsoleLink link, CancellationToken ct)
    {
        ConsoleInstall? now;
        try
        {
            now = IsInstalling ? null : (await Task.Run(() => ConsolePackages.InstallsAsync(link, ct), ct)).FirstOrDefault(install => install.IsRunning);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Resume: " + ex.Message);
            return;
        }

        if (now == null || IsInstalling || ct.IsCancellationRequested)
        {
            return;
        }

        var stop = _stop = new CancellationTokenSource();
        var item = Items.FirstOrDefault(known => known.Source == now.Path);
        if (item == null)
        {
            item = new InstallItem(now.Path, DropKind.ConsolePackage);
            Watch(item);
            Items.Insert(0, item);
        }

        item.Name = now.Name;
        item.Size = now.Total;
        item.State = InstallState.Installing;
        _launchable = null;
        IsInstalling = true;
        OnPropertyChanged(nameof(Featured));
        _ = LoadResumedIconAsync(link, item, now.ContentId);
        var batch = new List<InstallItem> { item };
        try
        {
            var (bytes, rate, misses, clock) = (now.Bytes, 0d, 0, System.Diagnostics.Stopwatch.StartNew());
            while (now.IsRunning)
            {
                var left = rate > 0 ? TimeSpan.FromSeconds(Math.Min(864000, (now.Total - now.Bytes) / rate)) : (TimeSpan?)null;
                item.Progress = new InstallProgress(now.State switch
                {
                    ConsoleInstallState.HandingOver => InstallStage.HandingOver,
                    ConsoleInstallState.Finishing => InstallStage.Finishing,
                    _ => now.Idle.TotalSeconds >= 20 ? InstallStage.Paused : InstallStage.Streaming,
                }, now.Bytes, now.Total, rate, left);
                UpdateTotal(batch);
                RaiseList();
                await Task.Delay(1000, stop.Token);
                try
                {
                    var id = now.Id;
                    now = (await Task.Run(() => ConsolePackages.InstallsAsync(link, stop.Token), stop.Token)).FirstOrDefault(install => install.Id == id) ?? throw new IOException(Loc.T("ConsolePkg.HelperRestarted"));
                    misses = 0;
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException && ++misses < 30)
                {
                    // Máy bận hoặc rớt mạng một lúc: lượt cài vẫn chạy trên PS5, hỏi lại sau.
                    continue;
                }

                var sample = Math.Max(0, now.Bytes - bytes) / Math.Max(0.2, clock.Elapsed.TotalSeconds);
                rate = rate == 0 ? sample : rate + ((sample - rate) * 0.3);
                (bytes, clock) = (now.Bytes, System.Diagnostics.Stopwatch.StartNew());
            }

            item.Unverified = now is { State: ConsoleInstallState.Done, Verified: false };
            item.Error = now.Error ?? (now.State == ConsoleInstallState.Failed ? Loc.T("Ps5.Error.Cut") : string.Empty);
            item.State = now.State == ConsoleInstallState.Done ? InstallState.Done : InstallState.Failed;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            item.State = InstallState.Stopped;
            try
            {
                await ConsolePackages.CancelInstallAsync(link, now);
            }
            catch (Exception ex)
            {
                Say(Hub.Describe(ex), NoticeKind.Error);
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Resume: " + ex);
            item.Error = Hub.Describe(ex);
            item.State = InstallState.Failed;
        }
        finally
        {
            IsInstalling = false;
            IsStopping = false;
            TotalPercent = 0;
            TotalText = string.Empty;
            RaiseList();
            Summarize(batch);
        }
    }

    /// <summary>Update và DLC mượn bìa của game đã có trên máy; game gốc đang cài lần đầu thì chưa có bìa.</summary>
    private static async Task LoadResumedIconAsync(ConsoleLink link, InstallItem item, string contentId)
    {
        if (contentId.Length >= 16 && await RemoteImages.GetAsync(link, $"/user/appmeta/{contentId[7..16]}/icon0.png", null, 480) is { } icon)
        {
            item.Icon = icon;
        }
    }

    /// <summary>
    /// Hỏi máy về mọi gói đang chờ rồi hỏi người dùng đúng một lần, chỉ những điều đáng hỏi. false = người dùng thôi không cài. Game đang chạy thì được đóng sau
    /// khi đồng ý.
    /// </summary>
    private async Task<bool> AskAsync(ConsoleLink link, CancellationToken ct)
    {
        var waiting = Items.Where(item => item is { State: InstallState.Waiting, IsChecked: false, Packages.Count: > 0 }).ToList();
        var questions = new List<DialogRow>();
        var closeGame = false;
        var checks = waiting.SelectMany(item => item.Packages.Select(package => (Item: item, Package: package))).ToList();
        foreach (var (item, target) in checks)
        {
            var warnings = await Task.Run(() => _installer!.CheckAsync(link, target, ct), ct);
            // Game gốc nằm ngay trong danh sách và cài trước: thiếu game gốc lúc này là bình thường.
            var baseFirst = Items.Where(other => other.State is InstallState.Waiting or InstallState.Done).SelectMany(other => other.Packages).Any(package => package.Role == PackageRole.Base && package.TitleId == target.TitleId);
            // Bản mà update này cần cũng nằm trong danh sách và cài trước nó: lúc này máy chưa có là bình thường.
            var stepFirst = target.InstallsOver is { Length: > 0 } needed && Items.Where(other => other.State is InstallState.Waiting or InstallState.Done).SelectMany(other => other.Packages)
                .Any(package => package != target && package.TitleId == target.TitleId && package.Role != PackageRole.Addon && package.Version == needed);
            foreach (var warning in warnings.Where(w => w != InstallWarning.None && !(w == InstallWarning.BaseMissing && baseFirst) && !(w == InstallWarning.UpdateOtherVersion && stepFirst)))
            {
                closeGame |= warning == InstallWarning.Running;
                questions.Add(new DialogRow(item.Packages.Count > 1 ? target.DisplayName : item.Title, Loc.T("InstallPage.Warn." + warning)));
            }
        }

        if (questions.Count > 0 && !await Dialogs.ConfirmListAsync(Loc.T("InstallPage.Ask.Title"), string.Empty, questions.Distinct().ToList(), Loc.T("InstallPage.Ask.Yes"), Loc.T("Common.Cancel")))
        {
            return false;
        }

        if (closeGame)
        {
            await Task.Run(() => link.Client.CloseGameAsync(ct), ct);
        }

        foreach (var item in waiting)
        {
            item.IsChecked = true;
        }

        return true;
    }

    private async Task InstallOneAsync(ConsoleLink link, InstallItem item, List<InstallItem> batch, CancellationToken ct)
    {
        item.State = InstallState.Installing;
        OnPropertyChanged(nameof(Featured));
        var progress = new Progress<InstallProgress>(p =>
        {
            if (item.State == InstallState.Installing)
            {
                item.IsUnreachable = Hub.Connect.IsLost;
                item.Progress = p;
                UpdateTotal(batch);
                OnPropertyChanged(nameof(FlowText));
            }
        });
        try
        {
            if (item.IsCopy)
            {
                await CopyAsync(link, item, batch, ct);
            }
            else if (item.Action == DropAction.InstallInside)
            {
                await InstallInsideAsync(link, item, progress, batch, ct);
            }
            else
            {
                var package = item.Package ?? await BuildAsync(item, batch, ct);
                var delete = item.Action == DropAction.InstallAndDelete;
                var outcome = await Task.Run(() => _installer!.InstallAsync(link, package, delete, progress, ct), ct);
                item.Unverified = !outcome.Verified;
            }

            item.State = InstallState.Done;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.State = InstallState.Stopped;
            throw;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Install: " + ex);
            item.Error = Hub.Describe(ex);
            item.State = InstallState.Failed;
            if (item.Package is { Role: PackageRole.Base } failed)
            {
                foreach (var other in Items.Where(other => other.State == InstallState.Waiting && other.Package?.TitleId == failed.TitleId))
                {
                    other.State = InstallState.Held;
                }
            }
        }
    }

    /// <summary>Tạo PKG từ thư mục game / ảnh đĩa; gói nằm lại cạnh nguồn như khi tạo ở trang Tạo PKG.</summary>
    private async Task<InstallPackage> BuildAsync(InstallItem item, List<InstallItem> batch, CancellationToken ct)
    {
        if (BuildPackage is not { } build || !_games.TryGetValue(item, out var game))
        {
            throw new InvalidOperationException(Loc.T("InstallPage.NoPackage"));
        }

        var progress = new Progress<Core.Models.BuildProgress>(p =>
        {
            if (item is { State: InstallState.Installing, Progress: null })
            {
                item.ReportStep(Loc.T("InstallPage.Stage.Building"), p.OverallPercent);
                UpdateTotal(batch);
                OnPropertyChanged(nameof(FlowText));
            }
        });
        item.ReportStep(Loc.T("InstallPage.Stage.Building"), 0);
        var path = await build(game, progress, ct);
        var package = await Task.Run(() => PkgProbe.Read(path, ct), ct);
        item.Package = package;
        item.ReportStep(string.Empty, null);
        return package;
    }

    /// <summary>Chép nguyên một mục vào thư mục đã chọn của PS5. Trùng tên thì giữ cả hai: trang này không hỏi chuyện tệp.</summary>
    private async Task CopyAsync(ConsoleLink link, InstallItem item, List<InstallItem> batch, CancellationToken ct)
    {
        var files = new ConsoleFiles(link);
        var progress = new Progress<FileJobProgress>(p =>
        {
            if (item.State == InstallState.Installing)
            {
                item.ReportStep(Loc.T(item.Action is DropAction.Unpack or DropAction.UnpackAndAdd ? "InstallPage.Stage.UnpackingOnto" : "InstallPage.Stage.Copying"), null, p.Bytes, p.TotalBytes);
                _copyRate = p.BytesPerSecond;
                _copyLeft = p.Remaining;
                UpdateTotal(batch);
                OnPropertyChanged(nameof(FlowText));
            }
        });
        MountTool? tool = null;
        item.HandledBy = string.Empty;
        var game = string.Empty;
        var titleId = _games.TryGetValue(item, out var known) && known.ContentId is { Length: >= 16 } content ? content[7..16] : string.Empty;
        var result = await Task.Run(async () =>
        {
            // Game đã cài từ gói thì máy không nhận bản thư mục: nói trước khi chép, đừng để chép xong cả trăm GB mới báo.
            if (item.Action == DropAction.CopyAndAdd && titleId.Length > 0
                && (await new ConsoleGames(link).TitlesAsync(ct)).Any(title => title.TitleId == titleId && title.Origin == TitleOrigin.Package))
            {
                throw new HelperException("game_installed", titleId);
            }

            var games = new ConsoleGames(link);
            if (item.Action is DropAction.CopyAndAdd or DropAction.UnpackAndAdd && item.CopiedTo.StartsWith(item.TargetFolder.TrimEnd('/') + "/", StringComparison.Ordinal) && await files.StatAsync(item.CopiedTo, ct) != null)
            {
                game = item.CopiedTo;
                tool = await ToolAtAsync(games, game, ct);
                return null;
            }

            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(item.Source));
            var folder = item.TargetFolder;
            switch (item.Action)
            {
                case DropAction.CopyAndAdd:
                    game = await FreeNameAsync(files, folder, name, ct);
                    // Trùng tên thì ảnh đĩa vào một thư mục riêng, giữ nguyên tên tệp để máy nhận ra.
                    if (!Directory.Exists(item.Source) && !game.EndsWith("/" + name, StringComparison.Ordinal))
                    {
                        folder = await FreeNameAsync(files, item.TargetFolder, Path.GetFileNameWithoutExtension(name), ct);
                        game = Files.FilePaths.Combine(folder, name);
                    }

                    break;
                case DropAction.UnpackAndAdd:
                    // Tệp nén đã có sẵn thư mục gốc cùng tên thì bộ giải nén không lồng thêm một lớp.
                    var top = item.Archive!.Archive!.SingleTopFolder;
                    folder = await FreeNameAsync(files, item.TargetFolder, item.Archive.SuggestedFolderName, ct);
                    game = top == null || folder.EndsWith("/" + top, StringComparison.OrdinalIgnoreCase) ? folder : Files.FilePaths.Combine(folder, top);
                    break;
            }

            if (game.Length > 0)
            {
                tool = await ToolAtAsync(games, game, ct);
            }

            foreach (var needed in new[] { item.TargetFolder, folder }.Distinct())
            {
                if (await files.StatAsync(needed, ct) == null)
                {
                    await files.CreateFolderAsync(needed, ct);
                }
            }

            var password = item.Password.Length > 0 ? item.Password : null;
            switch (item.Action)
            {
                case DropAction.CopyAndAdd:
                    return Directory.Exists(item.Source)
                        ? await files.UploadDirectoryContentsAsync(item.Source, game, ConflictChoice.Replace, progress, ct)
                        : await files.UploadAsync([item.Source], folder, ConflictChoice.KeepBoth, progress, ct);
                case DropAction.UnpackAndAdd:
                    return await IntakeExecutor.UnpackArchiveAsync(files, item.Archive!, folder, ConflictChoice.Replace, new ArchiveUnpackOptions(password, WrapLooseFiles: false), progress, ct);
                case DropAction.Unpack:
                    return await IntakeExecutor.UnpackArchiveAsync(files, item.Archive!, item.TargetFolder, ConflictChoice.KeepBoth, new ArchiveUnpackOptions(password), progress, ct);
                default:
                    return item.Archive is { } archive
                        ? await IntakeExecutor.CopyToConsoleAsync(files, archive, item.TargetFolder, ConflictChoice.KeepBoth, progress, ct)
                        : await files.UploadAsync([item.Source], item.TargetFolder, ConflictChoice.KeepBoth, progress, ct);
            }
        }, ct);
        if (result is { Failed.Count: > 0 })
        {
            throw new IOException(result.Failed[0].Reason);
        }

        if (game.Length > 0)
        {
            item.CopiedTo = game;
            if (tool is { IsRunning: true })
            {
                item.HandledBy = tool.Name;
            }
            else
            {
                item.ReportStep(Loc.T("InstallPage.Stage.Adding"), 100);
                await Task.Run(() => new ConsoleGames(link).AddAsync(game, ct), ct);
            }

            item.CopiedTo = string.Empty;
        }
    }

    /// <summary>
    /// Công cụ gắn khác (ShadowMount+, Kraken Mount…) đang chạy thì chính nó đưa game lên màn hình chính, và chỉ với game nằm trong thư mục nó theo dõi. Hỏi trước khi
    /// chép: không hợp thì từ chối ngay, đừng để chép xong cả trăm GB mới báo.
    /// </summary>
    private static async Task<MountTool?> ToolAtAsync(ConsoleGames games, string path, CancellationToken ct)
    {
        var tool = await games.ToolAtAsync(path, ct);
        return tool is { IsRunning: true, WatchesThis: false } ? throw new HelperException("game_tool", tool.Name) : tool;
    }

    /// <summary>Đường dẫn chưa ai dùng: "tên", rồi "tên (2)", "tên (3)"…</summary>
    private static async Task<string> FreeNameAsync(ConsoleFiles files, string folder, string name, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            var path = Files.FilePaths.Combine(folder, i == 1 ? name : $"{name} ({i})");
            if (await files.StatAsync(path, ct) == null)
            {
                return path;
            }
        }
    }

    /// <summary>Cài lần lượt các gói trong một tệp nén; gói nén chặt được giải nén tạm từng gói một rồi xoá ngay.</summary>
    private async Task InstallInsideAsync(ConsoleLink link, InstallItem item, IProgress<InstallProgress> progress, List<InstallItem> batch, CancellationToken ct)
    {
        var inside = new Progress<ArchiveInstallProgress>(p =>
        {
            if (item.State != InstallState.Installing)
            {
                return;
            }

            if (p.Install is { } install)
            {
                progress.Report(install);
            }
            else if (p.Extract is { } extract)
            {
                item.Progress = null;
                item.ReportStep(Loc.F("InstallPage.Stage.Unpacking", p.PackageIndex + 1, p.PackageCount), null, extract.Bytes, extract.TotalBytes);
                UpdateTotal(batch);
                OnPropertyChanged(nameof(FlowText));
            }
        });
        var options = new ArchiveInstallOptions(item.Password.Length > 0 ? item.Password : null);
        var outcomes = await Task.Run(() => IntakeExecutor.InstallArchiveAsync(link, _installer!, item.Source, options, inside, ct), ct);
        item.Unverified = outcomes.Any(outcome => !outcome.Verified);
    }

    private double _copyRate;
    private TimeSpan? _copyLeft;

    private void UpdateTotal(List<InstallItem> batch)
    {
        var all = batch.Concat(Items.Where(item => item.State == InstallState.Waiting)).Distinct().ToList();
        var total = all.Sum(SizeOf);
        var done = all.Sum(item => item.IsDone ? SizeOf(item) : item.IsInstalling ? (long)(SizeOf(item) * item.Percent / 100) : 0);
        TotalPercent = total > 0 ? Math.Clamp(done * 100.0 / total, 0, 100) : 0;
        TotalText = Loc.F("InstallPage.Total", batch.Count, all.Count);
        OnPropertyChanged(nameof(StageLine));
        OnPropertyChanged(nameof(StageDetail));

        static long SizeOf(InstallItem item) => Math.Max(1, item.Package?.Size ?? item.Size);
    }

    // ───────── Xong ─────────

    private InstallItem? _launchable;

    [ObservableProperty] private string? _noticeAction;

    private void Summarize(List<InstallItem> batch)
    {
        var done = batch.Count(item => item.IsDone);
        var failed = batch.Count(item => item.IsFailed);
        _launchable = batch.LastOrDefault(item => item is { CanLaunch: true, Unverified: false });
        // Mọi mục xong thì nút mở game nằm ngay ở thẻ bên phải, thông báo không lặp lại nó.
        NoticeAction = _launchable != null && failed == 0 && !IsAllDone ? Loc.F("InstallPage.LaunchGame", _launchable.Title) : null;
        OnPropertyChanged(nameof(StageButton));
        if (IsAllDone)
        {
            // Thẻ bên phải vừa báo xong, không cần thêm một dải thông báo đẩy danh sách xuống.
        }
        else if (done > 0 && failed == 0)
        {
            Say(done == 1 ? Loc.F("InstallPage.DoneOne", batch.First(item => item.IsDone).Title) : Loc.F("InstallPage.DoneMany", done), NoticeKind.Success);
        }
        else if (failed > 0)
        {
            Say(Loc.F("InstallPage.DoneWithErrors", done, failed), NoticeKind.Warning);
        }
    }

    [RelayCommand]
    private Task LaunchLatestAsync() => LaunchAsync(_launchable);

    [RelayCommand]
    private async Task LaunchAsync(InstallItem? item)
    {
        if (item == null)
        {
            return;
        }

        var kept = false;
        if (await RunAsync(string.Empty, async (link, ct) =>
        {
            // Đang có game khác chạy thì nó sẽ bị đóng: hỏi trước, như ở trang Game.
            var info = await Task.Run(() => link.Client.InfoAsync(ct), ct);
            if (info.IsGameRunning && info.RunningTitleId != item.Package!.TitleId)
            {
                if (!await Dialogs.ConfirmAsync(Loc.F("GamesPage.Switch.Title", info.RunningName, item.Title), Loc.T("Console.CloseGame.Text"), Loc.T("GamesPage.Switch.Yes"), Loc.T("Common.Cancel"), destructive: true))
                {
                    kept = true;
                    return;
                }

                await Task.Run(() => link.Client.CloseGameAsync(ct), ct);
            }

            await Task.Run(() => link.Client.LaunchAsync(item.Package!.TitleId, ct), ct);
        }))
        {
            if (kept)
            {
                return;
            }

            NoticeAction = null;
            Say(Loc.F("InstallPage.Launched", item.Title), NoticeKind.Success);
        }
        else
        {
            NoticeAction = null;
        }
    }

    protected override void RefreshTexts()
    {
        foreach (var item in Items)
        {
            item.RefreshTexts();
        }

        RaiseList();
    }

    /// <summary>Cửa sổ thật sự đóng: dừng máy chủ gửi gói. Một PkgInstaller sống suốt phiên làm việc vì PS5 còn có thể xin lại vài đoạn sau khi cài xong.</summary>
    public async Task ShutdownAsync()
    {
        StopNow();
        for (var i = 0; i < 70 && IsInstalling; i++)
        {
            // Lượt cài nằm trên chính PS5 phải nhận được lệnh dừng trước khi ứng dụng tắt, không thì nó vẫn cài tiếp dù người dùng đã chọn dừng.
            await Task.Delay(50);
        }

        if (_installer is { } installer)
        {
            _installer = null;
            await installer.DisposeAsync();
        }
    }
}
