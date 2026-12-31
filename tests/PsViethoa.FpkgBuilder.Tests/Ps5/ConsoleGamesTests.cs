using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Game từ thư mục, nhìn từ ứng dụng. Hỏng ở từng bước và khởi động lại máy được thử ở payload/psviethoa-helper/host/test_games.py.</summary>
public sealed class ConsoleGamesTests
{
    private const string Folder = "/data/homebrew/Vườn thử";
    private const string Id = "PPSA55501";

    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(40));

    internal static void MakeGame(ConsoleFilesSimulator sim, string folder, string id, string required = "0x0500000000000000", string drm = "standard")
    {
        Directory.CreateDirectory(sim.HostPath("/system_ex/app"));
        Directory.CreateDirectory(sim.HostPath(folder + "/sce_sys"));
        File.WriteAllText(sim.HostPath(folder + "/eboot.bin"), "game");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(sim.HostPath(folder + "/eboot.bin"), (UnixFileMode)0x1FF);
        File.WriteAllBytes(sim.HostPath(folder + "/sce_sys/icon0.png"), TestPackage.Icon);
        File.WriteAllText(sim.HostPath(folder + "/sce_sys/param.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["titleId"] = id, ["contentVersion"] = "01.002.000", ["requiredSystemSoftwareVersion"] = required, ["applicationDrmType"] = drm,
            ["localizedParameters"] = new Dictionary<string, object> { ["defaultLanguage"] = "en-US", ["en-US"] = new Dictionary<string, string> { ["titleName"] = TestPackage.Title } },
        }));
    }

    [Fact]
    public async Task AddsPlaysListsAndRemovesAFolder()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        MakeGame(sim, Folder, Id);
        var games = new ConsoleGames(sim.Link);

        var check = await games.CheckAsync(Folder + "/", limit.Token);
        Assert.True(check.CanAdd);
        Assert.Equal((Folder, ConsoleGameSource.Folder, Id, TestPackage.Title, "01.002.000", "5.00", "10.20"),
            (check.Path, check.Source, check.TitleId, check.Name, check.Version, check.RequiredFirmware, check.ConsoleFirmware));
        Assert.Empty(check.Problems);
        Assert.Null(check.Tool);
        Assert.Null(await games.ToolAtAsync("/data/homebrew/Chưa có", limit.Token));
        Assert.Equal(Folder, (await games.CheckAsync("/data/homebrew", limit.Token)).GameInside);

        var added = await games.AddAsync(Folder, limit.Token);
        Assert.Equal((Id, TestPackage.Title, Folder, ConsoleGameState.Ready, false), (added.TitleId, added.DisplayName, added.Path, added.State, added.IsRunning));
        Assert.Equal(TestPackage.Icon, await new ConsoleFiles(sim.Link).ReadHeadAsync(added.IconPath, 1 << 20, limit.Token));
        Assert.Equal(added, await games.AddAsync(Folder, limit.Token));
        Assert.False((await games.CheckAsync(Folder, limit.Token)).CanAdd);

        await games.StartAsync(Id, limit.Token);
        Assert.True(Assert.Single(await games.ListAsync(limit.Token)).IsRunning);
        Assert.Equal("running", (await Assert.ThrowsAsync<HelperException>(() => games.RemoveAsync(Id, limit.Token))).Code);
        Assert.True(await sim.Link.Client.CloseGameAsync(limit.Token));

        var titles = (await games.TitlesAsync(limit.Token)).ToDictionary(t => t.TitleId);
        Assert.Equal((TitleOrigin.Folder, Folder), (titles[Id].Origin, titles[Id].Path));
        Assert.Equal((TitleOrigin.Package, "Astro Garden"), (titles["PPSA01234"].Origin, titles["PPSA01234"].DisplayName));
        Assert.True(titles["PPSA01234"].Size > 0);
        Assert.Equal(TitleOrigin.Unavailable, titles["CUSA00999"].Origin);

        await games.RemoveAsync(Id, limit.Token);
        Assert.Empty(await games.ListAsync(limit.Token));
        Assert.True(File.Exists(sim.HostPath(Folder + "/eboot.bin")));
        Assert.Equal("not_installed", (await Assert.ThrowsAsync<HelperException>(() => games.StartAsync(Id, limit.Token))).Code);

        added = await games.AddAsync(Folder, limit.Token);
        var deleted = await games.RemoveAndDeleteAsync(added, null, limit.Token);
        Assert.Empty(deleted.Failed);
        Assert.False(Directory.Exists(sim.HostPath(Folder)));
    }

    [Fact]
    public async Task ExplainsWhyAFolderCannotBeAdded()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        var games = new ConsoleGames(sim.Link);

        MakeGame(sim, "/data/a", "PPSA01234", "0x1240000000000000", "PSN");
        var check = await games.CheckAsync("/data/a", limit.Token);
        Assert.Equal([(GameProblemKind.NeedsFirmware, "12.40", false), (GameProblemKind.DrmType, "PSN", false), (GameProblemKind.AlreadyInstalled, "/user/app/PPSA01234/app.pkg", true)],
            check.Problems.Select(p => (p.Kind, p.Detail, p.Blocks)));
        Assert.All(check.Problems, p => Assert.False(p.Text.StartsWith("ConsoleGame.", StringComparison.Ordinal)));
        var refused = await Assert.ThrowsAsync<HelperException>(() => games.AddAsync("/data/a", limit.Token));
        Assert.Equal(Loc.T("Ps5.Error.game_installed"), refused.Message);

        // ShadowMount+ đang chạy: thư mục nằm trong chỗ nó theo dõi thì nó tự đưa lên, nằm ngoài thì chỉ cho người dùng chỗ cần chép tới.
        MakeGame(sim, Folder, Id);
        Directory.CreateDirectory(sim.HostPath("/data/shadowmount"));
        File.WriteAllText(sim.HostPath("/.processes"), "shadowmountplus.elf\n");
        check = await games.CheckAsync(Folder, limit.Token);
        Assert.Equal(("ShadowMount+", true, true), (check.Tool!.Name, check.Tool.IsRunning, check.Tool.WatchesThis));
        Assert.Contains("/data/homebrew", check.Tool.WatchedFolders);
        Assert.Equal((GameProblemKind.OtherTool, "ShadowMount+"), (Assert.Single(check.Problems).Kind, check.Problems[0].Detail));
        Assert.Equal("game_tool", (await Assert.ThrowsAsync<HelperException>(() => games.AddAsync(Folder, limit.Token))).Code);
        MakeGame(sim, "/data/elsewhere/Game", "PPSA55502");
        Assert.False((await games.CheckAsync("/data/elsewhere/Game", limit.Token)).Tool!.WatchesThis);

        // Chỗ sắp chép tới, chưa có gì ở đó: biết trước ai sẽ đưa game lên màn hình chính.
        Assert.Equal((true, true), (await games.ToolAtAsync("/data/homebrew/Chưa có", limit.Token)) is { } near ? (near.IsRunning, near.WatchesThis) : default);
        Assert.Equal((true, false), (await games.ToolAtAsync("/data/nơi khác/Chưa có", limit.Token)) is { } far ? (far.IsRunning, far.WatchesThis) : default);

        File.WriteAllText(sim.HostPath("/data/Game.ffpkg"), "UFS");
        check = await games.CheckAsync("/data/Game.ffpkg", limit.Token);
        Assert.Equal((ConsoleGameSource.DiskImage, GameProblemKind.ImageNeedsShadowMount), (check.Source, Assert.Single(check.Problems).Kind));
        Assert.True(ConsoleGames.IsDiskImage("/x/A.FFPKG") && ConsoleGames.IsDiskImage("/x/a.exfat") && !ConsoleGames.IsDiskImage("/x/a.pkg"));
        await Assert.ThrowsAsync<HelperException>(() => games.CheckAsync("/data/none", limit.Token));
    }

    /// <summary>Mọi mã lỗi hai phần này của helper có thể trả về đều có câu dịch ở cả hai ngôn ngữ, và mọi giá trị enum hiện cho người dùng cũng vậy.</summary>
    [Fact]
    public void EveryErrorAndStateHasAText()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Directory.Build.props"))) root = root.Parent;
        var source = Path.Combine(root.FullName, "payload", "psviethoa-helper", "src");
        var codes = Directory.GetFiles(source, "games*.c").Append(Path.Combine(source, "local_install.c"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"((?:game|image|pkg)_[a-z0-9]+(?:_[a-z]+)*)\"").Select(m => m.Groups[1].Value))
            .Where(c => c is not ("image_only" or "game_firmware" or "game_drm" or "game_usb" or "game_mode")).Distinct().ToList();
        Assert.True(codes.Count > 25, string.Join(' ', codes));
        var keys = codes.Select(c => "Ps5.Error." + c)
            .Concat(Enum.GetValues<GameProblemKind>().Select(k => "ConsoleGame.Problem." + k))
            .Concat(Enum.GetValues<ConsoleGameState>().Select(s => "ConsoleGame.State." + s))
            .Concat(Enum.GetValues<InstallWarning>().Where(w => w != InstallWarning.None).Select(w => "Install.Warning." + w))
            .ToList();
        foreach (var language in new[] { "vi", "en" })
        {
            var table = Loc.TableResources(language).SelectMany(r =>
            {
                using var stream = typeof(Loc).Assembly.GetManifestResourceStream(r)!;
                return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.Keys;
            }).ToHashSet();
            Assert.DoesNotContain(keys, k => !table.Contains(k));
        }
    }
}
