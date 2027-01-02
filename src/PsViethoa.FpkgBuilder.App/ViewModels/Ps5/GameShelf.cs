using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một game đã cài trên PS5: tên, bìa, có những phần nào và nằm ở ổ nào.</summary>
public sealed partial class GameRow : ObservableObject
{
    private readonly ConsoleLink _link;
    private Task<Bitmap?>? _loading;
    private readonly ConsoleVolume? _volume;
    private Bitmap? _cover;

    public GameRow(ConsoleLink link, InstalledTitle title, TitleStatus? status, DateTime? installed, IReadOnlyList<InstalledAddon> addons, ConsoleVolume? volume)
    {
        _link = link;
        Title = title;
        Status = status;
        Installed = installed?.ToLocalTime();
        Addons = addons;
        _volume = volume;
    }

    /// <summary>Máy ghi nhận game này thế nào và nó từ đâu tới: gói, thư mục, ảnh đĩa hay công cụ khác.</summary>
    public InstalledTitle Title { get; }

    /// <summary>Các gói đã cài; null với game không cài từ gói.</summary>
    public TitleStatus? Status { get; }

    public string TitleId => Title.TitleId;

    public string Name => Status?.Name is { Length: > 0 } name ? name : Title.DisplayName;

    public string Version => Status?.Version is { Length: > 0 } version ? version : Title.Version;

    public bool IsPackage => Title.Origin == TitleOrigin.Package;

    /// <summary>Do ứng dụng này đưa ra màn hình chính từ thư mục hoặc ảnh đĩa: gỡ và nối lại được.</summary>
    public bool IsAdded => Title.Origin is TitleOrigin.Folder or TitleOrigin.DiskImage;

    public string OriginText => Loc.T("GamesPage.Origin." + Title.Origin);

    /// <summary>Game, hay một ứng dụng: homebrew, ứng dụng xem phim, biểu tượng chỉ mở một trang web.</summary>
    public bool IsGame => Title.IsGame;

    private bool IsWeb => Title.Origin == TitleOrigin.WebPage;

    /// <summary>"FPKG", "Chính hãng", "Thư mục"…: game này từ đâu tới, nói bằng một hai chữ.</summary>
    public string KindText => Title.Origin switch
    {
        TitleOrigin.Package => Loc.T("Uninstall.Kind." + (Title.Made == PackageMake.Unknown ? "Package" : Title.Made.ToString())),
        TitleOrigin.DiskImage => Loc.T("Uninstall.Kind.Image"),
        TitleOrigin.Folder or TitleOrigin.OtherTool => Loc.T("Uninstall.Kind.Folder"),
        TitleOrigin.WebPage => Loc.T("Uninstall.WebText"),
        _ => OriginText,
    };

    public bool IsPs4 => TitleId.StartsWith("CUSA", StringComparison.Ordinal);

    public DateTime? Installed { get; }

    public IReadOnlyList<InstalledAddon> Addons { get; }

    /// <summary>Tên ổ đang chứa game gốc.</summary>
    public string Drive => _volume is { } volume ? VolumeRow.NameOf(volume) : string.Empty;

    public long Size => (Status?.Base?.Size ?? 0) + (Status?.Patch?.Size ?? 0) + Addons.Sum(addon => addon.Size);

    /// <summary>"01.002.000, 58 GB"; game không cài từ gói thì một hai chữ nói nó từ đâu tới: "01.015.000, chưa gắn". Câu đầy đủ nằm ở <see cref="MetaTip"/> và trong tấm chi tiết.</summary>
    public string Meta => Words.Join(Version.Length > 0 ? Version : null, IsPackage ? Formatters.Size(Size) : IsWeb ? Loc.T("Uninstall.Web") : Loc.T("GamesPage.Short." + Title.Origin));

    public string MetaTip => Words.Join(Version.Length > 0 ? Version : null, IsPackage ? Formatters.Size(Size) : IsWeb ? Loc.T("Uninstall.WebText") : OriginText);

    // ───────── Bìa ─────────

    /// <summary>Bìa của các game đã trôi khỏi kệ còn được giữ lại chừng này cái (mỗi cái gần 1 MB) để cuộn lui không phải đọc lại.</summary>
    private const int Spare = 48;

    private static readonly LinkedList<GameRow> Passed = [];

    private int _viewers;
    private bool _keeps;

