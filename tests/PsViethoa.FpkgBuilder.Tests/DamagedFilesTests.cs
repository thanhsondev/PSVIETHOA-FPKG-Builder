using System.Buffers.Binary;
using System.IO.Compression;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Tệp hỏng, tệp cụt, tệp không đọc được: phải nói đúng tệp nào và dừng sớm, không bao giờ làm ra gói hay thư mục hỏng mà vẫn báo xong.</summary>
public sealed class DamagedFilesTests(PackageExtractionFixture fixture) : IClassFixture<PackageExtractionFixture>, IDisposable
{
    private const string Noise = "data/levels/deep/random.bin";
    private readonly string _root = Directory.CreateTempSubdirectory("psv-damaged-").FullName;

    public void Dispose()
    {
        foreach (var file in OperatingSystem.IsWindows() ? [] : Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToArray())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Directory.Delete(_root, true);
    }

    private static string Passcode => new('0', BuildRequest.PasscodeLength);

    /// <summary>Bản sao của gói với 64 byte bị đổi ở giữa một tệp lưu không nén được.</summary>
    private string? Broken()
    {
        if (fixture.GetPackage(OuterImageMode.PlaintextNoAuth) is not { } package)
        {
            return null;
        }

        var bytes = File.ReadAllBytes(package);
        var noise = fixture.SourceFiles()[Noise];
        var at = bytes.AsSpan().IndexOf(noise.AsSpan(noise.Length / 2, 256));
        Assert.True(at > 0, "không thấy dữ liệu của tệp trong gói");
        for (var i = 0; i < 64; i++)
        {
            bytes[at + i] ^= 0x5A;
        }

        var broken = Path.Combine(_root, "broken.pkg");
        File.WriteAllBytes(broken, bytes);
        return broken;
    }

