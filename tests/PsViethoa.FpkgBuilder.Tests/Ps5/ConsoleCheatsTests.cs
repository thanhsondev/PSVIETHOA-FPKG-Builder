using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// <see cref="ConsoleCheats"/> trên bản helper chạy ở máy tính: bộ nhớ của game giả là tệp dưới sim/ (host/host_cheats.c). Các tình huống của engine nằm ở
/// host/test_cheats.py; ở đây chỉ thử phía ứng dụng.
/// </summary>
public sealed class ConsoleCheatsTests : IDisposable
{
    private const string Game = "PPSA01234";
    private const string Ours = "data/psviethoa/helper/cheats";
    private readonly string _cache = Directory.CreateTempSubdirectory("psvh-cheat-list-").FullName;

    public void Dispose() => Directory.Delete(_cache, true);

    [Fact]
    public void HelperGetsOnlyTheLanguagesItKnows() =>
        Assert.All(Loc.Languages, language => Assert.Equal(language.Code == "vi" ? "vi" : "en", ConsoleCheats.HelperLanguage(language.Code)));

    [Fact]
    public async Task SwitchesACheatInTheRunningGameAndPutsTheBytesBack()
    {
        await using var sim = await HelperSimulator.Start(Fill);
        if (sim is null)
        {
            return;
        }

        var cheats = new ConsoleCheats(sim.Link, _cache);
        var games = (await cheats.OverviewAsync()).Games;
        Assert.Equal([Game, "PPSA05555"], games.Select(g => g.TitleId));
        Assert.Equal(("Astro Garden", "01.004.000", true, false, true), (games[0].Name, games[0].InstalledVersion, games[0].IsInstalled, games[0].IsRunning, games[0].FitsInstalled));
        Assert.Equal(("Other: Game", false), (games[1].Name, games[1].IsInstalled));

        var health = (await cheats.GameAsync(Game)).Cheats.Single(c => c.Name == "Infinite Health");
        var stopped = await Assert.ThrowsAsync<CheatException>(() => cheats.SetAsync(Game, health.Id, true));
        Assert.Equal("not_running", stopped.Reason);
        Assert.Equal(Loc.T("Cheats.Reason.not_running"), stopped.Message);

        await sim.Client.LaunchAsync(Game);
        var on = await cheats.SetAsync(Game, health.Id, true);
        Assert.Equal((true, CheatState.Applied, Loc.T("Cheats.State.Applied")), (on.IsOn, on.State, on.StateText));
        Assert.Equal([0x90, 0x90, 0x90], Peek(sim, 0x1000, 3));

        var detail = await cheats.GameAsync(Game);
        Assert.Equal((true, 1), (detail.Game.IsRunning, detail.Game.On));
        var old = detail.Cheats.Single(c => c.Name == "Old version");
        Assert.Equal((false, "01.003.000", Loc.F("Cheats.Reason.wrong_version", "01.003.000", "01.004.000")), (old.FitsInstalled, old.MadeForVersion, old.StateText));
        Assert.Equal(old.StateText, (await Assert.ThrowsAsync<CheatException>(() => cheats.SetAsync(Game, old.Id, true))).Message);
        Assert.Contains(detail.Files, f => f is { Source: "etaHEN", IsOurs: false, Format: CheatFormat.Shn, Author: "Someone" });
        Assert.Contains(detail.Files, f => f.Problem == "bad_file" && f.ProblemText == Loc.T("Cheats.Reason.bad_file"));

        var auto = await cheats.SetAutoApplyAsync(Game, health.Id, true);
        Assert.True(auto is { AutoApply: true, IsOn: true });
        Assert.Equal(1, await cheats.AllOffAsync());
        Assert.Equal(Code[0x1000..0x1003], Peek(sim, 0x1000, 3));
        Assert.True((await cheats.GameAsync(Game)).Cheats.Single(c => c.Name == "Infinite Health") is { AutoApply: true, IsOn: false, State: CheatState.Off, StateText: "" });
        await cheats.ResumeAsync(Game);
        await Assert.ThrowsAsync<CheatException>(() => cheats.AllowProgramCodeAsync(true));
    }

