using System.Net;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Gói đã nằm trên PS5: tìm, đọc, cài. Bỏ qua khi máy này không dựng được bản giả lập của helper.</summary>
public sealed class ConsolePackagesTests
{
    private const string OnUsb = "/mnt/usb0/Gói game/Bản thử.pkg";

    private sealed class Observer<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private static CancellationTokenSource Deadline(int seconds = 40) => new(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalInstall_CancelDuringHandoverOrReusedId(bool cancel)
    {
        using var deadline = Deadline(5);
        using var user = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var link = new ConsoleLink("127.0.0.1", controlPort: ((IPEndPoint)server.LocalEndpoint).Port);
        using var game = new TestPackage();
        var package = game.Read() with { ConsolePath = OnUsb };
        var install = ConsolePackages.InstallAsync(link, package, false, null, user.Token, user.Token);

        async Task ReplyAsync(string command, string response, bool cancelNow = false)
        {
            using var peer = await server.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(peer.GetStream());
            Assert.StartsWith(command, await reader.ReadLineAsync(deadline.Token));
            if (cancelNow)
            {
                user.Cancel();
            }

            await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), deadline.Token);
        }

        await ReplyAsync("HELLO", $"OK\tversion={HelperPayload.Version}\tbuild={HelperPayload.Build}\tprotocol={HelperPayload.Protocol}");
        await ReplyAsync("LOCAL_INSTALL", "OK\tid=12", cancel);
        if (cancel)
        {
            var cleanup = ReplyAsync("LOCAL_CANCEL\t12", "OK");
            Assert.Same(cleanup, await Task.WhenAny(cleanup, install));
            await cleanup;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install);
        }
        else
        {
            await ReplyAsync("LOCAL_STATUS\t12", "OK\nINSTALL\tid=12\tpath=/data/other.pkg\tcontent_id=other\tstate=done\tverified=1");
            await Assert.ThrowsAsync<IOException>(() => install);
        }
    }

    private static void Put(ConsoleFilesSimulator sim, string localFile, string consolePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(sim.HostPath(consolePath))!);
        File.Copy(localFile, sim.HostPath(consolePath), overwrite: true);
    }

    [Fact]
    public async Task FindsPackagesOnEveryDriveAndReadsThem()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        using var game = new TestPackage();
        using var update = new TestPackage(flags: 0x40000000);
        using var ps4 = new TestPackage("CNT", 0x1A);
        Put(sim, game.Path, OnUsb);
        Put(sim, update.Path, "/data/pkg/Update.fpkg");
        Put(sim, ps4.Path, "/mnt/ext1/PS4.PKG");
        Put(sim, game.Path, "/user/patch/PPSA12345/patch.pkg");
        Put(sim, game.Path, "/mnt/ext1/user/app/PPSA12345/app.pkg");
        Put(sim, game.Path, "/data/._Hidden.pkg");
        Put(sim, game.Path, "/data/Image.ffpkg");

        var skipped = new List<BackupProblem>();
        var found = new List<InstallPackage>();
        await foreach (var package in ConsolePackages.FindAsync(sim.Link, new Observer<BackupProblem>(skipped.Add), limit.Token))
        {
            found.Add(package);
        }

        Assert.Equal(["/data/pkg/Update.fpkg", "/mnt/ext1/PS4.PKG", OnUsb], found.Select(p => p.ConsolePath!).Order(StringComparer.Ordinal));
        var one = found.Single(p => p.ConsolePath == OnUsb);
        // Cùng kết quả như đọc tệp ấy ở máy tính, chỉ khác nơi nằm.
        var local = game.Read();
        Assert.Equal("Bản thử.pkg", one.Path);
        Assert.Equal((local.ContentId, local.Size, local.Title, local.Version, local.Role, local.Platform), (one.ContentId, one.Size, one.Title, one.Version, one.Role, one.Platform));
        Assert.Equal(TestPackage.Icon, one.Icon);
        Assert.Equal(PackageRole.Patch, found.Single(p => p.ConsolePath!.EndsWith(".fpkg", StringComparison.Ordinal)).Role);
        Assert.Equal(SavePlatform.Ps4, found.Single(p => p.ConsolePath!.EndsWith(".PKG", StringComparison.Ordinal)).Platform);
        // Các gói rỗng có sẵn trong ổ giả: không làm hỏng lượt tìm, và được nêu lý do.
        Assert.Contains(skipped, p => p.Item == "/data/games/Old Game.pkg" && p.Reason.Length > 0);
        Assert.DoesNotContain(skipped, p => p.Item.Contains("/user/", StringComparison.Ordinal) || p.Item.Contains("._", StringComparison.Ordinal));

        await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ReadConsoleAsync(sim.Link, "/data/none.pkg", limit.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ReadConsoleAsync(sim.Link, "/data/games", limit.Token));
        File.WriteAllBytes(sim.HostPath("/data/cut.pkg"), File.ReadAllBytes(game.Path)[..(TestPackage.Offset + 100)]);
        Assert.Equal(Loc.T("Install.Truncated"), (await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ReadConsoleAsync(sim.Link, "/data/cut.pkg", limit.Token))).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstallsLikeAnyOtherPackage(bool delete)
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string> { ["PSVH_RATE"] = "4" });
        if (sim == null) return;
        using var limit = Deadline();
        using var file = new TestPackage(size: (30 << 20) + 13);
        Put(sim, file.Path, OnUsb);
        var package = await PkgProbe.ReadConsoleAsync(sim.Link, OnUsb, limit.Token);
        await using var installer = new PkgInstaller();
        Assert.Empty(await installer.CheckAsync(sim.Link, package, limit.Token));

        var progress = new List<InstallProgress>();
        var outcome = await installer.InstallAsync(sim.Link, package, delete, new Observer<InstallProgress>(progress.Add), limit.Token);

        Assert.True(outcome.Verified);
        Assert.Equal(delete, outcome.PackageDeleted);
        Assert.Equal(!delete, File.Exists(sim.HostPath(OnUsb)));
        Assert.True(File.ReadAllBytes(file.Path).AsSpan().SequenceEqual(File.ReadAllBytes(sim.HostPath("/user/app/PPSA12345/app.pkg"))));
        var stages = progress.Select(p => p.Stage).Distinct().ToList();
        Assert.Equal(InstallStage.Connecting, stages[0]);
        Assert.Equal(InstallStage.Done, stages[^1]);
        Assert.Contains(InstallStage.Streaming, stages);
        Assert.DoesNotContain(InstallStage.CheckingRoute, stages);
        Assert.Contains(progress, p => p is { Stage: InstallStage.Streaming, BytesPerSecond: > 0, Remaining: not null });
        Assert.Contains(InstallWarning.AlreadyInstalled, await installer.CheckAsync(sim.Link, package, limit.Token));
        var last = Assert.Single(await ConsolePackages.InstallsAsync(sim.Link, limit.Token));
        Assert.Equal((OnUsb, ConsoleInstallState.Done, false), (last.Path, last.State, last.IsRunning));
    }

    /// <summary>Bản update PS5 nằm trên ổ của máy: helper nhận ra nó đã vào game (máy không để lại patch.pkg) nên mới dám xoá gói.</summary>
    /// <summary>Gói PS4 nằm trên USB hay ổ của PS5: trước đây helper từ chối, dù cũng gói ấy gửi từ máy tính thì máy nhận.</summary>
    [Fact]
    public async Task Ps4PackageOnTheConsoleInstallsToo()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        using var game = new TestPackage("CNT", 0x1A);
        Put(sim, game.Path, OnUsb);
        var package = await PkgProbe.ReadConsoleAsync(sim.Link, OnUsb, limit.Token);
        Assert.Equal((SavePlatform.Ps4, "CUSA12345"), (package.Platform, package.TitleId));
        var outcome = await ConsolePackages.InstallAsync(sim.Link, package, false, null, limit.Token, limit.Token);
        Assert.True(outcome.Verified);
        Assert.Equal(File.ReadAllBytes(game.Path), File.ReadAllBytes(sim.HostPath("/user/app/CUSA12345/app.pkg")));
    }

    [Fact]
    public async Task UpdateOnTheConsoleIsConfirmedAndThenDeleted()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        using var game = new TestPackage();
        using var file = new TestPackage(flags: 0x40000000, version: "01.010.003", installsOver: "01.010.002", size: (3 << 20) + 5);
        Put(sim, game.Path, "/user/app/PPSA12345/app.pkg");
        var meta = sim.HostPath("/user/appmeta/PPSA12345/param.json");
        Directory.CreateDirectory(Path.GetDirectoryName(meta)!);
        File.WriteAllText(meta, "{\"contentVersion\":\"01.010.002\"}");
        Put(sim, file.Path, OnUsb);
        var package = await PkgProbe.ReadConsoleAsync(sim.Link, OnUsb, limit.Token);
        Assert.Equal("01.010.002", package.InstallsOver);
        await using var installer = new PkgInstaller();
        Assert.Empty(await installer.CheckAsync(sim.Link, package, limit.Token));

        var outcome = await installer.InstallAsync(sim.Link, package, true, null, limit.Token);

        Assert.True(outcome.Verified);
        Assert.True(outcome.PackageDeleted);
        Assert.False(File.Exists(sim.HostPath(OnUsb)));
        Assert.Equal("01.010.003", (await sim.Link.Client.TitleAsync("PPSA12345", ct: limit.Token)).Version);
    }

    [Fact]
    public async Task ClosingTheAppLeavesTheInstallRunningButCancellingStopsIt()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string> { ["PSVH_RATE"] = "5" });
        if (sim == null) return;
        using var limit = Deadline();
        using var file = new TestPackage(size: 24 << 20);
        Put(sim, file.Path, OnUsb);
        var package = await PkgProbe.ReadConsoleAsync(sim.Link, OnUsb, limit.Token);

        async Task<(Task<InstallOutcome> Install, PkgInstaller Installer)> StartAsync(CancellationToken ct)
        {
            var moving = new TaskCompletionSource();
            var installer = new PkgInstaller();
            var install = installer.InstallAsync(sim.Link, package, new Observer<InstallProgress>(p =>
            {
                if (p is { Stage: InstallStage.Streaming, Bytes: > 0 }) moving.TrySetResult();
            }), ct);
            await Task.WhenAny(moving.Task, install).WaitAsync(limit.Token);
            return (install, installer);
        }

        using var cancel = new CancellationTokenSource();
        var (cancelled, first) = await StartAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await first.DisposeAsync();
        ConsoleInstall stopped;
        while ((stopped = (await ConsolePackages.InstallsAsync(sim.Link, limit.Token))[0]).IsRunning) await Task.Delay(50, limit.Token);
        Assert.Equal((ConsoleInstallState.Failed, Loc.T("Ps5.Error.pkg_cancelled")), (stopped.State, stopped.Error));
        Assert.False(File.Exists(sim.HostPath("/user/app/PPSA12345/app.pkg")));

        var (left, second) = await StartAsync(CancellationToken.None);
        await second.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        var running = (await ConsolePackages.InstallsAsync(sim.Link, limit.Token))[0];
        Assert.True(running.IsRunning);
        // Mở lại ứng dụng và cài đúng gói đó: theo dõi tiếp lượt đang chạy, không cài hai lần.
        await using var again = new PkgInstaller();
        Assert.True((await again.InstallAsync(sim.Link, package, null, limit.Token)).Verified);
        Assert.Equal(running.Id, (await ConsolePackages.InstallsAsync(sim.Link, limit.Token))[0].Id);
        await ConsolePackages.CancelInstallAsync(sim.Link, running, limit.Token);
    }

    [Fact]
    public async Task PulledDriveAndLostConsoleEndInAClearError()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string> { ["PSVH_RATE"] = "4" });
        if (sim == null) return;
        using var limit = Deadline();
        using var file = new TestPackage(size: 40 << 20);
        Put(sim, file.Path, OnUsb);
        var package = await PkgProbe.ReadConsoleAsync(sim.Link, OnUsb, limit.Token);
        await using var installer = new PkgInstaller();

        var pulled = false;
        var error = await Assert.ThrowsAsync<HelperException>(() => installer.InstallAsync(sim.Link, package, new Observer<InstallProgress>(p =>
        {
            if (p.Bytes > 0 && !pulled)
            {
                pulled = true;
                Directory.Move(sim.HostPath("/mnt/usb0"), sim.HostPath("/pulled"));
            }
        }), limit.Token));
        Assert.Equal("pkg_gone", error.Code);
        Assert.StartsWith(Loc.F("Ps5.Error.pkg_gone", string.Empty).Trim(), error.Message, StringComparison.Ordinal);

        Directory.Move(sim.HostPath("/pulled"), sim.HostPath("/mnt/usb0"));
        var before = ConsolePackages.LostContactLimit;
        ConsolePackages.LostContactLimit = TimeSpan.FromSeconds(1);
        try
        {
            var lost = await Assert.ThrowsAsync<IOException>(() => installer.InstallAsync(sim.Link, package, new Observer<InstallProgress>(p =>
            {
                if (p.Bytes > 0) sim.KillNow();
            }), limit.Token));
            Assert.Equal(Loc.F("ConsolePkg.LostContact", "127.0.0.1"), lost.Message);
        }
        finally
        {
            ConsolePackages.LostContactLimit = before;
        }
    }

    [Fact]
    public async Task RefusesATitleThatRunsFromAFolder()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim == null) return;
        using var limit = Deadline();
        using var file = new TestPackage();
        Put(sim, file.Path, OnUsb);
        ConsoleGamesTests.MakeGame(sim, "/data/homebrew/Game", "PPSA12345");
        await new ConsoleGames(sim.Link).AddAsync("/data/homebrew/Game", limit.Token);
        await using var installer = new PkgInstaller();
        foreach (var package in new[] { file.Read(), await PkgProbe.ReadConsoleAsync(sim.Link, OnUsb, limit.Token) })
        {
            Assert.Contains(InstallWarning.AddedFromFolder, await installer.CheckAsync(sim.Link, package, limit.Token));
            var error = await Assert.ThrowsAsync<HelperException>(() => installer.InstallAsync(sim.Link, package, null, limit.Token));
            Assert.Equal(("game_folder", Loc.F("Ps5.Error.game_folder", "/data/homebrew/Game")), (error.Code, error.Message));
        }

        Assert.Equal(ConsoleGameState.Ready, Assert.Single(await new ConsoleGames(sim.Link).ListAsync(limit.Token)).State);
    }

    [Theory]
    [InlineData("/user/app/PPSA12345/app.pkg", true)]
    [InlineData("/mnt/ext0/user/patch/PPSA12345/patch.pkg", true)]
    [InlineData("/mnt/ext1/user/addcont/PPSA12345/A/ac.pkg", true)]
    [InlineData("/user/bgft/task/1/x.pkg", true)]
    [InlineData("/user/data/pkg/x.pkg", false)]
    [InlineData("/mnt/usb0/user/app/x.pkg", false)]
    [InlineData("/mnt/ext1/x.pkg", false)]
    [InlineData("/data/app/x.pkg", false)]
    public void KnowsWhatSonyKeeps(string path, bool kept) => Assert.Equal(kept, ConsolePackages.IsKeptBySony(path));
}