    [Fact]
    public void Extract_NamesTheDamagedFileAndKeepsTheOthersRight()
    {
        if (Broken() is not { } package)
        {
            return;
        }

        using var reader = PackageReader.Open(package, Passcode, _root, CancellationToken.None);
        var folder = Path.Combine(_root, "out");
        var result = reader.Extract(reader.Entries, folder, null, CancellationToken.None, check: true);
        Assert.Equal([Noise], result.Damaged);
        foreach (var (name, data) in fixture.SourceFiles().Where(file => file.Key != Noise && !file.Key.StartsWith("sce_sys/", StringComparison.Ordinal)))
        {
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar))));
        }

        // Chỉ lấy tệp lành của gói đó thì không có gì để báo.
        var small = reader.Entries.Where(entry => entry.Path.StartsWith("data/small/", StringComparison.Ordinal)).ToList();
        Assert.Empty(reader.Extract(small, Path.Combine(_root, "small"), null, CancellationToken.None, check: true).Damaged);
    }

    [Fact]
    public void Extract_FindsNothingInAGoodPackage()
    {
        if (fixture.GetPackage(OuterImageMode.PlaintextNoAuth) is not { } package)
        {
            return;
        }

        using var reader = PackageReader.Open(package, Passcode, _root, CancellationToken.None);
        var result = reader.Extract(reader.Entries, Path.Combine(_root, "good"), null, CancellationToken.None, check: true);
        Assert.Empty(result.Damaged);
        Assert.Equal(fixture.SourceFiles()[Noise], File.ReadAllBytes(Path.Combine(_root, "good", "data", "levels", "deep", "random.bin")));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.97)]
    public void Inspect_SaysHowMuchOfACutPackageIsThere(double part)
    {
        if (fixture.GetPackage(OuterImageMode.PlaintextNoAuth) is not { } package)
        {
            return;
        }

        using (var stream = File.OpenRead(package))
        {
            PackageVerifier.RequireWhole(stream);
        }

        var cut = Cut(package, part);
        var failure = Assert.Throws<InvalidDataException>(() => PackageInspector.Inspect(cut, Passcode, CancellationToken.None));
        Assert.Contains(Formatters.Size(new FileInfo(cut).Length), failure.Message);
    }

    /// <summary>Thiếu đúng vài byte cuối (vùng SI): header không nói lên được, nhưng lượt kiểm tra nhanh lúc mở gói phải thấy.</summary>
    [Fact]
    public void QuickCheck_SeesAPackageThatMissesItsLastBytes()
    {
        if (fixture.GetPackage(OuterImageMode.PlaintextNoAuth) is not { } package)
        {
            return;
        }

        Assert.True(PackageVerifier.VerifyContents(package, Passcode, false, CancellationToken.None).IsValid);
        Assert.False(PackageVerifier.VerifyContents(Cut(package, 0.9999), Passcode, false, CancellationToken.None).IsValid);
    }

    private string Cut(string package, double part)
    {
        var bytes = File.ReadAllBytes(package);
        var cut = Path.Combine(_root, "cut.pkg");
        File.WriteAllBytes(cut, bytes[..(int)(bytes.Length * part)]);
        return cut;
    }

    private string Image()
    {
        var image = Path.Combine(_root, "small.exfat");
        using var input = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "small-bare.exfat.gz")), CompressionMode.Decompress);
        using var output = File.Create(image);
        input.CopyTo(output);
        return image;
    }

    /// <summary>Phần thiếu của ảnh từng được đọc thành "hết tệp": gói thiếu dữ liệu mà không ai báo.</summary>
    [Fact]
    public void CutImage_IsFoundBeforeBuildingAndNeverReadAsShortFiles()
    {
        var path = Image();
        ExFatEntry last;
        long end;
        using (var image = ExFatImage.Open(path))
        {
            var root = SourceLocator.FindAppRoot(image)!;
            Assert.Null(image.FindCut(root));
            (last, end) = Files(image, root).Select(file => (file, image.GetExtents(file).Max(extent => extent.Offset) + 1)).MaxBy(item => item.Item2);
        }

        using (var stream = File.Open(path, FileMode.Open))
        {
            stream.SetLength(end);
        }

        using (var image = ExFatImage.Open(path))
        {
            var root = SourceLocator.FindAppRoot(image)!;
            Assert.Equal(last.Path, image.FindCut(root)?.Path);
            var file = Files(image, root).Single(item => item.Path == last.Path);
            using var reading = image.OpenRead(file);
            var failure = Assert.Throws<InvalidDataException>(() => reading.CopyTo(Stream.Null));
            Assert.Contains(Path.GetFileName(last.Path), failure.Message);
        }

        var stopped = Assert.Throws<BuildValidationException>(() => SourceHealth.RequireWhole(SourceLocator.Resolve(path)));
        Assert.Equal(BuildPreparer.FieldSource, stopped.Errors[0].Field);
        Assert.True(MetadataReader.Read(path, CancellationToken.None).IsCut);

        static IEnumerable<ExFatEntry> Files(ExFatImage image, ExFatEntry folder) =>
            image.Enumerate(folder).SelectMany(entry => entry.IsDirectory ? Files(image, entry) : entry.Length > 0 ? [entry] : []);
    }

    [Fact]
    public void Source_NamesProgramsAndPicturesThatCannotWork()
    {
        var app = Path.Combine(_root, "app");
        Directory.CreateDirectory(Path.Combine(app, "sce_sys"));
        var eboot = Path.Combine(app, "eboot.bin");
        var icon = Path.Combine(app, "sce_sys", "icon0.png");
        var good = File.ReadAllBytes(Path.Combine(fixture.Source, "sce_sys", "icon0.png"));
        File.WriteAllBytes(icon, good);

        // Một đoạn 1000 byte bắt đầu từ byte 100.
        var self = new byte[1100];
        new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(self, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(self.AsSpan(0x18), 1);
        BinaryPrimitives.WriteInt64LittleEndian(self.AsSpan(0x28), 100);
        BinaryPrimitives.WriteInt64LittleEndian(self.AsSpan(0x30), 1000);
        File.WriteAllBytes(eboot, self);
        Assert.Empty(SourceHealth.Damaged(app));

        // Bản dump chưa giải mã: đủ dữ liệu, nhưng các đoạn còn mang cờ mã hoá.
        self[0x20] |= 2;
        File.WriteAllBytes(eboot, self);
        Assert.Equal([Loc.F("Source.Damaged.Encrypted", "eboot.bin")], SourceHealth.Damaged(app));
        self[0x20] &= 0xFD;

        File.WriteAllBytes(eboot, self[..600]);
        Assert.Equal([Loc.F("Source.Damaged.Cut", "eboot.bin", Formatters.Size(600), Formatters.Size(1100))], SourceHealth.Damaged(app));
        File.WriteAllBytes(eboot, []);
        Assert.Equal([Loc.F("Source.Damaged.Empty", "eboot.bin")], SourceHealth.Damaged(app));
        File.WriteAllBytes(eboot, new byte[4096]);
        File.WriteAllBytes(icon, good[..(good.Length / 2)]);
        Assert.Equal([Loc.F("Source.Damaged.NotProgram", "eboot.bin"), Loc.F("Source.Damaged.Short", "sce_sys/icon0.png")], SourceHealth.Damaged(app));
        File.WriteAllBytes(icon, new byte[4096]);
        Assert.Contains(Loc.F("Source.Damaged.Picture", "sce_sys/icon0.png"), SourceHealth.Damaged(app));
        // Ghi thêm gì sau đoạn cuối, hay JPEG đổi đuôi, thì ảnh vẫn dùng được.
        File.WriteAllBytes(icon, [.. good, .. new byte[9000]]);
        Assert.DoesNotContain(SourceHealth.Damaged(app), problem => problem.Contains("icon0.png", StringComparison.Ordinal));
        File.WriteAllBytes(icon, [0xFF, 0xD8, 0xFF, 0xE0, .. new byte[64]]);
        Assert.DoesNotContain(SourceHealth.Damaged(app), problem => problem.Contains("icon0.png", StringComparison.Ordinal));

        // param.json hỏng thì không gói nào làm ra được: dừng ở bước kiểm tra, trước khi nén cả game.
        File.WriteAllText(Path.Combine(app, "sce_sys", "param.json"), "{\"titleId\": \"PPSA0");
        var errors = BuildPreparer.Validate(new BuildRequest { SourcePath = app, OutputFolder = Path.Combine(_root, "o"), TemporaryFolder = Path.Combine(_root, "t"), ContentId = PackageExtractionFixture.ContentId });
        Assert.Contains(errors, error => error.Field == BuildPreparer.FieldSource && error.Message.Contains("param.json", StringComparison.Ordinal));
    }

    /// <summary>Lỗi đọc nguồn không phải lỗi của engine: không được nén lại cả game bằng engine cũ rồi dừng ở đúng tệp đó.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreadableSourceFile_StopsOnceAndNamesTheFile(bool sony)
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root" || !BuildEngine.KeysAvailable || !FastNative.IsAvailable)
        {
            return;
        }

        var app = Path.Combine(_root, "game");
        foreach (var (name, data) in fixture.SourceFiles())
        {
            var target = Path.Combine(app, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
        }

        File.WriteAllBytes(Path.Combine(app, "sce_sys", "keystone"), new byte[96]);
        var eboot = new byte[64 * 1024];
        new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(eboot, 0);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), eboot);
        using (var icon = new ImageMagick.MagickImage(ImageMagick.MagickColors.SteelBlue, 512, 512))
        {
            icon.Write(Path.Combine(app, "sce_sys", "icon0.png"), ImageMagick.MagickFormat.Png24);
        }

        var locked = Path.Combine(app, "data", "levels", "compressible.txt");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        var log = new List<string>();
        var request = new BuildRequest
        {
            SourcePath = app,
            OutputFolder = Path.Combine(_root, "made"),
            TemporaryFolder = Path.Combine(_root, "tmp"),
            ContentId = PackageExtractionFixture.ContentId,
            Title = PackageExtractionFixture.Title,
            UseSonySdk = sony,
            NativeEngine = sony ? NativeEngineMode.Automatic : NativeEngineMode.Off,
            PreventSleep = false,
        };
        var failure = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new BuildEngine().BuildAsync(request, entry => { lock (log) { log.Add(entry.Message); } }, null, CancellationToken.None));
        Assert.True(failure.Message.Contains(locked, StringComparison.Ordinal), failure + "\n" + string.Join("\n", log));
        Assert.DoesNotContain(log, line => line.StartsWith(Loc.F("Native.FailedUsingOldEngine", string.Empty)[..12], StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFiles(request.OutputFolder, "*.pkg"));
    }
}
