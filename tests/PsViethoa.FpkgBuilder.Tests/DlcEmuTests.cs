using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Bộ giả lập DLC: đọc dlc_emu.ini, phát hiện trong nguồn, loại khỏi gói và tạo gói DLC chỉ quyền sở hữu.</summary>
public sealed class DlcEmuTests : IDisposable
{
    private const string RealIni = """
[PSAC]
content_id=EP9000-PPSA13197_00-COMPLETEREWARD00
download_status=NO_EXTRA_DATA

[PSAC]
content_id=EP9000-PPSA13197_00-STELLARBLADEDLC1
download_status=NO_EXTRA_DATA

; ghi chú bị bỏ qua
[PSAC]
content_id=EP9000-PPSA13197_00-STELLARBLADEDLC2
download_status=NO_EXTRA_DATA
""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-dlc-" + Guid.NewGuid().ToString("N"));

    public DlcEmuTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private DlcBuildOptions Options(string output, string temporary) => new() { OutputFolder = Path.Combine(_root, output), TemporaryFolder = Path.Combine(_root, temporary), GameTitle = "Game" };

    private string MakeSource(bool withEmu)
    {
        var folder = Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        File.WriteAllText(Path.Combine(folder, "sce_sys", "param.json"), "{\"titleId\":\"PPSA13197\"}");
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), new byte[64 * 1024]);
        if (withEmu)
        {
            Directory.CreateDirectory(Path.Combine(folder, "fakelib"));
            File.WriteAllText(Path.Combine(folder, DlcEmuInspector.ConfigName), RealIni);
            foreach (var module in new[] { "libSceAppContent.sprx", "libSceNpEntitlementAccess.sprx", "libSceGameUpdate.sprx" })
            {
                File.WriteAllBytes(Path.Combine(folder, "fakelib", module), new byte[4096]);
            }

            File.WriteAllBytes(Path.Combine(folder, "fakelib", "libSceNgs2.sprx"), new byte[2048]);
        }

        return folder;
    }

    [Fact]
    public void Parse_ReadsEveryEntryOnce()
    {
        var entries = DlcEmuIni.Parse(RealIni);
        Assert.Equal(3, entries.Count);
        Assert.Equal("EP9000-PPSA13197_00-COMPLETEREWARD00", entries[0].ContentId);
        Assert.Equal("NO_EXTRA_DATA", entries[0].DownloadStatus);
        Assert.All(entries, e => Assert.True(e.NoExtraData));
        Assert.Equal("COMPLETEREWARD00", entries[0].Label);
        Assert.Equal("STELLARBLADEDLC2", entries[2].Label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rác\nkhông phải ini")]
    [InlineData("[PSAC]\ndownload_status=NO_EXTRA_DATA")]
    public void Parse_IgnoresGarbage(string text) => Assert.Empty(DlcEmuIni.Parse(text));

    [Fact]
    public void Parse_KeepsEntriesThatShipData()
    {
        var entries = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA13197_00-WITHDATA00000000\ndownload_status=DOWNLOADED");
        var entry = Assert.Single(entries);
        Assert.False(entry.NoExtraData);
    }

    [Fact]
    public void Scan_FindsConfigAndModules()
    {
        var info = DlcEmuInspector.ScanFolder(MakeSource(withEmu: true), CancellationToken.None);
        Assert.True(info.Present);
        Assert.True(info.Config);
        Assert.Equal(4, info.Paths.Count);
        Assert.Contains("dlc_emu.ini", info.Paths);
        Assert.Contains("fakelib/libSceAppContent.sprx", info.Paths);
        Assert.DoesNotContain("fakelib/libSceNgs2.sprx", info.Paths);

        Assert.False(DlcEmuInspector.ScanFolder(MakeSource(withEmu: false), CancellationToken.None).Present);
    }

    [Fact]
    public void Read_LoadsTheIniFromAFolderOrAFileDirectly()
    {
        var folder = MakeSource(withEmu: true);
        Assert.Equal(3, DlcEmuIni.Read(folder, CancellationToken.None).Count);
        Assert.Equal(3, DlcEmuIni.Read(Path.Combine(folder, DlcEmuInspector.ConfigName), CancellationToken.None).Count);
        Assert.Empty(DlcEmuIni.Read(MakeSource(withEmu: false), CancellationToken.None));
    }

    [Fact]
    public async Task ExportDlcTemplate_WritesSceSysAndAGp5ThatRebuildsTheDlc()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var entries = DlcEmuIni.Parse(RealIni);
        var built = DlcPackageBuilder.BuildAll(entries.Take(1).ToList(), Options("tpl-dlc", "tpl-tmp"), null, CancellationToken.None);
        var package = Assert.Single(built).OutputPath!;
        var passcode = new string('0', 32);
        Assert.True(PackageInspector.Inspect(package, passcode, CancellationToken.None).IsDlcWithData);

        var folder = PackageReader.SuggestDlcTemplateFolder(package);
        Assert.EndsWith("-dlc-template", folder, StringComparison.Ordinal);
        var files = PackageReader.ExportDlcTemplate(package, folder, passcode, CancellationToken.None);

        var contentId = entries[0].ContentId;
        Assert.Contains("sce_sys/param.json", files);
        Assert.Contains(contentId + ".gp5", files);
        var project = File.ReadAllText(Path.Combine(folder, contentId + ".gp5"));
        Assert.Contains("prospero_ac", project, StringComparison.Ordinal);
        Assert.Contains(contentId, project, StringComparison.Ordinal);

        // Thư mục đã có nội dung: không ghi đè, gợi ý thư mục kế tiếp.
        Assert.Throws<IOException>(() => PackageReader.ExportDlcTemplate(package, folder, passcode, CancellationToken.None));
        Assert.EndsWith("-dlc-template (2)", PackageReader.SuggestDlcTemplateFolder(package), StringComparison.Ordinal);

        // Mẫu dùng được ngay: thêm dữ liệu rồi đóng gói lại từ tệp .gp5.
        File.WriteAllBytes(Path.Combine(folder, "extra.bin"), new byte[300_000]);
        var rebuilt = await new BuildEngine().BuildAsync(new BuildRequest
        {
            UseSonySdk = false,
            SourcePath = Path.Combine(folder, contentId + ".gp5"),
            OutputFolder = Path.Combine(_root, "tpl-rebuilt"),
            TemporaryFolder = Path.Combine(_root, "tpl-rebuilt-tmp"),
            ContentId = contentId,
            Title = "Stellar Blade DLC",
            Kind = PackageKind.DlcWithData,
            KrakenBackend = KrakenBackendKind.BuiltIn,
            KrakenLevel = -4,
            PreventSleep = false,
        }, _ => { }, null, CancellationToken.None);
        Assert.True(rebuilt.Verification.Contents!.IsValid);
        Assert.Equal(contentId, PackageInspector.Inspect(rebuilt.OutputPath, passcode, CancellationToken.None).ContentId);
    }

    [Fact]
    public void ExportDlcTemplate_RefusesAGamePackage()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var app = Path.Combine(_root, "tpl-app");
        Directory.CreateDirectory(Path.Combine(app, "sce_sys"));
        File.WriteAllText(Path.Combine(app, "sce_sys", "param.json"), "{\"contentId\":\"UP9000-PPSA26344_00-PSVIETHOATPLAPP1\",\"contentVersion\":\"01.000.000\",\"sdkVersion\":\"0x0450000000000000\",\"localizedParameters\":{\"defaultLanguage\":\"en-US\",\"en-US\":{\"titleName\":\"A\"}}}");
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), new byte[4096]);
        var outcome = new BuildEngine().BuildAsync(new BuildRequest
        {
            UseSonySdk = false,
            SourcePath = app,
            OutputFolder = Path.Combine(_root, "tpl-app-out"),
            TemporaryFolder = Path.Combine(_root, "tpl-app-tmp"),
            ContentId = "UP9000-PPSA26344_00-PSVIETHOATPLAPP1",
            KrakenBackend = KrakenBackendKind.BuiltIn,
            KrakenLevel = -4,
            PreventSleep = false,
        }, _ => { }, null, CancellationToken.None).GetAwaiter().GetResult();

        Assert.False(PackageInspector.Inspect(outcome.OutputPath, new string('0', 32), CancellationToken.None).IsDlcWithData);
        Assert.Throws<InvalidOperationException>(() => PackageReader.ExportDlcTemplate(outcome.OutputPath, Path.Combine(_root, "tpl-app-template"), new string('0', 32), CancellationToken.None));
    }

    [Fact]
    public void BuildRequest_KeepsTheEmulatorByDefault() => Assert.True(new BuildRequest().KeepDlcEmu);

    [Fact]
    public void BuildAll_MakesOneEntitlementPackagePerEntry()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var entries = DlcEmuIni.Parse(RealIni + "\n[PSAC]\ncontent_id=EP9000-PPSA13197_00-WITHDATA00000000\ndownload_status=DOWNLOADED\n");
        var results = DlcPackageBuilder.BuildAll(entries, Options("dlc-out", "dlc-tmp"), null, CancellationToken.None);

        // Mọi mục [PSAC] đều ra gói (như PS5_DLC_Converter): mục có dữ liệu mà không tìm thấy thư mục thì vẫn ra gói mở khoá quyền.
        Assert.Equal(4, results.Count);
        Assert.All(results, r => Assert.True(r.Success, r.Error));
        Assert.Contains(results, r => !r.Entry.NoExtraData);

        foreach (var result in results.Where(r => r.Success))
        {
            Assert.True(File.Exists(result.OutputPath));
            Assert.True(result.Size > 0);
            Assert.Contains(result.Entry.Label, Path.GetFileName(result.OutputPath!));
            var info = PackageInspector.Inspect(result.OutputPath!, new string('0', 32), CancellationToken.None);
            Assert.Equal(result.Entry.ContentId, info.ContentId);
        }
    }

    [Fact]
    public void BuildAll_Stopped_KeepsFinishedPackagesAndNothingHalfWritten()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var entries = DlcEmuIni.Parse(RealIni).Where(entry => entry.IsAdditionalContent).ToList();
        Assert.True(entries.Count >= 2);
        var output = Path.Combine(_root, "dlc-stop");
        var temporary = Path.Combine(_root, "dlc-stop-tmp");
        // Gói cũ của mục thứ hai: dừng trước khi gói mới của nó xong thì nó phải còn nguyên.
        var whole = DlcPackageBuilder.BuildOne(entries[1], Options("dlc-stop", "dlc-stop-tmp"), null, CancellationToken.None);
        File.WriteAllText(whole.OutputPath!, "gói cũ");

        using var stop = new CancellationTokenSource();
        var built = new List<string>();
        Assert.ThrowsAny<OperationCanceledException>(() => DlcPackageBuilder.BuildAll(entries, Options("dlc-stop", "dlc-stop-tmp"), entry =>
        {
            if (entry.Level == LogLevel.Success)
            {
                built.Add(entry.Message);
                stop.Cancel();
            }
        }, stop.Token));

        Assert.Single(built);
        var packages = Directory.EnumerateFiles(output).ToList();
        Assert.Equal(2, packages.Count);
        Assert.Equal("gói cũ", File.ReadAllText(whole.OutputPath!));
        Assert.Equal(entries[0].ContentId, PackageInspector.Inspect(packages.Single(path => path != whole.OutputPath), new string('0', 32), CancellationToken.None).ContentId);
        Assert.Empty(Directory.EnumerateDirectories(output));
        Assert.Empty(Directory.EnumerateFileSystemEntries(temporary));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(60)]
    [InlineData(200)]
    public void BuildOne_StoppedInTheMiddle_LeavesNoPackageUnderItsName(int milliseconds)
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var entry = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA13197_00-WITHDATA00000000\nmount_point=/app0/dlc01\ndownload_status=INSTALLED\n").Single();
        var data = Directory.CreateDirectory(Path.Combine(_root, "dlc-big")).FullName;
        var noise = new byte[48 << 20];
        new Random(5).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(data, "big.bin"), noise);
        var output = Directory.CreateDirectory(Path.Combine(_root, "dlc-mid")).FullName;
        var temporary = Directory.CreateDirectory(Path.Combine(_root, "dlc-mid-tmp")).FullName;
        using var stop = new CancellationTokenSource(milliseconds);
        try
        {
            DlcPackageBuilder.BuildOne(entry, Options("dlc-mid", "dlc-mid-tmp"), null, stop.Token, data);
            // Máy nhanh: xong trước khi kịp dừng, gói phải trọn vẹn.
            Assert.Single(Directory.EnumerateFiles(output));
        }
        catch (OperationCanceledException)
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(temporary));
        Assert.Equal(noise.Length, new FileInfo(Path.Combine(data, "big.bin")).Length);
        Assert.Single(Directory.EnumerateFileSystemEntries(data));
    }

    [Fact]
    public void Parse_ReadsMountPointAndSectionName()
    {
        var entries = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA13197_00-WITHDATA00000000\nmount_point=/app0/dlc01\ndownload_status=INSTALLED\n\n[PSAL]\ncontent_id=EP9000-PPSA13197_00-LICENSE000000000\ndownload_status=NO_EXTRA_DATA\n");

        Assert.Equal(2, entries.Count);
        Assert.Equal("/app0/dlc01", entries[0].MountPoint);
        Assert.True(entries[0].IsAdditionalContent);
        Assert.Equal("PSAL", entries[1].Section);
        Assert.True(entries[1].IsAdditionalContent);
        Assert.True(entries[1].IsLicenseOnly);

        var source = Path.Combine(_root, "mount-source");
        Directory.CreateDirectory(Path.Combine(source, "dlc01"));
        Assert.Equal([null, null], DlcEmuInspector.MatchData(entries, source));
        File.WriteAllBytes(Path.Combine(source, "dlc01", "pack.bin"), new byte[16]);
        Assert.Equal([Path.Combine(source, "dlc01"), null], DlcEmuInspector.MatchData(entries, source));
        Assert.Equal([null, null], DlcEmuInspector.MatchData(entries, (string?)null));
    }

    /// <summary>Mục có mount_point trỏ vào thư mục dữ liệu trong game: gói DLC mang theo dữ liệu đó, nguồn không bị đụng tới. [PSAL] cũng ra gói, [PSCONS] thì không.</summary>
    [Fact]
    public void BuildAll_PacksTheMountPointDataAndSkipsOtherSections()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var source = Path.Combine(_root, "dlc-data-source");
        Directory.CreateDirectory(Path.Combine(source, "dlc01", "sub"));
        File.WriteAllBytes(Path.Combine(source, "dlc01", "pack.bin"), new byte[70_000]);
        File.WriteAllBytes(Path.Combine(source, "dlc01", "sub", "More.bin"), new byte[1234]);
        var before = Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(source, p)).OrderBy(p => p, StringComparer.Ordinal).ToList();

        var entries = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA13197_00-WITHDATA00000000\nmount_point=/app0/dlc01\ndownload_status=INSTALLED\n\n[PSAL]\ncontent_id=EP9000-PPSA13197_00-LICENSE000000000\ndownload_status=NO_EXTRA_DATA\n\n[PSCONS]\ncontent_id=EP9000-PPSA13197_00-CONSUMABLE000000\n");
        var progress = new List<DlcProgress>();
        var results = DlcPackageBuilder.BuildAll(entries, Options("dlc-data-out", "dlc-data-tmp") with { SourcePath = source, Progress = progress.Add }, null, CancellationToken.None);

        Assert.Equal(["PSAC", "PSAL"], results.Where(r => r.Success).Select(r => r.Entry.Section));
        var built = results[0];
        Assert.Equal("EP9000-PPSA13197_00-WITHDATA00000000", built.Entry.ContentId);
        var skipped = Assert.Single(results.Where(r => !r.Success));
        Assert.True(skipped.IsSkipped);
        Assert.Equal("PSCONS", skipped.Entry.Section);
        Assert.True(progress.Zip(progress.Skip(1)).All(pair => pair.First.ReadBytes <= pair.Second.ReadBytes));
        Assert.Equal(progress[^1].TotalBytes, progress[^1].ReadBytes);

        using (var reader = PackageReader.Open(built.OutputPath!, new string('0', 32), Path.Combine(_root, "dlc-data-tmp"), CancellationToken.None))
        {
            var paths = reader.Entries.Where(e => !e.IsDirectory).Select(e => e.Path.Replace('\\', '/')).ToList();
            Assert.Contains(paths, p => p.EndsWith("pack.bin", StringComparison.Ordinal));
            Assert.Contains(paths, p => p.EndsWith("sub/More.bin", StringComparison.Ordinal));
        }

        var after = Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(source, p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Build_DropsFakelibWhenTheCleanupEmptiesIt()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        // Nguồn kiểu Stellar Blade: fakelib chỉ chứa AMPR emu + 3 module DLC emu.
        var folder = MakeSource(withEmu: true);
        File.WriteAllBytes(Path.Combine(folder, "fakelib", "libSceAmpr.sprx"), new byte[4096]);
        File.Delete(Path.Combine(folder, "fakelib", "libSceNgs2.sprx"));

        var request = new BuildRequest
        {
            UseSonySdk = false,
            SourcePath = folder,
            OutputFolder = Path.Combine(_root, "out-empty"),
            TemporaryFolder = Path.Combine(_root, "tmp-empty"),
            ContentId = "EP9000-PPSA13197_00-PSVIETHOAEMPTY01",
            Title = "Empty fakelib",
            KrakenLevel = -4,
            KeepDlcEmu = false,
        };

        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);
        using var reader = PackageReader.Open(outcome.OutputPath, new string('0', 32), request.TemporaryFolder, CancellationToken.None);
        var entries = reader.Entries.Select(e => e.Path).ToList();

        Assert.DoesNotContain(entries, p => p.StartsWith("fakelib", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, p => p.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase));

        // Thư mục nguồn phải nguyên vẹn: fakelib được tạo lại kèm đủ 4 tệp.
        Assert.True(Directory.Exists(Path.Combine(folder, "fakelib")));
        Assert.Equal(4, Directory.GetFiles(Path.Combine(folder, "fakelib")).Length);
        Assert.True(File.Exists(Path.Combine(folder, DlcEmuInspector.ConfigName)));
    }

    [Fact]
    public async Task Build_StripsTheEmulatorOnlyWhenAsked()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        async Task<List<string>> BuildAsync(bool strip, string tag)
        {
            var request = new BuildRequest
            {
                UseSonySdk = false,
                SourcePath = MakeSource(withEmu: true),
                OutputFolder = Path.Combine(_root, "out-" + tag),
                TemporaryFolder = Path.Combine(_root, "tmp-" + tag),
                ContentId = "EP9000-PPSA13197_00-PSVIETHOADLCTEST",
                Title = "DLC emu test",
                KrakenLevel = -4,
                KeepDlcEmu = !strip,
            };

            var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);
            using var reader = PackageReader.Open(outcome.OutputPath, new string('0', 32), Path.Combine(_root, "tmp-" + tag), CancellationToken.None);
            return reader.Entries.Where(e => !e.IsDirectory).Select(e => e.Path).ToList();
        }

        var kept = await BuildAsync(strip: false, "keep");
        Assert.Contains("dlc_emu.ini", kept);
        Assert.Contains("fakelib/libSceAppContent.sprx", kept);

        var stripped = await BuildAsync(strip: true, "strip");
        Assert.DoesNotContain("dlc_emu.ini", stripped);
        Assert.DoesNotContain("fakelib/libSceAppContent.sprx", stripped);
        Assert.DoesNotContain("fakelib/libSceGameUpdate.sprx", stripped);
        Assert.Contains("fakelib/libSceNgs2.sprx", stripped);
    }
}
