using System.Text.Json;
using System.Text.Json.Nodes;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// DLC là nội dung thêm của PS5 (<see cref="BuildRequest.DlcAsPackages"/>): gói game không mang bộ giả lập và dữ liệu DLC, mỗi DLC thành một gói trong cùng lượt. Đo trên PS5: còn
/// bộ giả lập trong gói game thì game không thấy gói DLC nào.
/// </summary>
public sealed class DlcAsPackagesTests : IDisposable
{
    private const string Passcode = "00000000000000000000000000000000";
    private const string ContentId = "EP9999-PPSA99993_00-PSVIETHOADLCPKG0";

    private const string Ini =
        "# Game - Vùng đất mới\r\n[PSAC]\r\ncontent_id=EP9999-PPSA99993_00-NEWLAND000000001\r\nmount_point=/app0/dlc00\r\n\r\n" +
        "[PSAC]\r\ncontent_id=EP9999-PPSA99993_00-MIXEDIN000000001\r\nmount_point=/app0/content\r\n\r\n" +
        "[PSAL]\r\ncontent_id=EP9999-PPSA99993_00-ONLYUNLOCK000001\r\n";

    private static readonly string[] Emulator = ["dlc_emu.ini", "fakelib/libSceAppContent.sprx", "fakelib/libSceNpEntitlementAccess.sprx"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-dlcas-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public DlcAsPackagesTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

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

    private string MakeGame(string name, string version = "01.000.000")
    {
        var folder = Path.Combine(_root, name);
        foreach (var child in new[] { "sce_sys", "fakelib", "dlc00/maps", "content" })
        {
            Directory.CreateDirectory(Path.Combine(folder, child.Replace('/', Path.DirectorySeparatorChar)));
        }

        File.WriteAllText(Path.Combine(folder, "sce_sys", "param.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["conceptId"] = "10012345",
            ["contentId"] = ContentId,
            ["contentVersion"] = version,
            ["masterVersion"] = "01.00",
            ["titleId"] = "PPSA99993",
            ["sdkVersion"] = "0x0450000000000000",
            ["requiredSystemSoftwareVersion"] = "0x0450000000000000",
            ["applicationCategoryType"] = 0,
            ["applicationDrmType"] = "standard",
            ["localizedParameters"] = new Dictionary<string, object> { ["defaultLanguage"] = "en-US", ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Game" } },
        }));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "keystone"), new byte[96]);
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), Bytes(64 * 1024, version.Length + version[4]));
        File.WriteAllText(Path.Combine(folder, "dlc_emu.ini"), Ini);
        foreach (var module in new[] { "libSceAppContent", "libSceNpEntitlementAccess", "libSceGameUpdate", "libScePsml" })
        {
            File.WriteAllBytes(Path.Combine(folder, "fakelib", module + ".sprx"), Bytes(4096, module.Length));
        }

        File.WriteAllBytes(Path.Combine(folder, "dlc00", "maps", "land.bin"), Bytes(900_000, 5));
        File.WriteAllBytes(Path.Combine(folder, "content", "base.bin"), Bytes(300_000, 11));
        return folder;
    }

    private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * seed + (i >> 9))).ToArray();

    private BuildRequest Request(string source, string output, bool useSdk) => new()
    {
        UseSonySdk = useSdk,
        SourcePath = source,
        OutputFolder = Path.Combine(_root, output),
        TemporaryFolder = Path.Combine(_root, "tmp-" + output),
        ContentId = ContentId,
        Title = "Game",
        KrakenBackend = KrakenBackendKind.BuiltIn,
        KrakenLevel = -4,
        PreventSleep = false,
        DlcAsPackages = true,
    };

    private HashSet<string> Entries(string package)
    {
        using var reader = PackageReader.Open(package, Passcode, Path.Combine(_root, "read-tmp"), CancellationToken.None);
        return new HashSet<string>(reader.Entries.Select(entry => entry.Path.Replace('\\', '/').Trim('/')), StringComparer.Ordinal);
    }

    private JsonObject ParamOf(string package)
    {
        var target = package + "-param";
        PackageReader.ExportDlcTemplate(package, target, Passcode, CancellationToken.None);
        return (JsonObject)JsonNode.Parse(File.ReadAllBytes(Path.Combine(target, "sce_sys", "param.json")))!;
    }

    private static string? TitleOf(JsonObject param) => param["localizedParameters"]?["en-US"]?["titleName"]?.GetValue<string>();

    /// <summary>Tên nằm ở dòng chú thích ngay trên khối, hoặc ngay dưới tên khối; ghi công, địa chỉ web và khoá bị tắt không phải tên.</summary>
    [Fact]
    public void Names_AreReadFromTheCommentOfTheBlock()
    {
        var entries = DlcEmuIni.Parse("""
            # Duoc tao boi PSVIETHOA.COM - credit: PSVIETHOA.COM
            [PSAC]
            content_id=EP4497-PPSA04027_00-00000000000000N1
            # Overcooked! All You Can Eat - Swedish Chef

            [PSAC]
            content_id=EP4064-PPSA01528_00-6274126448192949
            download_status=NO_EXTRA_DATA
            #mount_point=/app0/dlc00
            [PSAC]
            ; Deluxe Edition
            content_id=EP4064-PPSA01528_00-DELUXE0000000001
            # Baldur's Gate 3 - Digital Deluxe Edition
            [PSCONS]
            label=0597671614512529
            [PSAL]
            content_id=EP4064-PPSA01528_00-NONAME0000000001
            """);

        Assert.Equal([null, "Overcooked! All You Can Eat - Swedish Chef", "Deluxe Edition", null], entries.Select(entry => entry.Name));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneBuild_MakesTheGameWithoutTheEmulatorAndOnePackagePerDlc(bool useSdk)
    {
        if (useSdk ? SonyTool.StandardMissing(_output) : !BuildEngine.KeysAvailable)
        {
            return;
        }

        var source = MakeGame("game");
        var before = Snapshot(source);
        var request = Request(source, "out", useSdk);
        request.DlcNames = new Dictionary<string, string> { ["EP9999-PPSA99993_00-ONLYUNLOCK000001"] = "Trang phục" };
        var (steps, log) = (new Steps(), new List<LogEntry>());
        var outcome = await new BuildEngine().BuildAsync(request, log.Add, steps, CancellationToken.None);

        var game = Entries(outcome.OutputPath);
        Assert.All(Emulator, path => Assert.DoesNotContain(path, game));
        // Không trả lời thay PS5 về DLC, và firmware thấp có thể thiếu thư viện này.
        Assert.Contains("fakelib/libSceGameUpdate.sprx", game);
        Assert.Contains("fakelib/libScePsml.sprx", game);
        Assert.DoesNotContain(game, path => path.StartsWith("dlc00", StringComparison.Ordinal));
        // ini trỏ vào một thư mục của chính game: bỏ nó là hỏng game.
        Assert.Contains("content/base.bin", game);

        Assert.All(outcome.Dlc, item => Assert.True(item.Success, item.Error));
        Assert.Equal([outcome.OutputPath, .. outcome.Dlc.Select(item => item.OutputPath!)], outcome.Packages);
        Assert.Equal(["NEWLAND000000001", "MIXEDIN000000001", "ONLYUNLOCK000001"], outcome.Dlc.Select(item => item.Entry.Label));
        Assert.Contains("maps/land.bin", Entries(outcome.Dlc[0].OutputPath!));
        Assert.Contains("base.bin", Entries(outcome.Dlc[1].OutputPath!));
        var param = outcome.Dlc.Select(item => ParamOf(item.OutputPath!)).ToList();
        Assert.Equal(["Game - Vùng đất mới", "Game — MIXEDIN000000001", "Trang phục"], param.Select(TitleOf));
        Assert.All(param, item => Assert.Equal("10012345", item["conceptId"]!.GetValue<string>()));
        Assert.All(param, item => Assert.Equal("0x0100000000000000", item["requiredSystemSoftwareVersion"]!.GetValue<string>()));
        Assert.Equal(before, Snapshot(source));

        // Một thanh tiến độ cho cả lượt: không lùi, không báo xong khi mới xong gói game.
        var seen = steps.Seen;
        Assert.True(seen[^1] is { IsComplete: true, OverallPercent: > 99.9 });
        Assert.DoesNotContain(seen.SkipLast(1), step => step is { IsComplete: true, DlcNumber: 0 });
        Assert.Equal([1, 2, 3], seen.Select(step => step.DlcNumber).Where(number => number > 0).Distinct());
        var known = seen.SkipWhile(step => step.TotalBytes == 0).ToList();
        Assert.All(known.Zip(known.Skip(1)), pair => Assert.True(pair.Second.OverallPercent >= pair.First.OverallPercent - 0.01, $"{pair.First.OverallPercent} → {pair.Second.OverallPercent}"));
        Assert.Single(known.Select(step => step.TotalBytes).Distinct());
    }

    /// <summary>Không bật thì không có gì khác trước: gói game giữ bộ giả lập và dữ liệu, không có gói DLC nào.</summary>
    [Fact]
    public async Task Off_LeavesEverythingInTheGamePackage()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var request = Request(MakeGame("plain"), "plain-out", useSdk: true);
        request.DlcAsPackages = false;
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);

        var game = Entries(outcome.OutputPath);
        Assert.All(Emulator, path => Assert.Contains(path, game));
        Assert.Contains("dlc00/maps/land.bin", game);
        Assert.Empty(outcome.Dlc);
        Assert.Single(Directory.GetFiles(request.OutputFolder, "*.pkg"));
    }

    /// <summary>Bản update từ một bản dump mới đầy đủ: bộ giả lập và dữ liệu DLC không quay lại game, các gói DLC không bị tạo lại.</summary>
    [Fact]
    public async Task Update_DoesNotBringTheEmulatorBack()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var first = await new BuildEngine().BuildAsync(Request(MakeGame("v1"), "v1-out", useSdk: true), _ => { }, null, CancellationToken.None);
        var request = Request(MakeGame("v2", "01.001.000"), "v2-out", useSdk: true);
        request.SdkReferencePackage = first.OutputPath;
        request.SdkPatchOutput = SdkPatchOutput.Both;
        request.Version = "01.001.000";
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);

        Assert.Empty(outcome.Dlc);
        var updated = Entries(SonySdkPatchReference.CompanionPathOf(outcome.OutputPath));
        Assert.All(Emulator, path => Assert.DoesNotContain(path, updated));
        Assert.DoesNotContain(updated, path => path.StartsWith("dlc00", StringComparison.Ordinal));
        Assert.Contains("content/base.bin", updated);
    }

    /// <summary>
    /// Gói gốc đóng kiểu cũ: DLC của nó chạy nhờ bộ giả lập bên trong. Bản update không được gỡ thứ đó đi, kể cả khi lựa chọn đang bật.
    /// </summary>
    [Fact]
    public async Task Update_KeepsTheEmulatorOfAnInstalledGameThatHasIt()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var old = Request(MakeGame("old"), "old-out", useSdk: true);
        old.DlcAsPackages = false;
        var first = await new BuildEngine().BuildAsync(old, _ => { }, null, CancellationToken.None);
        var request = Request(MakeGame("old2", "01.001.000"), "old2-out", useSdk: true);
        request.SdkReferencePackage = first.OutputPath;
        request.SdkPatchOutput = SdkPatchOutput.Both;
        request.Version = "01.001.000";
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);

        Assert.Empty(outcome.Dlc);
        Assert.True(request.DlcAsPackages);
        var updated = Entries(SonySdkPatchReference.CompanionPathOf(outcome.OutputPath));
        Assert.All(Emulator, path => Assert.Contains(path, updated));
        Assert.Contains("dlc00/maps/land.bin", updated);
    }

    /// <summary>
    /// Quyền loại PSCONS không có gói nào thay được: còn DLC khác thì cảnh báo, danh sách chỉ có loại đó thì bộ giả lập ở lại vì bỏ nó đi là mất trắng.
    /// </summary>
    [Fact]
    public async Task RightsOnlyTheEmulatorGrants_AreNamedOrKept()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        const string rights = "# Game - Digital Deluxe Edition\r\n[PSCONS]\r\nlabel=0597671614512529\r\naddcont_visible=false\r\n";
        var source = MakeGame("rights");
        File.WriteAllText(Path.Combine(source, "dlc_emu.ini"), Ini + "\r\n" + rights);
        Assert.Equal(["Game - Digital Deluxe Edition"], DlcPlan.Read(source, CancellationToken.None).EmulatorOnly);
        var log = new List<LogEntry>();
        var both = await new BuildEngine().BuildAsync(Request(source, "rights-out", useSdk: true), log.Add, null, CancellationToken.None);
        Assert.Equal(3, both.Dlc.Count);
        Assert.Contains(log, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("Digital Deluxe Edition", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(source, "dlc_emu.ini"), rights);
        var only = await new BuildEngine().BuildAsync(Request(source, "only-out", useSdk: true), _ => { }, null, CancellationToken.None);
        Assert.Empty(only.Dlc);
        Assert.All(Emulator, path => Assert.Contains(path, Entries(only.OutputPath)));
    }

    /// <summary>Dự án .gp5 của người dùng tự khai báo từng tệp của gói: không bỏ gì, không thêm gói nào.</summary>
    [Fact]
    public async Task OwnProject_IsLeftAsItIs()
    {
        if (SonyTool.EngineMissing(_output))
        {
            return;
        }

        var source = MakeGame("project");
        var project = SonySdkProject.Create(source, Path.Combine(_root, "project-gp5", "game.gp5"), Passcode, path => path).ProjectPath;
        var outcome = await new BuildEngine().BuildAsync(Request(project, "project-out", useSdk: true), _ => { }, null, CancellationToken.None);

        Assert.Empty(outcome.Dlc);
        var game = Entries(outcome.OutputPath);
        Assert.All(Emulator, path => Assert.Contains(path, game));
        Assert.Contains("dlc00/maps/land.bin", game);
    }

    /// <summary>Chỉ DLC được chọn thành gói; dữ liệu của DLC không chọn không nằm trong gói nào, và cỡ dự kiến tính đúng như vậy.</summary>
    [Fact]
    public async Task OnlyTheChosenDlc_BecomePackages()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeGame("some");
        var request = Request(source, "some-out", useSdk: true);
        request.DlcOnly = ["ONLYUNLOCK000001", "EP9999-PPSA99993_00-MIXEDIN000000001"];
        var log = new List<LogEntry>();
        var outcome = await new BuildEngine().BuildAsync(request, log.Add, null, CancellationToken.None);

        Assert.Equal(["MIXEDIN000000001", "ONLYUNLOCK000001"], outcome.Dlc.Select(item => item.Entry.Label));
        Assert.DoesNotContain(Entries(outcome.OutputPath), path => path.StartsWith("dlc00", StringComparison.Ordinal));
        Assert.Contains(log, entry => entry.Message.Contains("NEWLAND000000001", StringComparison.Ordinal));

        var everything = PackageSizeEstimator.Estimate(source, 7, null, CancellationToken.None)!;
        var without = PackageSizeEstimator.Estimate(source, 7, null, CancellationToken.None, ["dlc00"])!;
        Assert.Equal(900_000, everything.SourceBytes - without.SourceBytes);

        request.DlcOnly = [];
        Assert.Empty((await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None)).Dlc);

        // Trang Tách DLC chỉ quan tâm tới chính dữ liệu DLC.
        var only = PackageSizeEstimator.Estimate(source, 7, null, CancellationToken.None, null, ["dlc00"])!;
        Assert.Equal(900_000, only.SourceBytes);
        Assert.Equal(everything.SourceBytes, without.SourceBytes + only.SourceBytes);
    }

    /// <summary>Gói DLC đã có từ lượt trước: lượt tạo gói game không làm lại và cũng không hỏi về chúng, nhưng game vẫn không mang bộ giả lập và dữ liệu của chúng.</summary>
    [Fact]
    public async Task ReadyDlc_AreNotMadeAgain()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var request = Request(MakeGame("ready"), "ready-out", useSdk: true);
        var made = DlcPackageBuilder.BuildAll(DlcPlan.Read(request.SourcePath, CancellationToken.None).Items.Select(item => item.Entry), DlcBuildOptions.For(request), null, CancellationToken.None);
        Assert.All(made, item => Assert.True(item.Success, item.Error));
        var times = made.Select(item => File.GetLastWriteTimeUtc(item.OutputPath!)).ToList();

        request.DlcReady = made.Select(item => item.Entry.ContentId).ToList();
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None, null, _ => throw new InvalidOperationException("asked"));

        Assert.Empty(outcome.Dlc);
        var game = Entries(outcome.OutputPath);
        Assert.All(Emulator, path => Assert.DoesNotContain(path, game));
        Assert.DoesNotContain(game, path => path.StartsWith("dlc00", StringComparison.Ordinal));
        Assert.Equal(times, made.Select(item => File.GetLastWriteTimeUtc(item.OutputPath!)));
    }

    /// <summary>Làm riêng một DLC: chỉ gói đó ra đời, y hệt gói cùng tên khi làm cả bộ; từng gói xong là được báo ngay, để dừng giữa chừng vẫn dùng được những gói đã xong.</summary>
    [Fact]
    public void OneDlc_IsTheSameAsInAFullRun()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeGame("single");
        var entries = DlcPlan.Read(source, CancellationToken.None).Items.Select(item => item.Entry).ToList();
        var finished = new List<string>();
        var all = DlcPackageBuilder.BuildAll(entries, DlcBuildOptions.For(Request(source, "single-all", useSdk: true)) with { Finished = result => finished.Add(result.Entry.Label) }, null, CancellationToken.None);
        var one = DlcPackageBuilder.BuildAll([entries[1]], DlcBuildOptions.For(Request(source, "single-one", useSdk: true)), null, CancellationToken.None);

        Assert.Equal(entries.Select(entry => entry.Label), finished);
        var made = Assert.Single(one);
        Assert.Equal([made.OutputPath!], Directory.GetFiles(Path.GetDirectoryName(made.OutputPath!)!));
        Assert.Equal(Path.GetFileName(all[1].OutputPath), Path.GetFileName(made.OutputPath));
        Assert.Equal(new FileInfo(all[1].OutputPath!).Length, new FileInfo(made.OutputPath!).Length);
    }

    /// <summary>Rút ổ hay đổi tên thư mục game giữa chừng: các DLC còn lại phải báo lỗi. Trước đây chúng thành gói thiếu ảnh và conceptId mà không ai biết.</summary>
    [Fact]
    public void SourceGoneHalfway_IsAnErrorNotAPoorPackage()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeGame("gone");
        var entries = DlcPlan.Read(source, CancellationToken.None).Items.Select(item => item.Entry).Reverse().ToList();
        var first = true;
        var options = DlcBuildOptions.For(Request(source, "gone-out", useSdk: true)) with
        {
            Finished = _ =>
            {
                if (first)
                {
                    Directory.Move(source, source + "-moved");
                    first = false;
                }
            },
        };
        var made = DlcPackageBuilder.BuildAll(entries, options, null, CancellationToken.None);

        Assert.True(made[0].Success, made[0].Error);
        Assert.All(made.Skip(1), result => Assert.Contains(source, result.Error));
        Assert.Equal([made[0].OutputPath!], Directory.GetFiles(options.OutputFolder));
    }

    /// <summary>Gói cũ còn trong thư mục lưu: chỉ hỏi một lần, ngay từ đầu, cho cả gói game lẫn gói DLC.</summary>
    [Fact]
    public async Task ExistingPackages_AreAskedAboutOnce()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var request = Request(MakeGame("again"), "again-out", useSdk: true);
        await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);
        var asked = new List<IReadOnlyList<string>>();
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None, null, files =>
        {
            asked.Add(files);
            return OutputConflictChoice.KeepExisting;
        });

        Assert.Equal(4, Assert.Single(asked).Count);
        Assert.All(outcome.Packages, path => Assert.True(File.Exists(path)));
        Assert.Equal(8, Directory.GetFiles(request.OutputFolder, "*.pkg").Length);
    }

    private static List<string> Snapshot(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(path => path + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) + " " + File.GetLastWriteTimeUtc(path).Ticks).ToList();

    private sealed class Steps : IProgress<BuildProgress>
    {
        private readonly List<BuildProgress> _seen = [];

        public IReadOnlyList<BuildProgress> Seen
        {
            get
            {
                lock (_seen)
                {
                    return _seen.ToList();
                }
            }
        }

        public void Report(BuildProgress value)
        {
            lock (_seen)
            {
                _seen.Add(value);
            }
        }
    }
}
