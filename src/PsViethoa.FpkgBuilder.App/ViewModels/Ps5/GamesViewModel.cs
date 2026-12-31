using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một phần đã cài của game (game gốc, update, từng DLC) và cách gỡ nó.</summary>
public sealed record GamePart(InstalledPart Part, string Name, string Detail, string? Label);

/// <summary>
/// Trang Game: kệ các game đã cài. Chọn một game thì thấy từng phần của nó, mở, gỡ (cả game, chỉ update, từng DLC) hoặc xem tệp bên trong gói. Danh sách game chung
/// với kệ ở trang Tổng quan.
/// </summary>
public sealed partial class GamesViewModel : Ps5PageViewModel
{
    private List<GameRow> _all = [];

    public GamesViewModel(ConsoleHub hub, DialogService dialogs, RemotePkgViewModel package)
        : base(hub, dialogs) => Package = package;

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

    public string EmptyText => Loc.T(_all.Count == 0 ? "GamesPage.Empty" : "GamesPage.NoMatch");

    /// <summary>"12 game, 480 GB".</summary>
    public string Summary => _all.Count == 0 ? string.Empty : Words.Join(Loc.Count("GamesPage.Count", _all.Count), Formatters.Size(_all.Sum(row => row.Size)));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(Parts), nameof(PlaceText), nameof(CanSeeFiles), nameof(HasParts), nameof(IsAdded), nameof(PathText))]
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

    /// <summary>Game do ứng dụng này đưa ra từ thư mục hoặc ảnh đĩa.</summary>
    public bool IsAdded => Selected is { IsAdded: true };

    /// <summary>Thư mục hoặc ảnh đĩa mà máy đang chạy game từ đó.</summary>
    public string PathText => Selected is { IsPackage: false, Title.Path: { Length: > 0 } path } ? path : string.Empty;

    /// <summary>Đưa khỏi màn hình chính, thư mục game trên máy giữ nguyên.</summary>
    [RelayCommand]
    private Task TakeOffAsync() => TakeOffAsync(delete: false);

    /// <summary>Đưa khỏi màn hình chính và xoá luôn thư mục hoặc ảnh đĩa.</summary>
    [RelayCommand]
    private Task DeleteGameAsync() => TakeOffAsync(delete: true);

    private async Task TakeOffAsync(bool delete)
    {
        if (Selected is not { IsAdded: true } game
            || !await Dialogs.ConfirmAsync(Loc.F(delete ? "GamesPage.Delete.Title" : "GamesPage.TakeOff.Title", game.Name), Loc.F(delete ? "GamesPage.Delete.Text" : "GamesPage.TakeOff.Text", game.Title.Path),
                Loc.T(delete ? "Common.Delete" : "GamesPage.TakeOff"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        if (await RunAsync(Loc.F("GamesPage.Removing", game.Name), async (link, ct) =>
        {
            var games = new ConsoleGames(link);
            await Task.Run(async () =>
            {
                if (delete && (await games.ListAsync(ct)).FirstOrDefault(item => item.TitleId == game.TitleId) is { } added)
                {
                    await games.RemoveAndDeleteAsync(added, null, ct);
                }
                else
                {
                    await games.RemoveAsync(game.TitleId, ct);
                }
            }, ct);
            Take(await GameShelf.LoadAsync(link, ct));
        }))
        {
            Say(Loc.F("GamesPage.Removed", game.Name), NoticeKind.Success);
        }
    }

    partial void OnFilterChanged(string value) => Apply();

    partial void OnSortIndexChanged(int value) => Apply();

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        if (GameShelf.Last(link) is { Count: > 0 } known)
        {
            // Trang Tổng quan vừa đọc rồi: hiện ngay, đọc lại ở nền.
            Take(known);
            _ = ReadAgainAsync(link, ct);
            return;
        }

        var rows = await GameShelf.LoadAsync(link, ct);
        ct.ThrowIfCancellationRequested();
        Take(rows);
    }

    private async Task ReadAgainAsync(ConsoleLink link, CancellationToken ct)
    {
        try
        {
            var rows = await GameShelf.LoadAsync(link, ct);
            if (!ct.IsCancellationRequested && !rows.SequenceEqual(_all))
            {
                Take(rows);
            }
        }
        catch (Exception ex)
        {
            // Danh sách đang hiện vẫn dùng được; máy có mất kết nối thì màn hình kết nối tự báo.
            DebugLog.Write("Games: " + ex.Message);
        }
    }

    private void Take(List<GameRow> rows)
    {
        var keep = Selected?.TitleId ?? _wanted;
        _wanted = null;
        _all = rows;
        Apply();
        Selected = _all.FirstOrDefault(row => row.TitleId == keep) ?? Rows.FirstOrDefault();
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(FindText));
    }

    private string? _wanted;

    /// <summary>Trang Tổng quan mở trang này ở đúng một game.</summary>
    public void Show(string titleId)
    {
        ShowFiles = false;
        _wanted = titleId;
        Selected = _all.FirstOrDefault(row => row.TitleId == titleId) ?? Selected;
        if (titleId.Length > 0 && Selected?.TitleId == titleId)
        {
            // Đợi trang hiện xong rồi tấm mới trượt lên.
            Avalonia.Threading.DispatcherTimer.RunOnce(() => ShowDetail?.Invoke(), TimeSpan.FromMilliseconds(350));
        }
    }

    private void Apply()
    {
        var found = _all.Where(row => row.Matches(Filter.Trim()));
        Rows = (SortIndex switch
        {
            1 => found.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => found.OrderByDescending(row => row.Size),
            _ => found.OrderByDescending(row => row.Installed),
        }).ToList();
    }

    protected override void Clear()
    {
        _all = [];
        Rows = [];
        Selected = null;
        ShowFiles = false;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(FindText));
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

    [RelayCommand]
    private async Task UninstallAsync(GamePart? part)
    {
        if (Selected is not { } game || part == null)
        {
            return;
        }

        var what = part.Part == InstalledPart.App ? game.Name : Loc.F("GamesPage.PartOf", part.Name, game.Name);
        var text = part.Part == InstalledPart.App && (game.Status?.Patch != null || game.Addons.Count > 0) ? "GamesPage.Remove.AllText" : "GamesPage.Remove.Text";
        if (!await Dialogs.ConfirmAsync(Loc.F("GamesPage.Remove.Title", what), Loc.T(text), Loc.T("GamesPage.Remove"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        var gone = false;
        if (await RunAsync(Loc.F("GamesPage.Removing", what), async (link, ct) =>
        {
            gone = await Task.Run(() => link.Client.UninstallAsync(part.Part, game.TitleId, part.Label, ct), ct);
            Take(await GameShelf.LoadAsync(link, ct));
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

    public string FindText => _all.Count == 0 ? Loc.T("GamesPage.Find") : Loc.Count("GamesPage.FindIn", _all.Count);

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
    }
}
