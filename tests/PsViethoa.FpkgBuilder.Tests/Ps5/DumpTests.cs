using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Các bài thử cho <see cref="ConsoleDump"/> (lệnh <c>DUMP_*</c> của helper và kéo thẳng về máy tính).
/// Tự bỏ qua trên Windows hoặc khi thiếu trình dịch C, giống các bài <c>Ps5/*</c> khác.
/// </summary>
public sealed class DumpTests : IDisposable
{
    private const string TitleId = "PPSA77701";
    private const string OtherTitleId = "PPSA88802";
    private const string DlcName = "UP0001-PPSA77701_00-DLC0000000000001-ac";
    private const string DlcLabel = "DLC0000000000001";
    private const string UsbDest = "/mnt/usb0/psviethoa-dump";

    private readonly string _localRoot = Path.Combine(Path.GetTempPath(), "psvh-dump-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_localRoot))
        {
            Directory.Delete(_localRoot, recursive: true);
        }
    }

    private static CancellationTokenSource Deadline(int seconds = 60) => new(TimeSpan.FromSeconds(seconds));

    // ── 1. Kiểm tra trước ───────────────────────────────────────────────────

    [Fact]
    public async Task CheckAsync_ReportsFirmwareDecryptStatusSizesAndExistingFolder()
    {
        await using var sim = await DumpHost.StartAsync(root =>
        {
            PopulateGame(root, TitleId, includeAddon: true);
            PopulateGame(root, OtherTitleId, includeAddon: false);
        });
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);

        // Chưa truyền thư mục đích.
        var noFolder = await dump.CheckAsync(TitleId, null, limit.Token);
        Assert.Equal("10.20", noFolder.Firmware);
        Assert.True(noFolder.CanDecrypt);
        Assert.False(noFolder.IsOpen);
        Assert.Equal(string.Empty, noFolder.Running);
        Assert.True(noFolder.AppBytes > 0);
        Assert.Equal(0, noFolder.PatchBytes);
        Assert.True(noFolder.AddonBytes > 0);
        Assert.Null(noFolder.Path);
        Assert.Null(noFolder.FreeBytes);
        Assert.Equal(DumpFound.None, noFolder.Found);

        // Có thư mục đích trên USB.
        var withFolder = await dump.CheckAsync(TitleId, UsbDest, limit.Token);
        Assert.Equal($"{UsbDest}/{TitleId}-app", withFolder.Path);
        Assert.True(withFolder.FreeBytes is > 0);
        Assert.Equal(DumpFound.None, withFolder.Found);

        // Tạo sẵn thư mục dở dang -> Unfinished; xoá dấu -> Done.
        var outDir = HostPath(sim.Root, $"{UsbDest}/{TitleId}-app");
        Directory.CreateDirectory(outDir);
        await File.WriteAllTextAsync(Path.Combine(outDir, "dump-incomplete.txt"), "incomplete", limit.Token);
        Assert.Equal(DumpFound.Unfinished, (await dump.CheckAsync(TitleId, UsbDest, limit.Token)).Found);

        File.Delete(Path.Combine(outDir, "dump-incomplete.txt"));
        Assert.Equal(DumpFound.Done, (await dump.CheckAsync(TitleId, UsbDest, limit.Token)).Found);