    [Fact]
    public async Task ImportsLocalFilesAndDeletesOnlyItsOwn()
    {
        await using var sim = await HelperSimulator.Start(Fill);
        if (sim is null)
        {
            return;
        }

        var cheats = new ConsoleCheats(sim.Link, _cache);
        var local = Path.Combine(_cache, "bản của tôi (1).json");
        await File.WriteAllTextAsync(local, Json("Ammo", 0x2000, "01.004.000"));
        var stored = await cheats.ImportAsync(local);
        Assert.Equal((Game, 1, "01.004.000", true, false), (stored.TitleId, stored.Cheats, stored.MadeForVersion, stored.FitsInstalled, stored.Replaced));
        Assert.StartsWith(Game + "_01.004.000_", stored.FileName, StringComparison.Ordinal);
        Assert.True((await cheats.ImportAsync(local, Game)).Replaced);
        Assert.Equal("other_title", (await Assert.ThrowsAsync<CheatException>(() => cheats.ImportAsync(local, "PPSA05555"))).Reason);

        await File.WriteAllTextAsync(local, "không phải tệp cheat");
        Assert.Equal(Loc.T("Cheats.Reason.bad_file"), (await Assert.ThrowsAsync<CheatException>(() => cheats.ImportAsync(local))).Message);
        await Assert.ThrowsAsync<FileNotFoundException>(() => cheats.ImportAsync(local + ".x"));
        Assert.Empty(Directory.GetFiles(Path.Combine(sim.Root, "data/psviethoa/helper/inbox")));

        var files = (await cheats.GameAsync(Game)).Files;
        await cheats.DeleteFileAsync(files.Single(f => f.FileName == stored.FileName));
        var theirs = files.First(f => !f.IsOurs);
        Assert.Equal("not_ours", (await Assert.ThrowsAsync<CheatException>(() => cheats.DeleteFileAsync(theirs))).Reason);
        Assert.DoesNotContain((await cheats.GameAsync(Game)).Files, f => f.FileName == stored.FileName);
        Assert.True(File.Exists(sim.Root + theirs.Path));
    }

    [Fact]
    public async Task SearchesTheCollectionsOnceAndKeepsTheList()
    {
        var web = new FakeWeb();
        var cheats = new ConsoleCheats(new ConsoleLink("127.0.0.1", controlPort: 1), _cache, web);
        var found = await cheats.SearchOnlineAsync("astro garden", "1.4");
        Assert.Equal(["PPSA01234_01.004.000.json", "PPSA01234_01.004.000_ab12.shn", "PPSA01234_01.003.000.json"], found.Files.Select(f => f.FileName));
        Assert.True(found.Files[0].FitsInstalled);
        Assert.False(found.Files[^1].FitsInstalled);
        Assert.All(found.Files, f => Assert.Equal("Astro Garden®", f.GameName)); // bộ thứ ba không ghi tên: mượn tên của hai bộ kia
        Assert.Empty(found.Unreachable);

        var asked = web.Asked.Count;
        Assert.All(web.Asked, url => Assert.Matches("^https://(raw\\.githubusercontent\\.com|api\\.github\\.com)/", url));
        Assert.Equal(2, (await cheats.SearchOnlineAsync("POKEMON")).Files.Count); // "Pokémon"; danh sách đã có, không lên mạng lần nữa
        Assert.Equal(2, (await cheats.SearchOnlineAsync("cusa00001")).Files.Count); // ".mc4.xml" và tên có đường dẫn không được nhận
        Assert.Equal(asked, web.Asked.Count);

        web.Down = true;
        Assert.Equal(3, (await cheats.SearchOnlineAsync("astro", refresh: true)).Files.Count); // mất mạng: dùng bản lưu
        Assert.True(web.Asked.Count > asked);
        var empty = Directory.CreateDirectory(Path.Combine(_cache, "empty")).FullName;
        var offline = await Assert.ThrowsAsync<CheatException>(() => new ConsoleCheats(cheats.Link, empty, web).SearchOnlineAsync("astro"));
        Assert.Equal(Loc.T("Cheats.Online.Offline"), offline.Message);
    }

    /// <summary>Cả thư viện, gộp theo game: game đang có trên PS5 trước với đúng tên và phiên bản của máy; game mà mục lục không ghi tên thì lấy tên từ bảng đi kèm.</summary>
    [Fact]
    public async Task LibraryListsEveryGameWithTheInstalledOnesFirst()
    {
        var web = new FakeWeb();
        var cheats = new ConsoleCheats(new ConsoleLink("127.0.0.1", controlPort: 1), _cache, web);
        var library = await cheats.LibraryAsync([new InstalledTitle(Game, "Vườn sao", "01.004.000", TitleOrigin.Package, "/user/app/PPSA01234/app.pkg", 1)]);
        Assert.Equal((Game, "Vườn sao", "01.004.000", true), (library.Games[0].TitleId, library.Games[0].Name, library.Games[0].InstalledVersion, library.Games[0].IsInstalled));
        Assert.Equal("PPSA01234_01.004.000.json", library.Games[0].BestFit?.FileName);
        Assert.All(library.Games.Skip(1), game => Assert.True(game is { IsInstalled: false, BestFit: null }));
        Assert.Equal(library.FileCount, library.Games.Sum(game => game.Files.Count));
        Assert.Equal(library.Games.Count, library.Games.Select(game => game.TitleId).Distinct().Count());
        Assert.Equal("Hades II", library.Games.Single(game => game.TitleId == "PPSA36082").Name);
        // Gõ tên của máy hay tên trong bộ sưu tập đều ra, không cần dấu.
        foreach (var typed in new[] { "vuon", "ASTRO garden", "ppsa01234" })
        {
            Assert.Equal(Game, Assert.Single(library.Games, game => game.Matches(ConsoleCheats.WordsOf(typed))).TitleId);
        }

        Assert.All(library.Games, game => Assert.True(game.Matches(ConsoleCheats.WordsOf("  "))));
    }

