using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một phần đã cài của game (game gốc, update, từng DLC) và cách gỡ nó.</summary>
public sealed record GamePart(InstalledPart Part, string Name, string Detail, string? Label)
{
    /// <summary>Update và DLC gỡ riêng được; gỡ bản gốc là gỡ cả game, có hàng riêng ở dưới.</summary>
    public bool CanRemove => Part != InstalledPart.App;
}

/// <summary>Hộp hỏi gỡ game: nó là FPKG, bản gốc hay thư mục, gỡ thì mất gì, và có xoá luôn nguồn không.</summary>
/// <param name="otherName">Tên game đang dùng chung nguồn, hoặc thư mục của game nằm bên trong nó.</param>
public sealed partial class RemoveQuestion(GameRow game, GameSource source, string otherName) : ObservableObject
{
    public GameRow Game { get; } = game;

    public string Title => Loc.F("GamesPage.Remove.Title", Game.Name);

    private bool IsWeb => Game.Title.Origin == TitleOrigin.WebPage;

    /// <summary>Phần giữa của khoá chữ; null khi không biết nguồn (ổ đang rút ra).</summary>
    private string? KindKey => source.Kind switch
    {
        ConsoleGameSource.Folder => "Folder",
        ConsoleGameSource.DiskImage => "Image",
        _ => IsWeb ? "Web" : source.Origin == TitleOrigin.Package ? source.Made == PackageMake.Unknown ? "Package" : source.Made.ToString() : null,
    };

    public bool HasKind => KindKey is not (null or "Web");

    public string Kind => HasKind ? Loc.T("Uninstall.Kind." + KindKey) : string.Empty;

    public string Size => source.Kind != null ? source.Bytes > 0 ? Formatters.Size(source.Bytes) : string.Empty : Game.Size > 0 ? Formatters.Size(Game.Size) : string.Empty;

    public string KindText => KindKey is { } key ? Loc.T("Uninstall." + key + "Text") : Loc.T("GamesPage.Origin.Unavailable");

    public string Path => source.Kind != null ? source.Path : string.Empty;

    public bool HasPath => Path.Length > 0;

    /// <summary>Điều đáng dừng lại đọc: bản gốc không tải lại được, hoặc công cụ gắn đang giữ game.</summary>
    public IReadOnlyList<string> Warnings
    {
        get
        {
            var lines = new List<string>();
            if (KindKey == "Retail" && Game.IsGame)
            {
                lines.Add(Loc.T("Uninstall.RetailWarn"));
            }

            if (source.IsHeld)
            {
                lines.Add(source.Tool.Length > 0 ? Loc.F("Uninstall.Holds", source.Tool) : Loc.T("Uninstall.ToolAny"));
            }

            return lines;
        }
    }

    public IReadOnlyList<string> Notes
    {
        get
        {
            var lines = new List<string>();
            if (source is { Origin: TitleOrigin.OtherTool, IsHeld: false })
            {
                lines.Add(source.Tool.Length > 0 ? Loc.F("Uninstall.Tool", source.Tool) : Loc.T("Uninstall.ToolAny"));
            }

            if (source.Kind != null && !source.CanDelete)
            {
                lines.Add(Loc.F("Uninstall.Blocked." + source.Lock, otherName));
            }

            if (Game.IsGame)
            {
                lines.Add(Loc.T(Game.Status?.Patch != null || Game.Addons.Count > 0 ? "GamesPage.Remove.AllText" : "GamesPage.Remove.Text"));
            }

            return lines;
        }
    }

    public bool HasWarnings => Warnings.Count > 0;

    public bool HasNotes => Notes.Count > 0;

    public bool CanDelete => source.CanDelete;

    public string DeleteText => Loc.T(source.Kind == ConsoleGameSource.DiskImage ? "Uninstall.Image" : "Uninstall.Folder");

    public string Frees => Loc.F(source.IsPartial ? "Uninstall.FreesMore" : "Uninstall.Frees", Formatters.Size(source.Bytes));

    /// <summary>Xoá luôn thư mục hay tệp ảnh gốc. Không bao giờ bật sẵn.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemove), nameof(ButtonText), nameof(ShowsKeeps))]
    private bool _deletesSource;