        // Mở game khác -> Running báo đúng mã game đó.
        await sim.Client.LaunchAsync(OtherTitleId, limit.Token);
        var otherOpen = await dump.CheckAsync(TitleId, UsbDest, limit.Token);
        Assert.False(otherOpen.IsOpen);
        Assert.Equal(OtherTitleId, otherOpen.Running);
    }

    [Fact]
    public async Task CheckAsync_OnFirmware14_CannotDecrypt()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId),
            new Dictionary<string, string> { ["PSVH_FW"] = "14000000" });
        if (sim is null) return;
        using var limit = Deadline();

        var check = await new ConsoleDump(sim.Link).CheckAsync(TitleId, UsbDest, limit.Token);
        Assert.False(check.CanDecrypt);
    }

    // ── 2. Dump ra USB ──────────────────────────────────────────────────────

    [Fact]
    public async Task ToConsoleAsync_DumpsGameWithDecryptAndAddonsToUsb()
    {
        GameFixture? game = null;
        await using var sim = await DumpHost.StartAsync(root => game = PopulateGame(root, TitleId, includeAddon: true));
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        var events = new ConcurrentQueue<DumpProgress>();
        var result = await dump.ToConsoleAsync(
            TitleId,
            UsbDest,
            new DumpOptions(Addons: true, Decrypt: true),
            new SyncProgress<DumpProgress>(events.Enqueue),
            limit.Token);

        Assert.Equal($"{UsbDest}/{TitleId}-app", result.Path);
        Assert.Equal(1, result.Decrypted);
        Assert.Equal(0, result.DecryptFailed);
        Assert.False(result.DecryptSkipped);
        Assert.Equal(1, result.Plain);
        Assert.Equal(0, result.Missing);
        Assert.Equal(0, result.MissingBytes);
        Assert.Equal([DlcName], result.Addons);
        Assert.Contains(events, e => e.State == DumpState.Done);

        var outApp = HostPath(sim.Root, result.Path);
        Assert.False(File.Exists(Path.Combine(outApp, "dump-incomplete.txt")));
        Assert.False(File.Exists(Path.Combine(outApp, "dump-info.json")));
        Assert.Equal(game!.PlainElf, await File.ReadAllBytesAsync(Path.Combine(outApp, "decrypted", "eboot.bin"), limit.Token));
        Assert.Equal(game.BigData, await File.ReadAllBytesAsync(Path.Combine(outApp, "data", "big.bin"), limit.Token));
        Assert.Equal("xin chao", await File.ReadAllTextAsync(Path.Combine(outApp, "data", "a", "b", "nho.txt"), limit.Token));
        Assert.Equal(game.PlainSelf, await File.ReadAllBytesAsync(Path.Combine(outApp, "fakelib", "libSceX.sprx"), limit.Token));
        Assert.Equal(game.IconPng, await File.ReadAllBytesAsync(Path.Combine(outApp, "sce_sys", "icon0.png"), limit.Token));
        // eboot.bin đã ký giả (magic SELF Prospero, không còn giống bản mã hoá gốc).
        var fself = await File.ReadAllBytesAsync(Path.Combine(outApp, "eboot.bin"), limit.Token);
        Assert.Equal(0xEEF51454u, BinaryPrimitives.ReadUInt32LittleEndian(fself));
        Assert.NotEqual(game.EncryptedSelf, fself);

        var outDlc = HostPath(sim.Root, $"{UsbDest}/{DlcName}");
        Assert.Equal(game.DlcData, await File.ReadAllBytesAsync(Path.Combine(outDlc, "dlc_data", "pack.bin"), limit.Token));
        Assert.Equal(game.DlcIcon, await File.ReadAllBytesAsync(Path.Combine(outDlc, "sce_sys", "icon0.png"), limit.Token));

        // Đã xong: CheckAsync báo Done, dump lại lần nữa báo "exists".
        Assert.Equal(DumpFound.Done, (await dump.CheckAsync(TitleId, UsbDest, limit.Token)).Found);
        var exists = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToConsoleAsync(TitleId, UsbDest, new DumpOptions(Addons: true, Decrypt: true), null, limit.Token));
        Assert.Equal("exists", exists.Code);
    }

    // ── 3. Hết chỗ trống ────────────────────────────────────────────────────

    [Fact]
    public async Task ToConsoleAsync_WhenUsbHasNoSpace_ThrowsNoSpaceWithTwoNumbers()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId),
            new Dictionary<string, string> { ["PSVH_USB_FREE"] = "1048576" }); // chỉ 1 MiB
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        var ex = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToConsoleAsync(TitleId, UsbDest, new DumpOptions(Addons: false, Decrypt: true), null, limit.Token));

        Assert.Equal("no_space", ex.Code);
        var nums = ex.Detail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, nums.Length);
        Assert.True(long.TryParse(nums[0], CultureInfo.InvariantCulture, out var need) && need > 0);
        Assert.True(long.TryParse(nums[1], CultureInfo.InvariantCulture, out var avail) && avail >= 0 && need > avail);
    }

    [Fact]
    public async Task ToComputerAsync_WhenLocalDiskHasNoSpace_ThrowsNoSpaceAndDropsStage()
    {
        await using var sim = await DumpHost.StartAsync(root => PopulateGame(root, TitleId));
        if (sim is null) return;
        using var limit = Deadline();

        var localDir = CreateLocalSubdir("nospace");
        var dump = new ConsoleDump(sim.Link) { LocalFreeSpace = _ => 1024 };

        var ex = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToComputerAsync(TitleId, localDir, new DumpOptions(Addons: false, Decrypt: false), null, limit.Token));

        Assert.Equal("no_space", ex.Code);
        var nums = ex.Detail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, nums.Length);
        Assert.True(long.Parse(nums[0], CultureInfo.InvariantCulture) > 1024);
        Assert.Equal(1024L, long.Parse(nums[1], CultureInfo.InvariantCulture));
        // Lỗi giữa chừng phải DUMP_DROP dọn stage và không tạo thư mục đích.
        Assert.False(Directory.Exists(Path.Combine(localDir, TitleId + "-app")));
        Assert.False(Directory.Exists(HostPath(sim.Root, "/data/psviethoa/helper/dump-stage")));
    }

    // ── 4. Game khác đang chạy ──────────────────────────────────────────────

    [Fact]
    public async Task Start_WhenAnotherGameIsRunning_ThrowsOtherRunningWithTitleId()
    {
        await using var sim = await DumpHost.StartAsync(root =>
        {
            PopulateGame(root, TitleId);
            PopulateGame(root, OtherTitleId);
        });
        if (sim is null) return;
        using var limit = Deadline();

        await sim.Client.LaunchAsync(OtherTitleId, limit.Token);
        var dump = new ConsoleDump(sim.Link);

        var exConsole = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToConsoleAsync(TitleId, UsbDest, new DumpOptions(Addons: false, Decrypt: false), null, limit.Token));
        Assert.Equal("other_running", exConsole.Code);
        Assert.Equal(OtherTitleId, exConsole.Detail);

        var exComputer = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToComputerAsync(TitleId, CreateLocalSubdir("other"), new DumpOptions(Addons: false, Decrypt: false), null, limit.Token));
        Assert.Equal("other_running", exComputer.Code);
        Assert.Equal(OtherTitleId, exComputer.Detail);
    }

    // ── 5. Huỷ rồi chạy tiếp (ra USB) ──────────────────────────────────────

    [Fact]
    public async Task ToConsoleAsync_CancelThenResume_KeepsProgressAndFinishesCleanly()
    {
        GameFixture? game = null;
        await using var sim = await DumpHost.StartAsync(
            root => game = PopulateGame(root, TitleId, bigSizeBytes: 6 << 20),
            new Dictionary<string, string>
            {
                ["PSVH_DUMP_SLOW"] = "60",
                ["PSVH_DUMP_SMALL"] = "65536",
            });
        if (sim is null) return;
        using var limit = Deadline(90);

        // Chép thêm một tệp lớn thứ hai để chắc chắn có tệp xong trước khi bị huỷ.
        var extraBytes = MakeDeterministicBytes(1 << 20, seed: 42);
        var mnt = HostPath(sim.Root, $"/sim/{TitleId}/pfsmnt/{TitleId}-app0");
        await File.WriteAllBytesAsync(Path.Combine(mnt, "data", "a_first.bin"), extraBytes, limit.Token);

        var dump = new ConsoleDump(sim.Link) { PollInterval = TimeSpan.FromMilliseconds(50) };
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);

        var cancelledOnce = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dump.ToConsoleAsync(
            TitleId,
            UsbDest,
            new DumpOptions(Addons: false, Decrypt: true),
            new SyncProgress<DumpProgress>(p =>
            {
                if (!cancelledOnce && p.State == DumpState.Running && p.Bytes > 0)
                {
                    cancelledOnce = true;
                    cancelCts.Cancel();
                }
            }),
            cancelCts.Token));

        Assert.True(cancelledOnce);
        // Sau khi OperationCanceledException ném ra, helper phải đã dừng hẳn (DUMP_STATUS không còn đang chạy).
        Assert.Null(await dump.ResumeWatchingAsync(null, limit.Token));
        Assert.Equal(DumpFound.Unfinished, (await dump.CheckAsync(TitleId, UsbDest, limit.Token)).Found);

        // Chạy lại với cùng tuỳ chọn: tiếp tục từ chỗ dừng và xong trọn vẹn.
        var resumedEvents = new ConcurrentQueue<DumpProgress>();
        var result = await dump.ToConsoleAsync(
            TitleId,
            UsbDest,
            new DumpOptions(Addons: false, Decrypt: true),
            new SyncProgress<DumpProgress>(resumedEvents.Enqueue),
            limit.Token);

        var outApp = HostPath(sim.Root, result.Path);
        Assert.Equal(DumpFound.Done, (await dump.CheckAsync(TitleId, UsbDest, limit.Token)).Found);
        Assert.Equal(game!.BigData, await File.ReadAllBytesAsync(Path.Combine(outApp, "data", "big.bin"), limit.Token));
        Assert.Equal(extraBytes, await File.ReadAllBytesAsync(Path.Combine(outApp, "data", "a_first.bin"), limit.Token));
        Assert.Equal(game.PlainElf, await File.ReadAllBytesAsync(Path.Combine(outApp, "decrypted", "eboot.bin"), limit.Token));
        // Trong pha resuming không được báo tốc độ ảo từ kept_bytes.
        Assert.All(resumedEvents.Where(e => e.Phase == "resuming"), e => Assert.Equal(0.0, e.BytesPerSecond));
    }

    // ── 6. Dump về máy tính so từng byte với bản ra USB ─────────────────────

    [Fact]
    public async Task ToComputerAsync_MatchesUsbDumpByteForByte_IncludingAddonsAndDecrypt()
    {
        await using var sim = await DumpHost.StartAsync(root => PopulateGame(root, TitleId, includeAddon: true));
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        var options = new DumpOptions(Addons: true, Decrypt: true);

        // 1. Dump ra USB.
        var usbResult = await dump.ToConsoleAsync(TitleId, UsbDest, options, null, limit.Token);

        // 2. Dump thẳng về máy tính.
        var pcRoot = CreateLocalSubdir("pc-compare");
        var pcEvents = new ConcurrentQueue<DumpProgress>();
        var pcResult = await dump.ToComputerAsync(TitleId, pcRoot, options, new SyncProgress<DumpProgress>(pcEvents.Enqueue), limit.Token);

        Assert.Equal(Path.Combine(pcRoot, TitleId + "-app"), pcResult.Path);
        Assert.Equal(usbResult.Decrypted, pcResult.Decrypted);
        Assert.Equal(usbResult.DecryptFailed, pcResult.DecryptFailed);
        Assert.Equal(usbResult.DecryptSkipped, pcResult.DecryptSkipped);
        Assert.Equal(usbResult.Plain, pcResult.Plain);
        Assert.Equal(usbResult.Missing, pcResult.Missing);
        Assert.Equal(usbResult.Addons, pcResult.Addons);
        Assert.Contains(pcEvents, e => e.State == DumpState.Downloading);
        Assert.Contains(pcEvents, e => e.State == DumpState.Done);

        // Stage trên PS5 đã được DUMP_DROP dọn sạch.
        Assert.False(Directory.Exists(HostPath(sim.Root, "/data/psviethoa/helper/dump-stage")));

        // So từng tệp, từng byte giữa thư mục game trên USB và trên máy tính (cả game chính lẫn DLC).
        AssertTreesIdentical(HostPath(sim.Root, usbResult.Path), pcResult.Path);
        AssertTreesIdentical(HostPath(sim.Root, $"{UsbDest}/{DlcName}"), Path.Combine(pcRoot, DlcName));

        // Đã có thư mục hoàn chỉnh (không có dump-incomplete.txt) -> dump lại báo "exists".
        var exists = await Assert.ThrowsAsync<HelperException>(() => dump.ToComputerAsync(TitleId, pcRoot, options, null, limit.Token));
        Assert.Equal("exists", exists.Code);
    }

    // ── 7. Về máy tính bị ngắt giữa chừng rồi tiếp ──────────────────────────

    [Fact]
    public async Task ToComputerAsync_InterruptedThenResumed_KeepsGoodFilesFixesCorruptAndMatchesUsb()
    {
        GameFixture? game = null;
        await using var sim = await DumpHost.StartAsync(
            root => game = PopulateGame(root, TitleId, bigSizeBytes: 5 << 20),
            new Dictionary<string, string> { ["PSVH_RATE"] = "1.5" }); // giới hạn tốc độ tải để kịp huỷ giữa chừng
        if (sim is null) return;
        using var limit = Deadline(90);

        var dump = new ConsoleDump(sim.Link) { PollInterval = TimeSpan.FromMilliseconds(50) };
        var options = new DumpOptions(Addons: false, Decrypt: true);
        var pcRoot = CreateLocalSubdir("pc-resume");
        var targetDir = Path.Combine(pcRoot, TitleId + "-app");

        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var cancelled = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dump.ToComputerAsync(
            TitleId,
            pcRoot,
            options,
            new SyncProgress<DumpProgress>(p =>
            {
                if (!cancelled && p.State == DumpState.Downloading && p.Bytes > 0)
                {
                    cancelled = true;
                    cancelCts.Cancel();
                }
            }),
            cancelCts.Token));

        Assert.True(cancelled);
        Assert.True(File.Exists(Path.Combine(targetDir, "dump-incomplete.txt")));
        // DUMP_DROP phải chạy cả khi bị huỷ giữa chừng.
        Assert.False(Directory.Exists(HostPath(sim.Root, "/data/psviethoa/helper/dump-stage")));

        // Đặt sẵn một tệp đúng cỡ (nho.txt) với mốc thời gian cũ để chắc chắn lượt sau giữ nguyên không tải lại,
        // và đặt một tệp sai cỡ (big.bin chỉ 123 byte) để chắc chắn lượt sau tải đè lại đủ cỡ.
        var smallPath = Path.Combine(targetDir, "data", "a", "b", "nho.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(smallPath)!);
        await File.WriteAllBytesAsync(smallPath, Encoding.UTF8.GetBytes("xin chao"), limit.Token);
        var markerTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(smallPath, markerTime);

        var bigPath = Path.Combine(targetDir, "data", "big.bin");
        await File.WriteAllBytesAsync(bigPath, new byte[123], limit.Token);

        // Chạy tiếp với cùng phiên bản và tuỳ chọn.
        var resumed = await dump.ToComputerAsync(TitleId, pcRoot, options, null, limit.Token);
        Assert.False(File.Exists(Path.Combine(targetDir, "dump-incomplete.txt")));
        // nho.txt đúng cỡ đã được giữ nguyên (mtime không đổi).
        Assert.Equal(markerTime, File.GetLastWriteTimeUtc(smallPath));
        // big.bin sai cỡ đã được tải lại nguyên vẹn.
        Assert.Equal(game!.BigData, await File.ReadAllBytesAsync(bigPath, limit.Token));
        Assert.Equal(game.PlainElf, await File.ReadAllBytesAsync(Path.Combine(targetDir, "decrypted", "eboot.bin"), limit.Token));
        Assert.True(resumed.Files >= 6);
    }

    // ── 8. Khác phiên bản hoặc khác tuỳ chọn -> other_dump ──────────────────

    [Fact]
    public async Task ToComputerAsync_DifferentVersionOrOptions_ThrowsOtherDump()
    {
        await using var sim = await DumpHost.StartAsync(root => PopulateGame(root, TitleId, contentVersion: "01.000.000"));
        if (sim is null) return;
        using var limit = Deadline();

        var pcRoot = CreateLocalSubdir("pc-other-dump");
        var targetDir = Path.Combine(pcRoot, TitleId + "-app");
        Directory.CreateDirectory(targetDir);
        await File.WriteAllTextAsync(
            Path.Combine(targetDir, "dump-incomplete.txt"),
            JsonSerializer.Serialize(new { titleId = TitleId, contentVersion = "01.000.000", addons = false, decrypt = true }),
            limit.Token);

        var dump = new ConsoleDump(sim.Link);

        // Khác tuỳ chọn (Decrypt: false thay vì true) -> other_dump.
        var diffOpt = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToComputerAsync(TitleId, pcRoot, new DumpOptions(Addons: false, Decrypt: false), null, limit.Token));
        Assert.Equal("other_dump", diffOpt.Code);

        // Đổi phiên bản game trên PS5 lên 01.002.000 -> khác phiên bản -> other_dump.
        var updatedParam = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["titleId"] = TitleId,
            ["contentVersion"] = "01.002.000",
            ["localizedParameters"] = new Dictionary<string, object>
            {
                ["defaultLanguage"] = "en-US",
                ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Test Dump Game" },
            },
        });
        await File.WriteAllTextAsync(HostPath(sim.Root, $"/user/appmeta/{TitleId}/param.json"), updatedParam, limit.Token);
        await File.WriteAllTextAsync(HostPath(sim.Root, $"/sim/{TitleId}/pfsmnt/{TitleId}-app0/sce_sys/param.json"), updatedParam, limit.Token);

        var diffVer = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToComputerAsync(TitleId, pcRoot, new DumpOptions(Addons: false, Decrypt: true), null, limit.Token));
        Assert.Equal("other_dump", diffVer.Code);
    }

    // ── 9. Tệp thiếu (PlayGo chunk không có trên máy) ───────────────────────

    [Fact]
    public async Task MissingFiles_AreSkippedAndListedBesideFolderOnBothUsbAndComputer()
    {
        await using var sim = await DumpHost.StartAsync(
            root =>
            {
                PopulateGame(root, TitleId);
                var absentPath = HostPath(root, $"/sim/{TitleId}/pfsmnt/{TitleId}-app0/data/lang/jp_voice.pak");
                Directory.CreateDirectory(Path.GetDirectoryName(absentPath)!);
                File.WriteAllBytes(absentPath, new byte[4096]);
            },
            new Dictionary<string, string> { ["PSVH_DUMP_ABSENT"] = "data/lang/jp_voice.pak" });
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        var options = new DumpOptions(Addons: false, Decrypt: true);

        var usb = await dump.ToConsoleAsync(TitleId, UsbDest, options, null, limit.Token);
        Assert.Equal(1, usb.Missing);
        Assert.Equal(4096, usb.MissingBytes);
        var usbMissingFile = HostPath(sim.Root, usb.Path) + "-missing.txt";
        Assert.True(File.Exists(usbMissingFile));
        Assert.False(File.Exists(Path.Combine(HostPath(sim.Root, usb.Path), "dump-missing.txt")));
        Assert.False(File.Exists(Path.Combine(HostPath(sim.Root, usb.Path), "data", "lang", "jp_voice.pak")));

        var pcRoot = CreateLocalSubdir("pc-missing");
        var pc = await dump.ToComputerAsync(TitleId, pcRoot, options, null, limit.Token);
        Assert.Equal(1, pc.Missing);
        Assert.Equal(4096, pc.MissingBytes);
        var pcMissingFile = pc.Path + "-missing.txt";
        Assert.True(File.Exists(pcMissingFile));
        Assert.False(File.Exists(Path.Combine(pc.Path, "dump-missing.txt")));
        Assert.False(File.Exists(Path.Combine(pc.Path, "data", "lang", "jp_voice.pak")));

        // Danh sách tệp thiếu và toàn bộ cây thư mục khớp từng byte giữa USB và máy tính.
        Assert.Equal(await File.ReadAllBytesAsync(usbMissingFile, limit.Token), await File.ReadAllBytesAsync(pcMissingFile, limit.Token));
        AssertTreesIdentical(HostPath(sim.Root, usb.Path), pc.Path);
    }

    // ── 10. Game đóng giữa chừng ────────────────────────────────────────────

    [Fact]
    public async Task ToComputerAsync_WhenGameClosesMidDownload_ThrowsGameClosedKeepsPartialAndResumes()
    {
        GameFixture? game = null;
        await using var sim = await DumpHost.StartAsync(
            root => game = PopulateGame(root, TitleId, bigSizeBytes: 5 << 20),
            new Dictionary<string, string> { ["PSVH_RATE"] = "1.5" });
        if (sim is null) return;
        using var limit = Deadline(90);

        var dump = new ConsoleDump(sim.Link)
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
            GameCheckInterval = TimeSpan.FromMilliseconds(150),
        };
        var options = new DumpOptions(Addons: false, Decrypt: false);
        var pcRoot = CreateLocalSubdir("pc-game-closed");
        var targetDir = Path.Combine(pcRoot, TitleId + "-app");

        var closedTriggered = 0;
        var ex = await Assert.ThrowsAsync<HelperException>(() => dump.ToComputerAsync(
            TitleId,
            pcRoot,
            options,
            new SyncProgress<DumpProgress>(p =>
            {
                if (p.State == DumpState.Downloading && p.Bytes > 0 && Interlocked.Exchange(ref closedTriggered, 1) == 0)
                {
                    _ = sim.Client.CloseGameAsync(CancellationToken.None);
                }
            }),
            limit.Token));

        Assert.Equal("game_closed", ex.Code);
        Assert.True(File.Exists(Path.Combine(targetDir, "dump-incomplete.txt")));
        Assert.False(Directory.Exists(HostPath(sim.Root, "/data/psviethoa/helper/dump-stage")));

        // Chạy lại: mở lại game, giữ phần đã tải và hoàn tất.
        var resumed = await dump.ToComputerAsync(TitleId, pcRoot, options, null, limit.Token);
        Assert.False(File.Exists(Path.Combine(targetDir, "dump-incomplete.txt")));
        Assert.Equal(game!.BigData, await File.ReadAllBytesAsync(Path.Combine(resumed.Path, "data", "big.bin"), limit.Token));
    }

    [Fact]
    public async Task ToConsoleAsync_WhenGameClosesMidDump_ThrowsGameClosed()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId, bigSizeBytes: 5 << 20),
            new Dictionary<string, string> { ["PSVH_DUMP_CLOSE"] = "2" });
        if (sim is null) return;
        using var limit = Deadline();

        var ex = await Assert.ThrowsAsync<HelperException>(() =>
            new ConsoleDump(sim.Link).ToConsoleAsync(TitleId, UsbDest, new DumpOptions(Addons: false, Decrypt: false), null, limit.Token));
        Assert.Equal("game_closed", ex.Code);
    }

    // ── 11. Mở lại ứng dụng theo dõi tiếp ───────────────────────────────────

    [Fact]
    public async Task ResumeWatchingAsync_AttachesToRunningDumpAndReturnsNullWhenIdle()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId, bigSizeBytes: 4 << 20),
            new Dictionary<string, string> { ["PSVH_DUMP_SLOW"] = "40" });
        if (sim is null) return;
        using var limit = Deadline(90);

        var watcher = new ConsoleDump(new ConsoleLink(sim.Host, sim.LoaderPort, sim.ControlPort))
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
        };

        // Chưa có lượt nào -> trả null.
        Assert.Null(await watcher.ResumeWatchingAsync(null, limit.Token));

        // Giả lập ứng dụng trước đã gửi DUMP_START rồi đóng lại.
        await sim.Client.SendAsync(TimeSpan.FromSeconds(15), limit.Token, "DUMP_START", TitleId, UsbDest, "launch");

        var events = new ConcurrentQueue<DumpProgress>();
        var result = await watcher.ResumeWatchingAsync(new SyncProgress<DumpProgress>(events.Enqueue), limit.Token);
        Assert.NotNull(result);
        Assert.Equal($"{UsbDest}/{TitleId}-app", result!.Path);
        Assert.Contains(events, e => e.State == DumpState.Done);
        Assert.Equal(DumpFound.Done, (await watcher.CheckAsync(TitleId, UsbDest, limit.Token)).Found);

        // Xong rồi -> hỏi lại trả null.
        Assert.Null(await watcher.ResumeWatchingAsync(null, limit.Token));
    }

    // ── 12. Mất mạng ngắn không làm hỏng lượt dump ra ổ PS5 ────────────────

    [Fact]
    public async Task ToConsoleAsync_SurvivesBriefNetworkOutage()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId, bigSizeBytes: 4 << 20),
            new Dictionary<string, string> { ["PSVH_DUMP_SLOW"] = "30" });
        if (sim is null) return;
        using var limit = Deadline(90);

        await using var proxy = new FlakyTcpProxy(sim.ControlPort);
        var dump = new ConsoleDump(new ConsoleLink("127.0.0.1", sim.LoaderPort, proxy.Port))
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
            QuietLimit = TimeSpan.FromSeconds(30),
        };

        var droppedOnce = 0;
        var result = await dump.ToConsoleAsync(
            TitleId,
            UsbDest,
            new DumpOptions(Addons: false, Decrypt: false),
            new SyncProgress<DumpProgress>(p =>
            {
                if (p.State == DumpState.Running && Interlocked.Exchange(ref droppedOnce, 1) == 0)
                {
                    proxy.DropFor(TimeSpan.FromSeconds(1.2));
                }
            }),
            limit.Token);

        Assert.Equal(1, droppedOnce);
        Assert.Equal($"{UsbDest}/{TitleId}-app", result.Path);
        Assert.Equal(DumpFound.Done, (await dump.CheckAsync(TitleId, UsbDest, limit.Token)).Found);
    }

    // ── 13. CancelAsync, firmware 14.00, tên tệp cấm trên Windows và an toàn đường dẫn ──

    [Fact]
    public async Task CancelAsync_StopsRunningDumpAndIsSafeWhenIdle()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId, bigSizeBytes: 5 << 20),
            new Dictionary<string, string> { ["PSVH_DUMP_SLOW"] = "50" });
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        // Không có lượt nào đang chạy -> không ném lỗi.
        await dump.CancelAsync();

        // Đang chạy -> CancelAsync dừng hẳn.
        await sim.Client.SendAsync(TimeSpan.FromSeconds(15), limit.Token, "DUMP_START", TitleId, UsbDest, "launch");
        await dump.CancelAsync();
        Assert.Null(await dump.ResumeWatchingAsync(null, limit.Token));
    }

    [Fact]
    public async Task ToComputerAsync_OnFirmware14_SkipsDecryptAndMatchesUsb()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId),
            new Dictionary<string, string> { ["PSVH_FW"] = "14000000" });
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        var options = new DumpOptions(Addons: false, Decrypt: true);
        var usb = await dump.ToConsoleAsync(TitleId, UsbDest, options, null, limit.Token);
        var pcRoot = CreateLocalSubdir("pc-fw14");
        var pc = await dump.ToComputerAsync(TitleId, pcRoot, options, null, limit.Token);

        Assert.True(usb.DecryptSkipped);
        Assert.True(pc.DecryptSkipped);
        Assert.Equal(0, pc.Decrypted);
        AssertTreesIdentical(HostPath(sim.Root, usb.Path), pc.Path);
    }

    [Fact]
    public async Task ToComputerAsync_SanitizesWindowsIllegalFileNames()
    {
        await using var sim = await DumpHost.StartAsync(root =>
        {
            PopulateGame(root, TitleId);
            WriteHostBytes(root, $"/sim/{TitleId}/pfsmnt/{TitleId}-app0/data/note?bad*name.txt", "safe"u8.ToArray());
        });
        if (sim is null) return;
        using var limit = Deadline();

        var pcRoot = CreateLocalSubdir("pc-win-names");
        var result = await new ConsoleDump(sim.Link).ToComputerAsync(TitleId, pcRoot, new DumpOptions(Addons: false, Decrypt: false), null, limit.Token);
        var sanitized = Path.Combine(result.Path, "data", "note_bad_name.txt");
        Assert.True(File.Exists(sanitized));
        Assert.Equal("safe", await File.ReadAllTextAsync(sanitized, limit.Token));
    }

    [Fact]
    public async Task ToComputerAsync_RejectsPs4TitleWithPs5Only()
    {
        var dump = new ConsoleDump(new ConsoleLink("127.0.0.1", 1, 1));
        var ex = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToComputerAsync("CUSA00123", CreateLocalSubdir("ps4"), new DumpOptions(Addons: false, Decrypt: false)));
        Assert.Equal("ps5_only", ex.Code);

        var bad = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToComputerAsync("../escape", CreateLocalSubdir("bad"), new DumpOptions(Addons: false, Decrypt: false)));
        Assert.Equal("bad_title", bad.Code);
    }

    [Fact]
    public void PathSafetyGuards_RejectTraversalAndAbsolutePaths()
    {
        Assert.True(ConsoleDump.IsSafeRelativePath("data/a/b.bin"));
        Assert.False(ConsoleDump.IsSafeRelativePath(string.Empty));
        Assert.False(ConsoleDump.IsSafeRelativePath("/etc/passwd"));
        Assert.False(ConsoleDump.IsSafeRelativePath("../outside.txt"));
        Assert.False(ConsoleDump.IsSafeRelativePath("data/../../outside.txt"));
        Assert.False(ConsoleDump.IsSafeRelativePath("data/./file.bin"));
        Assert.False(ConsoleDump.IsSafeRelativePath("data\\file.bin"));

        Assert.True(ConsoleDump.IsSafeDlcName(DlcName, TitleId));
        Assert.False(ConsoleDump.IsSafeDlcName("../" + DlcName, TitleId));
        Assert.False(ConsoleDump.IsSafeDlcName("UP0001-PPSA99999_00-OTHER-ac", TitleId));

        var root = Path.Combine(_localRoot, "dest");
        Assert.True(ConsoleDump.IsSafeRemoteChild("/mnt/sandbox/pfsmnt/PPSA77701-app0/data/ok.bin", "/mnt/sandbox/pfsmnt/PPSA77701-app0", root));
        Assert.False(ConsoleDump.IsSafeRemoteChild("/mnt/sandbox/pfsmnt/PPSA77701-app0/../escape", "/mnt/sandbox/pfsmnt/PPSA77701-app0", root));
        Assert.False(ConsoleDump.IsSafeRemoteChild("/etc/passwd", "/mnt/sandbox/pfsmnt/PPSA77701-app0", root));
        Assert.False(ConsoleDump.IsStrictlyInside(root, root));
        Assert.False(ConsoleDump.IsStrictlyInside(root + "-sibling/x", root));
        Assert.True(ConsoleDump.IsStrictlyInside(Path.Combine(root, "sub", "file.bin"), root));
    }

    [Fact]
    public void FoundAt_DetectsNoneUnfinishedAndDone()
    {
        var dir = CreateLocalSubdir("found-at");
        Assert.Equal(DumpFound.None, ConsoleDump.FoundAt(dir, TitleId));

        var target = Path.Combine(dir, TitleId + "-app");
        Directory.CreateDirectory(target);
        var mark = Path.Combine(target, "dump-incomplete.txt");
        File.WriteAllText(mark, "{}");
        Assert.Equal(DumpFound.Unfinished, ConsoleDump.FoundAt(dir, TitleId));

        File.Delete(mark);
        Assert.Equal(DumpFound.Done, ConsoleDump.FoundAt(dir, TitleId));
    }

    [Fact]
    public async Task RunningAsync_AndConcurrentDump_ReportStateAndRejectSecondStart()
    {
        await using var sim = await DumpHost.StartAsync(
            root => PopulateGame(root, TitleId, bigSizeBytes: 5 << 20),
            new Dictionary<string, string> { ["PSVH_DUMP_SLOW"] = "50" });
        if (sim is null) return;
        using var limit = Deadline(90);

        var dump = new ConsoleDump(sim.Link) { PollInterval = TimeSpan.FromMilliseconds(50) };
        Assert.Null(await dump.RunningAsync(limit.Token));

        var startedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = dump.ToConsoleAsync(
            TitleId,
            UsbDest,
            new DumpOptions(Addons: false, Decrypt: false),
            new SyncProgress<DumpProgress>(p =>
            {
                if (p.State is DumpState.Starting or DumpState.Counting or DumpState.Running)
                {
                    startedSignal.TrySetResult();
                }
            }),
            limit.Token);

        await startedSignal.Task.WaitAsync(limit.Token);
        Assert.Equal((TitleId, UsbDest), await dump.RunningAsync(limit.Token));

        // Hai lượt cùng lúc: lượt thứ hai bị từ chối với dump_busy, lượt đầu vẫn hoàn tất trọn vẹn.
        var busy = await Assert.ThrowsAsync<HelperException>(() =>
            dump.ToConsoleAsync(TitleId, "/data/psviethoa-dump", new DumpOptions(Addons: false, Decrypt: false), null, limit.Token));
        Assert.Equal("dump_busy", busy.Code);

        var result = await first;
        Assert.Equal($"{UsbDest}/{TitleId}-app", result.Path);
        Assert.Null(await dump.RunningAsync(limit.Token));
    }

    [Fact]
    public async Task WithAddonsFalse_ExcludesDlcOnBothUsbAndComputer()
    {
        await using var sim = await DumpHost.StartAsync(root => PopulateGame(root, TitleId, includeAddon: true));
        if (sim is null) return;
        using var limit = Deadline();

        var dump = new ConsoleDump(sim.Link);
        var options = new DumpOptions(Addons: false, Decrypt: false);

        var usb = await dump.ToConsoleAsync(TitleId, UsbDest, options, null, limit.Token);
        Assert.Empty(usb.Addons);
        Assert.False(Directory.Exists(HostPath(sim.Root, $"{UsbDest}/{DlcName}")));

        var pcRoot = CreateLocalSubdir("pc-no-dlc");
        var pc = await dump.ToComputerAsync(TitleId, pcRoot, options, null, limit.Token);
        Assert.Empty(pc.Addons);
        Assert.False(Directory.Exists(Path.Combine(pcRoot, DlcName)));
        AssertTreesIdentical(HostPath(sim.Root, usb.Path), pc.Path);
    }

    // ── Dựng game giả và so sánh cây thư mục ────────────────────────────────

    private sealed record GameFixture(byte[] EncryptedSelf, byte[] PlainElf, byte[] PlainSelf, byte[] BigData, byte[] IconPng, byte[] DlcData, byte[] DlcIcon);

    private static GameFixture PopulateGame(string root, string titleId, bool includeAddon = false, int bigSizeBytes = 2 << 20, string contentVersion = "01.000.000")
    {
        var (encSelf, plainElf) = MakeSyntheticSelf(encrypted: true, MakeDeterministicBytes(70_000, seed: 1));
        var (plainSelf, _) = MakeSyntheticSelf(encrypted: false, MakeDeterministicBytes(9_000, seed: 2));
        var bigData = MakeDeterministicBytes(bigSizeBytes, seed: 3);
        var iconPng = "\x89PNG\r\n\x1a\nICON"u8.ToArray();
        var dlcData = MakeDeterministicBytes(128 * 1024, seed: 4);
        var dlcIcon = "\x89PNG\r\n\x1a\nDLC!"u8.ToArray();

        var paramJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["titleId"] = titleId,
            ["contentVersion"] = contentVersion,
            ["localizedParameters"] = new Dictionary<string, object>
            {
                ["defaultLanguage"] = "en-US",
                ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Test Dump Game" },
            },
        });

        var mount = $"/sim/{titleId}/pfsmnt/{titleId}-app0";
        WriteHostBytes(root, mount + "/eboot.bin", encSelf);
        WriteHostBytes(root, mount + "/fakelib/libSceX.sprx", plainSelf);
        WriteHostBytes(root, mount + "/data/big.bin", bigData);
        WriteHostBytes(root, mount + "/data/a/b/nho.txt", Encoding.UTF8.GetBytes("xin chao"));
        WriteHostBytes(root, mount + "/sce_sys/param.json", Encoding.UTF8.GetBytes(paramJson));

        var appPkg = new byte[1 << 20];
        "\x7fFIH"u8.CopyTo(appPkg);
        WriteHostBytes(root, $"/user/app/{titleId}/app.pkg", appPkg);
        WriteHostBytes(root, $"/user/appmeta/{titleId}/icon0.png", iconPng);
        WriteHostBytes(root, $"/user/appmeta/{titleId}/param.json", Encoding.UTF8.GetBytes(paramJson));

        if (includeAddon)
        {
            var dlcMount = $"/sim/{titleId}/pfsmnt/{DlcName}";
            WriteHostBytes(root, dlcMount + "/dlc_data/pack.bin", dlcData);
            var acPkg = new byte[256 * 1024];
            "\x7fFIH"u8.CopyTo(acPkg);
            WriteHostBytes(root, $"/user/addcont/{titleId}/{DlcLabel}/ac.pkg", acPkg);
            WriteHostBytes(root, $"/user/appmeta/addcont/{titleId}/{DlcLabel}/icon0.png", dlcIcon);
        }

        Directory.CreateDirectory(HostPath(root, "/mnt/usb0"));
        return new GameFixture(encSelf, plainElf, plainSelf, bigData, iconPng, dlcData, dlcIcon);
    }

    /// <summary>Tạo một SELF tối giản hai đoạn PT_LOAD giống <c>so.py</c> để <c>host_dump.c</c> giải mã.</summary>
    internal static (byte[] Self, byte[] Elf) MakeSyntheticSelf(bool encrypted, byte[] data, bool ps4 = false)
    {
        var second = new byte[data.Length + 4];
        for (var i = 0; i < data.Length; i++)
        {
            second[i] = data[data.Length - 1 - i];
        }

        "tail"u8.CopyTo(second.AsSpan(data.Length));
        byte[][] segs = [data, second];

        var eh = new byte[64];
        eh[0] = 0x7F;
        eh[1] = (byte)'E';
        eh[2] = (byte)'L';
        eh[3] = (byte)'F';
        BinaryPrimitives.WriteUInt16LittleEndian(eh.AsSpan(16), 0xFE10); // e_type
        BinaryPrimitives.WriteUInt16LittleEndian(eh.AsSpan(18), 62);     // e_machine
        BinaryPrimitives.WriteUInt32LittleEndian(eh.AsSpan(20), 1);      // e_version
        BinaryPrimitives.WriteUInt64LittleEndian(eh.AsSpan(24), 0x100);  // e_entry
        BinaryPrimitives.WriteUInt64LittleEndian(eh.AsSpan(32), 64);     // e_phoff
        BinaryPrimitives.WriteUInt16LittleEndian(eh.AsSpan(52), 64);     // e_ehsize
        BinaryPrimitives.WriteUInt16LittleEndian(eh.AsSpan(54), 56);     // e_phentsize
        BinaryPrimitives.WriteUInt16LittleEndian(eh.AsSpan(56), (ushort)segs.Length);

        var ph = new byte[56 * segs.Length];
        var phOffsets = new int[segs.Length];
        var off = 0x4000;
        for (var i = 0; i < segs.Length; i++)
        {
            phOffsets[i] = off;
            var span = ph.AsSpan(i * 56, 56);
            BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], 1); // PT_LOAD
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], 5); // PF_R | PF_X
            BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], (ulong)off);
            BinaryPrimitives.WriteUInt64LittleEndian(span[16..24], (ulong)off);
            BinaryPrimitives.WriteUInt64LittleEndian(span[32..40], (ulong)segs[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(span[40..48], (ulong)segs[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(span[48..56], 0x4000);
            off += (segs[i].Length + 0x3FFF) / 0x4000 * 0x4000;
        }

        var rawHeaderLen = 32 + 32 * segs.Length + eh.Length + ph.Length;
        var start = (rawHeaderLen + 15) / 16 * 16 + 0x200;
        var rows = new byte[32 * segs.Length];
        using var body = new MemoryStream();
        var at = (ulong)start;
        for (var i = 0; i < segs.Length; i++)
        {
            var props = (encrypted ? 2UL : 0UL) | 4UL | (1UL << 11) | ((ulong)i << 20);
            var row = rows.AsSpan(i * 32, 32);
            BinaryPrimitives.WriteUInt64LittleEndian(row[0..8], props);
            BinaryPrimitives.WriteUInt64LittleEndian(row[8..16], at);
            BinaryPrimitives.WriteUInt64LittleEndian(row[16..24], (ulong)segs[i].Length);
            BinaryPrimitives.WriteUInt64LittleEndian(row[24..32], (ulong)segs[i].Length);
            if (encrypted)
            {
                var enc = new byte[segs[i].Length];
                for (var b = 0; b < enc.Length; b++)
                {
                    enc[b] = (byte)(segs[i][b] ^ 0x5A);
                }

                body.Write(enc);
            }
            else
            {
                body.Write(segs[i]);
            }

            at += (ulong)segs[i].Length;
        }

        var head = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0), ps4 ? 0x1D3D154Fu : 0xEEF51454u);
        head[4] = 0;
        head[5] = 1;
        head[6] = 1;
        head[7] = 0x12;
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), 0x101);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(16), at);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(24), (ushort)segs.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(26), 0x22);

        using var selfStream = new MemoryStream();
        selfStream.Write(head);
        selfStream.Write(rows);
        selfStream.Write(eh);
        selfStream.Write(ph);
        selfStream.Write(new byte[start - (int)selfStream.Length]);
        body.Position = 0;
        body.CopyTo(selfStream);

        var elfEnd = 0;
        for (var i = 0; i < segs.Length; i++)
        {
            elfEnd = Math.Max(elfEnd, phOffsets[i] + segs[i].Length);
        }

        var elf = new byte[elfEnd];
        eh.CopyTo(elf, 0);
        ph.CopyTo(elf, 64);
        for (var i = 0; i < segs.Length; i++)
        {
            segs[i].CopyTo(elf, phOffsets[i]);
        }

        return (selfStream.ToArray(), elf);
    }

    private static byte[] MakeDeterministicBytes(int length, int seed)
    {
        var rng = new Random(seed);
        var buf = new byte[length];
        rng.NextBytes(buf);
        return buf;
    }

    private static string HostPath(string root, string consolePath) =>
        Path.Combine(root, consolePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static void WriteHostBytes(string root, string consolePath, byte[] data)
    {
        var full = HostPath(root, consolePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }

    private string CreateLocalSubdir(string name)
    {
        var dir = Path.Combine(_localRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void AssertTreesIdentical(string expectedDir, string actualDir)
    {
        static SortedDictionary<string, string> CollectFiles(string root)
        {
            var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                map[rel] = file;
            }

            return map;
        }

        var expected = CollectFiles(expectedDir);
        var actual = CollectFiles(actualDir);
        Assert.Equal(expected.Keys, actual.Keys);

        foreach (var (rel, expPath) in expected)
        {
            var actPath = actual[rel];
            Assert.Equal(File.ReadAllBytes(expPath), File.ReadAllBytes(actPath));
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>
    /// Bọc <see cref="HelperSimulator"/>: mặc định tự dựng từ <c>payload/psviethoa-helper</c> qua <see cref="HelperSimulator.Start"/>.
    /// Khi đặt biến <c>PSVH_TEST_HELPER_BIN</c> trỏ tới bản <c>psviethoa-helper-host</c> đã dựng sẵn thì dùng trực tiếp bản đó.
    /// </summary>
    private sealed class DumpHost : IAsyncDisposable
    {
        private readonly HelperSimulator? _sim;
        private readonly PortLease? _ports;
        private readonly Process? _process;
        private readonly string? _scratch;

        private DumpHost(HelperSimulator sim)
        {
            _sim = sim;
            Root = sim.Root;
            Link = sim.Link;
            ControlPort = sim.ControlPort;
            LoaderPort = sim.LoaderPort;
        }

        private DumpHost(PortLease ports, Process process, string scratch, string root, ConsoleLink link)
        {
            _ports = ports;
            _process = process;
            _scratch = scratch;
            Root = root;
            Link = link;
            ControlPort = ports.Port;
            LoaderPort = ports.Port + 2;
        }

        public string Host => "127.0.0.1";
        public string Root { get; }
        public ConsoleLink Link { get; }
        public HelperClient Client => Link.Client;
        public int ControlPort { get; }
        public int LoaderPort { get; }

        public static async Task<DumpHost?> StartAsync(
            Action<string>? rootPopulator = null,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            if (OperatingSystem.IsWindows())
            {
                return null;
            }

            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["PSVH_DUMP_FAST"] = "1" };
            if (environment is not null)
            {
                foreach (var (k, v) in environment)
                {
                    env[k] = v;
                }
            }

            var prebuilt = Environment.GetEnvironmentVariable("PSVH_TEST_HELPER_BIN");
            if (string.IsNullOrWhiteSpace(prebuilt))
            {
                var sim = await HelperSimulator.Start(rootPopulator, env);
                return sim is null ? null : new DumpHost(sim);
            }

            if (!File.Exists(prebuilt))
            {
                return null;
            }

            var ports = PortLease.Rent(19200, 19249, 3);
            var scratch = Directory.CreateTempSubdirectory("psvh-dump-host-").FullName;
            var root = Directory.CreateDirectory(Path.Combine(scratch, "ps5")).FullName;
            Process? process = null;
            try
            {
                rootPopulator?.Invoke(root);
                var link = new ConsoleLink("127.0.0.1", ports.Port + 2, ports.Port);
                var start = new ProcessStartInfo(prebuilt)
                {
                    WorkingDirectory = scratch,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var name in start.Environment.Keys.Where(n => n.StartsWith("PSVH_", StringComparison.Ordinal)).ToList())
                {
                    start.Environment.Remove(name);
                }

                foreach (var (k, v) in env)
                {
                    start.Environment[k] = v;
                }

                start.Environment["PSVH_ROOT"] = root;
                start.Environment["PSVH_PORT"] = ports.Port.ToString(CultureInfo.InvariantCulture);
                start.Environment["PSVH_FTP_PORT"] = (ports.Port + 1).ToString(CultureInfo.InvariantCulture);

                process = Process.Start(start)!;
                var stderr = new ConcurrentQueue<string>();
                process.BeginOutputReadLine();
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is not null) stderr.Enqueue(e.Data);
                };
                process.BeginErrorReadLine();

                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while ((await link.ProbeAsync(limit.Token)).State != ConsoleState.Ready)
                {
                    if (process.HasExited)
                    {
                        throw new IOException(string.Join(Environment.NewLine, stderr));
                    }

                    await Task.Delay(30, limit.Token);
                }

                return new DumpHost(ports, process, scratch, root, link);
            }
            catch
            {
                if (process is not null)
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync();
                    process.Dispose();
                }

                ports.Dispose();
                if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_sim is not null)
            {
                await _sim.DisposeAsync();
                return;
            }

            if (_process is not null)
            {
                if (!_process.HasExited) _process.Kill();
                await _process.WaitForExitAsync();
                _process.Dispose();
            }

            _ports?.Dispose();
            if (_scratch is not null && Directory.Exists(_scratch))
            {
                Directory.Delete(_scratch, recursive: true);
            }
        }
    }

    /// <summary>Proxy TCP cục bộ có thể ngắt kết nối một lúc để thử khả năng nối lại của <see cref="ConsoleDump.ToConsoleAsync"/>.</summary>
    private sealed class FlakyTcpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly int _targetPort;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private long _dropUntilTicks;

        public FlakyTcpProxy(int targetPort)
        {
            _targetPort = targetPort;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = AcceptLoopAsync(_stop.Token);
        }

        public int Port { get; }

        public void DropFor(TimeSpan duration) =>
            Interlocked.Exchange(ref _dropUntilTicks, DateTime.UtcNow.Add(duration).Ticks);

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _dropUntilTicks))
                    {
                        client.Dispose();
                        continue;
                    }

                    _ = ForwardAsync(client, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task ForwardAsync(TcpClient incoming, CancellationToken ct)
        {
            using (incoming)
            {
                using var upstream = new TcpClient();
                try
                {
                    await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, ct);
                    await using var a = incoming.GetStream();
                    await using var b = upstream.GetStream();
                    var up = a.CopyToAsync(b, ct);
                    var down = b.CopyToAsync(a, ct);
                    await Task.WhenAny(up, down);
                }
                catch
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch
            {
            }

            _stop.Dispose();
        }
    }
}