    [Fact]
    public async Task ShowsWhatIsInAFileBeforeItIsTaken()
    {
        var web = new FakeWeb();
        var cheats = new ConsoleCheats(new ConsoleLink("127.0.0.1", controlPort: 1), _cache, web);
        var game = (await cheats.LibraryAsync([new InstalledTitle(Game, "", "01.004.000", TitleOrigin.Package, "", 1)])).Games[0];
        var json = await cheats.PeekAsync(game.Files[0]);
        Assert.Equal(["From the web"], json!.Names);
        // Tệp SHN tự ghi "utf-16" mà nội dung là UTF-8, có và không có dấu đầu tệp.
        var shn = await cheats.PeekAsync(game.Files.Single(file => file.Format == CheatFormat.Shn));
        Assert.Equal(("Người làm", "Máu vô hạn|Đạn vô hạn"), (shn!.Author, string.Join('|', shn.Names)));
        Assert.Equal(CheatFormat.Shn, (await cheats.BestFileAsync(game))!.Format); // nhiều cheat hơn tệp JSON
        Assert.Null(await cheats.PeekAsync(game.Files[0] with { FileName = "../../x.json" }));
        web.Down = true;
        Assert.Equal(shn, await cheats.PeekAsync(game.Files.Single(file => file.Format == CheatFormat.Shn))); // đã đọc rồi thì không lên mạng nữa
        Assert.Null(await cheats.PeekAsync(game.Files[0] with { FileName = "PPSA01234_09.json" }));
    }

    [Fact]
    public async Task DownloadsAFileToTheConsole()
    {
        await using var sim = await HelperSimulator.Start(Fill);
        if (sim is null)
        {
            return;
        }

        var web = new FakeWeb();
        var cheats = new ConsoleCheats(sim.Link, _cache, web);
        var file = (await cheats.SearchOnlineAsync(Game, "01.004.000")).Files.First(f => f.FileName == "PPSA01234_01.004.000.json");
        var stored = await cheats.DownloadAsync(file);
        Assert.Equal((file.FileName, true, 1), (stored.FileName, stored.FitsInstalled, stored.Cheats));
        Assert.Contains((await cheats.GameAsync(Game)).Cheats, c => c.Name == "From the web");
        web.Down = true;
        var failed = await Assert.ThrowsAsync<CheatException>(() => cheats.DownloadAsync(file));
        Assert.Contains(file.FileName, failed.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<CheatException>(() => cheats.DownloadAsync(file with { FileName = "../../x.json" }));
    }

    /// <summary>Mọi mã lý do trong mã nguồn C đều có câu trong cả hai thứ tiếng.</summary>
    [Fact]
    public void EveryReasonOfTheHelperHasAText()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Directory.Build.props")))
        {
            root = root.Parent;
        }

        var source = string.Concat(Directory.GetFiles(Path.Combine(root!.FullName, "payload", "psviethoa-helper", "src"), "cheats*.c").Select(File.ReadAllText));
        var reasons = Regex.Matches(source, "(?:why\\(\\w+, |refuse\\(r, |snprintf\\(reason, [^,]+, )\"([a-z_]+)[|\"]").Select(m => "Cheats.Reason." + m.Groups[1].Value)
            .Concat(Regex.Matches(source, "\\{ (?:\"the game|\"it could|CHEATS_SESSION)[^,]*, \"([a-z_]+)\" \\}").Select(m => "Cheats.Reason." + m.Groups[1].Value))
            .Concat(Regex.Matches(source, "(?:spoil\\(\\w+, \"|bad_cheat\\|)([a-z]+)").Select(m => "Cheats.Bad." + m.Groups[1].Value))
            .Append("Cheats.Reason.empty_file").ToHashSet();
        Assert.True(reasons.Count > 30, string.Join(' ', reasons));
        foreach (var code in new[] { "vi", "en" })
        {
            var table = Loc.TableResources(code).Where(name => name.Contains("cheats", StringComparison.Ordinal)).SelectMany(Read).ToHashSet();
            Assert.Empty(reasons.Where(key => !table.Contains(key)));
        }
    }

