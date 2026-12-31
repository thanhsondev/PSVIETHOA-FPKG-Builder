using System.Buffers.Binary;
using System.IO.Compression;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Services.Delta;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Gói DLC từ dlc_emu.ini: danh sách được hiểu như bộ giả lập hiểu, và gói có dữ liệu do engine của ứng dụng ghi giống gói của thư viện.</summary>
public sealed class DlcPackageTests : IDisposable
{
    private const string Game = "JP0365-PPSA18463_00-0753194602367452";
    private static readonly string Passcode = new('0', 32);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-dlcpkg-" + Guid.NewGuid().ToString("N"));

    public DlcPackageTests() => Directory.CreateDirectory(_root);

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

    private DlcBuildOptions Options(string name, string? source = null) =>
        new() { OutputFolder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName, TemporaryFolder = Path.Combine(_root, name + "-tmp"), GameTitle = "Game", SourcePath = source };

    /// <summary>Khoá mặc định là số thứ tự + 1024 và chỗ gắn mặc định là addcontN; số thứ tự đếm cả khối không thành gói, N chỉ đếm khối không ghi mount_point.</summary>
    [Fact]
    public void List_IsReadTheWayTheEmulatorReadsIt()
    {
        var entries = DlcEmuIni.Parse("""
            [PSCONS]
            label=SAMPLEPSCONS001
            [PSAC]
            content_id=EP9000-PPSA08330_00-GOWRDLCCONTENT00
            mount_point=/app0/dlc00
            entitlement_key=01040000000000000000000000000000
            [PSAC]
            content_id=EP9000-PPSA08330_00-GOWRAGNAROKDDE00
            [PSAL]
            content_id=EP9000-PPSA08330_00-LICENSEONLY00000
            [PSAC]
            content_id=EP9000-PPSA08330_00-GOWRAGNAROKDDE00
            [PSAC]
            content_id=EP9000-PPSA08330_00-GOWRAGNAROKPREOR
            """);

        Assert.Equal([1, 2, 3, 4], entries.Select(entry => entry.Index));
        Assert.Equal([null, "/app0/addcont0", null, "/app0/addcont1"], entries.Select(entry => entry.DefaultMountPoint));
        Assert.Equal(["01040000000000000000000000000000", "02040000000000000000000000000000", "03040000000000000000000000000000", "04040000000000000000000000000000"], entries.Select(entry => Convert.ToHexString(entry.Key)));
        Assert.Equal(["dlc00", "addcont0", null, "addcont1"], entries.Select(entry => entry.DataPath));
        Assert.Equal([true, false, false, false], entries.Select(entry => entry.ExpectsData));
        Assert.All(entries, entry => Assert.True(entry.IsAdditionalContent));
    }

    /// <summary>Dữ liệu DLC nằm dưới tên khác với mount_point: chỉ nhận khi không thể nhầm, tức còn đúng một DLC thiếu dữ liệu và đúng một thư mục có sce_sys riêng.</summary>
    [Fact]
    public void Data_UnderAnotherNameIsUsedOnlyWhenThereIsNoDoubt()
    {
        var one = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP4497-PPSA04027_00-00000000000000N1\nmount_point=/app0\n[PSAC]\ncontent_id=EP4497-PPSA04027_00-EXPANSION1000000\nmount_point=/app0/addcont0\n[PSAL]\ncontent_id=EP4497-PPSA04027_00-3333333333333333\n");
        Assert.Equal([null, "PLDLC", null], DlcEmuInspector.MatchData(one, path => path == "PLDLC", ["PLDLC"]));
        Assert.Equal([null, "addcont0", null], DlcEmuInspector.MatchData(one, _ => true, ["PLDLC"]));
        Assert.Equal([null, null, null], DlcEmuInspector.MatchData(one, path => path != "addcont0", ["PLDLC", "OTHER"]));
        Assert.Equal([null, null, null], DlcEmuInspector.MatchData(one, _ => false, ["PLDLC"]));

        var two = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP4497-PPSA04027_00-EXPANSION1000000\nmount_point=/app0/a\n[PSAC]\ncontent_id=EP4497-PPSA04027_00-EXPANSION2000000\nmount_point=/app0/b\n");
        Assert.Equal([null, null], DlcEmuInspector.MatchData(two, path => path == "X", ["X"]));
        Assert.Equal(["a", "X"], DlcEmuInspector.MatchData(two, path => path is "a" or "X", ["a", "X"]));
    }

    /// <summary>ini chép từ bản phát hành vùng khác: PS5 chỉ đưa cho game những DLC mang mã dịch vụ của chính nó.</summary>
    [Theory]
    [InlineData(Game, "JP0365-PPSA18463_00-BG3CONTENT000002")]
    [InlineData(" " + Game + " ", "JP0365-PPSA18463_00-BG3CONTENT000002")]
    [InlineData(null, "EP3383-PPSA14002_00-BG3CONTENT000002")]
    [InlineData("", "EP3383-PPSA14002_00-BG3CONTENT000002")]
    [InlineData("PPSA18463", "EP3383-PPSA14002_00-BG3CONTENT000002")]
    public void ContentId_FollowsTheGame(string? game, string expected) =>
        Assert.Equal(expected, new DlcEmuEntry("EP3383-PPSA14002_00-BG3CONTENT000002", string.Empty).ContentIdFor(game));

