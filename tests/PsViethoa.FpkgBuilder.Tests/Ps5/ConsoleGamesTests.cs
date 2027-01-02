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

    /// <summary>Gỡ game: hỏi trước nó là gói hay thư mục, giữ hoặc xoá thư mục gốc, và không bao giờ xoá khi gỡ chưa được.</summary>
    [Fact]
    public async Task SaysWhereAGameComesFromAndRemovesItWithOrWithoutItsFolder()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        MakeGame(sim, Folder, Id);
        var games = new ConsoleGames(sim.Link);

        var package = await games.SourceAsync("PPSA01234", limit.Token);
        Assert.Equal((TitleOrigin.Package, null, "/user/app/PPSA01234/app.pkg", false, false), (package.Origin, package.Kind, package.Path, package.CanDelete, package.IsRunning));
        Assert.Equal("protected", (await Assert.ThrowsAsync<HelperException>(() => games.RemoveAsync("PPSA01234", package, deleteSource: true, ct: limit.Token))).Code);

        // Bỏ khỏi màn hình chính, thư mục giữ nguyên.
        await games.AddAsync(Folder, limit.Token);
        var source = await games.SourceAsync(Id, limit.Token);
        Assert.Equal((TitleOrigin.Folder, ConsoleGameSource.Folder, Folder, SourceLock.None, true, false), (source.Origin, source.Kind, source.Path, source.Lock, source.CanDelete, source.IsHeld));
        Assert.True(source.Bytes > 0);
        await games.StartAsync(Id, limit.Token);
        Assert.True((await games.SourceAsync(Id, limit.Token)).IsRunning);
        Assert.Equal("running", (await Assert.ThrowsAsync<HelperException>(() => games.RemoveAsync(Id, source, deleteSource: true, ct: limit.Token))).Code);
        Assert.True(File.Exists(sim.HostPath(Folder + "/eboot.bin")));
        await sim.Link.Client.CloseGameAsync(limit.Token);
        var kept = await games.RemoveAsync(Id, source, deleteSource: false, ct: limit.Token);
        Assert.True(kept.Gone);
        Assert.Null(kept.Deleted);
        Assert.True(File.Exists(sim.HostPath(Folder + "/eboot.bin")));

        // Xoá luôn thư mục.
        await games.AddAsync(Folder, limit.Token);
        var gone = await games.RemoveAsync(Id, await games.SourceAsync(Id, limit.Token), deleteSource: true, ct: limit.Token);
        Assert.True(gone.Gone);
        Assert.Empty(gone.Deleted!.Failed);
        Assert.False(Directory.Exists(sim.HostPath(Folder)));
        Assert.DoesNotContain(await games.TitlesAsync(limit.Token), title => title.TitleId == Id);
    }

    /// <summary>ShadowMount+ đang chạy và đang nối thư mục: chỉ gỡ được khi xoá luôn thư mục, và thư mục đi trước.</summary>
    [Fact]
    public async Task RemovesAGameThatAnotherToolHoldsOnlyTogetherWithItsFolder()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        MakeGame(sim, Folder, Id);
        var games = new ConsoleGames(sim.Link);
        var added = await games.AddAsync(Folder, limit.Token);
        // Cùng mối nối ấy, nhưng là của công cụ khác: bỏ game khỏi sổ của helper.
        File.Delete(sim.HostPath("/data/psviethoa/helper/games/" + added.TitleId));
        File.WriteAllText(sim.HostPath("/user/app/" + Id + "/mount.lnk"), Folder + "\n");
        Directory.CreateDirectory(sim.HostPath("/data/shadowmount"));
        File.WriteAllText(sim.HostPath("/.processes"), "shadowmountplus.elf\n");

        var source = await games.SourceAsync(Id, limit.Token);
        Assert.Equal((TitleOrigin.OtherTool, "ShadowMount+", true, true), (source.Origin, source.Tool, source.IsHeld, source.CanDelete));
        Assert.Equal("game_tool", (await Assert.ThrowsAsync<HelperException>(() => games.RemoveAsync(Id, source, deleteSource: false, ct: limit.Token))).Code);
        Assert.Equal("game_tool", (await Assert.ThrowsAsync<HelperException>(() => sim.Link.Client.UninstallAsync(InstalledPart.App, Id, null, limit.Token))).Code);
        Assert.True(File.Exists(sim.HostPath(Folder + "/eboot.bin")));

        var removed = await games.RemoveAsync(Id, source, deleteSource: true, ct: limit.Token);
        Assert.True(removed.Gone);
        Assert.Empty(removed.Deleted!.Failed);
        Assert.False(Directory.Exists(sim.HostPath(Folder)));
        Assert.DoesNotContain(await games.TitlesAsync(limit.Token), title => title.TitleId == Id);
    }

    /// <summary>ShadowMount+ đã tắt: gỡ mà giữ thư mục gốc phải thành công và không đụng tới tệp nguồn.</summary>
    [Fact]
    public async Task RemovesAGameFromStoppedOtherToolWithoutDeletingItsFolder()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        MakeGame(sim, Folder, Id);
        var games = new ConsoleGames(sim.Link);
        var added = await games.AddAsync(Folder, limit.Token);
        File.Delete(sim.HostPath("/data/psviethoa/helper/games/" + added.TitleId));
        File.WriteAllText(sim.HostPath("/user/app/" + Id + "/mount.lnk"), Folder + "\n");
        Directory.CreateDirectory(sim.HostPath("/data/shadowmount"));
        var proc = sim.HostPath("/.processes");
        if (File.Exists(proc)) File.Delete(proc);

        var source = await games.SourceAsync(Id, limit.Token);
        Assert.Equal((TitleOrigin.OtherTool, "ShadowMount+", false, true), (source.Origin, source.Tool, source.IsHeld, source.CanDelete));

        var kept = await games.RemoveAsync(Id, source, deleteSource: false, ct: limit.Token);
        Assert.True(kept.Gone);
        Assert.Null(kept.Deleted);
        Assert.True(File.Exists(sim.HostPath(Folder + "/eboot.bin")));
        Assert.DoesNotContain(await games.TitlesAsync(limit.Token), title => title.TitleId == Id);
    }

    /// <summary>Thư mục gốc chứa thêm một game khác bên trong: không cho phép xoá nguồn để tránh mất game kia.</summary>
    [Fact]
    public async Task SourceAsync_BlocksDeleteWhenAnotherGameLivesInsideFolder()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        MakeGame(sim, Folder, Id);
        MakeGame(sim, Folder + "/nested", "PPSA55509");
        var games = new ConsoleGames(sim.Link);
        await games.AddAsync(Folder, limit.Token);

        var source = await games.SourceAsync(Id, limit.Token);
        Assert.Equal(SourceLock.Inside, source.Lock);
        Assert.False(source.CanDelete);
        Assert.Equal("protected", (await Assert.ThrowsAsync<HelperException>(() => games.RemoveAsync(Id, source, deleteSource: true, ct: limit.Token))).Code);
        Assert.True(File.Exists(sim.HostPath(Folder + "/nested/eboot.bin")));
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
