using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Kiểm thử <see cref="ConsoleBackup"/> trên bộ giả lập helper: đo dung lượng nhóm, sao lưu song song nhiều kết nối FTP,
/// khôi phục tròn vòng cả tệp có dấu cách và tiếng Việt, huỷ để lại thư mục chưa hoàn tất, bỏ qua tệp không đọc được và chặn đường dẫn ngoài gốc.
/// </summary>
public sealed class ConsoleBackupTests
{
    [Fact]
    public async Task Restore_MissingSaveArchiveIsReported()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var manager = new ConsoleBackup(sim.CreateSubDir("snapshots"));
        var snapshot = await manager.BackupAsync(sim.Link, [BackupGroup.Saves], null, CancellationToken.None);
        var saves = new SaveVault(Path.Combine(snapshot.Folder, "Saves"));
        saves.Delete(saves.List().First());
        var problems = await manager.RestoreAsync(sim.Link, snapshot, snapshot.Groups, null, CancellationToken.None);
        Assert.Equal("Saves", Assert.Single(problems).Item);
    }

    [Fact]
    public async Task Restore_FileShrinksAfterPreflightPreservesConsoleCopy()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var manager = new ConsoleBackup(sim.CreateSubDir("snapshots"));
        const string remote = "/user/av_contents/clip.mp4";
        WriteConsoleFile(sim, remote, [1, 2, 3]);
        var snapshot = await manager.BackupAsync(sim.Link, [BackupGroup.Captures], null, CancellationToken.None);
        var progress = new SyncProgress<CopyProgress>(_ => File.WriteAllBytes(Path.Combine(snapshot.Folder, "Captures", "clip.mp4"), []));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.RestoreAsync(sim.Link, snapshot, snapshot.Groups, progress, CancellationToken.None));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(sim.HostPath(remote)));
    }

    [Fact]
    public async Task Restore_TruncatedSnapshotCannotOverwriteAConsoleFile()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var manager = new ConsoleBackup(sim.CreateSubDir("snapshots"));
        const string remote = "/user/av_contents/clip.mp4";
        WriteConsoleFile(sim, remote, [1, 2, 3]);
        var snapshot = await manager.BackupAsync(sim.Link, [BackupGroup.Captures], null, CancellationToken.None);
        File.WriteAllBytes(Path.Combine(snapshot.Folder, "Captures", "clip.mp4"), []);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.RestoreAsync(sim.Link, snapshot, snapshot.Groups, null, CancellationToken.None));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(sim.HostPath(remote)));
    }

    [Fact]
    public async Task MeasureAsync_ReportsPresentGroups_AndOmitsEmptyOnes()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var backup = new ConsoleBackup(sim.CreateSubDir("console-measure"));
        var initial = await backup.MeasureAsync(sim.Link);

        Assert.True(initial.ContainsKey(BackupGroup.Saves));
        Assert.True(initial.ContainsKey(BackupGroup.HomebrewSettings));
        Assert.True(initial.ContainsKey(BackupGroup.Homebrew));
        Assert.False(initial.ContainsKey(BackupGroup.Captures));

        // Thêm tệp vào /user/av_contents → Captures xuất hiện.
        var capPath = sim.HostPath("/user/av_contents/clip.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(capPath)!);
        await File.WriteAllBytesAsync(capPath, new byte[4096]);

        var updated = await backup.MeasureAsync(sim.Link);
        Assert.True(updated.ContainsKey(BackupGroup.Captures));
        Assert.Equal(4096, updated[BackupGroup.Captures].Bytes);
    }

    [Fact]
    public async Task BackupAndRestoreRoundTrip_IncludesSpacesVietnamese_Saves_AndNeverDeletesConsoleExtras()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        // Tạo tệp ở mọi nhóm, gồm tên có dấu cách và tiếng Việt có dấu, và đủ nhiều tệp để chạy song song nhiều kết nối FTP.
        var vnCapturePath = "/user/av_contents/Ảnh chụp màn hình/Cảnh đẹp Sài Gòn 01.png";
        var vnCaptureData = Encoding.UTF8.GetBytes("PNG-FAKE-VIETNAM-CONTENT-" + new string('A', 2048));
        WriteConsoleFile(sim, vnCapturePath, vnCaptureData);

        var vnSettingPath = "/data/etaHEN/Cài đặt chung/cấu hình tiếng Việt.ini";
        var vnSettingData = Encoding.UTF8.GetBytes("[vi]\nname=Tiếng Việt có dấu\n");
        WriteConsoleFile(sim, vnSettingPath, vnSettingData);

        var goldHenPath = "/data/GoldHEN/plugins/plugin mẫu.prx";
        var goldHenData = new byte[8192];
        new Random(42).NextBytes(goldHenData);
        WriteConsoleFile(sim, goldHenPath, goldHenData);

        var homebrewFiles = new Dictionary<string, byte[]>();
        for (var i = 0; i < 8; i++)
        {
            var path = $"/data/homebrew/Ứng dụng {i}/tệp dữ liệu số {i}.bin";
            var data = new byte[4096 + i * 512];
            new Random(100 + i).NextBytes(data);
            WriteConsoleFile(sim, path, data);
            homebrewFiles[path] = data;
        }

        var origSaveHost = sim.HostPath("/user/home/1a2b3c4d/savedata_prospero/PPSA01234/sdimg_SLOT0");
        var origSaveBytes = await File.ReadAllBytesAsync(origSaveHost);

        var backupRoot = sim.CreateSubDir("console-backups");
        var mgr = new ConsoleBackup(backupRoot);

        var reports = new List<CopyProgress>();
        var progress = new SyncProgress<CopyProgress>(p => reports.Add(p));
        BackupGroup[] allGroups = [BackupGroup.Saves, BackupGroup.Captures, BackupGroup.HomebrewSettings, BackupGroup.Homebrew];

        var snapshot = await mgr.BackupAsync(sim.Link, allGroups, progress, CancellationToken.None);

        Assert.True(Directory.Exists(snapshot.Folder));
        Assert.Equal("127.0.0.1", snapshot.ConsoleHost);
        Assert.Equal(4, snapshot.Groups.Count);
        Assert.True(snapshot.Size > 0);
        Assert.True(snapshot.Files >= 12);
        Assert.NotEmpty(reports);
        Assert.True(reports[^1].Bytes > 0);
        Assert.True(reports[^1].Bytes <= reports[^1].Total);

        var listed = mgr.List();
        var listedSnap = Assert.Single(listed);
        Assert.Equal(snapshot.Folder, listedSnap.Folder);

        // Save trong snapshot nằm ở thư mục con Saves/ đọc được bằng SaveVault.
        var savesVault = new SaveVault(Path.Combine(snapshot.Folder, "Saves"));
        Assert.True(savesVault.List().Count >= 4);

        // Xoá / sửa dữ liệu trên máy và thêm một tệp mới mà bản sao lưu không có (khôi phục KHÔNG được xoá nó).
        Directory.Delete(sim.HostPath("/user/av_contents"), recursive: true);
        Directory.Delete(sim.HostPath("/data/GoldHEN"), recursive: true);
        File.WriteAllText(sim.HostPath(vnSettingPath), "changed");
        foreach (var path in homebrewFiles.Keys)
        {
            File.Delete(sim.HostPath(path));
        }

        var mutatedSave = (byte[])origSaveBytes.Clone();
        mutatedSave[0x1010] ^= 0xAA;
        await File.WriteAllBytesAsync(origSaveHost, mutatedSave);

        var consoleOnlyExtra = "/data/homebrew/keep-me-unharmed.txt";
        WriteConsoleFile(sim, consoleOnlyExtra, "do not delete"u8.ToArray());

        await mgr.RestoreAsync(sim.Link, snapshot, allGroups, null, CancellationToken.None);

        Assert.Equal(vnCaptureData, await File.ReadAllBytesAsync(sim.HostPath(vnCapturePath)));
        Assert.Equal(vnSettingData, await File.ReadAllBytesAsync(sim.HostPath(vnSettingPath)));
        Assert.Equal(goldHenData, await File.ReadAllBytesAsync(sim.HostPath(goldHenPath)));
        foreach (var (path, data) in homebrewFiles)
        {
            Assert.Equal(data, await File.ReadAllBytesAsync(sim.HostPath(path)));
        }

        Assert.Equal(origSaveBytes, await File.ReadAllBytesAsync(origSaveHost));
        Assert.True(File.Exists(sim.HostPath(consoleOnlyExtra)));
        Assert.Equal("do not delete", await File.ReadAllTextAsync(sim.HostPath(consoleOnlyExtra)));
    }

    [Fact]
    public async Task Cancellation_LeavesIncompleteFolder_IgnoredByList()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        for (var i = 0; i < 6; i++)
        {
            WriteConsoleFile(sim, $"/data/homebrew/big-{i}.bin", new byte[128 * 1024]);
        }

        var backupRoot = sim.CreateSubDir("console-cancel");
        var mgr = new ConsoleBackup(backupRoot);

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<CopyProgress>(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            mgr.BackupAsync(sim.Link, [BackupGroup.Homebrew], progress, cts.Token));

        // Thư mục chưa hoàn tất vẫn nằm lại trên đĩa với complete = false và bị List() bỏ qua.
        var dirs = Directory.GetDirectories(backupRoot);
        var incompleteDir = Assert.Single(dirs);
        var manifestJson = await File.ReadAllTextAsync(Path.Combine(incompleteDir, "console-backup.json"));
        using var doc = JsonDocument.Parse(manifestJson);
        Assert.False(doc.RootElement.GetProperty("complete").GetBoolean());

        Assert.Empty(mgr.List());
    }

    [Fact]
    public async Task UnreadableFile_IsSkippedAndRecordedInManifest()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        WriteConsoleFile(sim, "/data/homebrew/readable.bin", "good-data"u8.ToArray());
        var lockedPath = sim.HostPath("/data/homebrew/locked.bin");
        WriteConsoleFile(sim, "/data/homebrew/locked.bin", "secret"u8.ToArray());
        File.SetUnixFileMode(lockedPath, UnixFileMode.None);

        try
        {
            // Bỏ qua nếu tiến trình đang chạy với quyền root (root vẫn đọc được tệp chmod 000).
            try
            {
                _ = File.ReadAllBytes(lockedPath);
                return;
            }
            catch (UnauthorizedAccessException)
            {
            }

            var mgr = new ConsoleBackup(sim.CreateSubDir("console-unreadable"));
            var snapshot = await mgr.BackupAsync(sim.Link, [BackupGroup.Homebrew], null, CancellationToken.None);

            var manifestPath = Path.Combine(snapshot.Folder, "console-backup.json");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            var skipped = doc.RootElement.GetProperty("skipped").EnumerateArray().ToList();
            Assert.Contains(skipped, e => e.GetProperty("remotePath").GetString() == "/data/homebrew/locked.bin");
            Assert.True(File.Exists(Path.Combine(snapshot.Folder, "Homebrew", "readable.bin")));
        }
        finally
        {
            File.SetUnixFileMode(lockedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>Một save không khôi phục được thì báo lại, các save khác vẫn về đủ.</summary>
    [Fact]
    public async Task Restore_OneSaveThatCannotComeBack_DoesNotStopTheRest()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var mgr = new ConsoleBackup(sim.CreateSubDir("console-partial"));
        var snapshot = await mgr.BackupAsync(sim.Link, [BackupGroup.Saves], null, CancellationToken.None);
        Assert.Empty(snapshot.Skipped);
        var saves = await sim.Link.Client.SavesAsync();
        // Người dùng thứ hai không còn trên máy: save của họ không có chỗ để về.
        Directory.Delete(sim.HostPath("/user/home/2b3c4d5e"), recursive: true);
        var mine = saves.Where(s => s.UserId == 0x1a2b3c4d).ToList();
        foreach (var save in mine)
        {
            await File.WriteAllBytesAsync(sim.HostPath(save.ImagePath(save.Parts[0])), new byte[64]);
        }

        var problems = await mgr.RestoreAsync(sim.Link, snapshot, [BackupGroup.Saves], null, CancellationToken.None);
        Assert.Contains("Player 2", Assert.Single(problems).Item);
        Assert.All(mine, s => Assert.True(new FileInfo(sim.HostPath(s.ImagePath(s.Parts[0]))).Length > 1024, s.Path));
    }

    [Fact]
    public async Task Restore_RefusesPathOutsideGroupRoot()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var mgr = new ConsoleBackup(sim.CreateSubDir("console-tamper"));
        var snapshot = await mgr.BackupAsync(sim.Link, [BackupGroup.Homebrew], null, CancellationToken.None);

        // Sửa console-backup.json trỏ ra ngoài /data/homebrew để kiểm tra bảo vệ đường dẫn.
        var manifestPath = Path.Combine(snapshot.Folder, "console-backup.json");
        var text = await File.ReadAllTextAsync(manifestPath);
        var tampered = text.Replace("/data/homebrew/keep.pkg", "/user/app/PPSA01234/evil.pkg", StringComparison.Ordinal);
        Assert.NotEqual(text, tampered);
        await File.WriteAllTextAsync(manifestPath, tampered);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            mgr.RestoreAsync(sim.Link, snapshot, [BackupGroup.Homebrew], null, CancellationToken.None));
        Assert.False(File.Exists(sim.HostPath("/user/app/PPSA01234/evil.pkg")));
    }

    [Fact]
    public async Task HomebrewBackup_DisablesSelfConversion_AndPreservesSelfBytesExactly()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        // Tạo tệp mang magic PS5 SELF (0xEEF51454 LE): nếu không gửi lệnh SELF để tắt chuyển đổi, ftpsrv sẽ cố giải nén thành ELF và lỗi/sai byte.
        var rawSelf = new byte[256];
        rawSelf[0] = 0x54;
        rawSelf[1] = 0x14;
        rawSelf[2] = 0xF5;
        rawSelf[3] = 0xEE;
        new Random(7).NextBytes(rawSelf.AsSpan(4));
        WriteConsoleFile(sim, "/data/homebrew/sample.self", rawSelf);

        // Xác nhận kết nối mặc định (chưa gửi SELF) không thể tải nguyên tệp SELF này từ ftpsrv.
        using (var rawFtp = await sim.ConnectFtpAsync())
        {
            Assert.Contains(rawFtp.Features, f => f.Equals("SELF", StringComparison.OrdinalIgnoreCase));
            await Assert.ThrowsAsync<FtpException>(() => rawFtp.ReadAllBytesAsync("/data/homebrew/sample.self"));
        }

        // ConsoleBackup phải tắt SELF theo từng kết nối và tải tệp nguyên byte.
        var mgr = new ConsoleBackup(sim.CreateSubDir("console-self"));
        var snapshot = await mgr.BackupAsync(sim.Link, [BackupGroup.Homebrew], null, CancellationToken.None);
        var backedUpPath = Path.Combine(snapshot.Folder, "Homebrew", "sample.self");
        Assert.True(File.Exists(backedUpPath));
        Assert.Equal(rawSelf, await File.ReadAllBytesAsync(backedUpPath));
    }

    private static void WriteConsoleFile(SaveTestSimulator sim, string consolePath, byte[] data)
    {
        var full = sim.HostPath(consolePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