    private static IEnumerable<string> Read(string resource)
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream(resource)!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.Keys;
    }

    // ── Máy giả ──

    private static readonly byte[] Code = Enumerable.Range(0, 0x4000).Select(i => (byte)(1 + (i * 37 + i / 251) % 250)).ToArray();

    private static byte[] Peek(HelperSimulator sim, int at, int count) => File.ReadAllBytes(Path.Combine(sim.Root, "sim", Game, "400000.bin"))[at..(at + count)];

    private static string Json(string name, int at, string version, string on = "909090") =>
        JsonSerializer.Serialize(new
        {
            name = "Astro Garden", id = Game, version, mods = new[] { new { name, type = "checkbox", memory = new[] { new { offset = at.ToString("X"), on, off = Convert.ToHexString(Code[at..(at + on.Length / 2)]) } } } },
        });

    private static void Fill(string root)
    {
        void Write(string path, byte[] content)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
        }

        void Text(string path, string content) => Write(path, Encoding.UTF8.GetBytes(content));
        Text($"user/app/{Game}/app.pkg", "gói đã cài");
        Text($"user/appmeta/{Game}/param.json", $$$$"""{"titleId":"{{{{Game}}}}","contentVersion":"01.004.000","localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"Astro Garden"}}}""");
        Text($"{Ours}/json/{Game}_01.004.000.json", Json("Infinite Health", 0x1000, "01.004.000"));
        Text($"data/GoldHEN/cheats/json/{Game}_01.003.000.json", Json("Old version", 0x1100, "01.003.000"));
        Text($"data/GoldHEN/cheats/mc4/{Game}_01.004.000.mc4", "hỏng");
        Text($"data/etaHEN/cheats/shn/{Game}_01.004.000.shn", $"<Trainer Game=\"x\" Moder=\"Someone\"><Cheat Text=\"Shn\"><Cheatline><Offset>1200</Offset><ValueOn>90</ValueOn><ValueOff>{Code[0x1200]:X2}</ValueOff></Cheatline></Cheat></Trainer>");
        Text("data/etaHEN/cheats/json/PPSA05555_01.000.000.json", Json("Other", 0x1300, "01.000.000").Replace("Astro Garden", "Other: Game", StringComparison.Ordinal));
        Text($"sim/{Game}/modules", $"0 400000 4000 /mnt/sandbox/{Game}_000/app0/eboot.bin\n");
        Write($"sim/{Game}/400000.bin", Code);
    }

    /// <summary>GitHub giả: hai bộ có mục lục, một bộ đọc bằng cây thư mục.</summary>
    private sealed class FakeWeb : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        public bool Down { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (Asked)
            {
                Asked.Add(url);
            }

            if (Down)
            {
                throw new HttpRequestException("no network");
            }

            var text = url switch
            {
                _ when url.EndsWith("etaHEN/PS5_Cheats/main/json.txt", StringComparison.Ordinal) => "# danh sách\r\nPPSA01234_01.004.000.json=Astro Garden®\r\nPPSA01234_01.003.000.json=Astro Garden®\r\n../CUSA00001_01.00.json=Bad\r\nhỏng\r\n",
                _ when url.EndsWith("etaHEN/PS5_Cheats/main/shn.txt", StringComparison.Ordinal) => "CUSA00001_01.00.shn=Pok&#233;mon\n",
                _ when url.EndsWith("GoldHEN_Cheat_Repository/main/json.txt", StringComparison.Ordinal) => "PPSA01234_01.004.000.json=Astro Garden\nPPSA05555_01.000.000.json=PPSA05555_00-GAME0000\n",
                _ when url.EndsWith("GoldHEN_Cheat_Repository/main/mc4.txt", StringComparison.Ordinal) => "CUSA00001_01.00.mc4.xml=Pokémon\n",
                _ when url.Contains("api.github.com", StringComparison.Ordinal) => """{"tree":[{"path":"README.md"},{"path":"cheats/json/PPSA36082_01.006.000_49feaec1.json"},{"path":"cheats/shn/PPSA01234_01.004.000_ab12.shn"},{"path":"cheats/shn/deep/PPSA01234_1.0.shn"},{"path":"cheats/json/CUSA00001_01.01.json"}]}""",
                _ when url.EndsWith("/shn/PPSA01234_01.004.000_ab12.shn", StringComparison.Ordinal) =>
                    "\ufeff<?xml version=\"1.0\" encoding=\"utf-16\"?>\n<Trainer Game=\"Astro\" Moder=\"Người làm\"><Cheat Text=\"Máu vô hạn\"><Cheatline/></Cheat><Cheat Text=\"Đạn vô hạn\"/></Trainer>",
                _ when url.EndsWith("/json/PPSA01234_01.004.000.json", StringComparison.Ordinal) => Json("From the web", 0x1400, "01.004.000"),
                _ when url.EndsWith(".txt", StringComparison.Ordinal) => "\n",
                _ => null,
            };
            return Task.FromResult(text is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }
    }
}
