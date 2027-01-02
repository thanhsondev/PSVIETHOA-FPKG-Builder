using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public enum ConsoleGameSource
{
    /// <summary>Thư mục game (dump) trên một ổ của PS5.</summary>
    Folder,

    /// <summary>Ảnh đĩa .exfat; helper gắn chỉ đọc.</summary>
    DiskImage,
}

public enum ConsoleGameState
{
    /// <summary>Chơi được ngay.</summary>
    Ready,

    /// <summary>Ô game còn trên màn hình chính nhưng thư mục chưa nối lại (PS5 vừa khởi động lại, vừa cắm lại ổ). <see cref="ConsoleGames.ReconnectAsync"/>.</summary>
    NeedsReconnect,

    /// <summary>Không thấy thư mục hay ảnh đĩa: ổ chưa cắm, đã đổi tên hoặc đã xoá.</summary>
    SourceMissing,

    /// <summary>Công cụ gắn khác (ShadowMount+, Kraken Mount…) đang chạy và tự lo game này.</summary>
    OtherTool,
}

public enum GameProblemKind
{
    /// <summary>Không phải thư mục game, và không có thư mục game nào ngay bên trong.</summary>
    NotAGame,

    /// <summary>Game nằm trong một thư mục con: <see cref="GameProblem.Detail"/> là đường dẫn đúng.</summary>
    GameInside,

    /// <summary>Thiếu tệp: <see cref="GameProblem.Detail"/> là tên tệp.</summary>
    MissingFile,

    /// <summary>param.json không đọc được hoặc không có mã game hợp lệ.</summary>
    BadParam,

    /// <summary>Thư mục hệ thống hoặc nơi không được phép dùng.</summary>
    ForbiddenPlace,

    /// <summary>Game PS4: chỉ chạy được từ gói đã cài.</summary>
    Ps4Game,

    /// <summary>Game cần firmware cao hơn firmware của máy. Vẫn thêm được, nhưng thường không mở được.</summary>
    NeedsFirmware,

    /// <summary>applicationDrmType khác "standard": PS5 thường từ chối mở dump như vậy.</summary>
    DrmType,

    /// <summary>
    /// eboot.bin không cho mọi người đọc và chạy (<see cref="GameProblem.Detail"/> là quyền hiện có, "644"): thường gặp khi chép từ macOS hay Linux. Vẫn thêm
    /// được, nhưng game thường không mở. Sửa bằng <see cref="ConsoleFiles.SetPermissionsAsync"/> với 0o777 cho cả thư mục.
    /// </summary>
    Permissions,

    /// <summary>Game này đã cài từ gói.</summary>
    AlreadyInstalled,

    /// <summary>Game này đã được thêm rồi, từ <see cref="GameProblem.Detail"/>.</summary>
    AlreadyAdded,

    /// <summary>Game đang chạy.</summary>
    Running,

    /// <summary>Công cụ gắn khác đang chạy hoặc đang giữ game này: <see cref="GameCheck.Tool"/>.</summary>
    OtherTool,

    /// <summary>Ảnh đĩa bị cụt hoặc hỏng.</summary>
    ImageDamaged,

    /// <summary>Kiểu ảnh đĩa này chỉ ShadowMount+ chạy được (.ffpkg, .ffpfs, .ffpfsc).</summary>
    ImageNeedsShadowMount,

    /// <summary>Ảnh đĩa nằm trên ổ USB: phải chép vào bộ nhớ trong hoặc ổ M.2.</summary>
    ImageOnUsb,

    /// <summary>Game nằm trên ổ USB: rút ổ thì không chơi được. Chỉ là lời nhắc.</summary>
    OnUsb,

    /// <summary>Firmware này không có lệnh cần dùng.</summary>
    Unsupported,

    Other,
}

/// <summary>Một điều cần biết trước khi thêm game. <see cref="Blocks"/>: không thêm được cho tới khi xử lý xong.</summary>
public sealed record GameProblem(GameProblemKind Kind, string Detail, bool Blocks)
{
    /// <summary>Câu đã dịch để hiện cho người dùng.</summary>
    public string Text => Loc.F("ConsoleGame.Problem." + Kind, Detail);
}

/// <summary>Công cụ gắn game khác có trên máy.</summary>
/// <param name="WatchedFolders">Các thư mục nó theo dõi; rỗng khi không đọc được cấu hình của nó.</param>
/// <param name="WatchesThis">Mục đang kiểm tra nằm trong một thư mục nó theo dõi, nên nó sẽ tự đưa game lên màn hình chính.</param>
public sealed record MountTool(string Name, bool IsRunning, IReadOnlyList<string> WatchedFolders, bool WatchesThis);

