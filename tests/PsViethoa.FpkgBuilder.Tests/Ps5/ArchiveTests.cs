using System.Diagnostics;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;
using SharpCompress.Common;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed class ArchiveTests(ITestOutputHelper output)
{
    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private static string CreateScratchDir()
    {
        var baseDir = Directory.Exists("/private/tmp") ? "/private/tmp" : Path.GetTempPath();
        var dir = Path.Combine(baseDir, "psvh-archive-unit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ── 1. Bảo mật, lọc rác, mã hoá tên tệp & chuẩn hoá Unicode ──────────────

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData(@"..\escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData(@"\etc\passwd")]
    [InlineData(@"\\server\share\x.txt")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData(@"C:\Windows\evil.dll")]
    [InlineData("C:evil.txt")]
    [InlineData("ok/bad\0name.txt")]
    public void SanitizeEntryPath_RejectsTraversalAbsoluteDriveAndNul(string raw)
    {
        Assert.Throws<ArchiveUnsafePathException>(() => ArchiveInspector.SanitizeEntryPath(raw));
    }

    [Theory]
    [InlineData("__MACOSX/game/file.txt")]
    [InlineData("game/__MACOSX/._file.txt")]
    [InlineData("game/._eboot.bin")]
    [InlineData("game/.DS_Store")]
    [InlineData("game/Thumbs.db")]
    public void SanitizeEntryPath_FiltersJunkEntries(string raw)
    {
        Assert.Null(ArchiveInspector.SanitizeEntryPath(raw));
    }

    [Fact]
    public void SanitizeEntryPath_NormalizesMacOsNfdToNfcAndWindowsBackslashes()
    {
        var nfd = "Việt hoá/Bản thử.txt".Normalize(NormalizationForm.FormD);
        var sanitized = ArchiveInspector.SanitizeEntryPath(@"Game\" + nfd);
        Assert.Equal("Game/Việt hoá/Bản thử.txt", sanitized);
        Assert.True(sanitized!.IsNormalized(NormalizationForm.FormC));
    }

    [Fact]
    public void DecodeEntryName_HandlesLegacyShiftJisWindows1252AndCp437()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjis = Encoding.GetEncoding(932).GetBytes("ゲーム/日本語.txt");
        var w1252 = Encoding.GetEncoding(1252).GetBytes("café/résumé.txt");
        var cp437 = Encoding.GetEncoding(437).GetBytes("caf\u00e9/über.txt");

        Assert.Equal("ゲーム/日本語.txt", ArchiveInspector.DecodeEntryName(sjis, 0, sjis.Length, EncodingType.Default, null));
        Assert.Equal("café/résumé.txt", ArchiveInspector.DecodeEntryName(w1252, 0, w1252.Length, EncodingType.Default, null));
        Assert.Equal("café/über.txt", ArchiveInspector.DecodeEntryName(cp437, 0, cp437.Length, EncodingType.Default, null));
    }

    // ── 2. Giải nén 2.000 tệp nhỏ + 1 tệp lớn lên trình giả lập + đo tốc độ & bộ nhớ ──

    [Fact]
    public async Task EndToEnd_UnpackZip_2000SmallAnd1LargeFile_WithThroughputAndPeakMemory()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var local = sim.CreateLocalDir("bench");
        var zipPath = Path.Combine(local, "bench-2000.zip");

        const int smallCount = 2000;
        const int smallSize = 512;
        const int largeSize = 16 * 1024 * 1024; // 16 MiB
        var rng = new Random(42);
        var largeData = new byte[largeSize];
        rng.NextBytes(largeData);

        var entries = new List<(string Name, byte[] Data, bool Stored)>(smallCount + 1);
        for (var i = 0; i < smallCount; i++)
        {
            var payload = Encoding.UTF8.GetBytes($"item-{i:D4}-" + new string((char)('a' + (i % 26)), smallSize - 10));
            entries.Add(($"PackRoot/sub{i % 20:D2}/f{i:D4}.txt", payload, false));
        }

        entries.Add(("PackRoot/big/payload.bin", largeData, true));
        ArchiveFixtures.CreateZip(zipPath, entries);

        // Đo tốc độ và đỉnh bộ nhớ quản lý / tập làm việc trong lúc giải nén thẳng lên PS5 (không ghi bản giải nén ra máy tính)
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memBefore = GC.GetTotalMemory(true);
        long peakManaged = memBefore;
        long peakWorkingSet = Process.GetCurrentProcess().WorkingSet64;

        var progressUpdates = 0;
        var sw = Stopwatch.StartNew();
        var result = await ArchiveUnpacker.UnpackToConsoleAsync(
            sim.Files,
            zipPath,
            "/data/unpack-bench",
            ConflictChoice.Replace,
            new ArchiveUnpackOptions(),
            new Progress<FileJobProgress>(_ =>
            {
                Interlocked.Increment(ref progressUpdates);
                var m = GC.GetTotalMemory(false);
                if (m > peakManaged) peakManaged = m;
                var ws = Process.GetCurrentProcess().WorkingSet64;
                if (ws > peakWorkingSet) peakWorkingSet = ws;
            }),
            cts.Token);
        sw.Stop();

        var totalBytes = (long)smallCount * smallSize + largeSize;
        var mbPerSec = (totalBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;
        var filesPerSec = (smallCount + 1) / sw.Elapsed.TotalSeconds;
        var deltaPeakManagedMb = (peakManaged - memBefore) / (1024.0 * 1024.0);
        var peakWsMb = peakWorkingSet / (1024.0 * 1024.0);

        output.WriteLine($"BENCHMARK Unpack 2000 small + 16 MiB large: elapsed={sw.Elapsed.TotalSeconds:F2}s, throughput={mbPerSec:F1} MB/s, rate={filesPerSec:F0} files/s, peakManagedDelta={deltaPeakManagedMb:F1} MiB, peakWS={peakWsMb:F1} MiB");

        Assert.Empty(result.Failed);
        Assert.Equal(smallCount + 1, result.Files);
        Assert.Equal(totalBytes, result.Bytes);

        // Kiểm tra không tạo lồng thư mục gốc hai lần và dữ liệu khớp từng byte
        Assert.True(File.Exists(sim.HostPath("/data/unpack-bench/PackRoot/sub00/f0000.txt")));
        Assert.True(File.Exists(sim.HostPath("/data/unpack-bench/PackRoot/sub19/f1999.txt")));
        Assert.False(Directory.Exists(sim.HostPath("/data/unpack-bench/PackRoot/PackRoot")));

        var uploadedLarge = File.ReadAllBytes(sim.HostPath("/data/unpack-bench/PackRoot/big/payload.bin"));
        Assert.True(largeData.AsSpan().SequenceEqual(uploadedLarge));
    }

    // ── 3. Bảo mật, liên kết, rác, bảng mã, NFC và thư mục gốc duy nhất trên simulator ──

    [Fact]
    public async Task EndToEnd_UnpackZipWithTraversal_RejectsAndWritesNothing()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var local = sim.CreateLocalDir("sec");
        var zipPath = ArchiveFixtures.CreateRawZip(Path.Combine(local, "evil.zip"),
        [
            (Encoding.UTF8.GetBytes("good.txt"), "ok"u8.ToArray(), 0, 0x0800, null),
            (Encoding.UTF8.GetBytes("../escaped.txt"), "pwn"u8.ToArray(), 0, 0x0800, null),
        ]);

        await Assert.ThrowsAsync<ArchiveUnsafePathException>(() =>
            ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, zipPath, "/data/safe-target", ConflictChoice.Replace, ct: cts.Token));

        Assert.False(File.Exists(sim.HostPath("/data/escaped.txt")));
        Assert.False(File.Exists(sim.HostPath("/data/safe-target/good.txt")));
    }

    [Fact]
    public async Task EndToEnd_UnpackSkipsSymlinksAndJunk_PreservesCodePagesNfcAndDeduplicatesTopFolder()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var local = sim.CreateLocalDir("hygiene");
        var nfd = "MyGame/Tiếng Việt.txt".Normalize(NormalizationForm.FormD);
        var sjis = Encoding.GetEncoding(932).GetBytes("MyGame/ゲーム.txt");

        var zipPath = ArchiveFixtures.CreateRawZip(Path.Combine(local, "MyGame.zip"),
        [
            (Encoding.UTF8.GetBytes(nfd), "nfc-ok"u8.ToArray(), 0, 0x0800, null),
            (sjis, "sjis-ok"u8.ToArray(), 0, 0, null),
            (Encoding.UTF8.GetBytes("MyGame/sym.txt"), "/etc/passwd"u8.ToArray(), 0xA1FF0000u, 0x0800, null), // Unix symlink mode 0xA000
            (Encoding.UTF8.GetBytes("__MACOSX/MyGame/._Tiếng Việt.txt"), "junk"u8.ToArray(), 0, 0x0800, null),
            (Encoding.UTF8.GetBytes("MyGame/.DS_Store"), "junk"u8.ToArray(), 0, 0x0800, null),
            (Encoding.UTF8.GetBytes("MyGame/._hidden"), "junk"u8.ToArray(), 0, 0x0800, null),
            (Encoding.UTF8.GetBytes("MyGame/Thumbs.db"), "junk"u8.ToArray(), 0, 0x0800, null),
        ]);

        // Giải nén vào /data/dest/MyGame -> không tạo /data/dest/MyGame/MyGame
        var result = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, zipPath, "/data/dest/MyGame", ConflictChoice.Replace, ct: cts.Token);
        Assert.Empty(result.Failed);
        Assert.Equal(2, result.Files);
        Assert.Equal(1, result.Skipped); // symlink bị bỏ qua

        Assert.Equal("nfc-ok", File.ReadAllText(sim.HostPath("/data/dest/MyGame/Tiếng Việt.txt")));
        Assert.Equal("sjis-ok", File.ReadAllText(sim.HostPath("/data/dest/MyGame/ゲーム.txt")));
        Assert.False(File.Exists(sim.HostPath("/data/dest/MyGame/sym.txt")));
        Assert.False(File.Exists(sim.HostPath("/data/dest/MyGame/.DS_Store")));
        Assert.False(File.Exists(sim.HostPath("/data/dest/MyGame/Thumbs.db")));
        Assert.False(Directory.Exists(sim.HostPath("/data/dest/MyGame/MyGame")));
        Assert.False(Directory.Exists(sim.HostPath("/data/dest/MyGame/__MACOSX")));
    }

    // ── 4. Kho bị cụt / sai kích thước công bố -> báo lỗi rõ & không để lại tệp dở trên PS5 ──

    [Fact]
    public async Task EndToEnd_CutArchiveAndLyingSize_FailCleanlyWithNoHalfFileOnConsole()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var local = sim.CreateLocalDir("corrupt");

        // 1. .tar.zst bị cắt cụt giữa tệp lớn 2 MiB
        var big = new byte[2 * 1024 * 1024];
        new Random(9).NextBytes(big);
        var tarZst = ArchiveFixtures.CreateTar(Path.Combine(local, "full.tar.zst"), [("big.bin", big)], CompressionType.ZStandard);
        var raw = File.ReadAllBytes(tarZst);
        var cutPath = Path.Combine(local, "cut.tar.zst");
        File.WriteAllBytes(cutPath, raw[..(raw.Length / 2)]);

        await Assert.ThrowsAsync<ArchiveCorruptException>(() =>
            ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, cutPath, "/data/cut-dest", ConflictChoice.Replace, new ArchiveUnpackOptions(WrapLooseFiles: false), ct: cts.Token));

        var hostDir = sim.HostPath("/data/cut-dest");
        Assert.Empty(Directory.GetFiles(hostDir, "*", SearchOption.AllDirectories));

        // 2. ZIP khai báo sai kích thước (tiêu đề báo lớn hơn thực tế)
        var lyingZip = ArchiveFixtures.CreateRawZip(Path.Combine(local, "lying.zip"),
        [
            (Encoding.UTF8.GetBytes("bad.bin"), new byte[1024], 0, 0x0800, OverrideUncompSize: 4096),
        ]);

        await Assert.ThrowsAsync<ArchiveCorruptException>(() =>
            ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, lyingZip, "/data/lying-dest", ConflictChoice.Replace, new ArchiveUnpackOptions(WrapLooseFiles: false), ct: cts.Token));

        Assert.Empty(Directory.GetFiles(sim.HostPath("/data/lying-dest"), "*", SearchOption.AllDirectories));
    }

    // ── 5. Đủ định dạng: .tar.gz, .tar.xz, .tar.bz2, .tar.zst, .gz, .xz, .bz2, .zst, .7z, .rar ──

    [Fact]
    public async Task EndToEnd_UnpackAllSupportedFormatsAndMultiPartAndPasswords()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var local = sim.CreateLocalDir("formats");
        var payload = "Nội dung kiểm thử đa định dạng 12345"u8.ToArray();

        // .tar, .tar.gz, .tar.bz2, .tar.zst, .tar.xz
        var tarFormats = new (string Ext, CompressionType Comp)[]
        {
            (".tar", CompressionType.None),
            (".tar.gz", CompressionType.GZip),
            (".tar.bz2", CompressionType.BZip2),
            (".tar.zst", CompressionType.ZStandard),
            (".tar.xz", CompressionType.LZMA),
        };
        foreach (var (ext, comp) in tarFormats)
        {
            var p = ArchiveFixtures.CreateTar(Path.Combine(local, "sample" + ext), [("inner/data.txt", payload)], comp);
            var dest = "/data/fmt-" + ext.Replace('.', '-');
            var res = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, p, dest, ConflictChoice.Replace, ct: cts.Token);
            Assert.Empty(res.Failed);
            Assert.Equal(payload, File.ReadAllBytes(sim.HostPath(dest + "/inner/data.txt")));
        }

        // Tệp nén đơn: .gz, .bz2, .zst, .xz
        foreach (var ext in new[] { ".gz", ".bz2", ".zst", ".xz" })
        {
            var p = ArchiveFixtures.CreateSingleCompressed(Path.Combine(local, "single.bin" + ext), payload);
            var dest = "/data/single-" + ext.TrimStart('.');
            var res = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, p, dest, ConflictChoice.Replace, ct: cts.Token);
            Assert.Empty(res.Failed);
            Assert.Equal(payload, File.ReadAllBytes(sim.HostPath(dest + "/single.bin")));
        }

        // .7z (cả thường, solid và mật khẩu)
        var sevenZ = ArchiveFixtures.Create7z(Path.Combine(local, "solid.7z"), [("s/a.txt", payload), ("s/b.txt", payload)], solid: true);
        var res7z = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, sevenZ, "/data/fmt-7z", ConflictChoice.Replace, ct: cts.Token);
        Assert.Empty(res7z.Failed);
        Assert.Equal(payload, File.ReadAllBytes(sim.HostPath("/data/fmt-7z/s/a.txt")));
        Assert.Equal(payload, File.ReadAllBytes(sim.HostPath("/data/fmt-7z/s/b.txt")));

        if (ArchiveFixtures.Has7zCli)
        {
            // Mật khẩu 7z (-mhe=on: mã hoá cả tiêu đề)
            var pw7z = ArchiveFixtures.Create7z(Path.Combine(local, "secret.7z"), [("secret.txt", payload)], password: "my-password", encryptHeaders: true);

            // Inspect không mật khẩu -> báo NeedsPassword
            var lockedItem = Assert.Single(await IntakeScanner.InspectAsync([pw7z], cts.Token));
            Assert.True(lockedItem.NeedsPassword);

            // Mật khẩu sai -> ArchivePasswordException (PasswordWasProvided = true)
            var wrongEx = await Assert.ThrowsAsync<ArchivePasswordException>(() =>
                IntakeScanner.ReinspectArchiveAsync(lockedItem, "wrong-pw", ct: cts.Token));
            Assert.True(wrongEx.PasswordWasProvided);

            var wrongUnpack = await Assert.ThrowsAsync<ArchivePasswordException>(() =>
                ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, pw7z, "/data/fmt-pw", ConflictChoice.Replace, new ArchiveUnpackOptions(Password: "wrong-pw"), ct: cts.Token));
            Assert.True(wrongUnpack.PasswordWasProvided);

            // Thiếu mật khẩu -> ArchivePasswordException (PasswordWasProvided = false)
            var missingPw = await Assert.ThrowsAsync<ArchivePasswordException>(() =>
                ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, pw7z, "/data/fmt-pw", ConflictChoice.Replace, ct: cts.Token));
            Assert.False(missingPw.PasswordWasProvided);

            // Mật khẩu đúng -> mở khoá và giải nén thành công
            var unlocked = await IntakeScanner.ReinspectArchiveAsync(lockedItem, "my-password", ct: cts.Token);
            Assert.False(unlocked.NeedsPassword);
            var resPw = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, pw7z, "/data/fmt-pw", ConflictChoice.Replace,
                new ArchiveUnpackOptions(Password: "my-password", WrapLooseFiles: false), ct: cts.Token);
            Assert.Empty(resPw.Failed);
            Assert.Equal(payload, File.ReadAllBytes(sim.HostPath("/data/fmt-pw/secret.txt")));
        }

        // .rar (đơn và nhiều phần .part1.rar / .part2.rar)
        var rarParts = ArchiveFixtures.CreateSyntheticRar4Stored(Path.Combine(local, "multi"), "rdir/hello.txt", payload, partsCount: 2);
        Assert.Equal(2, rarParts.Count);
        var resRar = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, rarParts[0], "/data/fmt-rar", ConflictChoice.Replace, ct: cts.Token);
        Assert.Empty(resRar.Failed);
        Assert.Equal(payload, File.ReadAllBytes(sim.HostPath("/data/fmt-rar/rdir/hello.txt")));

        // Xung đột Skip / KeepBoth khi giải nén
        var zipConflict = ArchiveFixtures.CreateZip(Path.Combine(local, "conf.zip"), [("dup.txt", "v2"u8.ToArray(), false)]);
        File.WriteAllText(sim.HostPath("/data/fmt-rar/rdir/dup.txt"), "v1");
        var skipRes = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, zipConflict, "/data/fmt-rar/rdir", ConflictChoice.Skip, new ArchiveUnpackOptions(WrapLooseFiles: false), ct: cts.Token);
        Assert.Equal(1, skipRes.Skipped);
        Assert.Equal("v1", File.ReadAllText(sim.HostPath("/data/fmt-rar/rdir/dup.txt")));

        var keepRes = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, zipConflict, "/data/fmt-rar/rdir", ConflictChoice.KeepBoth, new ArchiveUnpackOptions(WrapLooseFiles: false), ct: cts.Token);
        Assert.Equal(1, keepRes.Files);
        Assert.Equal("v1", File.ReadAllText(sim.HostPath("/data/fmt-rar/rdir/dup.txt")));
        Assert.Equal("v2", File.ReadAllText(sim.HostPath("/data/fmt-rar/rdir/dup (2).txt")));
    }

    // ── 6. Cài gói từ kho lưu trữ (stored ZIP, compressed ZIP, .tar.zst, .7z, multi-part) qua PkgInstaller ──

    [Fact]
    public async Task EndToEnd_InstallPackageFromStoredZip_ZeroTempWrites()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var pkg = new TestPackage(size: (2 << 20) + 17);
        var pkgBytes = File.ReadAllBytes(pkg.Path);
        var local = sim.CreateLocalDir("stored-zip");
        var tempDir = sim.CreateLocalDir("isolated-temp");
        var zipPath = ArchiveFixtures.CreateZip(Path.Combine(local, "game-stored.zip"), [("folder/game.pkg", pkgBytes, Stored: true)]);

        var summary = ArchiveInspector.Inspect(zipPath, ct: cts.Token);
        var entry = Assert.Single(summary.Packages);
        Assert.True(entry.IsStored);
        Assert.NotNull(entry.ProbedPackage);
        Assert.Equal(TestPackage.Title, entry.ProbedPackage!.Title);

        using var prepared = await ArchivePackageSession.PrepareAsync(zipPath, entry, tempFolder: tempDir, ct: cts.Token);
        Assert.False(prepared.ExtractedToTemp);
        Assert.Null(prepared.TempFilePath);
        Assert.Empty(Directory.GetFileSystemEntries(tempDir)); // Không ghi bất kỳ byte nào ra đĩa tạm!

        await using var installer = new PkgInstaller();
        var outcome = await installer.InstallAsync(sim.Link, prepared.Package, null, cts.Token);
        Assert.True(outcome.Verified, sim.Log);
        var installed = File.ReadAllBytes(sim.HostPath("/user/app/PPSA12345/app.pkg"));
        Assert.True(pkgBytes.AsSpan().SequenceEqual(installed));
        Assert.Empty(Directory.GetFileSystemEntries(tempDir));
    }

    [Fact]
    public async Task EndToEnd_InstallPackageFromCompressedZip_ExtractsToTempAndDeletesAfterInstall()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var pkg = new TestPackage(size: (2 << 20) + 33);
        var pkgBytes = File.ReadAllBytes(pkg.Path);
        var local = sim.CreateLocalDir("comp-zip");
        var tempDir = sim.CreateLocalDir("isolated-temp");
        var zipPath = ArchiveFixtures.CreateZip(Path.Combine(local, "game-deflate.zip"), [("game.pkg", pkgBytes, Stored: false)]);

        var summary = ArchiveInspector.Inspect(zipPath, ct: cts.Token);
        var entry = Assert.Single(summary.Packages);
        Assert.False(entry.IsStored);

        string? stagedPath;
        await using (var installer = new PkgInstaller())
        using (var prepared = await ArchivePackageSession.PrepareAsync(zipPath, entry, tempFolder: tempDir, ct: cts.Token))
        {
            Assert.True(prepared.ExtractedToTemp);
            stagedPath = prepared.TempFilePath;
            Assert.NotNull(stagedPath);
            Assert.True(File.Exists(stagedPath));

            var outcome = await installer.InstallAsync(sim.Link, prepared.Package, null, cts.Token);
            Assert.True(outcome.Verified, sim.Log);
        }

        // Tệp tạm đã bị xoá sạch sau khi cài xong
        Assert.False(File.Exists(stagedPath));
        var installed = File.ReadAllBytes(sim.HostPath("/user/app/PPSA12345/app.pkg"));
        Assert.True(pkgBytes.AsSpan().SequenceEqual(installed));
    }

    [Fact]
    public async Task EndToEnd_InstallPackageFromTarZstAnd7zAndMultiPart()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var local = sim.CreateLocalDir("multi-install");
        var tempDir = sim.CreateLocalDir("isolated-temp");
        await using var installer = new PkgInstaller();

        // 1. .tar.zst
        using (var pkg1 = new TestPackage(id: "UP9000-PPSA11111_00-ABCDEFGHIJKLMNOP", size: (1 << 20) + 11))
        {
            var bytes = File.ReadAllBytes(pkg1.Path);
            var tarZst = ArchiveFixtures.CreateTar(Path.Combine(local, "g1.tar.zst"), [("g1.pkg", bytes)], CompressionType.ZStandard);
            var outcomes = await IntakeExecutor.InstallArchiveAsync(sim.Link, installer, tarZst, new ArchiveInstallOptions(TempFolder: tempDir), ct: cts.Token);
            Assert.True(Assert.Single(outcomes).Verified, sim.Log);
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(sim.HostPath("/user/app/PPSA11111/app.pkg"))));
        }

        // 2. .7z
        using (var pkg2 = new TestPackage(id: "UP9000-PPSA22222_00-ABCDEFGHIJKLMNOP", size: (1 << 20) + 22))
        {
            var bytes = File.ReadAllBytes(pkg2.Path);
            var sevenZ = ArchiveFixtures.Create7z(Path.Combine(local, "g2.7z"), [("g2.pkg", bytes)]);
            var outcomes = await IntakeExecutor.InstallArchiveAsync(sim.Link, installer, sevenZ, new ArchiveInstallOptions(TempFolder: tempDir), ct: cts.Token);
            Assert.True(Assert.Single(outcomes).Verified, sim.Log);
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(sim.HostPath("/user/app/PPSA22222/app.pkg"))));
        }

        // 3. Multi-part stored .zip.001 / .zip.002 (đọc trực tiếp xuyên qua 2 phần, không ghi đĩa tạm!)
        using (var pkg3 = new TestPackage(id: "UP9000-PPSA33333_00-ABCDEFGHIJKLMNOP", size: (2 << 20) + 33))
        {
            var bytes = File.ReadAllBytes(pkg3.Path);
            var zipPath = ArchiveFixtures.CreateZip(Path.Combine(local, "g3.zip"), [("g3.pkg", bytes, Stored: true)]);
            var parts = ArchiveFixtures.SplitIntoNumberedVolumes(zipPath, 900 * 1024);
            Assert.True(parts.Count >= 3);

            var summary = ArchiveInspector.Inspect(parts[0], ct: cts.Token);
            var entry = Assert.Single(summary.Packages);
            Assert.True(entry.IsStored);

            using var prepared = await ArchivePackageSession.PrepareAsync(parts[0], entry, tempFolder: tempDir, ct: cts.Token);
            Assert.False(prepared.ExtractedToTemp);

            var outcome = await installer.InstallAsync(sim.Link, prepared.Package, null, cts.Token);
            Assert.True(outcome.Verified, sim.Log);
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(sim.HostPath("/user/app/PPSA33333/app.pkg"))));
        }

        // 4. Multi-part stored .part1.rar / .part2.rar (đọc trực tiếp xuyên qua 2 phần RAR4, không ghi đĩa tạm!)
        using (var pkg4 = new TestPackage(id: "UP9000-PPSA44444_00-ABCDEFGHIJKLMNOP", size: (1 << 20) + 44))
        {
            var bytes = File.ReadAllBytes(pkg4.Path);
            var rarParts = ArchiveFixtures.CreateSyntheticRar4Stored(Path.Combine(local, "g4"), "g4.pkg", bytes, partsCount: 2);
            var summary = ArchiveInspector.Inspect(rarParts[1], ct: cts.Token); // đưa phần 2 vẫn tự tìm phần 1!
            var entry = Assert.Single(summary.Packages);
            Assert.True(entry.IsStored);

            using var prepared = await ArchivePackageSession.PrepareAsync(rarParts[0], entry, tempFolder: tempDir, ct: cts.Token);
            Assert.False(prepared.ExtractedToTemp);

            var outcome = await installer.InstallAsync(sim.Link, prepared.Package, null, cts.Token);
            Assert.True(outcome.Verified, sim.Log);
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(sim.HostPath("/user/app/PPSA44444/app.pkg"))));
        }

        // Không còn tệp tạm nào sót lại
        var stagingRoot = Path.Combine(tempDir, "psvh-intake-pkg");
        Assert.True(!Directory.Exists(stagingRoot) || Directory.GetFileSystemEntries(stagingRoot).Length == 0);
    }

    [Fact]
    public void CleanupOrphanedTemp_LeavesUnmarkedAndUnrelatedDirectoriesAlone()
    {
        var scratch = Directory.CreateTempSubdirectory();
        try
        {
            var root = Path.Combine(scratch.FullName, "psvh-intake-pkg");
            var starting = Directory.CreateDirectory(Path.Combine(root, $"{Environment.ProcessId}-starting"));
            var unrelated = Directory.CreateDirectory(Path.Combine(root, "my-files"));
            File.WriteAllText(Path.Combine(unrelated.FullName, ".lock"), "999999");
            Assert.Equal(0, ArchivePackageSession.CleanupOrphanedTemp(scratch.FullName));
            Assert.True(Directory.Exists(starting.FullName));
            Assert.True(Directory.Exists(unrelated.FullName));
        }
        finally
        {
            scratch.Delete(true);
        }
    }

    [Theory]
    [InlineData("game.part10000.rar")]
    [InlineData("game.z10000")]
    public void ResolveVolumes_LimitsMissingNamesForSparseSets(string leaf)
    {
        var scratch = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(scratch.FullName, leaf);
            File.WriteAllBytes(file, []);
            var set = ArchiveInspector.ResolveVolumes(file);
            Assert.Contains(file, set.VolumePaths);
            Assert.InRange(set.MissingParts.Count, 1, 256);
        }
        finally
        {
            scratch.Delete(true);
        }
    }

    [Fact]
    public void Drop_RetainsDriveRootAndSkipsAppleDouble()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var item = Assert.Single(ArchiveInspector.GroupDroppedPaths([root, Path.Combine(root, "._file.pkg")]));
        Assert.Equal(root, item.OriginalPath);
    }

    [Fact]
    public void Inspect_KeepsCaseDistinctTopFoldersSeparate()
    {
        using var pkg = new TestPackage();
        var zip = ArchiveFixtures.CreateZip(pkg.Path + ".zip", [("Game/a", new byte[] { 1 }, true), ("game/a", new byte[] { 2 }, true)]);
        Assert.Null(ArchiveInspector.Inspect(zip).SingleTopFolder);
    }

    [Fact]
    public async Task Prepare_PackagesAfterTheTarPreviewAreIncluded()
    {
        using var pkg = new TestPackage();
        var entries = Enumerable.Range(0, 512).Select(i => ($"game/f{i}", new byte[] { 1 })).ToList();
        entries.Add(("CON.pkg", File.ReadAllBytes(pkg.Path)));
        var path = ArchiveFixtures.CreateTar(pkg.Path + ".tar.gz", entries, CompressionType.GZip);
        using (var stream = File.OpenWrite(path))
        {
            // Đệm số 0 sau gzip để vượt ngưỡng xem nhanh mà không phải nén 64 MiB.
            stream.SetLength((64L << 20) + 1);
        }

        using var result = await ArchivePackageSession.PrepareAllAsync(path, tempFolder: Path.GetDirectoryName(path));
        var item = Assert.Single(result.Items);
        Assert.Equal(TestPackage.Id, item.Package.ContentId);
        Assert.Equal("_CON.pkg", Path.GetFileName(item.TempFilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prepare_TruncatedGzipDoesNotPublishAPartialPackage(bool plausibleSize)
    {
        using var pkg = new TestPackage();
        var path = ArchiveFixtures.CreateSingleCompressed(pkg.Path + ".gz", File.ReadAllBytes(pkg.Path));
        using (var stream = File.OpenWrite(path))
        {
            stream.SetLength(stream.Length / 2);
            if (plausibleSize)
            {
                stream.Seek(-8, SeekOrigin.End);
                stream.Write([0, 0, 0, 0, 10, 0, 0, 0]);
            }
        }

        var entry = Assert.Single(ArchiveInspector.Inspect(path).Packages);
        await Assert.ThrowsAsync<ArchiveCorruptException>(async () =>
        {
            using var prepared = await ArchivePackageSession.PrepareAsync(path, entry, tempFolder: Path.GetDirectoryName(path));
        });
    }

    [Fact]
    public async Task Prepare_ConcatenatedGzipMembersUseTheWholePackage()
    {
        using var pkg = new TestPackage();
        var bytes = File.ReadAllBytes(pkg.Path);
        var path = pkg.Path + ".gz";
        using (var output = File.Create(path))
        {
            foreach (var part in bytes.Chunk(bytes.Length / 2))
            {
                using var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress, true);
                gzip.Write(part);
            }
        }

        var entry = Assert.Single(ArchiveInspector.Inspect(path).Packages);
        using var prepared = await ArchivePackageSession.PrepareAsync(path, entry, tempFolder: Path.GetDirectoryName(path));
        Assert.Equal(bytes, File.ReadAllBytes(prepared.TempFilePath!));
    }

    [Fact]
    public async Task CleanupOrphanedTemp_RemovesLeftoversFromDeadProcessAndKeepsActiveSession()
    {
        var scratch = CreateScratchDir();
        try
        {
            var tempDir = Path.Combine(scratch, "temp");
            var stagingRoot = Path.Combine(tempDir, "psvh-intake-pkg");
            var deadSession = Path.Combine(stagingRoot, "999999-deadcrash");
            Directory.CreateDirectory(deadSession);
            File.WriteAllText(Path.Combine(deadSession, ".lock"), "999999");
            File.WriteAllBytes(Path.Combine(deadSession, "leftover.pkg"), new byte[4096]);

            using var pkg = new TestPackage(size: 1 << 20);
            var zipPath = ArchiveFixtures.CreateZip(Path.Combine(scratch, "comp.zip"), [("game.pkg", File.ReadAllBytes(pkg.Path), Stored: false)]);
            var entry = Assert.Single(ArchiveInspector.Inspect(zipPath).Packages);

            // PrepareAsync tự gọi CleanupOrphanedTemp -> xoá deadSession nhưng giữ phiên sống hiện tại
            using var prepared = await ArchivePackageSession.PrepareAsync(zipPath, entry, tempFolder: tempDir);
            Assert.False(Directory.Exists(deadSession));
            Assert.True(File.Exists(prepared.TempFilePath));

            // Gọi CleanupOrphanedTemp lần nữa trong lúc phiên vẫn sống -> không được xoá phiên đang chạy!
            Assert.Equal(0, ArchivePackageSession.CleanupOrphanedTemp(tempDir));
            Assert.True(File.Exists(prepared.TempFilePath));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task EndToEnd_ZipAesPassword_MissingPart_AndCancelCleansHalfFiles()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        // Hạn chung cho cả bốn phần: máy đang bận (nhiều bộ test cùng chạy) thì 30 giây không đủ và bài hỏng oan.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var local = sim.CreateLocalDir("edge");

        // 1. Thiếu phần ở giữa (.zip.001 + .zip.003, thiếu .zip.002) -> báo lỗi rõ
        var rand = new byte[6000];
        new Random(11).NextBytes(rand);
        var fullZip = ArchiveFixtures.CreateZip(Path.Combine(local, "gap.zip"), [("a.bin", rand, true)]);
        var parts = ArchiveFixtures.SplitIntoNumberedVolumes(fullZip, 2000);
        Assert.True(parts.Count >= 3);
        File.Delete(parts[1]); // xoá phần 002

        var gapSummary = ArchiveInspector.Inspect(parts[0], ct: cts.Token);
        Assert.NotNull(gapSummary.MissingPartMessage);
        await Assert.ThrowsAsync<ArchiveCorruptException>(() =>
            ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, parts[0], "/data/gap", ConflictChoice.Replace, ct: cts.Token));

        // 2. ZIP mã hoá AES-256: sai mật khẩu ném ArchivePasswordException, đúng mật khẩu giải nén thành công
        if (ArchiveFixtures.SevenZipTool is { } tool)
        {
            var src = Path.Combine(local, "aes.txt");
            File.WriteAllText(src, "AES256 secret payload");
            var aesZip = Path.Combine(local, "aes.zip");
            ArchiveFixtures.RunTool(tool, "a", "-tzip", "-mem=AES256", "-paespass", aesZip, src);

            var wrong = await Assert.ThrowsAsync<ArchivePasswordException>(() =>
                ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, aesZip, "/data/aes-out", ConflictChoice.Replace, new ArchiveUnpackOptions(Password: "bad", WrapLooseFiles: false), ct: cts.Token));
            Assert.True(wrong.PasswordWasProvided);

            var ok = await ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, aesZip, "/data/aes-out", ConflictChoice.Replace, new ArchiveUnpackOptions(Password: "aespass", WrapLooseFiles: false), ct: cts.Token);
            Assert.Empty(ok.Failed);
            Assert.Equal("AES256 secret payload", File.ReadAllText(sim.HostPath("/data/aes-out/aes.txt")));
        }

        // 3. Huỷ giữa chừng khi giải nén tệp lớn -> không để lại tệp dở hay .psvh-part.* trên PS5
        var big = new byte[6 * 1024 * 1024];
        new Random(21).NextBytes(big);
        var bigTarBz2 = ArchiveFixtures.CreateTar(Path.Combine(local, "cancel-big.tar.bz2"), [("huge.bin", big)], CompressionType.BZip2);
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var progress = new SyncProgress<FileJobProgress>(p =>
        {
            if (p.Bytes > 0 && p.Bytes < p.TotalBytes)
            {
                cancelCts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveUnpacker.UnpackToConsoleAsync(sim.Files, bigTarBz2, "/data/cancel-out", ConflictChoice.Replace, new ArchiveUnpackOptions(WrapLooseFiles: false), progress, cancelCts.Token));

        var cancelled = sim.HostPath("/data/cancel-out");
        Assert.Empty(Directory.Exists(cancelled) ? Directory.GetFiles(cancelled, "*", SearchOption.AllDirectories) : []);

        // 4. Huỷ giữa chừng khi giải nén tạm gói bị nén -> xoá sạch thư mục tạm phiên đó
        var tempDir = sim.CreateLocalDir("cancel-temp");
        using var pkg = new TestPackage(size: 6 << 20);
        var compTarBz2 = ArchiveFixtures.CreateTar(Path.Combine(local, "cancel-pkg.tar.bz2"), [("big.pkg", File.ReadAllBytes(pkg.Path))], CompressionType.BZip2);
        var pkgEntry = Assert.Single(ArchiveInspector.Inspect(compTarBz2, ct: cts.Token).Packages);
        using var stageCancel = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchivePackageSession.PrepareAsync(compTarBz2, pkgEntry, tempFolder: tempDir, progress: new SyncProgress<ArchiveExtractProgress>(p =>
            {
                if (p.Bytes > 0 && p.Bytes < p.TotalBytes) stageCancel.Cancel();
            }), ct: stageCancel.Token));
        var stagingRoot = Path.Combine(tempDir, "psvh-intake-pkg");
        Assert.True(!Directory.Exists(stagingRoot) || Directory.GetFileSystemEntries(stagingRoot).Length == 0);
    }
}