    [Fact]
    public void Package_CarriesTheGamesServiceIdAndTheKeyOfTheList()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var entries = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP3383-PPSA14002_00-BG3CONTENT000002\n[PSAL]\ncontent_id=EP3383-PPSA14002_00-FULLGAMEUNLOCK00\nentitlement_key=46554C4C47414D45554E4C4F434B3030\n");
        var results = DlcPackageBuilder.BuildAll(entries, Options("key") with { GameContentId = Game }, null, CancellationToken.None);

        Assert.All(results, result => Assert.True(result.Success, result.Error));
        Assert.Equal(["JP0365-PPSA18463_00-BG3CONTENT000002-A0100-V0100.pkg", "JP0365-PPSA18463_00-FULLGAMEUNLOCK00-A0100-V0100.pkg"], results.Select(result => Path.GetFileName(result.OutputPath)));
        Assert.Equal(["00040000000000000000000000000000", "46554C4C47414D45554E4C4F434B3030"], results.Select(result => KeyOf(result.OutputPath!)));
    }

    /// <summary>pfsdump ghi khoá thật của DLC vào một tệp cạnh dữ liệu: khoá đó được dùng khi ini không ghi khoá, và tệp không vào gói.</summary>
    [Fact]
    public void SavedKey_IsUsedAndLeftOut()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var game = MakeGame();
        File.WriteAllBytes(Path.Combine(game, "dlc00", "entitlement_key.dat"), Convert.FromHexString("AABBCCDDEEFF00112233445566778899"));
        var result = Assert.Single(DlcPackageBuilder.BuildAll(DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA08330_00-GOWRDLCCONTENT00\nmount_point=/app0/dlc00\n"), Options("saved", game), null, CancellationToken.None));

        Assert.True(result.Success, result.Error);
        Assert.Equal("AABBCCDDEEFF00112233445566778899", KeyOf(result.OutputPath!));
        using var reader = PackageReader.Open(result.OutputPath!, Passcode, _root, CancellationToken.None);
        Assert.DoesNotContain(reader.Entries, entry => entry.Path.Contains("entitlement_key", StringComparison.Ordinal));
    }

    /// <summary>Engine của ứng dụng nén và xếp khối khác thư viện, nhưng header, các mục CNT, tệp phụ, license và nội dung phải như nhau.</summary>
    [Fact]
    public void OwnEngine_WritesWhatTheLibraryWrites()
    {
        if (!BuildEngine.KeysAvailable || !FastNative.IsAvailable)
        {
            return;
        }

        var game = MakeGame();
        var entries = DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA08330_00-GOWRDLCCONTENT00\nmount_point=/app0/dlc00\nentitlement_key=01040000000000000000000000000000\n");
        NativePackageBuilder.BuildTimeForTests.Value = new DateTimeOffset(2026, 12, 31, 5, 0, 0, TimeSpan.Zero);
        var log = new List<LogEntry>();
        var own = Assert.Single(DlcPackageBuilder.BuildAll(entries, Options("own", game), log.Add, CancellationToken.None));
        var library = Assert.Single(DlcPackageBuilder.BuildAll(entries, Options("library", game) with { UseOwnEngine = false }, log.Add, CancellationToken.None));

        Assert.True(own.Success && library.Success, own.Error + library.Error);
        Assert.DoesNotContain(log, entry => entry.Level is LogLevel.Warning or LogLevel.Error);
        var (a, b) = (File.ReadAllBytes(own.OutputPath!), File.ReadAllBytes(library.OutputPath!));
        // Số tệp, số tệp rỗng, số chỗ bỏ trống, phiên bản, loại gói: mọi ô không phụ thuộc cách nén.
        foreach (var offset in new[] { 0, 4, 8, 0x10, 0x28, 0x60, 0x68, 0x94, 0x98, 0x9C, 0xF0, 0xF4, 0xF8, 0xFC })
        {
            Assert.Equal(BitConverter.ToUInt32(b, offset), BitConverter.ToUInt32(a, offset));
        }

        var (first, second) = (NativePackageBuilder.ReadContainer(own.OutputPath!), NativePackageBuilder.ReadContainer(library.OutputPath!));
        foreach (var offset in new[] { 0x70, 0x74, 0x78, 0x7C, 0x88, 0x8C, 0x90, 0x94, 0x98, 0x9C })
        {
            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(second.AsSpan(offset)), BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(offset)));
        }

        var (left, right) = (DeltaCnt.ParseEntries(first), DeltaCnt.ParseEntries(second));
        Assert.Equal(right.Select(entry => (entry.Id, entry.Name, entry.Flags1, entry.Flags2)), left.Select(entry => (entry.Id, entry.Name, entry.Flags1, entry.Flags2)));
        foreach (var name in new[] { "param.json", "playgo-scenario.json", "playgo-hash-table.dat", "playgo-ficm.dat", "icon0.png", "icon0.dds" })
        {
            Assert.Equal(right.Single(entry => entry.Name == name).Data, left.Single(entry => entry.Name == name).Data);
        }

        Assert.Equal(Supplement(b, second), Supplement(a, first));
        Assert.Empty(DeltaCnt.FindDigestErrors(first, a[..0x10000]));
        Assert.Equal(Files(library.OutputPath!, "x-library"), Files(own.OutputPath!, "x-own"));
        Assert.True(PackageVerifier.VerifyContents(own.OutputPath!, Passcode, true, CancellationToken.None).IsValid);
    }

    [Fact]
    public void Data_ComesOutOfADiskImageToo()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var image = Path.Combine(_root, "game.exfat");
        using (var input = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "small-bare.exfat.gz")), CompressionMode.Decompress))
        using (var output = File.Create(image))
        {
            input.CopyTo(output);
        }

        var before = File.ReadAllBytes(image);
        var result = Assert.Single(DlcPackageBuilder.BuildAll(DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA08330_00-GOWRDLCCONTENT00\nmount_point=/app0/data/small\n"), Options("image", image), null, CancellationToken.None));

        Assert.True(result.Success, result.Error);
        using (var reader = PackageReader.Open(result.OutputPath!, Passcode, _root, CancellationToken.None))
        {
            var paths = reader.Entries.Where(entry => !entry.IsDirectory).Select(entry => entry.Path.Replace('\\', '/').TrimStart('/')).ToList();
            Assert.Contains("file_05.txt", paths);
            Assert.Contains("empty.txt", paths);
            Assert.DoesNotContain(paths, path => path.Contains("._", StringComparison.Ordinal));
        }

        Assert.Equal(before, File.ReadAllBytes(image));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "image-tmp")));
    }

    /// <summary>Một DLC hỏng được nêu tên cùng lý do, và không kéo theo các DLC khác.</summary>
    [Fact]
    public void BrokenEntry_IsNamedAndTheOthersAreStillBuilt()
    {
        if (!BuildEngine.KeysAvailable)
        {
            return;
        }

        var log = new List<LogEntry>();
        var results = DlcPackageBuilder.BuildAll(DlcEmuIni.Parse("[PSAC]\ncontent_id=EP9000-PPSA08330_00-SHORT\n[PSAC]\ncontent_id=EP9000-PPSA08330_00-GOWRAGNAROKDDE00\n"), Options("broken"), log.Add, CancellationToken.None);

        Assert.Equal([false, true], results.Select(result => result.Success));
        Assert.False(results[0].IsSkipped);
        Assert.Contains("SHORT", results[0].Error);
        Assert.Contains(log, entry => entry.Level == LogLevel.Error && entry.Message.Contains("SHORT", StringComparison.Ordinal));
    }

    private string MakeGame()
    {
        var game = Path.Combine(_root, "game-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        Directory.CreateDirectory(Path.Combine(game, "dlc00", "exec", "wad"));
        Directory.CreateDirectory(Path.Combine(game, "dlc00", "nothing"));
        using (var icon = new ImageMagick.MagickImage(ImageMagick.MagickColors.SteelBlue, 512, 512))
        {
            icon.Format = ImageMagick.MagickFormat.Png24;
            icon.Write(Path.Combine(game, "sce_sys", "icon0.png"));
        }

        var noise = new byte[700_001];
        new Random(7).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(game, "dlc00", "exec", "wad", "b.wad"), noise);
        File.WriteAllBytes(Path.Combine(game, "dlc00", "exec", "wad", "A.wad"), Enumerable.Range(0, 1_300_000).Select(i => (byte)(i / 97 % 23 + (i >> 14))).ToArray());
        File.WriteAllBytes(Path.Combine(game, "dlc00", "exec", "empty.txt"), []);
        File.WriteAllBytes(Path.Combine(game, "dlc00", "z.txt"), Enumerable.Repeat((byte)'z', 5000).ToArray());
        File.WriteAllBytes(Path.Combine(game, "dlc00", ".DS_Store"), new byte[100]);
        return game;
    }

    private static string KeyOf(string package)
    {
        var folder = package + "-template";
        PackageReader.ExportDlcTemplate(package, folder, Passcode, CancellationToken.None);
        return Convert.ToHexString(File.ReadAllBytes(Path.Combine(folder, "sce_sys", "license.info")).AsSpan(0x30, 16));
    }

    private static List<string> Supplement(byte[] package, byte[] container)
    {
        var start = (int)BinaryPrimitives.ReadInt64LittleEndian(package.AsSpan(0x58)) + container.Length;
        using var zip = new ZipArchive(new MemoryStream(package, start, package.Length - start), ZipArchiveMode.Read);
        return zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToList();
    }

    private List<(string Path, string Hash)> Files(string package, string name)
    {
        var target = Path.Combine(_root, name);
        using var reader = PackageReader.Open(package, Passcode, _root, CancellationToken.None);
        reader.Extract(reader.Entries, target, null, CancellationToken.None);
        return Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(target, path).Replace('\\', '/'), Directory.Exists(path) ? "folder" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))))
            .OrderBy(item => item.Item1, StringComparer.Ordinal).ToList();
    }
}