/// <summary>Kết quả kiểm tra một thư mục hoặc ảnh đĩa trên PS5. Chỉ đọc, không đổi gì trên máy.</summary>
/// <param name="Version">contentVersion của game.</param>
/// <param name="RequiredFirmware">Firmware game đòi ("10.00"), rỗng khi game không ghi.</param>
/// <param name="Tool">null khi máy không có công cụ gắn nào khác.</param>
public sealed record GameCheck(
    string Path,
    ConsoleGameSource Source,
    string TitleId,
    string Name,
    string Version,
    string RequiredFirmware,
    string ConsoleFirmware,
    IReadOnlyList<GameProblem> Problems,
    MountTool? Tool)
{
    public bool CanAdd => TitleId.Length > 0 && !Problems.Any(p => p.Blocks);

    /// <summary>Thư mục game thật khi người dùng chọn thư mục bên ngoài nó; null khi không có.</summary>
    public string? GameInside => Problems.FirstOrDefault(p => p.Kind == GameProblemKind.GameInside)?.Detail;
}

/// <summary>Một game do ứng dụng này đưa lên màn hình chính từ thư mục hoặc ảnh đĩa.</summary>
/// <param name="Path">Thư mục hoặc ảnh đĩa trên PS5.</param>
public sealed record ConsoleGame(string TitleId, string Name, string Version, string Path, ConsoleGameSource Source, ConsoleGameState State)
{
    /// <summary>Tên công cụ đang giữ game khi <see cref="State"/> là <see cref="ConsoleGameState.OtherTool"/>.</summary>
    public string ToolName { get; init; } = string.Empty;

    public bool IsRunning { get; init; }

    public string DisplayName => Name.Length > 0 ? Name : TitleId;

    /// <summary>Ảnh bìa trên PS5, đọc bằng <see cref="ConsoleFiles.ReadHeadAsync"/>.</summary>
    public string IconPath => "/user/appmeta/" + TitleId + "/icon0.png";

    /// <summary>Câu trạng thái đã dịch.</summary>
    public string StateText => Loc.F("ConsoleGame.State." + State, ToolName);
}

public enum TitleOrigin
{
    /// <summary>Cài từ gói.</summary>
    Package,

    /// <summary>Thư mục game do ứng dụng này thêm.</summary>
    Folder,

    /// <summary>Ảnh đĩa do ứng dụng này thêm.</summary>
    DiskImage,

    /// <summary>Do công cụ khác đưa lên (ShadowMount+, Kraken Mount, ps5upload…).</summary>
    OtherTool,

    /// <summary>Máy có ghi nhận nhưng không thấy tệp: thường nằm trên ổ đang rút ra.</summary>
    Unavailable,

    /// <summary>Ô của một công cụ homebrew mở trang web (Payload Manager, trang PSVIETHOA trên PS5…): không phải game.</summary>
    WebPage,
}

/// <summary>Gói đã cài là gói giả (FPKG) hay bản gốc của Sony. Gói PS4 không cho biết.</summary>
public enum PackageMake
{
    Unknown,
    Fake,
    Retail,
}

/// <summary>Một game trong danh sách của máy.</summary>
/// <param name="Path">Tệp app.pkg, thư mục game hoặc ảnh đĩa; rỗng khi không biết.</param>
/// <param name="Size">Cỡ gói gốc và gói cập nhật; 0 với game từ thư mục.</param>
public sealed record InstalledTitle(string TitleId, string Name, string Version, TitleOrigin Origin, string Path, long Size)
{
    public string DisplayName => Name.Length > 0 ? Name : TitleId;

    public PackageMake Made { get; init; }

    /// <summary>false: ứng dụng (homebrew, ứng dụng xem phim, ô chỉ mở một trang web).</summary>
    public bool IsGame { get; init; } = true;

    public string IconPath => "/user/appmeta/" + TitleId + "/icon0.png";
}

/// <summary>Vì sao không xoá được thư mục hay tệp ảnh đĩa gốc của một game; <see cref="GameSource.Other"/> nói thêm.</summary>
public enum SourceLock
{
    /// <summary>Xoá được.</summary>
    None,

    /// <summary>Hiện không thấy ở đó: ổ đang rút ra, hoặc đã bị xoá.</summary>
    Missing,

    /// <summary>Nằm ở chỗ không được phép xoá.</summary>
    Protected,

    /// <summary>Một game khác cũng chạy từ đó: <see cref="GameSource.Other"/> là mã của nó.</summary>
    Shared,

