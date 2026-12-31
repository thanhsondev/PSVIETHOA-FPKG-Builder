using System.IO.Compression;
using System.Security.Cryptography;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Ps4.Native;
using Xunit;
using Source = PsViethoa.FpkgBuilder.Tests.Ps4SyntheticSource;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Engine PS4 tự viết ngoài phần so với Sony (<see cref="Ps4GoldenTests"/>): bộ nén, từ chối nguồn, phát hiện gói hỏng, cả chuỗi tác vụ. Chạy ở mọi hệ điều hành.</summary>
public sealed class Ps4NativeEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-ps4n-" + Guid.NewGuid().ToString("N")[..8]);

    public Ps4NativeEngineTests() => Directory.CreateDirectory(_root);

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

    private string Build(Source source, string name, bool full = false, string? basePackage = null, long? pending = null, bool keepUnused = false, CancellationToken token = default)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "out-" + name)).FullName;
        return Ps4NativeBuilder.Build(source.WriteProject(name, basePackage), folder, new Ps4NativeOptions
        {
            FullDigest = full,
            Threads = 4,
            RightModule = new byte[100],
            KeepUnusedBlocks = keepUnused,
            PendingLimit = pending ?? Ps4ImageWriter.DefaultPendingLimit,
        }, token);
    }

    private Source New(string name) => new(Path.Combine(_root, "src-" + name));

    private Source Game(string name) => New(name).AddMetadata("gd").Add("eboot.bin", Source.Elf(1)).Add("data/a.txt", Source.Text(300_000, 2)).Add("data/b.bin", Source.Noise(150_000, 3));

    // ── Bộ nén ──────────────────────────────────────────────────────────────────────────────────────────────────────

    public static TheoryData<int> Lengths => [0, 1, 2, 3, 4, 257, 258, 259, 262, 4095, 4096, 4097, 7930, 7931, 8192, 16383, 16384, 32769, 65535, 65536];

    [Theory]
    [MemberData(nameof(Lengths))]
    public void Deflate_IsReadableByAnyZlibAndUsesAFourKiBWindow(int length)
    {
        using var deflate = new Ps4Deflate();
        var output = new byte[0x40000];
        var repeated = Enumerable.Range(0, length).Select(i => (byte)(i % 5000 < 40 ? 7 : i * i >> 5)).ToArray();
        foreach (var input in new[] { Source.Text(length, 1), Source.Noise(length, 2), new byte[length], repeated })
        {
            var size = deflate.Compress(input, output, 0x20000);
            Assert.Equal(0x48, output[0]); // CINFO 4 = cửa sổ 4 KiB
            Assert.Equal(0x89, output[1]);
            using var stream = new ZLibStream(new MemoryStream(output, 0, size), CompressionMode.Decompress);
            var plain = new MemoryStream();
            stream.CopyTo(plain);
            Assert.Equal(input, plain.ToArray());
        }
    }

    [Fact]
    public void Deflate_GivesUpOnlyWhenTheResultIsLargerThanTheLimit()
    {
        using var deflate = new Ps4Deflate();
        var output = new byte[0x40000];
        var input = Source.Text(65536, 5);
        var size = deflate.Compress(input, output, 0x20000);
        Assert.Equal(size, deflate.Compress(input, output, size));
        Assert.Equal(0, deflate.Compress(input, output, size - 1));
        Assert.Equal(0, deflate.Compress(Source.Noise(65536, 6), output, Ps4ImageWriter.CompressLimit));
    }

    // ── Bảng tệp (discmap) ──────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Đo từ gói 36.500 tệp của orbis-pub-cmd: tệp chỉ lấn đúng một byte sang khối sau thì khối đó không được tính.</summary>
    [Theory]
    [InlineData(0x59, 1)]
    [InlineData(0x5A, 1)]
    [InlineData(0x5B, 2)]
    [InlineData(0x1005A, 2)]
    [InlineData(0x1005B, 3)]
    public void DiscMap_CountsPackageBlocksLikeSonysTool(int length, int blocks)
    {
        var file = new Ps4ImageFile("a.bin", new Ps4MemoryContent(new byte[16])) { StartBlock = 0 };
        var data = Ps4DiscMap.Build([file], [0, length], 0x5EFFA7, 100, Ps4SystemParameters.DdsVersion);
        Assert.Equal(MD5.HashData("a.bin"u8), data[24..40]);
        Assert.Equal([0, 0, 0, 0, 0, 0x5E, 0, (byte)blocks], data[40..48]);
    }

    [Fact]
    public void DiscMap_WithMoreFilesThanTheOldTableHolds_NeedsSystem170()
    {
        static Ps4ImageFile[] Files(int count) => [.. Enumerable.Range(0, count).Select(i => new Ps4ImageFile($"{i}", new Ps4MemoryContent(new byte[1])))];
        Assert.Equal(0u, Ps4DiscMap.RequiredVersion(Files(28_000)));
        Assert.Equal(Ps4SystemParameters.DdsVersion, Ps4DiscMap.RequiredVersion(Files(35_747)));
    }

    // ── Kiểm tra gói ────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verifier_AcceptsWhatWasBuiltAndFindsOneChangedByteAnywhere(bool full)
    {
        var package = Build(Game("verify"), "verify", full);
        void Verify() => Ps4NativeVerifier.Verify(package, Ps4Defaults.Passcode, 2, null, CancellationToken.None);
        Verify();
        using var opened = new Ps4NativePackage(package, Ps4Defaults.Passcode);
        var offsets = new[] { 0x7DL, 0x1003, opened.Entries.First(e => e.Id == 0x1000).Offset + 5, opened.PfsOffset + 0x20, opened.PfsOffset + 0x10010, opened.PfsOffset + 0x30001, opened.PfsOffset + 0x50010,
            opened.PfsOffset + opened.DataBlock * 0x10000 + 0x405, opened.Length / 2 + 0x40000, opened.Length - 1 };
        opened.Dispose();
        foreach (var offset in offsets)
        {
            Flip(package, offset);
            Assert.Throws<InvalidDataException>(Verify);
            Flip(package, offset);
        }

        Verify();
    }

    private static void Flip(string path, long offset)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        file.Position = offset;
        var value = file.ReadByte();
        file.Position = offset;
        file.WriteByte((byte)(value ^ 1));
    }

    /// <summary>Gói có dữ liệu nén nhiều hơn mức giữ trong bộ nhớ được ghi theo cận trên rồi dời về đúng chỗ: từng byte vẫn như gói nhỏ.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargerThanMemory_GivesTheSamePackage(bool full)
    {
        var source = Game("moved").AddSparse("zeros.bin", 160L << 20).Add("last.bin", Source.Noise(3_000_000, 8));
        var expected = Build(source, "in-memory", full);
        var moved = Build(source, "moved", full, pending: 0);
        Assert.Equal(new FileInfo(expected).Length, new FileInfo(moved).Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(expected))), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(moved))));
    }

    /// <summary>Không dời thì thừa vài khối trống; nội dung vẫn đúng và kiểm tra được.</summary>
    [Fact]
    public void LargerThanMemory_WithoutMoving_LeavesUnusedBlocksButKeepsTheContent()
    {
        var source = Game("large").AddSparse("zeros.bin", 160L << 20);
        var exact = Build(source, "exact", full: true);
        var bounded = Build(source, "bounded", full: true, pending: 0, keepUnused: true);
        Assert.True(new FileInfo(bounded).Length > new FileInfo(exact).Length);
        Assert.True(new FileInfo(bounded).Length - new FileInfo(exact).Length <= 0x100000);
        Ps4NativeVerifier.Verify(bounded, Ps4Defaults.Passcode, 4, null, CancellationToken.None);
        static Dictionary<string, string> Inner(string package) => Ps4GoldenReference.Describe("x", package).Parts.Where(p => p.Key.StartsWith("inner.file", StringComparison.Ordinal) && !p.Key.EndsWith(".plt", StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(Inner(exact), Inner(bounded));
        Assert.Contains("data/a.txt", Ps4PackageReader.ListFiles(bounded).Select(f => f.Path));
    }

    [Fact]
    public void Cancelling_LeavesNoPackage()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Build(Game("cancel"), "cancel", token: cancellation.Token));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "out-cancel")));
    }

    // ── Nguồn bị từ chối, đúng lời của orbis-pub-cmd ────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, (string Message, Action<Source> Fill)> Refused = new()
    {
        ["icon size"] = ("Format of the PNG file is not valid. (icon0.png, invalid resolution(256x256))", s => Replace(s, "sce_sys/icon0.png", Source.Png(256, 256, 1))),
        ["icon alpha"] = ("Format of the PNG file is not valid. (icon0.png, invalid color type/depth(32bit))", s => Replace(s, "sce_sys/icon0.png", Source.Png(512, 512, 1, colourType: 6))),
        ["icon not png"] = ("Format of the PNG file is not valid. (icon0.png)", s => Replace(s, "sce_sys/icon0.png", Source.Noise(3000, 1))),
        ["background size"] = ("Format of the PNG file is not valid. (pic1.png, invalid resolution(1280x720))", s => Replace(s, "sce_sys/pic1.png", Source.Png(1280, 720, 1))),
        ["np title"] = ("Format of the NP Title file is not valid. (nptitle.dat, invalid magic)", s => Replace(s, "sce_sys/nptitle.dat", Source.Noise(160, 1))),
        ["sound"] = ("Format of the sound file is not valid. (snd0.at9, container format is not RIFF)", s => Replace(s, "sce_sys/snd0.at9", Source.Noise(5000, 1))),
        ["content id"] = ("Format of the param file is not valid. (sce_sys/param.sfo, unexpected Content ID)", s => Replace(s, "sce_sys/param.sfo", Source.Sfo("gd", "01.00", "01.00", "UP0000-CUSA00001_00-PSVIETHOATEST009"))),
        ["base version"] = ("Format of the param file is not valid. (sce_sys/param.sfo, unexpected Application Version (APP_VER))", s => Replace(s, "sce_sys/param.sfo", Source.Sfo("gd", "01.01", "01.00"))),
        ["master version"] = ("sce_sys/param.sfo: Param VERSION: Invalid value.", s => Replace(s, "sce_sys/param.sfo", Source.Sfo("gd", "01.00", "1"))),
        ["other elf"] = ("Could not convert elf file. (ps2.elf)", s => Replace(s, "ps2.elf", [0x7F, 0x45, 0x4C, 0x46, 1, 1, 1, .. Source.Noise(9000, 3)])),
        ["accents"] = ("Format of the project file is not valid. (invalid attribute value targ_path=\"tệp.txt\")", s => Replace(s, "tệp.txt", [1])),
        ["semicolon"] = ("Format of the project file is not valid. (invalid attribute value targ_path=\"a;b\")", s => Replace(s, "a;b", [1])),
        ["same name"] = ("Format of the project file is not valid. (invalid attribute value targ_path=\"data/A.TXT\")", s => Replace(s, "data/A.TXT", [1])),
        ["depth"] = ("The directory depth is deeper than maximum. (d/d/d/d/d/d/d/d)", s => Replace(s, "d/d/d/d/d/d/d/d/f.bin", [1])),
        ["chunk"] = ("Format of the project file is not valid. (invalid attribute value chunks=\"7\")", s => s.Add("c.bin", [1], "chunks=\"7\"")),
        ["initial chunks"] = ("Format of the project file is not valid. (invalid attribute value initial_chunk_count=\"5\")", s => s.Chunks = Source.SingleChunk.Replace("initial_chunk_count=\"1\"", "initial_chunk_count=\"5\"")),
    };

    public static TheoryData<string> RefusedNames => new(Refused.Keys);

    private static void Replace(Source source, string target, byte[] data) => source.Replace(target, data);

    [Theory]
    [MemberData(nameof(RefusedNames))]
    public void RefusedSources_GiveTheSameMessageAsSonysTool(string name)
    {
        var (message, fill) = Refused[name];
        var source = Game("refused");
        fill(source);
        var error = Assert.Throws<Ps4RejectedException>(() => Build(source, "refused"));
        Assert.Equal(message, error.Message);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "out-refused")));
    }

    [Fact]
    public void Update_WithFewerChunksThanItsBase_IsRefused()
    {
        var origin = Game("two-chunks");
        origin.Chunks = "<chunk_info chunk_count=\"2\" scenario_count=\"1\"><chunks><chunk id=\"0\" label=\"0\"/></chunks><scenarios default_id=\"0\"><scenario id=\"0\" type=\"sp\" initial_chunk_count=\"1\" label=\"S\">0-1</scenario></scenarios></chunk_info>";
        var package = Build(origin, "two-chunks");
        var update = New("one-chunk").AddMetadata("gp", "01.01", keystone: false).Add("eboot.bin", Source.Elf(1));
        update.VolumeType = "pkg_ps4_patch";
        var error = Assert.Throws<Ps4RejectedException>(() => Build(update, "one-chunk", basePackage: package));
        Assert.Equal("Number of Chunks was changed by the patch/remaster. (2 -> 1) But it is not acceptable.", error.Message);
    }

    // ── Cả chuỗi tác vụ qua Ps4JobRunner ────────────────────────────────────────────────────────────────────────────

    /// <summary>macOS và Linux luôn dùng engine của ứng dụng, kể cả khi cài đặt cũ còn lưu lựa chọn khác; Windows như trước nay.</summary>
    [Fact]
    public void Engine_IsAlwaysNativeOutsideWindows()
    {
        var request = new Ps4JobRequest(Ps4JobKind.Base, "in", "out");
        var windows = OperatingSystem.IsWindows();
        Assert.True(Ps4NativeEngine.IsSelected(request with { Engine = Ps4EngineKind.Native }));
        Assert.Equal(!windows, Ps4NativeEngine.IsSelected(request));
        Assert.Equal(!windows, Ps4NativeEngine.IsSelected(request with { Engine = Ps4EngineKind.Sony }));
        Assert.Equal(!windows, Ps4NativeEngine.IsSelected(request with { NativeTool = @"C:\tools\orbis-pub-cmd.exe" }));
        Assert.Equal(!windows, Ps4JobRunner.KeepsOnlyLogWhenStopped(request with { Engine = Ps4EngineKind.Sony }));
        Assert.False(Ps4JobRunner.KeepsOnlyLogWhenStopped(request with { Kind = Ps4JobKind.Extract }));
    }

    /// <summary>Một đường dẫn orbis-pub-cmd.exe còn lưu trong cài đặt cũ không làm hỏng việc đóng gói ở macOS và Linux.</summary>
    [Fact]
    public async Task SavedToolPath_IsIgnoredOutsideWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var game = Folder("CUSA00001-saved", "gd", "01.00");
        var result = await Ps4JobRunner.RunAsync(
            new Ps4JobRequest(Ps4JobKind.Base, game, Path.Combine(_root, "packages"), NativeTool: Path.Combine(_root, "gone", "orbis-pub-cmd.exe"), Engine: Ps4EngineKind.Sony), null, null, CancellationToken.None);
        Ps4NativeVerifier.Verify(result.Package!, Ps4Defaults.Passcode, 2, null, CancellationToken.None);
    }

    private string Folder(string name, string category, string version, Action<string>? change = null)
    {
        var image = Path.Combine(_root, name, "image0");
        void Write(string target, byte[] data)
        {
            var path = Path.Combine(image, target.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        }

        Write("sce_sys/param.sfo", Source.Sfo(category, version, "01.00"));
        Write("sce_sys/icon0.png", Source.Png(512, 512, 4));
        if (category != "ac")
        {
            Write("eboot.bin", Source.Elf(1));
            Write("data/a.bin", Source.Noise(200_000, 2));
            Write("data/b.txt", Source.Text(100_000, 3));
            Write("sce_sys/npbind.dat", new byte[532]);
            var title = new byte[160];
            "NPTD"u8.CopyTo(title);
            "CUSA00001_00"u8.CopyTo(title.AsSpan(0x10));
            Write("sce_sys/nptitle.dat", title);
            Write("sce_sys/keystone", Source.Noise(96, 7));
        }

        change?.Invoke(image);
        return Path.Combine(_root, name);
    }

    private async Task<Ps4JobResult> Run(Ps4JobRequest request) => await Ps4JobRunner.RunAsync(request with { Engine = Ps4EngineKind.Native }, null, null, CancellationToken.None);

    private static Dictionary<string, string> Snapshot(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + File.GetLastWriteTimeUtc(f).Ticks);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_BuildsBaseUpdateMergeAndDlcWithoutTouchingTheSource(bool verify)
    {
        var game = Folder("CUSA00001-base", "gd", "01.00");
        var update = Folder("CUSA00001-update", "gp", "01.01", image => File.WriteAllBytes(Path.Combine(image, "data", "a.bin"), Source.Noise(5000, 30)));
        var dlc = Folder("CUSA00001-dlc", "ac", "01.00", image => File.WriteAllBytes(Path.Combine(image, "extra.bin"), Source.Noise(70_000, 31)));
        var before = Snapshot(_root);
        var output = Path.Combine(_root, "packages");
        var basePackage = (await Run(new Ps4JobRequest(Ps4JobKind.Base, game, output, Verify: verify))).Package!;
        var patch = (await Run(new Ps4JobRequest(Ps4JobKind.Patch, update, output, basePackage, Verify: verify))).Package!;
        var other = "0123456789abcdefghijABCDEFGHIJ-_";
        var foreign = (await Run(new Ps4JobRequest(Ps4JobKind.Patch, update, output, basePackage, Passcode: other, Verify: verify))).Package!;
        var merged = (await Run(new Ps4JobRequest(Ps4JobKind.Merge, patch, output, basePackage, Verify: verify))).Package!;
        var key = "00112233445566778899aabbccddeeff";
        var extra = (await Run(new Ps4JobRequest(Ps4JobKind.Dlc, dlc, output, EntitlementKey: key, Verify: verify))).Package!;
        Assert.Equal(before, Snapshot(_root).Where(p => before.ContainsKey(p.Key)).ToDictionary());

        Assert.Equal(("gd", "01.00"), (Ps4PackageReader.Inspect(basePackage).Category, Ps4PackageReader.Inspect(basePackage).Version));
        Assert.Equal(("gp", "01.01"), (Ps4PackageReader.Inspect(patch).Category, Ps4PackageReader.Inspect(patch).Version));
        Assert.True(Ps4PackageReader.Inspect(foreign, other).PasscodeMatches);
        Assert.Equal(("gd", "01.01"), (Ps4PackageReader.Inspect(merged).Category, Ps4PackageReader.Inspect(merged).MasterVersion));
        Assert.Equal("ac", Ps4PackageReader.Inspect(extra).Category);
        foreach (var (package, passcode) in new[] { (basePackage, Ps4Defaults.Passcode), (patch, Ps4Defaults.Passcode), (foreign, other), (merged, Ps4Defaults.Passcode), (extra, Ps4Defaults.Passcode) })
        {
            Ps4NativeVerifier.Verify(package, passcode, 2, null, CancellationToken.None);
        }

        var extracted = await Run(new Ps4JobRequest(Ps4JobKind.Extract, merged, Path.Combine(_root, "x")));
        Assert.Equal(Source.Noise(5000, 30), File.ReadAllBytes(Path.Combine(extracted.Directory, "image0", "data", "a.bin")));
        Assert.Equal(Source.Text(100_000, 3), File.ReadAllBytes(Path.Combine(extracted.Directory, "image0", "data", "b.txt")));
        var dlcFolder = await Run(new Ps4JobRequest(Ps4JobKind.Extract, extra, Path.Combine(_root, "y")));
        Assert.Equal(key, Ps4DlcMetadata.ResolveKey(Path.Combine(dlcFolder.Directory, "image0"), Source.ContentId));
    }

    /// <summary>Phiên bản tự đặt, param.sfo đã sửa và base là thư mục (engine cũ phải dựng base phụ) đều tới được gói.</summary>
    [Fact]
    public async Task Runner_HonoursVersionEditedSfoAndABaseFolder()
    {
        var game = Folder("CUSA00001-base", "gd", "01.00");
        var update = Folder("CUSA00001-update", "gp", "01.01", image => File.Delete(Path.Combine(image, "sce_sys", "keystone")));
        var output = Path.Combine(_root, "packages");
        var numbered = (await Run(new Ps4JobRequest(Ps4JobKind.Patch, update, output, game, Version: "01.09"))).Package!;
        Assert.Equal("01.09", Ps4PackageReader.Inspect(numbered).Version);
        Ps4NativeVerifier.Verify(numbered, Ps4Defaults.Passcode, 2, null, CancellationToken.None);

        var edited = Path.Combine(_root, "edited.sfo");
        var sfo = LibOrbisPkg.SFO.ParamSfo.Deserialize(Source.Sfo("gp", "01.01", "01.00"));
        sfo["TITLE"] = new LibOrbisPkg.SFO.Utf8Value("TITLE", "Edited title", 128);
        File.WriteAllBytes(edited, sfo.Serialize());
        var custom = (await Run(new Ps4JobRequest(Ps4JobKind.Patch, update, output, game, CustomParamSfo: edited))).Package!;
        Assert.Equal("Edited title", Ps4PackageReader.Inspect(custom).Title);

        // Update tham chiếu một base có passcode khác.
        var secret = "abcdefghijABCDEFGHIJ0123456789-_";
        var origin = (await Run(new Ps4JobRequest(Ps4JobKind.Base, game, output, Passcode: secret))).Package!;
        var patch = (await Run(new Ps4JobRequest(Ps4JobKind.Patch, update, Path.Combine(_root, "other"), origin, BasePasscode: secret))).Package!;
        Assert.True(Ps4PackageReader.Inspect(patch).PasscodeMatches);
        Ps4NativeVerifier.Verify(patch, Ps4Defaults.Passcode, 2, null, CancellationToken.None);
    }

    /// <summary>Dừng giữa chừng: thư mục tác vụ chỉ còn nhật ký, nguồn không đổi.</summary>
    [Fact]
    public async Task Runner_WhenStopped_KeepsOnlyTheLog()
    {
        var game = Folder("CUSA00001-stop", "gd", "01.00", image => File.WriteAllBytes(Path.Combine(image, "big.bin"), Source.Noise(30_000_000, 5)));
        var before = Snapshot(game);
        using var cancellation = new CancellationTokenSource();
        var error = await Assert.ThrowsAsync<Ps4JobFailureException>(() => Ps4JobRunner.RunAsync(
            new Ps4JobRequest(Ps4JobKind.Base, game, Path.Combine(_root, "packages"), Verify: true, Engine: Ps4EngineKind.Native), null,
            state => { if (state.BytesDone > 0) { cancellation.Cancel(); } }, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(["job.log"], new DirectoryInfo(error.Folder).GetFileSystemInfos().Select(f => f.Name));
        Assert.Equal([error.Folder], Directory.GetFileSystemEntries(Path.Combine(_root, "packages")));
        Assert.Equal(before, Snapshot(game));
    }

    /// <summary>Mô-đun nhúng trong Core đúng là đoạn của orbis-pub-cmd.exe kèm trong kho mã.</summary>
    [Fact]
    public void RightModule_IsTheOneInsideSonysTool()
    {
        var module = Ps4RightModule.Load();
        Assert.Equal(Ps4RightModule.Hash, Convert.ToHexStringLower(SHA256.HashData(module)));
        if (Ps4Engine.FindTools() is { } tools)
        {
            Assert.Equal(module, File.ReadAllBytes(Path.Combine(tools, Ps4Engine.ToolFileName)).AsSpan(Ps4RightModule.OffsetInTool, Ps4RightModule.Size).ToArray());
        }
    }

    /// <summary>Lời từ chối nằm trong nhật ký như dòng [Error] của công cụ cũ, và thư mục tác vụ được giữ lại.</summary>
    [Fact]
    public async Task Runner_LogsTheRefusalAndKeepsTheJobFolder()
    {
        var game = Folder("CUSA00001-bad", "gd", "01.00", image => File.WriteAllBytes(Path.Combine(image, "sce_sys", "nptitle.dat"), new byte[160]));
        var lines = new List<string>();
        var error = await Assert.ThrowsAsync<Ps4JobFailureException>(() => Ps4JobRunner.RunAsync(
            new Ps4JobRequest(Ps4JobKind.Base, game, Path.Combine(_root, "packages"), Engine: Ps4EngineKind.Native), (line, _) => lines.Add(line), null, CancellationToken.None));
        Assert.Contains("invalid magic", error.Message);
        Assert.Contains(lines, l => l.Contains("[Error]\tFormat of the NP Title file is not valid. (nptitle.dat, invalid magic)", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(error.Folder, "job.log")));
    }
}