    /// <summary>Bìa cho chỗ hiện lâu dài (kệ ở trang Tổng quan, tấm chi tiết): đã dùng thì giữ tới khi bỏ hàng.</summary>
    public Bitmap? Cover
    {
        get
        {
            _keeps = true;
            _ = CoverAsync();
            return _cover;
        }
    }

    /// <summary>Bìa cho kệ dài của trang Game: chỉ tải và chỉ giữ trong lúc ô đang có mặt (<see cref="Hold"/> tới <see cref="Release"/>).</summary>
    public Bitmap? ShelfCover => _cover;

    public void Hold()
    {
        _viewers++;
        Passed.Remove(this);
        if (Passed.Last is { Value._link: var before } && before != _link)
        {
            // Đã sang kệ của máy khác: bìa của máy cũ không ai cuộn lui về nữa.
            foreach (var old in Passed.Where(row => row._link != _link).ToList())
            {
                Passed.Remove(old);
                old.Forget();
            }
        }

        _ = CoverAsync();
    }

    public void Release()
    {
        if (--_viewers > 0 || _keeps)
        {
            return;
        }

        SetAside();
    }

    /// <summary>Không ai nhìn nữa: giữ thêm một lúc, cũ nhất thì bỏ trước.</summary>
    private void SetAside()
    {
        Passed.Remove(this);
        Passed.AddLast(this);
        while (Passed.Count > Spare)
        {
            var oldest = Passed.First!.Value;
            Passed.RemoveFirst();
            oldest.Forget();
        }
    }