    /// <summary>Công cụ gắn đang giữ game thì chỉ gỡ được khi xoá luôn nguồn.</summary>
    public bool CanRemove => !source.IsHeld || DeletesSource;

    public bool ShowsKeeps => CanDelete && !DeletesSource && !source.IsHeld;

    public string ButtonText => Loc.T(DeletesSource ? "Uninstall.Both" : "GamesPage.Remove");
}

/// <summary>Người dùng đồng ý gỡ; <paramref name="DeletesSource"/>: xoá luôn thư mục hay tệp ảnh gốc.</summary>
public sealed record RemoveAnswer(bool DeletesSource);

/// <summary>
/// Trang Game: kệ các game và ứng dụng đã cài. Chọn một game thì thấy từng phần của nó, mở, dump, gỡ (cả game, chỉ update, từng DLC) hoặc xem tệp bên trong gói. Danh
/// sách game chung với kệ ở trang Tổng quan.
/// </summary>
public sealed partial class GamesViewModel : Ps5PageViewModel
{
    private List<GameRow> _games = [], _apps = [];

    public GamesViewModel(ConsoleHub hub, DialogService dialogs, RemotePkgViewModel package, AppSettings settings, ActivityCenter activity)
        : base(hub, dialogs)
    {
        Package = package;
        Dump = new DumpViewModel(hub, dialogs, settings, activity);
    }

    /// <summary>Chép một game ra thành thư mục.</summary>
    public DumpViewModel Dump { get; }

    /// <summary>Kệ đang xem: 0 là game, 1 là ứng dụng.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(FindText), nameof(EmptyText))]
    private int _shelfIndex;

    partial void OnShelfIndexChanged(int value)
    {
        Apply();
        Selected = Rows.FirstOrDefault();
    }

    private List<GameRow> All => ShelfIndex == 1 ? _apps : _games;

    /// <summary>Chỉ máy có ứng dụng ngoài game mới cần thanh chọn kệ.</summary>
    public bool HasApps => _apps.Count > 0;

