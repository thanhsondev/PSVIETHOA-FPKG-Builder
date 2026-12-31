using PsViethoa.FpkgBuilder.Core.Localization;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed class PkgInstallerTests
{
    private sealed class Observer<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(25));

    [Theory]
    [InlineData(0x20, 0, "app/PPSA12345/app.pkg")]
    [InlineData(0x20, 0x40000000, "patch/PPSA12345/patch.pkg")]
    [InlineData(0x21, 0, "addcont/PPSA12345/ABCDEFGHIJKLMNOP/ac.pkg")]
    public async Task InstallsAndConfirmsTheRightPart(uint type, uint flags, string destination)
    {
        await using var sim = await HelperSimulator.Start();
        if (sim == null) return;
        using var file = new TestPackage(type: type, flags: flags, size: (35 << 20) + 13);
        using var timeout = Deadline();
        var package = file.Read();
        await using var installer = new PkgInstaller();
        Assert.Empty(await installer.CheckAsync(sim.Link, package, timeout.Token));
        var stages = new List<InstallStage>();
        var outcome = await installer.InstallAsync(sim.Link, package, new Observer<InstallProgress>(p => stages.Add(p.Stage)), timeout.Token);
        Assert.True(outcome.Verified, sim.Log);
        Assert.Equal(package, outcome.Package);
        Assert.Contains(InstallStage.Connecting, stages);
        Assert.Contains(InstallStage.CheckingRoute, stages);
        Assert.Contains(InstallStage.HandingOver, stages);
        Assert.Contains(InstallStage.Streaming, stages);
        Assert.Contains(InstallStage.Finishing, stages);
        Assert.Equal(InstallStage.Done, stages.Last());
        Assert.Contains("[sony] icon -> 200", sim.Log);
        Assert.Contains("[sony] crc -> 404", sim.Log);
        Assert.Contains(TestPackage.Title, sim.Log);
        var actual = File.ReadAllBytes(Path.Combine(sim.Root, "user", destination));
        Assert.True(File.ReadAllBytes(package.Path).AsSpan().SequenceEqual(actual));
        var status = await sim.Client.TitleAsync(package.TitleId, package.Label, timeout.Token);
        Assert.Equal(package.ContentId, (status.Base ?? status.Patch ?? status.Addon)?.ContentId);
        if (package.Role != PackageRole.Patch)
        {
            Assert.Contains(InstallWarning.AlreadyInstalled, await installer.CheckAsync(sim.Link, package, timeout.Token));
        }
    }

    [Fact]
    public void EveryWarningHasItsWordsOnThePageAndInTheCli()
    {
        var language = Loc.Current.Language;
        try
        {
            foreach (var code in new[] { "vi", "en" })
            {
                Loc.Current.SetLanguage(code);
                foreach (var warning in Enum.GetValues<InstallWarning>().Where(value => value != InstallWarning.None))
                {
                    Assert.NotEqual("Install.Warning." + warning, Loc.T("Install.Warning." + warning));
                    Assert.NotEqual("InstallPage.Warn." + warning, Loc.T("InstallPage.Warn." + warning));
                }
            }
        }
        finally
        {
            Loc.Current.SetLanguage(language);
        }
    }

    [Fact]
    public async Task PartialHelperReplyDoesNotCountAsSuccess()
    {
        await using var sim = await HelperSimulator.Start(missing: true);
        if (sim == null) return;
        using var timeout = Deadline();
        using var listener = new TcpListener(IPAddress.Loopback, sim.ControlPort);
        listener.Start();
        var hello = sim.Client.HelloAsync(timeout.Token);
        using (var connection = await listener.AcceptTcpClientAsync(timeout.Token))
        {
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.Equal("HELLO", await reader.ReadLineAsync(timeout.Token));
            await stream.WriteAsync("OK\tversion=1.0.0\tprotocol=1"u8.ToArray(), timeout.Token);
        }
        await Assert.ThrowsAsync<IOException>(() => hello);
    }

    [Fact]
    public async Task WarnsAboutRunningGameOldUpdateMissingBaseAndSpace()
    {
        using var file = new TestPackage();
        var package = file.Read();
        await using var sim = await HelperSimulator.Start(root =>
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "user", "app", package.TitleId));
            File.Copy(file.Path, Path.Combine(game.FullName, "app.pkg"));
            var meta = Directory.CreateDirectory(Path.Combine(root, "user", "appmeta", package.TitleId));
            File.WriteAllText(Path.Combine(meta.FullName, "param.json"), "{\"contentVersion\":\"01.010.003\"}");
        });
        if (sim == null) return;
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        await sim.Client.LaunchAsync(package.TitleId, timeout.Token);
        var warnings = await installer.CheckAsync(sim.Link, package with { Role = PackageRole.Patch, Size = 200L << 30 }, timeout.Token);
        Assert.Contains(InstallWarning.UpdateNotNewer, warnings);
        Assert.Contains(InstallWarning.Running, warnings);
        Assert.Contains(InstallWarning.LowSpace, warnings);
        var ps4 = package with { ContentId = TestPackage.Ps4Id, Platform = SavePlatform.Ps4, Role = PackageRole.Addon };
        Assert.Equal([InstallWarning.BaseMissing], await installer.CheckAsync(sim.Link, ps4, timeout.Token));
    }

    /// <summary>Máy đã có game này: gói gốc và tệp mô tả ghi phiên bản đang chạy.</summary>
    private static void Installed(string root, TestPackage game, string version)
    {
        var app = Directory.CreateDirectory(Path.Combine(root, "user", "app", "PPSA12345"));
        File.Copy(game.Path, Path.Combine(app.FullName, "app.pkg"));
        var meta = Directory.CreateDirectory(Path.Combine(root, "user", "appmeta", "PPSA12345"));
        File.WriteAllText(Path.Combine(meta.FullName, "param.json"), "{\"contentVersion\":\"" + version + "\"}");
    }

    /// <summary>PS5 nhập bản update vào gói gốc, không ghi riêng nó: phải nhận ra bằng phiên bản của game, không được đợi hết giờ rồi báo chưa xác nhận.</summary>
    [Fact]
    public async Task Ps5UpdateIsConfirmedByTheVersionOfTheGame()
    {
        using var game = new TestPackage();
        await using var sim = await HelperSimulator.Start(root => Installed(root, game, "01.010.002"));
        if (sim == null) return;
        using var file = new TestPackage(flags: 0x40000000, version: "01.010.003", installsOver: "01.010.002", size: (3 << 20) + 5);
        using var timeout = Deadline();
        var update = file.Read();
        Assert.Equal((PackageRole.Patch, "01.010.003", "01.010.002"), (update.Role, update.Version, update.InstallsOver));
        await using var installer = new PkgInstaller();
        Assert.Empty(await installer.CheckAsync(sim.Link, update, timeout.Token));
        var outcome = await installer.InstallAsync(sim.Link, update, null, timeout.Token);
        Assert.True(outcome.Verified, sim.Log);
        var status = await sim.Client.TitleAsync("PPSA12345", ct: timeout.Token);
        Assert.Equal("01.010.003", status.Version);
        Assert.NotNull(status.Base);
        Assert.Null(status.Patch);
        // Giờ máy ở 01.010.003: cài lại đúng bản đó sẽ bị từ chối, và app nói trước điều đó.
        Assert.Equal([InstallWarning.UpdateOtherVersion], await installer.CheckAsync(sim.Link, update, timeout.Token));
    }

    [Theory]
    [InlineData("01.010.002", "01.010.002", null)]
    [InlineData("01.010.001", "01.010.002", InstallWarning.UpdateOtherVersion)]
    [InlineData("01.010.004", "01.010.002", InstallWarning.UpdateOtherVersion)]
    [InlineData(null, "01.010.002", InstallWarning.BaseMissing)]
    public async Task SaysWhenAPs5UpdateDoesNotFitWhatIsInstalled(string? installed, string installsOver, InstallWarning? expected)
    {
        using var game = new TestPackage();
        await using var sim = await HelperSimulator.Start(root =>
        {
            if (installed != null) Installed(root, game, installed);
        });
        if (sim == null) return;
        using var file = new TestPackage(flags: 0x40000000, version: "01.010.003", installsOver: installsOver);
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        Assert.Equal(expected == null ? [] : [expected.Value], await installer.CheckAsync(sim.Link, file.Read(), timeout.Token));
    }

    /// <summary>
    /// Tệp gói đủ trên ổ rồi máy mới đóng lượt cài, khoảng một giây sau. Bản update tới trong lúc ấy làm máy huỷ lượt cài gốc và game kẹt (đã dựng lại trên PS5
    /// thật, máy giả lập làm y như vậy): phải đợi máy đóng xong mới coi là đã cài và mới giao gói sau.
    /// </summary>
    [Fact]
    public async Task UpdateRightAfterTheBaseGameWaitsUntilTheConsoleHasClosedTheInstall()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_CLOSE_MS"] = "1500" });
        if (sim == null) return;
        using var game = new TestPackage("CNT", 0x1A, size: 3 << 20);
        using var file = new TestPackage("CNT", 0x1A, flags: 0x40000000, size: 1 << 20);
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        var watch = Stopwatch.StartNew();
        Assert.True((await installer.InstallAsync(sim.Link, game.Read(), null, timeout.Token)).Verified, sim.Log);
        Assert.True(watch.Elapsed > TimeSpan.FromSeconds(1.4), "Báo xong khi máy chưa đóng lượt cài.");
        var closed = await sim.Client.TitleAsync("CUSA12345", ct: timeout.Token);
        Assert.True(closed.Task is { IsClosed: true, Error: 0 });
        Assert.True((await installer.InstallAsync(sim.Link, file.Read(), null, timeout.Token)).Verified, sim.Log);
        var status = await sim.Client.TitleAsync("CUSA12345", ct: timeout.Token);
        Assert.NotNull(status.Patch);
        Assert.True(status.Task!.Id > closed.Task!.Id);
        Assert.DoesNotContain("is stuck", sim.Log);
        await sim.Client.LaunchAsync("CUSA12345", timeout.Token);
    }

    /// <summary>Ai gửi lệnh cũng vậy (trang trên PS5, bản app khác): chính helper giữ gói sau lại tới khi máy đóng xong lượt trước.</summary>
    [Fact]
    public async Task HelperHoldsAPackageBackWhileTheConsoleClosesTheLastOne()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_CLOSE_MS"] = "2000" });
        if (sim == null) return;
        using var game = new TestPackage("CNT", 0x1A, size: 1 << 20);
        using var file = new TestPackage("CNT", 0x1A, flags: 0x40000000, size: 1 << 20);
        using var timeout = Deadline();
        await using var server = new PkgStreamServer();
        using var first = server.Serve(game.Read(), sim.Link.Host);
        using var second = server.Serve(file.Read(), sim.Link.Host);
        await sim.Client.InstallAsync(first.Url, "a", first.IconUrl, TimeSpan.FromSeconds(20), timeout.Token);
        TitleStatus status;
        while ((status = await sim.Client.TitleAsync("CUSA12345", ct: timeout.Token)).Base == null) await Task.Delay(30, timeout.Token);
        Assert.False(status.Task!.IsClosed);
        await sim.Client.InstallAsync(second.Url, "b", second.IconUrl, TimeSpan.FromSeconds(20), timeout.Token);
        Assert.DoesNotContain("is stuck", sim.Log);
        await sim.Client.LaunchAsync("CUSA12345", timeout.Token);
    }

    /// <summary>Firmware không có danh sách tải xuống kiểu này: vẫn nhận ra gói đã cài qua tệp, như trước.</summary>
    [Fact]
    public async Task WithoutTheDownloadListTheFileIsEnough()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_NO_TASKS"] = "1" });
        if (sim == null) return;
        using var game = new TestPackage("CNT", 0x1A, size: 1 << 20);
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        Assert.True((await installer.InstallAsync(sim.Link, game.Read(), null, timeout.Token)).Verified, sim.Log);
        Assert.Null((await sim.Client.TitleAsync("CUSA12345", ct: timeout.Token)).Task);
    }

    /// <summary>Máy nhận đủ dữ liệu rồi mới báo hỏng: nói đúng mã của Sony trong vài giây, không đợi hết giờ rồi bảo "chưa xác nhận được".</summary>
    [Fact]
    public async Task FailureAfterTheDownloadIsReportedWithSonysCode()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_LATE_FAIL"] = "80B21605" });
        if (sim == null) return;
        using var game = new TestPackage(size: 1 << 20);
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        var ex = await Assert.ThrowsAsync<HelperException>(() => installer.InstallAsync(sim.Link, game.Read(), null, timeout.Token));
        Assert.Equal(0x80B21605u, ex.SonyCode);
    }

    /// <summary>Lượt tải bị xoá trong mục Tải xuống của máy, hoặc máy bỏ cuộc giữa chừng: không còn gì tới nữa, phải nói ra thay vì đợi mãi và giữ cả hàng đợi.</summary>
    [Theory]
    [InlineData("PSVH_DROP_AT", "pkg_dropped", 0u)]
    [InlineData("PSVH_BREAK_AT", "sony", 0x80431068u)]
    public async Task DownloadTheConsoleGaveUpIsReportedInsteadOfWaitingForever(string how, string code, uint sony)
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { [how] = "9000000", ["PSVH_RATE"] = "8" });
        if (sim == null) return;
        using var game = new TestPackage(size: 40 << 20);
        using var timeout = Deadline();
        await using var installer = new PkgInstaller { QuietLimit = TimeSpan.FromSeconds(1.5) };
        var ex = await Assert.ThrowsAsync<HelperException>(() => installer.InstallAsync(sim.Link, game.Read(), null, timeout.Token));
        Assert.Equal((code, sony == 0 ? (uint?)null : sony), (ex.Code, ex.SonyCode));
    }

    /// <summary>Máy ngừng xin dữ liệu mà lượt tải vẫn còn đó (người dùng bấm tạm dừng, máy nghỉ): không được coi là hỏng.</summary>
    [Fact]
    public async Task DownloadThatOnlyRestsIsNotGivenUp()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_REST_AT"] = "9000000", ["PSVH_REST_MS"] = "7000" });
        if (sim == null) return;
        using var game = new TestPackage(size: 40 << 20);
        using var timeout = Deadline();
        await using var installer = new PkgInstaller { QuietLimit = TimeSpan.FromSeconds(1) };
        var stages = new List<InstallStage>();
        Assert.True((await installer.InstallAsync(sim.Link, game.Read(), new Observer<InstallProgress>(p => stages.Add(p.Stage)), timeout.Token)).Verified, sim.Log);
        Assert.Contains(InstallStage.Paused, stages);
    }

    [Fact]
    public async Task RefusalPropagatesSonyCodeWithoutRetry()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_FAIL"] = "80B21104" });
        if (sim == null) return;
        using var file = new TestPackage();
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        var ex = await Assert.ThrowsAsync<HelperException>(() => installer.InstallAsync(sim.Link, file.Read(), null, timeout.Token));
        Assert.Equal(0x80B21104u, ex.SonyCode);
        Assert.False(ex.IsConsoleNetworkError);
        Assert.Equal(0, sim.PayloadsReceived);
        Assert.Null((await sim.Client.TitleAsync("PPSA12345", ct: timeout.Token)).Base);
    }

    [Fact]
    public async Task NetworkRefusalRestartsAndRetriesOnce()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string>
        {
            ["PSVH_FAIL"] = "80431068", ["PSVH_FAIL_TIMES"] = "1",
        });
        if (sim == null) return;
        using var file = new TestPackage();
        using var timeout = Deadline();
        await using var installer = new PkgInstaller();
        var stages = new List<InstallStage>();
        var outcome = await installer.InstallAsync(sim.Link, file.Read(), new Observer<InstallProgress>(p => stages.Add(p.Stage)), timeout.Token);
        Assert.True(outcome.Verified, sim.Log);
        Assert.Equal(1, sim.PayloadsReceived);
        Assert.Equal(2, stages.Count(s => s == InstallStage.HandingOver));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadsMissingOrReplacesOldHelperOnlyOnce(bool old)
    {
        await using var sim = await HelperSimulator.Start(missing: !old, old: old);
        if (sim == null) return;
        using var timeout = Deadline();
        var before = await sim.Link.ProbeAsync(timeout.Token);
        Assert.Equal(old ? ConsoleState.OtherHelper : ConsoleState.NoHelper, before.State);
        Assert.Equal(0, sim.PayloadsReceived);
        var calls = Enumerable.Range(0, 4).Select(_ => sim.Link.EnsureAsync(ct: timeout.Token));
        var replies = await Task.WhenAll(calls);
        Assert.All(replies, hello => Assert.Equal(HelperPayload.Version, hello.Version));
        Assert.Equal(sim.FtpPort, sim.Link.Ftp.Port);
        Assert.Equal(old, sim.OldStopped);
        Assert.Equal(1, sim.PayloadsReceived);
    }

    [Fact]
    public async Task CancellationMidwayInterruptsTheDownload()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_RATE"] = "3" });
        if (sim == null) return;
        using var file = new TestPackage(size: 48 << 20);
        using var timeout = Deadline();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var installer = new PkgInstaller();
        var progress = new List<InstallProgress>();
        var observer = new Observer<InstallProgress>(p =>
        {
            progress.Add(p);
            if (p.BytesPerSecond > 0 && p.Bytes > 0 && p.Bytes < p.Total)
            {
                cancel.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installer.InstallAsync(sim.Link, file.Read(), observer, cancel.Token));
        Assert.False(timeout.IsCancellationRequested);
        Assert.Contains(progress, p => p.Stage == InstallStage.Streaming && p.Remaining > TimeSpan.Zero);
        Assert.DoesNotContain(progress, p => p.Stage == InstallStage.Done);
        while (!sim.Log.Contains("[sony] download failed"))
        {
            await Task.Delay(50, timeout.Token);
        }
        Assert.Null((await sim.Client.TitleAsync("PPSA12345", ct: timeout.Token)).Base);
    }

    [Fact]
    public async Task ConcurrentInstallersSerializeHandoversForOneConsole()
    {
        await using var sim = await HelperSimulator.Start(environment: new Dictionary<string, string> { ["PSVH_SLOW_MS"] = "400" });
        if (sim == null) return;
        using var first = new TestPackage();
        using var second = new TestPackage(id: TestPackage.Id.Replace("12345", "12346"));
        using var timeout = Deadline();
        await using var a = new PkgInstaller();
        await using var b = new PkgInstaller();
        var starts = new List<long>();
        var watch = Stopwatch.StartNew();
        var progress = new Observer<InstallProgress>(p =>
        {
            if (p.Stage == InstallStage.HandingOver)
            {
                lock (starts) starts.Add(watch.ElapsedMilliseconds);
            }
        });
        var link = new ConsoleLink(sim.Host, sim.LoaderPort, sim.Port);
        var results = await Task.WhenAll(a.InstallAsync(sim.Link, first.Read(), progress, timeout.Token),
            b.InstallAsync(link, second.Read(), progress, timeout.Token));
        Assert.All(results, outcome => Assert.True(outcome.Verified));
        Assert.Equal(2, starts.Count);
        Assert.True(starts[1] - starts[0] >= 350);
    }
}