    private void Forget()
    {
        if (_cover is { } cover && !_keeps && _viewers == 0)
        {
            _cover = null;
            _loading = null;
            OnPropertyChanged(nameof(ShelfCover));
            // Bộ nhớ của ảnh nằm ngoài tầm nhìn của bộ dọn rác nên trả sớm, nhưng để luồng dựng hình vẽ xong khung cuối đã.
            DispatcherTimer.RunOnce(cover.Dispose, TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Bìa cho chỗ dùng ngoài kệ (ba hộp xoè của trang Cài game): giữ tới khi bỏ hàng, kệ không được thu hồi.</summary>
    public Task<Bitmap?> KeepCoverAsync()
    {
        _keeps = true;
        return CoverAsync();
    }

    private Task<Bitmap?> CoverAsync() => _loading ??= LoadAsync();

    private async Task<Bitmap?> LoadAsync()
    {
        // Nhường luồng một nhịp để _loading kịp nhận giá trị trước khi phần dưới có thể xoá nó.
        await Task.Yield();
        try
        {
            if (await RemoteImages.GetAsync(_link, $"/user/appmeta/{TitleId}/icon0.png", Installed?.ToUniversalTime(), 480, () => _keeps || _viewers > 0) is { } picture)
            {
                _cover = await Task.Run(() => Controls.Ios.CoverTrim.Trim(picture));
                if (!ReferenceEquals(_cover, picture))
                {
                    picture.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Cover: " + ex.Message);
        }

        if (_cover == null)
        {
            // Đã trôi mất nên bị bỏ qua, hoặc máy vừa không trả lời: lần sau thấy lại thì tải lại.
            _loading = null;
            return null;
        }

        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(ShelfCover));
        if (_viewers == 0 && !_keeps)
        {
            // Tải xong thì ô đã trôi khỏi kệ: vẫn phải nằm trong danh sách chờ bỏ, không thì không bao giờ được trả.
            SetAside();
        }

        return _cover;
    }

    /// <summary>Đọc lại mà không có gì đổi thì giữ nguyên hàng cũ, khỏi tải lại bìa.</summary>
    internal bool IsSame(GameRow other) => _link == other._link && Title == other.Title && Name == other.Name && Version == other.Version && Size == other.Size && Drive == other.Drive && Installed == other.Installed && Addons.SequenceEqual(other.Addons);

    /// <summary>Tên của hàng cho trình đọc màn hình.</summary>
    public override string ToString() => Words.Join(Name, Meta);

    public bool Matches(string text) => text.Length == 0 || Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) || TitleId.Contains(text, StringComparison.OrdinalIgnoreCase);
}

/// <param name="Label">16 ký tự cuối của Content ID, cũng là tên thư mục của DLC trên máy.</param>
public sealed record InstalledAddon(string Label, long Size);

/// <summary>Đọc các game máy đang có: danh sách của helper, ngày cài theo thư mục user/app của mọi ổ, rồi từng gói một. Dùng chung cho kệ ở trang Tổng quan và trang Game.</summary>
public static partial class GameShelf
{
    private const int Parallel = 4;

    [GeneratedRegex("^(PPSA|CUSA)[0-9]{5}$")]
    private static partial Regex TitleId();

    /// <summary>Ô của chính trang PSVIETHOA HELPER: có công tắc riêng ở trang Payload, không gỡ ở đây.</summary>
    private const string OwnTile = "PSVH00001";

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ConsoleLink, List<GameRow>> Known = [], KnownApps = [];

    /// <summary>Các game của lần đọc gần nhất với máy này: trang mở sau hiện ngay danh sách đó rồi mới đọc lại.</summary>
    public static List<GameRow>? Last(ConsoleLink link) => Known.TryGetValue(link, out var rows) ? rows : null;

    /// <summary>Các ứng dụng (không phải game) của lần đọc gần nhất.</summary>
    public static List<GameRow> LastApps(ConsoleLink link) => KnownApps.TryGetValue(link, out var rows) ? rows : [];

    /// <summary>Đọc lại từ máy. Trả về các game; ứng dụng nằm ở <see cref="LastApps"/>.</summary>
    public static async Task<List<GameRow>> LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var rows = await ReadAsync(link, ct);
        List<GameRow> before = [.. Last(link) ?? [], .. LastApps(link)];
        rows = rows.ConvertAll(row => before.Find(old => old.TitleId == row.TitleId && old.IsSame(row)) ?? row);
        var games = rows.FindAll(row => row.IsGame);
        KnownApps.AddOrUpdate(link, rows.FindAll(row => !row.IsGame));
        Known.AddOrUpdate(link, games);
        return games;
    }

    private static Task<List<GameRow>> ReadAsync(ConsoleLink link, CancellationToken ct) => Task.Run(async () =>
    {
        var files = new ConsoleFiles(link);
        var volumes = await link.Client.VolumesAsync(ct);
        var found = new List<(string TitleId, DateTime? At, ConsoleVolume Volume)>();
        foreach (var volume in volumes)
        {
            var root = volume.Kind == VolumeKind.Internal ? "/user/app" : volume.Path.TrimEnd('/') + "/user/app";
            found.AddRange((await ListAsync(files, root, ct)).Where(entry => entry.IsFolder).Select(entry => (entry.Name, entry.ModifiedUtc, volume)));
        }

        using var gate = new SemaphoreSlim(Parallel);
        var titles = await new ConsoleGames(link).TitlesAsync(ct);
        var rows = await Task.WhenAll(titles.Where(title => title.TitleId != OwnTile && (title.Name.Length > 0 || title.Path.Length > 0)).Select(title => title with { IsGame = title.IsGame && TitleId().IsMatch(title.TitleId) }).Select(async title =>
        {
            var game = found.FirstOrDefault(entry => entry.TitleId == title.TitleId);
            if (title.Origin != TitleOrigin.Package)
            {
                return new GameRow(link, title, null, game.At, [], null);
            }

            await gate.WaitAsync(ct);
            try
            {
                var status = await link.Client.TitleAsync(title.TitleId, null, ct);
                var addons = new List<InstalledAddon>();
                foreach (var folder in (await ListAsync(files, "/user/addcont/" + title.TitleId, ct)).Where(entry => entry.IsFolder))
                {
                    var size = (await ListAsync(files, folder.Path, ct)).Sum(entry => entry.Size);
                    addons.Add(new InstalledAddon(folder.Name, size));
                }

                return new GameRow(link, title, status, game.At, addons, game.Volume);
            }
            finally
            {
                gate.Release();
            }
        }));
        return rows.OrderByDescending(row => row.Installed).ToList();
    }, ct);

    /// <summary>Thư mục không có thì coi như trống: ổ chưa cài game nào, game không có DLC.</summary>
    private static async Task<IReadOnlyList<Core.Ps5.ConsoleEntry>> ListAsync(ConsoleFiles files, string folder, CancellationToken ct)
    {
        try
        {
            return await files.StatAsync(folder, ct) == null ? [] : await files.ListAsync(folder, ct);
        }
        catch (HelperException)
        {
            return [];
        }
    }

    public static string AddonName(InstalledAddon addon) => Loc.F("GamesPage.Addon", addon.Label);
}