    /// <summary>Tệp bên trong gói đang mở và việc trích chúng về máy tính.</summary>
    public RemotePkgViewModel Package { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows), nameof(IsEmpty), nameof(EmptyText))]
    private IReadOnlyList<GameRow> _rows = [];

    [ObservableProperty] private string _filter = string.Empty;

    [ObservableProperty] private int _sortIndex;

    public IReadOnlyList<string> SortOptions => [Loc.T("GamesPage.Sort.New"), Loc.T("GamesPage.Sort.Name"), Loc.T("GamesPage.Sort.Size")];

    public bool HasRows => Rows.Count > 0;

    public bool IsEmpty => Rows.Count == 0;

    public string EmptyText => Loc.T(All.Count == 0 ? "GamesPage.Empty" : "GamesPage.NoMatch");

    /// <summary>"12 game, 480 GB".</summary>
    public string Summary => All.Count == 0 ? string.Empty : Words.Join(ShelfIndex == 1 ? Loc.F("Uninstall.AppsCount", All.Count) : Loc.Count("GamesPage.Count", All.Count), Formatters.Size(All.Sum(row => row.Size)));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(Parts), nameof(PlaceText), nameof(CanSeeFiles), nameof(HasParts), nameof(PathText), nameof(HasPath), nameof(CanDump), nameof(CanLaunch), nameof(LaunchText), nameof(RemoveText))]
    private GameRow? _selected;

    public bool HasSelection => Selected != null;

    public string PlaceText => Selected is { } game ? Words.Join(game.TitleId, game.Drive.Length > 0 ? game.Drive : null, game.IsPackage ? null : game.OriginText, game.Installed is { } at ? Loc.F("GamesPage.InstalledOn", Words.Date(at)) : null) : string.Empty;

    public IReadOnlyList<GamePart> Parts
    {
        get
        {
            var parts = new List<GamePart>();
            if (Selected is not { } game)
            {
                return parts;
            }

            if (game.Status?.Base is { } own)
            {
                parts.Add(new GamePart(InstalledPart.App, Loc.T("InstallPage.Tag.Base"), Formatters.Size(own.Size), null));
            }

            if (game.Status?.Patch is { } patch)
            {
                parts.Add(new GamePart(InstalledPart.Patch, Loc.T("InstallPage.Tag.Update"), Words.Join(game.Version, Formatters.Size(patch.Size)), null));
            }

            parts.AddRange(game.Addons.Select(addon => new GamePart(InstalledPart.Addon, GameShelf.AddonName(addon), Formatters.Size(addon.Size), addon.Label)));
            return parts;
        }
    }

    public bool HasParts => Parts.Count > 0;

    /// <summary>Gói, thư mục hoặc ảnh đĩa mà máy đang chạy game từ đó.</summary>
    public string PathText => Selected?.Title.Path ?? string.Empty;

    public bool HasPath => PathText.Length > 0;

    public bool CanLaunch => Selected is { Title.Origin: not TitleOrigin.Unavailable };

    /// <summary>"Chơi" cho game, "Mở" cho ứng dụng.</summary>
    public string LaunchText => Loc.T(Selected is { IsGame: false } ? "Uninstall.Open" : "Common.Launch");

    public string RemoveText => Loc.T(Selected is { IsGame: false } ? "Uninstall.DoApp" : "Uninstall.Do");

    // ───────── Dump ─────────

    /// <summary>Game chạy từ thư mục thì đã là thư mục sẵn: không có gì để chép ra.</summary>
    public bool CanDump => Selected is { IsGame: true, IsPackage: true };

    /// <summary>Mở tấm Dump cho game đang chọn; đang dump dở một game thì tấm nói về lượt đó.</summary>
    [RelayCommand]
    private void OpenDump()
    {
        if (Selected is { } game && CanDump)
        {
            Dump.Prepare(game);
            Dump.ShowSheet?.Invoke();
        }
    }

    // ───────── Gỡ cả game ─────────

    /// <summary>
    /// Hỏi máy game này từ đâu tới rồi mới hỏi người dùng: hộp hỏi nói rõ đó là FPKG, bản gốc hay thư mục, và với thư mục hay ảnh đĩa thì mời xoá luôn nguồn.
    /// </summary>
    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (Selected is not { } game)
        {
            return;
        }

        GameSource? source = null;
        if (!await RunAsync(Loc.T("Console.Gate.Loading"), async (link, ct) => source = await Task.Run(() => new ConsoleGames(link).SourceAsync(game.TitleId, ct), ct)) || source == null)
        {
            return;
        }

        if (source.IsRunning)
        {
            Say(Loc.T("Ps5.Error.running"), NoticeKind.Warning);
            return;
        }

        if (await Views.RemoveDialog.ShowAsync(Dialogs.Owner, new RemoveQuestion(game, source, _games.Concat(_apps).FirstOrDefault(row => row.TitleId == source.Other)?.Name ?? source.Other)) is not { } answer)
        {
            return;
        }

        RemovedTitle? removed = null;
        var progress = new Progress<FileJobProgress>(p => BusyText = Words.Join(Loc.F("Uninstall.Deleting", game.Name), p.TotalFiles > 0 && !p.Scanning ? Formatters.Percent(Math.Clamp(p.Files * 100.0 / p.TotalFiles, 0, 100)) : null));
        if (await RunAsync(Loc.F("GamesPage.Removing", game.Name), async (link, ct) =>
        {
            try
            {
                removed = await Task.Run(() => new ConsoleGames(link).RemoveAsync(game.TitleId, source, answer.DeletesSource, progress, ct), ct);
            }
            finally
            {
                // Gỡ xong mà xoá nguồn hỏng giữa chừng thì game cũng đã rời kệ. Đọc lại không được thì lỗi của việc gỡ vẫn phải là lỗi được nói ra.
                try
                {
                    Take(await GameShelf.LoadAsync(link, ct), GameShelf.LastApps(link));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DebugLog.Write("Games: " + ex.Message);
                }
            }
        }))
        {
            var whole = removed!.Deleted is not { Failed.Count: > 0 };
            Say(Loc.F(removed.IsKept ? "Uninstall.Kept" : removed.Deleted != null ? whole ? "Uninstall.Deleted" : "Uninstall.NotAll" : removed.Gone ? "GamesPage.Removed" : answer.DeletesSource ? "Uninstall.Later" : "GamesPage.StillRemoving", game.Name),
                !whole ? NoticeKind.Warning : removed.Gone ? NoticeKind.Success : NoticeKind.Info);
        }
    }

    partial void OnFilterChanged(string value) => Apply();

    partial void OnSortIndexChanged(int value) => Apply();

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        if (GameShelf.Last(link) is { Count: > 0 } known)
        {
            // Trang Tổng quan vừa đọc rồi: hiện ngay, đọc lại ở nền.
            Take(known, GameShelf.LastApps(link));
            _ = ReadAgainAsync(link, ct);
            _ = Dump.FollowAsync(link);
            return;
        }

        var rows = await GameShelf.LoadAsync(link, ct);
        ct.ThrowIfCancellationRequested();
        Take(rows, GameShelf.LastApps(link));
        _ = Dump.FollowAsync(link);
    }

    private async Task ReadAgainAsync(ConsoleLink link, CancellationToken ct)
    {
        try
        {
            var rows = await GameShelf.LoadAsync(link, ct);
            var apps = GameShelf.LastApps(link);
            if (!ct.IsCancellationRequested && !(rows.SequenceEqual(_games) && apps.SequenceEqual(_apps)))
            {
                Take(rows, apps);
            }
        }
        catch (Exception ex)
        {
            // Danh sách đang hiện vẫn dùng được; máy có mất kết nối thì màn hình kết nối tự báo.
            DebugLog.Write("Games: " + ex.Message);
        }
    }

    private void Take(List<GameRow> games, List<GameRow> apps)
    {
        var keep = Selected?.TitleId ?? _wanted;
        _wanted = null;
        _games = games;
        _apps = apps;
        if (apps.Count == 0)
        {
            ShelfIndex = 0;
        }

        Apply();
        Selected = All.FirstOrDefault(row => row.TitleId == keep) ?? Rows.FirstOrDefault();
        RaiseShelf();
    }

    private void RaiseShelf()
    {
        OnPropertyChanged(nameof(HasApps));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(FindText));
    }

    private string? _wanted;

    /// <summary>Trang Tổng quan mở trang này ở đúng một game.</summary>
    public void Show(string titleId)
    {
        ShowFiles = false;
        ShelfIndex = 0;
        _wanted = titleId;
        Selected = _games.FirstOrDefault(row => row.TitleId == titleId) ?? Selected;
        if (titleId.Length > 0 && Selected?.TitleId == titleId)
        {
            // Đợi trang hiện xong rồi tấm mới trượt lên.
            Avalonia.Threading.DispatcherTimer.RunOnce(() => ShowDetail?.Invoke(), TimeSpan.FromMilliseconds(350));
        }
    }

    private void Apply()
    {
        var found = All.Where(row => row.Matches(Filter.Trim()));
        Rows = (SortIndex switch
        {
            1 => found.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => found.OrderByDescending(row => row.Size),
            _ => found.OrderByDescending(row => row.Installed),
        }).ToList();
    }

    protected override void Clear()
    {
        _games = [];
        _apps = [];
        Rows = [];
        Selected = null;
        ShowFiles = false;
        RaiseShelf();
    }

    [RelayCommand]
    private Task RefreshAsync() => OpenAsync();

    // ───────── Mở và gỡ ─────────

    [RelayCommand]
    private Task LaunchAsync() => Selected is { } game ? LaunchAsync(game) : Task.CompletedTask;

    /// <summary>Mở một game. Đang có game khác chạy thì hỏi trước vì nó sẽ bị đóng.</summary>
    public async Task LaunchAsync(GameRow game)
    {
        var kept = false;
        if (await RunAsync(string.Empty, async (link, ct) =>
        {
            var info = await Task.Run(() => link.Client.InfoAsync(ct), ct);
            if (info.IsGameRunning && info.RunningTitleId != game.TitleId)
            {
                if (!await Dialogs.ConfirmAsync(Loc.F("GamesPage.Switch.Title", info.RunningName, game.Name), Loc.T("Console.CloseGame.Text"), Loc.T("GamesPage.Switch.Yes"), Loc.T("Common.Cancel"), destructive: true))
                {
                    // Người dùng giữ game đang chạy: không phải lỗi, không báo gì.
                    kept = true;
                    return;
                }

                await Task.Run(() => link.Client.CloseGameAsync(ct), ct);
            }

            // Game từ thư mục mất chỗ nối sau khi PS5 khởi động lại: nối lại rồi mới mở.
            await Task.Run(() => game.IsAdded ? new ConsoleGames(link).StartAsync(game.TitleId, ct) : link.Client.LaunchAsync(game.TitleId, ct), ct);
        }) && !kept)
        {
            Say(Loc.F("InstallPage.Launched", game.Name), NoticeKind.Success);
        }
    }

    /// <summary>Gỡ riêng bản update hoặc một DLC; game gốc thì đi qua <see cref="RemoveAsync"/>.</summary>
    [RelayCommand]
    private async Task UninstallAsync(GamePart? part)
    {
        if (Selected is not { } game || part == null)
        {
            return;
        }

        var what = Loc.F("GamesPage.PartOf", part.Name, game.Name);
        if (!await Dialogs.ConfirmAsync(Loc.F("GamesPage.Remove.Title", what), Loc.T("GamesPage.Remove.Text"), Loc.T("GamesPage.Remove"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        var gone = false;
        if (await RunAsync(Loc.F("GamesPage.Removing", what), async (link, ct) =>
        {
            gone = await Task.Run(() => link.Client.UninstallAsync(part.Part, game.TitleId, part.Label, ct), ct);
            Take(await GameShelf.LoadAsync(link, ct), GameShelf.LastApps(link));
        }))
        {
            Say(Loc.F(gone ? "GamesPage.Removed" : "GamesPage.StillRemoving", what), gone ? NoticeKind.Success : NoticeKind.Info);
        }
    }

    // ───────── Tệp trong gói ─────────

    /// <summary>Đang xem tệp bên trong gói của game đã chọn.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowShelf))]
    private bool _showFiles;

    public bool ShowShelf => !ShowFiles;

    /// <summary>Chỉ gói PS5 đọc thẳng được trên máy.</summary>
    public bool CanSeeFiles => Selected is { IsPs4: false, Status.Base: not null };

    [RelayCommand]
    private async Task SeeFilesAsync()
    {
        if (Selected is not { Status.Base: { } own } game || Hub.Current?.Link is not { } link)
        {
            return;
        }

        ShowFiles = true;
        Package.Cover = game.Cover;
        await Package.OpenAsync(link.Ftp, new RemoteGame
        {
            TitleId = game.TitleId,
            Folder = FilePathsOf(own.Path),
            PkgPath = own.Path,
            PkgSize = own.Size,
            Location = game.Drive,
            Title = game.Name,
            Version = game.Version,
            ContentId = own.ContentId,
        });
    }

    /// <summary>Trang mở tấm chi tiết của game đang chọn (khi được gọi từ màn hình chính).</summary>
    public Action? ShowDetail { get; set; }

    public string FindText => ShelfIndex == 1 ? Loc.T("Uninstall.FindApp") : _games.Count == 0 ? Loc.T("GamesPage.Find") : Loc.Count("GamesPage.FindIn", _games.Count);

    private static string FilePathsOf(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    [RelayCommand]
    private void LeaveFiles()
    {
        if (!Package.IsBusy)
        {
            Package.Close();
        }

        ShowFiles = false;
    }

    protected override void RefreshTexts()
    {
        OnPropertyChanged(nameof(SortOptions));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(FindText));
        OnPropertyChanged(nameof(Parts));
        OnPropertyChanged(nameof(PlaceText));
        OnPropertyChanged(nameof(LaunchText));
        OnPropertyChanged(nameof(RemoveText));
        Dump.RefreshTexts();
    }
}
