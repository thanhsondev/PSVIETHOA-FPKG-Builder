using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed class IntakeTests
{
    private static string CreateScratchDir()
    {
        var baseDir = Directory.Exists("/private/tmp") ? "/private/tmp" : Path.GetTempPath();
        var dir = Path.Combine(baseDir, "psvh-intake-unit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string CreatePs5GameFolder(string parent, string folderName, string titleId = "PPSA03355", string title = "Hades Test", string version = "01.002.000")
    {
        var root = Path.Combine(parent, folderName);
        var sceSys = Path.Combine(root, "sce_sys");
        Directory.CreateDirectory(sceSys);
        File.WriteAllText(Path.Combine(sceSys, "param.json"),
            $$"""
              {
                "titleId": "{{titleId}}",
                "contentId": "UP9000-{{titleId}}_00-HADESTEST0000000",
                "contentVersion": "{{version}}",
                "localizedParameters": {
                  "defaultLanguage": "en-US",
                  "en-US": { "titleName": "{{title}}" }
                }
              }
              """);
        File.WriteAllBytes(Path.Combine(sceSys, "icon0.png"), TestPackage.Icon);
        File.WriteAllBytes(Path.Combine(root, "eboot.bin"), new byte[1024]);
        return root;
    }

    private static string CreatePs4GameFolder(string parent, string folderName, string titleId = "CUSA12345", string title = "PS4 Dump Test")
    {
        var root = Path.Combine(parent, folderName);
        var sceSys = Path.Combine(root, "sce_sys");
        Directory.CreateDirectory(sceSys);
        var sfo = new Ps4SfoDocument();
        sfo.Add("TITLE", Ps4SfoDocument.Utf8, title);
        sfo.Add("TITLE_ID", Ps4SfoDocument.Utf8, titleId);
        sfo.Add("APP_VER", Ps4SfoDocument.Utf8, "01.20");
        File.WriteAllBytes(Path.Combine(sceSys, "param.sfo"), sfo.ToBytes());
        File.WriteAllBytes(Path.Combine(sceSys, "icon0.png"), TestPackage.Icon);
        File.WriteAllBytes(Path.Combine(root, "eboot.bin"), new byte[512]);
        return root;
    }

    [Fact]
    public async Task Inspect_ClassifiesAllDroppedKindsWithExpectedActionOrder()
    {
        var scratch = CreateScratchDir();
        try
        {
            using var ps5Pkg = new TestPackage();
            using var ps4Pkg = new TestPackage(magic: "CNT", type: 0x1A, id: TestPackage.Ps4Id);

            // Game folder ở cấp 0, cấp 1 và cấp 2
            var game0 = CreatePs5GameFolder(scratch, "PPSA00001", "PPSA00001", "Depth Zero");
            var wrap1 = Path.Combine(scratch, "Wrap1");
            var game1 = CreatePs5GameFolder(wrap1, "PPSA00002", "PPSA00002", "Depth One");
            var wrap2 = Path.Combine(scratch, "Wrap2");
            var game2 = CreatePs4GameFolder(Path.Combine(wrap2, "Sub"), "CUSA00003", "CUSA00003", "Depth Two PS4");

            // Ảnh đĩa game (.ffpfsc / .exfat / .ffpkg)
            var fakeImage = Path.Combine(scratch, "MyImage.ffpfsc");
            File.WriteAllBytes(fakeImage, new byte[4096]);

            // Kho lưu trữ không có gói và kho lưu trữ có gói
            var zipFiles = ArchiveFixtures.CreateZip(Path.Combine(scratch, "docs.zip"), [("readme.txt", "hello"u8.ToArray(), false)]);
            var zipPkg = ArchiveFixtures.CreateZip(Path.Combine(scratch, "pkg-stored.zip"), [("game.pkg", File.ReadAllBytes(ps5Pkg.Path), true)]);

            // Thư mục chứa nhiều gói .pkg (mở rộng thành từng mục)
            var pkgFolder = Path.Combine(scratch, "PkgBatch");
            Directory.CreateDirectory(pkgFolder);
            File.Copy(ps5Pkg.Path, Path.Combine(pkgFolder, "base.pkg"));
            using var patchPkg = new TestPackage(type: 0x20, flags: 0x40000000);
            File.Copy(patchPkg.Path, Path.Combine(pkgFolder, "patch.pkg"));

            // Tệp và thư mục bất kỳ khác
            var plainFile = Path.Combine(scratch, "notes.txt");
            File.WriteAllText(plainFile, "plain");
            var plainDir = Path.Combine(scratch, "MiscFolder");
            Directory.CreateDirectory(plainDir);
            File.WriteAllText(Path.Combine(plainDir, "a.txt"), "abc");

            var items = await IntakeScanner.InspectAsync([
                ps5Pkg.Path, ps4Pkg.Path, game0, wrap1, wrap2, fakeImage, zipFiles, zipPkg, pkgFolder, plainFile, plainDir
            ]);

            // 11 nguồn vào, nhưng pkgFolder có 2 gói => 12 mục
            Assert.Equal(12, items.Count);

            // PS5 PKG
            Assert.Equal(IntakeKind.Package, items[0].Kind);
            Assert.Equal([IntakeAction.Install], items[0].Actions);
            Assert.Equal(SavePlatform.Ps5, items[0].Platform);
            Assert.Equal("PPSA12345", items[0].TitleId);
            Assert.Equal(TestPackage.Title, items[0].Title);
            Assert.NotNull(items[0].Icon);

            // PS4 PKG
            Assert.Equal(IntakeKind.Package, items[1].Kind);
            Assert.Equal([IntakeAction.Install], items[1].Actions);
            Assert.Equal(SavePlatform.Ps4, items[1].Platform);
            Assert.Equal("CUSA12345", items[1].TitleId);

            // Game folder cấp 0
            Assert.Equal(IntakeKind.GameFolder, items[2].Kind);
            Assert.Equal([IntakeAction.BuildAndInstall, IntakeAction.CopyGame], items[2].Actions);
            Assert.Equal("Depth Zero", items[2].Title);
            Assert.Equal("PPSA00001", items[2].TitleId);
            Assert.Equal("01.002.000", items[2].Version);
            Assert.NotNull(items[2].Icon);
            Assert.Null(items[2].Size); // Đếm trong nền!
            Assert.True(items[2].NeedsSizeCalculation);

            // Game folder cấp 1
            Assert.Equal(IntakeKind.GameFolder, items[3].Kind);
            Assert.Equal(Path.GetFullPath(game1), items[3].ResolvedPath);
            Assert.Equal("Depth One", items[3].Title);

            // Game folder cấp 2 (PS4 param.sfo)
            Assert.Equal(IntakeKind.GameFolder, items[4].Kind);
            Assert.Equal(Path.GetFullPath(game2), items[4].ResolvedPath);
            Assert.Equal(SavePlatform.Ps4, items[4].Platform);
            Assert.Equal("Depth Two PS4", items[4].Title);
            Assert.Equal("CUSA00003", items[4].TitleId);
            Assert.Equal("01.20", items[4].Version);

            // Disk image (.ffpfsc)
            Assert.Equal(IntakeKind.DiskImage, items[5].Kind);
            Assert.Equal([IntakeAction.BuildAndInstall, IntakeAction.CopyGame], items[5].Actions);

            // Archive không có gói
            Assert.Equal(IntakeKind.Archive, items[6].Kind);
            Assert.Equal([IntakeAction.UnpackToConsole, IntakeAction.CopyFile], items[6].Actions);

            // Archive có gói lưu không nén -> đề xuất Install đầu tiên và đọc sẵn metadata
            Assert.Equal(IntakeKind.Archive, items[7].Kind);
            Assert.Equal([IntakeAction.Install, IntakeAction.UnpackToConsole, IntakeAction.CopyFile], items[7].Actions);
            Assert.Equal(TestPackage.Title, items[7].Title);
            Assert.Equal("PPSA12345", items[7].TitleId);
            Assert.NotNull(items[7].Icon);

            // Thư mục chứa gói -> mở rộng thành 2 mục Package theo thứ tự Base -> Patch
            Assert.Equal(IntakeKind.Package, items[8].Kind);
            Assert.Equal(PackageRole.Base, items[8].Package!.Role);
            Assert.Equal(IntakeKind.Package, items[9].Kind);
            Assert.Equal(PackageRole.Patch, items[9].Package!.Role);

            // Tệp & thư mục thông thường
            Assert.Equal(IntakeKind.File, items[10].Kind);
            Assert.Equal([IntakeAction.CopyFile], items[10].Actions);
            Assert.Equal(5, items[10].Size);

            Assert.Equal(IntakeKind.Folder, items[11].Kind);
            Assert.Equal([IntakeAction.CopyFile], items[11].Actions);
            Assert.Null(items[11].Size);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task MeasureSizeAsync_CountsFolderInBackgroundAndSupportsCancellation()
    {
        var scratch = CreateScratchDir();
        try
        {
            var game = CreatePs5GameFolder(scratch, "LargeDump");
            var assets = Path.Combine(game, "assets");
            Directory.CreateDirectory(assets);
            var expectedPayload = 0L;
            for (var i = 0; i < 400; i++)
            {
                var sub = Path.Combine(assets, $"b{i % 8}");
                Directory.CreateDirectory(sub);
                var data = new byte[256];
                File.WriteAllBytes(Path.Combine(sub, $"f{i:D4}.bin"), data);
                expectedPayload += data.Length;
            }

            var items = await IntakeScanner.InspectAsync([game]);
            var item = Assert.Single(items);
            Assert.Null(item.Size);

            var reports = new List<IntakeSizeProgress>();
            var measured = await IntakeScanner.MeasureSizeAsync(item, new Progress<IntakeSizeProgress>(p => { lock (reports) reports.Add(p); }));
            Assert.True(measured.Bytes >= expectedPayload + 1024);
            Assert.True(measured.Files >= 403);

            // Huỷ ngay khi bắt đầu
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IntakeScanner.MeasureSizeAsync(item, null, cts.Token));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task Inspect_GroupsMultiPartVolumesIntoOneItemAndNeverLocksSource()
    {
        var scratch = CreateScratchDir();
        try
        {
            var randomData = new byte[4096];
            new Random(7).NextBytes(randomData);
            var zipPath = ArchiveFixtures.CreateZip(Path.Combine(scratch, "multi.zip"), [("a.bin", randomData, true)]);
            var parts = ArchiveFixtures.SplitIntoNumberedVolumes(zipPath, 1500);
            Assert.True(parts.Count >= 2);

            var items = await IntakeScanner.InspectAsync(parts);
            var single = Assert.Single(items);
            Assert.Equal(IntakeKind.Archive, single.Kind);
            Assert.Equal(parts.Count, single.Archive!.VolumePaths.Count);

            // Nguồn không bị khoá hay sửa đổi: mở ghi độc quyền và xoá được ngay
            foreach (var p in parts)
            {
                using (var exclusive = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.True(exclusive.Length > 0);
                }
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void DestinationsAndLocalTempSpaceCheck_WorkCorrectly()
    {
        var item = new IntakeItem(
            IntakeKind.GameFolder, "/tmp/PPSA03355", "/tmp/PPSA03355", "Hades", "PPSA03355", "01.000.000",
            SavePlatform.Ps5, null, null, null, [IntakeAction.BuildAndInstall, IntakeAction.CopyGame], "PPSA03355", null, null, null);

        Assert.Equal("/data/homebrew", IntakeDestinations.GameHomebrewRoot(null));
        Assert.Equal("/data/homebrew", IntakeDestinations.GameHomebrewRoot(new ConsoleVolume("/user", VolumeKind.Internal, "dev", "ufs", 100, 50)));
        Assert.Equal("/mnt/ext1/homebrew", IntakeDestinations.GameHomebrewRoot(new ConsoleVolume("/mnt/ext1", VolumeKind.M2, "dev", "ufs", 100, 50)));
        Assert.Equal("/mnt/usb0/homebrew/PPSA03355", IntakeDestinations.GameDestination(new ConsoleVolume("/mnt/usb0", VolumeKind.Usb, "dev", "exfat", 100, 50), item));
        Assert.Equal("/data/homebrew/CustomName", IntakeDestinations.GameDestination(null, item, "CustomName"));

        var ok = IntakeSpace.CheckLocalTemp(1024);
        Assert.True(ok.Sufficient);
        Assert.Equal(0, ok.MissingBytes);
        Assert.True(ok.FreeBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(ok.Summary));

        var huge = IntakeSpace.CheckLocalTemp(1L << 60);
        Assert.False(huge.Sufficient);
        Assert.True(huge.MissingBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(huge.Summary));
    }

    [Fact]
    public async Task EndToEnd_CopyGameAndCopyFilesAndSpaceCheckOnSimulator()
    {
        await using var sim = await IntakeSimulator.TryStartAsync();
        if (sim is null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 1. Kiểm tra dung lượng trống trên PS5 trước khi bắt đầu
        var spaceOk = await IntakeSpace.CheckConsoleAsync(sim.Link, "/data/homebrew", 1024, cts.Token);
        Assert.True(spaceOk.Sufficient);
        Assert.True(spaceOk.FreeBytes > 0);

        var spaceLow = await IntakeSpace.CheckConsoleAsync(sim.Link, "/data/homebrew", 1L << 60, cts.Token);
        Assert.False(spaceLow.Sufficient);
        Assert.True(spaceLow.MissingBytes > 0);

        // 2. Chép game folder sâu 1 cấp -> phải nằm gọn ở /data/homebrew/<folderName> (không lồng thư mục bọc ngoài)
        var local = sim.CreateLocalDir("drop");
        var wrapper = Path.Combine(local, "OuterWrapper");
        CreatePs5GameFolder(wrapper, "PPSA03355", "PPSA03355", "Hades");
        var gameItem = Assert.Single(await IntakeScanner.InspectAsync([wrapper], cts.Token));
        Assert.Equal(IntakeKind.GameFolder, gameItem.Kind);

        var copyGame = await IntakeExecutor.CopyGameAsync(sim.Files, gameItem, volume: null, ConflictChoice.Replace, ct: cts.Token);
        Assert.Empty(copyGame.Failed);
        Assert.True(File.Exists(sim.HostPath("/data/homebrew/PPSA03355/eboot.bin")));
        Assert.True(File.Exists(sim.HostPath("/data/homebrew/PPSA03355/sce_sys/param.json")));

        // 3. Chép ảnh đĩa game vào ổ USB (/mnt/usb0/homebrew/<folderName>/<file>)
        var imagePath = Path.Combine(local, "Hades.ffpfsc");
        File.WriteAllBytes(imagePath, Encoding.UTF8.GetBytes("synthetic-ffpfsc-payload"));
        var imgItem = Assert.Single(await IntakeScanner.InspectAsync([imagePath], cts.Token));
        var usb = new ConsoleVolume("/mnt/usb0", VolumeKind.Usb, "/dev/da0", "exfat", 10L << 30, 5L << 30);
        var copyImg = await IntakeExecutor.CopyGameAsync(sim.Files, imgItem, usb, ConflictChoice.Replace, ct: cts.Token);
        Assert.Empty(copyImg.Failed);
        Assert.True(File.Exists(sim.HostPath("/mnt/usb0/homebrew/Hades/Hades.ffpfsc")));

        // 4. Chép tệp thông thường vào thư mục người dùng chọn
        var plain = Path.Combine(local, "readme.txt");
        File.WriteAllText(plain, "Xin chào PS5!");
        var plainItem = Assert.Single(await IntakeScanner.InspectAsync([plain], cts.Token));
        var copyFile = await IntakeExecutor.CopyToConsoleAsync(sim.Files, plainItem, "/data/custom", ConflictChoice.Replace, ct: cts.Token);
        Assert.Empty(copyFile.Failed);
        Assert.Equal("Xin chào PS5!", File.ReadAllText(sim.HostPath("/data/custom/readme.txt")));
    }
}
