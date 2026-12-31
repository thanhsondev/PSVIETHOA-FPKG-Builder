using System.Globalization;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public enum CheatFormat
{
    Json,
    Shn,
    Mc4,

    /// <summary>Bản vá XML kiểu PS-Game-Patch (60 fps, mở khoá khung hình…).</summary>
    Xml,
}

public enum CheatKind
{
    /// <summary>Công tắc: bật rồi tắt được.</summary>
    Toggle,

    /// <summary>Nút: mỗi lần bấm ghi một lần, không có trạng thái bật.</summary>
    Button,
}

/// <summary>Chuyện gì thật sự đã xảy ra với một cheat trong game đang chạy.</summary>
public enum CheatState
{
    Off,

    /// <summary>Đã bật nhưng game chưa nạp xong chỗ cần sửa; helper tự thử lại.</summary>
    Waiting,

    /// <summary>Đã ghi vào game và đọc lại đúng.</summary>
    Applied,

    /// <summary>Không áp dụng được trong lần chạy này. Lý do ở <see cref="Cheat.StateText"/>.</summary>
    Failed,

    /// <summary>Game đã tự đổi chỗ đó thành thứ khác nên helper không đụng tới nữa.</summary>
    Changed,
}

/// <summary>Lỗi của một thao tác cheat. <see cref="Exception.Message"/> đã dịch; <see cref="Reason"/> là mã ngắn của helper ("not_running", "wrong_version"…).</summary>
public sealed class CheatException(string reason, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>Công cụ cheat khác đang có mặt trên máy.</summary>
/// <param name="Id">"ps5upload", "etahen", "cheatrunner" hoặc "elf-arsenal".</param>
/// <param name="IsActive">
/// true: nó đang giữ cheat của chính game này, nên helper từ chối bật thêm (hai bên sẽ ghi đè nhau). false: chỉ đang chạy, dùng được bình thường miễn là không
/// bật cùng một cheat ở cả hai nơi.
/// </param>
public sealed record OtherCheatEngine(string Id, bool IsActive)
{
    public string Name => Id switch { "etahen" => "etaHEN", "cheatrunner" => "CheatRunner", _ => Id };

    /// <summary>Câu để hiện cho người dùng.</summary>
    public string Text => Loc.F(IsActive ? "Cheats.Other.Active" : "Cheats.Other.Present", Name);
}

/// <summary>Một game có cheat trên PS5.</summary>
/// <param name="Name">Tên game; mã game khi không biết tên.</param>
/// <param name="InstalledVersion">Phiên bản đang cài ("01.004.000"), rỗng khi không cài hoặc máy không cho biết.</param>
/// <param name="FileVersions">Các phiên bản game mà những tệp cheat này được làm cho, không trùng nhau.</param>
/// <param name="On">Số cheat đang bật trong lần chạy này.</param>
/// <param name="Auto">Số cheat tự bật mỗi khi mở game.</param>
/// <param name="IsPaused">
/// Game tắt ngay sau khi cheat tự bật (hai lần liền), hoặc máy sập lúc đó: helper ngừng tự bật cheat của game này tới khi gọi
/// <see cref="ConsoleCheats.ResumeAsync"/>.
/// </param>
public sealed record CheatGame(
    string TitleId, string Name, string InstalledVersion, bool IsInstalled, bool IsRunning, int Files, int Cheats, int On, int Auto, bool IsPaused, IReadOnlyList<string> FileVersions)
{
    /// <summary>false: không tệp cheat nào dành cho phiên bản đang cài. null: không đủ thông tin để biết.</summary>
    public bool? FitsInstalled { get; init; }
}

/// <param name="Games">Game đang chạy trước, rồi game đang cài, rồi các game khác; trong mỗi nhóm xếp theo tên.</param>
/// <param name="ProgramCodeAllowed">Chỉ có trên firmware 14 trở lên (null ở bản thấp hơn): cho cheat sửa mã chương trình của game hay không.</param>
/// <param name="Partial">Quá nhiều tệp nên danh sách bị cắt bớt.</param>
public sealed record CheatOverview(IReadOnlyList<CheatGame> Games, string RunningTitleId, OtherCheatEngine? Other, bool? ProgramCodeAllowed, bool Partial);

/// <summary>Một tệp cheat trên PS5.</summary>
/// <param name="MadeForVersion">Phiên bản game mà tệp được làm cho; rỗng khi tệp không ghi.</param>
/// <param name="FitsInstalled">false: tệp dành cho phiên bản khác nên không bật được. null: không đủ thông tin, helper dựa vào các byte gốc trong tệp.</param>
/// <param name="IsOurs">Nằm trong thư mục của PSVIETHOA nên xoá được. Tệp của công cụ khác chỉ đọc, không bao giờ bị sửa hay xoá.</param>
/// <param name="Problem">Mã lý do khi tệp không đọc được; rỗng khi tệp tốt.</param>
public sealed record CheatFile(string Path, CheatFormat Format, string MadeForVersion, bool? FitsInstalled, string Author, int Cheats, bool IsOurs, string Problem)
{
    public string FileName => Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>"PSVIETHOA", "etaHEN", "GoldHEN", "ps5upload"…: tệp này thuộc bộ nào.</summary>
    public string Source =>
        IsOurs ? "PSVIETHOA"
        : Path.Contains("/etaHEN/", StringComparison.OrdinalIgnoreCase) ? "etaHEN"
        : Path.Contains("/GoldHEN/", StringComparison.OrdinalIgnoreCase) ? "GoldHEN"
        : Path.Contains("/ps5upload/", StringComparison.OrdinalIgnoreCase) ? "ps5upload"
        : Path.Contains("/cheatrunner/", StringComparison.OrdinalIgnoreCase) ? "CheatRunner"
        : Path.Contains("/elf-arsenal/", StringComparison.OrdinalIgnoreCase) ? "elf-arsenal" : string.Empty;

    /// <summary>Vì sao không dùng được tệp, đã dịch; rỗng khi tệp tốt.</summary>
    public string ProblemText => Problem.Length == 0 ? string.Empty : CheatTexts.Reason(Problem, []);
}

/// <summary>Một cheat của một game.</summary>
/// <param name="Id">Định danh bền theo tệp và tên cheat; dùng cho mọi lệnh bật / tắt.</param>
/// <param name="FitsInstalled">Như <see cref="CheatFile.FitsInstalled"/>. false thì công tắc nên khoá: helper sẽ từ chối bật.</param>
/// <param name="IsOn">Đang bật trong lần chạy này của game.</param>
/// <param name="AutoApply">Tự bật mỗi khi mở game.</param>
/// <param name="Reason">Mã lý do đi với <paramref name="State"/>; rỗng khi không có gì để nói.</param>
/// <param name="AppliedAfter">Cheat tự bật xong sau khi game mở bao lâu; null khi bật bằng tay hoặc không biết.</param>
/// <param name="AppliedLate">Bật sau khi game đã chạy một lúc: bản vá mà game chỉ đọc lúc mở (60 fps…) có thể phải mở lại game mới có tác dụng.</param>
public sealed record Cheat(
    string Id, string Name, string Hint, CheatKind Kind, string FilePath, string MadeForVersion, bool? FitsInstalled, bool IsOn, bool AutoApply, CheatState State, string Reason,
    IReadOnlyList<string> ReasonArguments, TimeSpan? AppliedAfter, bool AppliedLate)
{
    /// <summary>Một dòng cho người dùng: cheat đang thế nào. Rỗng khi tắt và không có gì để nói.</summary>
    public string StateText => State switch
    {
        CheatState.Waiting => Reason.Length == 0 ? Loc.T("Cheats.State.Waiting") : CheatTexts.Reason(Reason, ReasonArguments),
        CheatState.Applied when AppliedLate && AppliedAfter is { } after => Loc.F("Cheats.State.AppliedLate", Math.Max(1, (int)Math.Round(after.TotalSeconds))),
        CheatState.Applied when AppliedLate => Loc.T("Cheats.State.AppliedLateUnseen"),
        CheatState.Applied => Loc.T("Cheats.State.Applied"),
        CheatState.Failed => CheatTexts.Reason(Reason, ReasonArguments),
        CheatState.Changed => Loc.T("Cheats.State.Changed"),
        _ => FitsInstalled == false ? CheatTexts.Reason("wrong_version", ReasonArguments) : string.Empty,
    };
}

public sealed record CheatGameDetail(CheatGame Game, IReadOnlyList<Cheat> Cheats, IReadOnlyList<CheatFile> Files, OtherCheatEngine? Other);

/// <summary>Kết quả đưa một tệp cheat lên PS5.</summary>
/// <param name="FileName">Tên tệp trên PS5; có thể khác tên gốc vì tên phải bắt đầu bằng mã game.</param>
/// <param name="FitsInstalled">false: tệp dành cho phiên bản game khác với bản đang cài (<paramref name="InstalledVersion"/>).</param>
/// <param name="Replaced">Đã thay một tệp cùng tên trong thư mục của PSVIETHOA.</param>
public sealed record CheatImport(string TitleId, string FileName, int Cheats, string MadeForVersion, bool? FitsInstalled, string InstalledVersion, bool Replaced);

internal static class CheatTexts
{
    public static string Reason(string code, IReadOnlyList<string> args)
    {
        var key = "Cheats.Reason." + code;
        if (code == "bad_cheat" && args.Count > 0)
        {
            // Helper gửi loại lỗi và số thứ tự; câu nằm ở đây.
            var kind = "Cheats.Bad." + args[0];
            args = [Loc.T(kind) == kind ? args[0] : Loc.F(kind, args.Count > 1 ? args[1] : "—")];
        }

        // Đủ bốn chỗ trống cho mọi câu: thiếu tham số thì hiện dấu gạch thay vì làm hỏng câu.
        var values = Enumerable.Range(0, 4).Select(i => (object)(i < args.Count && args[i].Length > 0 ? args[i] : "—")).ToArray();
        return Loc.T(key) == key ? Loc.F("Cheats.Reason.other", code) : Loc.F(key, values);
    }
}

/// <summary>
/// Cheat cho game đang chạy trên PS5 (helper: src/cheats.c). Helper chỉ ghi vào đúng tiến trình của game mà tệp cheat dành cho, đúng phiên bản, kiểm tra byte gốc
/// trước khi ghi, đọc lại sau khi ghi và trả byte gốc về khi tắt. Gọi <see cref="ConsoleLink.EnsureAsync"/> trước. Mọi thao tác ném <see cref="CheatException"/>
/// (đã dịch) khi helper từ chối, <see cref="IOException"/> hoặc <see cref="System.Net.Sockets.SocketException"/> khi mất kết nối.
/// </summary>
/// <param name="cacheFolder">Thư mục trên máy tính giữ danh sách của các bộ sưu tập trên mạng (nằm trong thư mục dữ liệu của ứng dụng).</param>
/// <param name="http">Chỉ để test: thay kết nối mạng thật.</param>
public sealed partial class ConsoleCheats(ConsoleLink link, string cacheFolder, HttpMessageHandler? http = null)
{
    /// <summary>Lần đầu helper phải đọc mọi tệp cheat trên máy; các lần sau chỉ đọc tệp đã đổi.</summary>
    private static readonly TimeSpan ListTime = TimeSpan.FromSeconds(90);

    /// <summary>Bản vá XML phải tìm mẫu trong toàn bộ mã của game.</summary>
    private static readonly TimeSpan ApplyTime = TimeSpan.FromSeconds(60);

    public ConsoleLink Link { get; } = link;

    /// <summary>Mọi game có tệp cheat trên máy.</summary>
    public async Task<CheatOverview> OverviewAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(ListTime, ct, "CHEATS").ConfigureAwait(false);
        var games = r.Rows.Select(ToGame)
            .OrderByDescending(g => g.IsRunning).ThenByDescending(g => g.IsInstalled)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.TitleId, StringComparer.Ordinal).ToList();
        return new CheatOverview(games, r.Text("running"), ToOther(r), r.Has("code") ? r.Number("code") != 0 : null, r.Number("partial") != 0);
    }

    /// <summary>Cheat của một game kèm trạng thái. Đọc lại mỗi vài giây khi có cheat đang <see cref="CheatState.Waiting"/>; còn lại chỉ cần đọc sau mỗi thao tác.</summary>
    public async Task<CheatGameDetail> GameAsync(string titleId, CancellationToken ct = default)
    {
        var r = await SendAsync(ListTime, ct, "CHEAT_LIST", titleId).ConfigureAwait(false);
        return new CheatGameDetail(ToGame(r), r.Rows.Where(x => x.Has("cheat")).Select(ToCheat).ToList(), r.Rows.Where(x => x.Has("file") && !x.Has("cheat")).Select(ToFile).ToList(), ToOther(r));
    }

    /// <summary>
    /// Bật hoặc tắt ngay trong game đang chạy, chỉ cho lần chạy này. Với <see cref="CheatKind.Button"/> thì mỗi lần gọi là một lần bấm. Trả về cheat với trạng thái
    /// mới. Game không chạy thì ném lỗi "not_running"; muốn cheat tự bật khi mở game thì dùng <see cref="SetAutoApplyAsync"/>.
    /// </summary>
    public async Task<Cheat> SetAsync(string titleId, string cheatId, bool on, CancellationToken ct = default) =>
        One(await SendAsync(ApplyTime, ct, "CHEAT_SET", titleId, cheatId, on ? "on" : "off").ConfigureAwait(false));

    /// <summary>Tự bật cheat này mỗi khi mở game, kể cả khi ứng dụng không chạy (helper phải đang chạy). Không đụng tới game đang mở.</summary>
    public async Task<Cheat> SetAutoApplyAsync(string titleId, string cheatId, bool auto, CancellationToken ct = default) =>
        One(await SendAsync(ListTime, ct, "CHEAT_AUTO", titleId, cheatId, auto ? "on" : "off").ConfigureAwait(false));

    /// <summary>Tắt mọi cheat đang bật trong game đang chạy. Trả về số cheat đã tắt; các công tắc tự bật giữ nguyên.</summary>
    public async Task<int> AllOffAsync(CancellationToken ct = default) => (int)(await SendAsync(ApplyTime, ct, "CHEAT_OFF").ConfigureAwait(false)).Number("off");

    /// <summary>Cho cheat của game tự bật lại sau khi bị tạm ngừng (<see cref="CheatGame.IsPaused"/>). Có tác dụng từ lần mở game sau.</summary>
    public Task ResumeAsync(string titleId, CancellationToken ct = default) => SendAsync(ListTime, ct, "CHEAT_RESUME", titleId);

    /// <summary>Firmware 14 trở lên: cho phép cheat sửa mã chương trình của game. Trên một số máy việc này làm PS5 sập, nên mặc định tắt và giao diện phải cảnh báo.</summary>
    public Task AllowProgramCodeAsync(bool allow, CancellationToken ct = default) => SendAsync(ListTime, ct, "CHEAT_OPTION", "code", allow ? "on" : "off");

    /// <summary>
    /// Đưa một tệp cheat từ máy tính lên PS5 (thư mục /data/psviethoa/helper/cheats). Helper đọc thử trước khi nhận; tệp hỏng hoặc của game khác bị từ chối.
    /// </summary>
    /// <param name="titleId">Game đang xem. null thì mã game lấy từ tên tệp hoặc nội dung tệp.</param>
    public async Task<CheatImport> ImportAsync(string localPath, string? titleId = null, CancellationToken ct = default)
    {
        var info = new FileInfo(localPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException(Loc.F("Cheats.Import.Missing", localPath), localPath);
        }

        if (info.Length > MaxFileSize)
        {
            throw Refused("too_big", []);
        }

        if (info.Length == 0)
        {
            // Tệp rỗng gửi lên thì helper báo "không còn trên máy", nghe như lỗi của PS5.
            throw Refused("bad_file", []);
        }

        return await StoreAsync(info.Name, await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false), titleId, ct).ConfigureAwait(false);
    }

    /// <summary>Xoá một tệp cheat trong thư mục của PSVIETHOA (<see cref="CheatFile.IsOurs"/>). Từ chối khi cheat của tệp đang bật trong game.</summary>
    public Task DeleteFileAsync(CheatFile file, CancellationToken ct = default) => SendAsync(ListTime, ct, "CHEAT_DELETE", file.Path);

    // ── Giao thức ──

    private const int MaxFileSize = 4 * 1024 * 1024;

    private async Task<CheatImport> StoreAsync(string name, byte[] content, string? titleId, CancellationToken ct)
    {
        var inbox = HelperFtp.InboxDir + "/cheat-" + Guid.NewGuid().ToString("N");
        using (var ftp = await HelperFtp.ConnectAsync(Link, disableSelf: false, ct).ConfigureAwait(false))
        {
            await HelperFtp.EnsureDirectoryAsync(ftp, HelperFtp.InboxDir, null, ct).ConfigureAwait(false);
            await ftp.WriteAllBytesAsync(inbox, content, ct).ConfigureAwait(false);
        }

        var r = await SendAsync(ListTime, ct, "CHEAT_IMPORT", inbox, name, titleId ?? string.Empty).ConfigureAwait(false);
        return new CheatImport(r.Text("title"), r.Text("name"), (int)r.Number("cheats"), r.Text("made_for"), Fits(r), r.Text("version"), r.Number("replaced") != 0);
    }

    /// <summary>Helper chỉ viết gợi ý và thông báo bằng tiếng Việt hoặc tiếng Anh; gửi mã ngôn ngữ khác thì nó từ chối cả lệnh.</summary>
    internal static string HelperLanguage(string language) => language == Loc.Vietnamese ? Loc.Vietnamese : Loc.English;

    /// <summary>Gửi một lệnh. Ngôn ngữ đi kèm mỗi lệnh để thông báo trên màn hình PS5 cùng thứ tiếng với ứng dụng.</summary>
    private async Task<HelperReply> SendAsync(TimeSpan timeout, CancellationToken ct, params string[] fields)
    {
        try
        {
            return await Link.Client.SendAsync(timeout, ct, [fields[0], HelperLanguage(Loc.Current.Language), .. fields[1..]]).ConfigureAwait(false);
        }
        catch (HelperException ex) when (ex.Code.StartsWith("cheat_", StringComparison.Ordinal))
        {
            throw Refused(ex.Code["cheat_".Length..], ex.Detail.Split('|'), ex);
        }
    }

    private static CheatException Refused(string code, IReadOnlyList<string> args, Exception? inner = null) => new(code, CheatTexts.Reason(code, args), inner);

    private static bool? Fits(HelperReply r) => r.Text("fits") switch { "1" => true, "0" => false, _ => null };

    private static OtherCheatEngine? ToOther(HelperReply r) => r.Text("other") is { Length: > 0 } id ? new OtherCheatEngine(id, r.Number("other_active") != 0) : null;

    private static CheatGame ToGame(HelperReply r)
    {
        var id = r.Text("title");
        return new CheatGame(
            id, r.Text("name") is { Length: > 0 } name ? name : id, r.Text("version"), r.Number("installed") != 0, r.Number("running") != 0, (int)r.Number("files"),
            (int)r.Number("cheats"), (int)r.Number("on"), (int)r.Number("auto"), r.Number("paused") != 0, r.Text("versions").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            FitsInstalled = Fits(r),
        };
    }

    private static CheatFile ToFile(HelperReply r) =>
        new(r.Text("file"), ToFormat(r.Text("format")), r.Text("made_for"), Fits(r), r.Text("author"), (int)r.Number("cheats"), r.Number("ours") != 0, r.Text("problem"));

    private static CheatFormat ToFormat(string text) => text switch { "shn" => CheatFormat.Shn, "mc4" => CheatFormat.Mc4, "xml" => CheatFormat.Xml, _ => CheatFormat.Json };

    private static Cheat One(HelperReply r) => r.Rows.FirstOrDefault(x => x.Has("cheat")) is { } row ? ToCheat(row) : throw new IOException(Loc.T("Ps5.Error.Cut"));

    private static Cheat ToCheat(HelperReply r)
    {
        var state = r.Text("state") switch
        {
            "waiting" => CheatState.Waiting,
            "applied" => CheatState.Applied,
            "failed" => CheatState.Failed,
            "changed" => CheatState.Changed,
            _ => CheatState.Off,
        };
        return new Cheat(
            r.Text("cheat"), r.Text("name"), r.Text("hint"), r.Text("kind") == "button" ? CheatKind.Button : CheatKind.Toggle, r.Text("file"), r.Text("made_for"), Fits(r),
            r.Number("on") != 0, r.Number("auto") != 0, state, r.Text("reason"), r.Text("detail").Split('|', StringSplitOptions.RemoveEmptyEntries),
            r.Has("after_ms") ? TimeSpan.FromMilliseconds(long.Parse(r.Text("after_ms"), CultureInfo.InvariantCulture)) : null, r.Number("late") != 0);
    }
}