    /// <summary>Bên trong còn một game khác: <see cref="GameSource.Other"/> là thư mục của nó.</summary>
    Inside,
}

/// <summary>Một game từ đâu tới, và xoá luôn nguồn của nó thì mất những gì. Hỏi trước khi gỡ.</summary>
/// <param name="Kind">Thư mục hay ảnh đĩa; null với game cài từ gói.</param>
/// <param name="Bytes">Cỡ của nguồn. <paramref name="IsPartial"/>: thư mục quá nhiều tệp, mới cân được một phần.</param>
/// <param name="Tool">Công cụ đã đưa game lên màn hình chính; rỗng khi không có hoặc không biết tên.</param>
/// <param name="IsHeld">Công cụ ấy đang chạy và sẽ nối lại chừng nào tệp game còn đó: chỉ gỡ được khi xoá luôn nguồn.</param>
public sealed record GameSource(TitleOrigin Origin, PackageMake Made, ConsoleGameSource? Kind, string Path, long Bytes, bool IsPartial, SourceLock Lock, string Other, string Tool, bool IsHeld, bool IsRunning)
{
    public bool CanDelete => Kind != null && Lock == SourceLock.None;
}

/// <param name="Gone">Máy đã gỡ xong; false là nó còn đang gỡ.</param>
/// <param name="Deleted">Kết quả xoá nguồn; null khi không xoá.</param>
public sealed record RemovedTitle(bool Gone, FileJobResult? Deleted)
{
    /// <summary>Nguồn chưa xoá hết được nên game vẫn còn trên màn hình chính: gỡ lúc đó thì công cụ gắn lại đưa nó trở lại.</summary>
    public bool IsKept { get; init; }
}

/// <summary>
/// Chơi thư mục game (dump) đã chép lên PS5 mà không đóng gói: helper đưa nó lên màn hình chính và nối thư mục vào chỗ máy tìm game. Thư mục không bị sửa. Mối
/// nối mất khi PS5 khởi động lại; helper tự nối lại khi chạy, và chỉ nối lại game do chính ứng dụng này thêm. Bị từ chối thì ném
/// <see cref="HelperException"/> với câu đã dịch, và máy trở lại đúng như trước.
/// </summary>
public sealed class ConsoleGames(ConsoleLink link)
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(30);

    // Helper chép sce_sys (có thể từ ổ USB chậm), nối thư mục rồi đợi Sony tối đa 3 phút.
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(6);

    public ConsoleLink Link { get; } = link;

    /// <summary>Có phải ảnh đĩa game không (.exfat, .ffpkg, .ffpfs, .ffpfsc), theo đuôi tệp.</summary>
    public static bool IsDiskImage(string path) =>
        new[] { ".exfat", ".ffpkg", ".ffpfs", ".ffpfsc" }.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Thư mục hay ảnh đĩa này có thêm được không, và vì sao không. Không đổi gì trên máy.</summary>
    public async Task<GameCheck> CheckAsync(string path, CancellationToken ct = default)
    {
        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var r = await Link.Client.SendAsync(Short, ct, "GAME_CHECK", ConsoleFilesProtocol.NormalizeRemotePath(path)).ConfigureAwait(false);
        return new GameCheck(
            r.Text("path"), SourceOf(r), r.Text("id"), r.Text("name"), r.Text("version"), r.Text("required"), r.Text("fw"),
            r.Rows.Select(p => new GameProblem(ProblemOf(p.Text("code")), p.Text("detail"), p.Number("blocks") != 0)).ToList(),
            ToolOf(r));
    }

    /// <summary>
    /// Game sẽ chép tới <paramref name="path"/> (chưa cần có) thì công cụ gắn nào khác lo việc đưa lên màn hình chính; null khi không có. Hỏi trước khi chép: công cụ ấy
    /// đang chạy thì <see cref="AddAsync"/> bị từ chối, còn game nằm trong thư mục nó theo dõi thì nó tự đưa lên.
    /// </summary>
    public async Task<MountTool?> ToolAtAsync(string path, CancellationToken ct = default)
    {
        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        return ToolOf(await Link.Client.SendAsync(Short, ct, "GAME_PLACE", ConsoleFilesProtocol.NormalizeRemotePath(path)).ConfigureAwait(false));
    }

    private static MountTool? ToolOf(HelperReply r) => r.Text("tool") is { Length: > 0 } name
        ? new MountTool(name, r.Number("tool_running") != 0, r.Text("tool_folders").Split('|', StringSplitOptions.RemoveEmptyEntries), r.Number("tool_watches") != 0)
        : null;

    /// <summary>Đưa lên màn hình chính. Hỏng ở bước nào thì mọi bước trước được hoàn tác. Thêm lại đúng thư mục đã thêm thì trả về game đó.</summary>
    public async Task<ConsoleGame> AddAsync(string path, CancellationToken ct = default)
    {
        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        return ParseGame(await Link.Client.SendAsync(Long, ct, "GAME_ADD", ConsoleFilesProtocol.NormalizeRemotePath(path)).ConfigureAwait(false));
    }

    /// <summary>Nối lại thư mục sau khi PS5 khởi động lại hoặc cắm lại ổ. Đang nối tốt thì không làm gì.</summary>
    public async Task<ConsoleGame> ReconnectAsync(string titleId, CancellationToken ct = default)
    {
        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        return ParseGame(await Link.Client.SendAsync(Long, ct, "GAME_CONNECT", titleId).ConfigureAwait(false));
    }

    /// <summary>Mở game, nối lại thư mục trước nếu cần.</summary>
    public async Task StartAsync(string titleId, CancellationToken ct = default)
    {
        await ReconnectAsync(titleId, ct).ConfigureAwait(false);
        await Link.Client.LaunchAsync(titleId, ct).ConfigureAwait(false);
    }

    /// <summary>Bỏ khỏi màn hình chính. Thư mục game và save giữ nguyên.</summary>
    public async Task RemoveAsync(string titleId, CancellationToken ct = default)
    {
        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        await Link.Client.SendAsync(Long, ct, "GAME_REMOVE", titleId).ConfigureAwait(false);
    }

    /// <summary>Bỏ khỏi màn hình chính rồi xoá luôn thư mục hoặc ảnh đĩa trên PS5. Bỏ không được thì không xoá gì.</summary>
    public async Task<FileJobResult> RemoveAndDeleteAsync(ConsoleGame game, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        await RemoveAsync(game.TitleId, ct).ConfigureAwait(false);
        return await new ConsoleFiles(Link).DeleteAsync([game.Path], progress, ct).ConfigureAwait(false);
    }

    /// <summary>Game này từ đâu tới, và xoá luôn nguồn thì mất những gì. Không đổi gì trên máy. Thư mục lớn mất tới 20 giây để cân.</summary>
    public async Task<GameSource> SourceAsync(string titleId, CancellationToken ct = default)
    {
        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var r = await Link.Client.SendAsync(TimeSpan.FromSeconds(60), ct, "GAME_SOURCE", titleId).ConfigureAwait(false);
        return new GameSource(OriginOf(r), MadeOf(r), r.Text("source") is { Length: > 0 } ? SourceOf(r) : null, r.Text("path"), r.Number("bytes"), r.Number("partial") != 0,
            r.Text("blocked") switch
            {
                "" => SourceLock.None,
                "missing" => SourceLock.Missing,
                "shared" => SourceLock.Shared,
                "inside" => SourceLock.Inside,
                _ => SourceLock.Protected,
            },
            r.Text("other"), r.Text("tool"), r.Number("held") != 0, r.Number("running") != 0);
    }

    /// <summary>
    /// Gỡ khỏi PS5, dù game cài từ gói hay chạy từ thư mục. <paramref name="deleteSource"/>: xoá luôn thư mục hay tệp ảnh gốc. Chưa gỡ xong thì không xoá gì, trừ khi một
    /// công cụ gắn đang giữ game (<see cref="GameSource.IsHeld"/>): khi đó tệp phải đi trước, không thì công cụ ấy đưa game trở lại.
    /// </summary>
    public async Task<RemovedTitle> RemoveAsync(string titleId, GameSource source, bool deleteSource, IProgress<FileJobProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.IsRunning)
        {
            throw new HelperException("running", titleId);
        }

        if (source.IsHeld && !deleteSource)
        {
            throw new HelperException("game_tool", source.Tool);
        }

        if (deleteSource && !source.CanDelete)
        {
            throw new HelperException("protected", source.Path);
        }

        await Link.EnsureAsync(ct: ct).ConfigureAwait(false);
        if (!source.IsHeld)
        {
            var gone = await Link.Client.UninstallAsync(InstalledPart.App, titleId, null, ct).ConfigureAwait(false);
            return new RemovedTitle(gone, gone && deleteSource ? await DeleteSourceAsync().ConfigureAwait(false) : null);
        }

        var deleted = await DeleteSourceAsync().ConfigureAwait(false);
        return deleted.Failed.Count > 0
            ? new RemovedTitle(false, deleted) { IsKept = true }
            : new RemovedTitle(await Link.Client.UninstallAsync(InstalledPart.App, titleId, null, ct).ConfigureAwait(false), deleted);

        Task<FileJobResult> DeleteSourceAsync() => new ConsoleFiles(Link).DeleteAsync([source.Path], progress, ct);
    }

    /// <summary>Các game do ứng dụng này thêm, kèm trạng thái.</summary>
    public async Task<IReadOnlyList<ConsoleGame>> ListAsync(CancellationToken ct = default) =>
        (await Link.Client.SendAsync(Short, ct, "GAMES").ConfigureAwait(false)).Rows.Select(ParseGame).ToList();

    /// <summary>Mọi game máy đang có: cài từ gói, từ thư mục, và do công cụ khác đưa lên.</summary>
    public async Task<IReadOnlyList<InstalledTitle>> TitlesAsync(CancellationToken ct = default) =>
        (await Link.Client.SendAsync(Short, ct, "TITLES").ConfigureAwait(false)).Rows.Select(t => new InstalledTitle(
            t.Text("id"), t.Text("name"), t.Text("version"), OriginOf(t), t.Text("path"), t.Number("size"))
        {
            Made = MadeOf(t),
            // Helper cũ chưa nói mục nào là game.
            IsGame = t.Has("game") ? t.Number("game") != 0 : OriginOf(t) != TitleOrigin.WebPage,
        }).ToList();

    private static TitleOrigin OriginOf(HelperReply r) => r.Text("origin") switch
    {
        "folder" => TitleOrigin.Folder,
        "image" => TitleOrigin.DiskImage,
        "tool" => TitleOrigin.OtherTool,
        "none" => TitleOrigin.Unavailable,
        "web" => TitleOrigin.WebPage,
        _ => TitleOrigin.Package,
    };

    private static PackageMake MadeOf(HelperReply r) => r.Text("made") switch
    {
        "fake" => PackageMake.Fake,
        "retail" => PackageMake.Retail,
        _ => PackageMake.Unknown,
    };

    /// <summary>Nơi một game đang chạy từ đó. <paramref name="Path"/> rỗng: cài từ gói hoặc chưa có.</summary>
    /// <param name="Held">Đang nối thật, nên cài gói gốc hay bản cập nhật đè lên sẽ hỏng cả hai. false: chỉ là ô cũ của công cụ khác.</param>
    internal sealed record FolderSource(string Path, bool Held);

    internal static async Task<FolderSource> SourceOfAsync(HelperClient client, string titleId, CancellationToken ct)
    {
        var r = await client.SendAsync(Short, ct, "TITLE", titleId, string.Empty).ConfigureAwait(false);
        return new FolderSource(r.Text("folder"), r.Number("folder_held") != 0);
    }

    private static ConsoleGameSource SourceOf(HelperReply r) => r.Text("source") == "image" ? ConsoleGameSource.DiskImage : ConsoleGameSource.Folder;

    private static ConsoleGame ParseGame(HelperReply r) => new(
        r.Text("id"), r.Text("name"), r.Text("version"), r.Text("path"), SourceOf(r),
        r.Text("state") switch
        {
            "ready" => ConsoleGameState.Ready,
            "missing" => ConsoleGameState.SourceMissing,
            "tool" => ConsoleGameState.OtherTool,
            _ => ConsoleGameState.NeedsReconnect,
        })
    {
        ToolName = r.Text("tool"),
        IsRunning = r.Number("running") != 0,
    };

    private static GameProblemKind ProblemOf(string code) => code switch
    {
        "game_none" => GameProblemKind.NotAGame,
        "game_inside" => GameProblemKind.GameInside,
        "game_file" => GameProblemKind.MissingFile,
        "game_param" => GameProblemKind.BadParam,
        "game_place" => GameProblemKind.ForbiddenPlace,
        "game_ps4" => GameProblemKind.Ps4Game,
        "game_firmware" => GameProblemKind.NeedsFirmware,
        "game_drm" => GameProblemKind.DrmType,
        "game_mode" => GameProblemKind.Permissions,
        "game_installed" => GameProblemKind.AlreadyInstalled,
        "game_added" => GameProblemKind.AlreadyAdded,
        "running" => GameProblemKind.Running,
        "game_tool" => GameProblemKind.OtherTool,
        "image_damaged" => GameProblemKind.ImageDamaged,
        "image_format" => GameProblemKind.ImageNeedsShadowMount,
        "image_usb" => GameProblemKind.ImageOnUsb,
        "game_usb" => GameProblemKind.OnUsb,
        "unsupported" => GameProblemKind.Unsupported,
        _ => GameProblemKind.Other,
    };
}
