using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Services.Native;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Tạo gói PS5 bằng engine của ứng dụng: thư viện C tăng tốc (nén Kraken, SHA3, BC7) và bộ ghi gói chạy đúng dự án GP5 của SDK Sony. Khi máy có SDK Sony thì
/// hai gói tạo từ cùng một nguồn được đối chiếu với nhau.
/// </summary>
public sealed class NativeEngineTests : IDisposable
{
    private const string Passcode = "00000000000000000000000000000000";
    private const string ContentId = "EP9999-PPSA99999_00-PSVIETHOATEST000";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-native-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    public NativeEngineTests(ITestOutputHelper output)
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

    private static readonly DateTimeOffset Moment = new(2026, 12, 30, 1, 2, 3, 456, TimeSpan.Zero);

    private static bool HasPrebuiltLibrary =>
        OperatingSystem.IsMacOS() || (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64) ||
        (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64); // tệp này chỉ đi theo bộ kiểm thử

    // ===================== Thư viện C =====================

    [Fact]
    public void FastLibrary_LoadsWhereItIsPrebuilt()
    {
        Assert.Equal(HasPrebuiltLibrary, FastNative.IsAvailable);
        Assert.Equal(HasPrebuiltLibrary, File.Exists(FastNative.LoadedPath));
    }

    [Fact]
    public void Sha3_MatchesTheEngine()
    {
        var random = new Random(3);
        foreach (var length in new[] { 0, 1, 135, 136, 137, 272, 4096, 65536, 100_003 })
        {
            var data = new byte[length];
            random.NextBytes(data);
            var actual = new byte[32];
            FastNative.Sha3(data, actual);
            Assert.Equal(LibProsperoPkg.Util.ProsperoSha3.HashData(data), actual);

            // Băm hai vùng một lúc phải ra đúng như băm từng vùng.
            var other = data.Select(value => (byte)(value ^ 0x5A)).ToArray();
            byte[] first = new byte[32], second = new byte[32];
            FastNative.Sha3Pair(data, other, first, second);
            Assert.Equal(actual, first);
            Assert.Equal(LibProsperoPkg.Util.ProsperoSha3.HashData(other), second);
        }
    }

    /// <summary>CRC-32C theo giá trị chuẩn; hai tổng của khối theo định nghĩa (tổng chạy từng byte).</summary>
    [Fact]
    public void BlockSums_FollowTheirDefinition()
    {
        if (!FastNative.IsAvailable)
        {
            return;
        }

        Assert.Equal(0xE3069283u, BlockSums.Crc32C("123456789"u8));
        var random = new Random(9);
        foreach (var length in new[] { 1, 15, 16, 2047, 2049, 65535, 65536, 65537, 200_001, 262_144 })
        {
            var data = new byte[length];
            random.NextBytes(data);
            ulong sum = 0, weighted = 0, rolling = 0;
            for (var i = 0; i < length; i++)
            {
                sum += data[i];
                weighted += sum;
                if (i == Math.Min(length, 65536) - 1)
                {
                    rolling = sum ^ (weighted + (ulong)(65535 - i) * sum) << 25;
                }
            }

            Assert.Equal(((uint)sum | (ulong)((uint)length + (uint)weighted) << 32, rolling), BlockSums.Compute(data));
        }
    }

    /// <summary>ELF trần → SELF: header, hai mục cho mỗi đoạn, dữ liệu nguyên vẹn, SHA-256 của tệp gốc; tệp hỏng thì từ chối.</summary>
    [Fact]
    public void SelfConverter_WrapsAPlainElf()
    {
        var elf = MakeElf(0xFE18, 0x4001);
        Assert.True(SelfConverter.TryConvert(elf, out var self));
        Assert.Equal([0x54, 0x14, 0xF5, 0xEE], self[..4]);
        Assert.Equal(self.Length, BitConverter.ToInt64(self, 16));
        Assert.Equal(2, BitConverter.ToUInt16(self, 24));
        Assert.Equal(64, BitConverter.ToInt64(self, 32 + 16)); // hai trang 16 KiB, mỗi trang 32 byte
        Assert.Equal(elf[0x4000..], self[(int)BitConverter.ToInt64(self, 64 + 8)..]);
        Assert.Equal(elf[..120], self[96..216]);
        Assert.Equal(0x4100000000000002UL, BitConverter.ToUInt64(self, 224));
        Assert.Equal(SHA256.HashData(elf), self[256..288]);

        Assert.False(SelfConverter.TryConvert(elf[..100], out _));
        Assert.False(SelfConverter.TryConvert(elf[..0x4100], out _));
        elf[4] = 1;
        Assert.False(SelfConverter.TryConvert(elf, out _));
    }

    private static byte[] MakeElf(ushort type, int size)
    {
        var elf = new byte[0x4000 + size];
        new byte[] { 0x7F, 0x45, 0x4C, 0x46, 2, 1, 1 }.CopyTo(elf, 0);
        BitConverter.TryWriteBytes(elf.AsSpan(16), type);
        BitConverter.TryWriteBytes(elf.AsSpan(18), (ushort)0x3E);
        BitConverter.TryWriteBytes(elf.AsSpan(32), 64L);
        BitConverter.TryWriteBytes(elf.AsSpan(54), (ushort)56);
        BitConverter.TryWriteBytes(elf.AsSpan(56), (ushort)1);
        BitConverter.TryWriteBytes(elf.AsSpan(64), 1);
        BitConverter.TryWriteBytes(elf.AsSpan(72), 0x4000L);
        BitConverter.TryWriteBytes(elf.AsSpan(96), (long)size);
        for (var i = 0; i < size; i++)
        {
            elf[0x4000 + i] = (byte)(i * 7);
        }

        return elf;
    }

    /// <summary>Dữ liệu nhiều kiểu, cỡ sát ranh giới chunk/khối: nén ở mọi mức rồi giải bằng bộ giải nén viết độc lập phải ra đúng nguồn.</summary>
    [Fact]
    public void Kraken_RoundTripsEveryLevelAndEdgeSize()
    {
        if (!FastNative.IsAvailable)
        {
            return;
        }

        var compressed = 0;
        var cases = new[] { 257, 300, 1000, 4095, 40_000, 131_071, 131_072, 131_073, 131_200, 200_000, 262_143, 262_144 }
            .SelectMany(size => Samples(size).Select(sample => (Size: size, sample.Name, sample.Data)));
        Parallel.ForEach(cases, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, item =>
        {
            var (size, name, source) = item;
            foreach (var level in size > 131_072 ? new[] { -4, 1, 4, 7, 9 } : [-4, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9])
            {
                var packed = new byte[size + 4096];
                var output = new byte[size];
                var written = FastNative.EncodeBlock(source, packed, level, out var info);
                if (written == 0)
                {
                    continue; // không đạt mức giảm tối thiểu: engine lưu nguyên khối
                }

                Interlocked.Increment(ref compressed);
                Assert.InRange(written, 1, size);
                Assert.True(FastNative.DecodeBlock(packed.AsSpan(0, written), info, output), $"{name} {size} L{level}");
                Assert.True(source.AsSpan().SequenceEqual(output), $"{name} {size} L{level}");
            }
        });

        Assert.True(compressed > 300, compressed.ToString());
        Assert.Equal(0, FastNative.Mismatches);
    }

    /// <summary>Dữ liệu nén hỏng không được làm bộ giải nén đọc/ghi ra ngoài: chỉ trả về lỗi hoặc dữ liệu sai.</summary>
    [Fact]
    public void Kraken_DecoderSurvivesCorruptInput()
    {
        if (!FastNative.IsAvailable)
        {
            return;
        }

        var random = new Random(11);
        foreach (var (_, source) in Samples(200_000))
        {
            var packed = new byte[source.Length + 4096];
            var output = new byte[source.Length];
            var written = FastNative.EncodeBlock(source, packed, 4, out var info);
            for (var i = 0; written > 0 && i < 400; i++)
            {
                var at = random.Next(written);
                packed[at] ^= (byte)(1 << random.Next(8));
                FastNative.DecodeBlock(packed.AsSpan(0, i % 5 == 0 ? random.Next(1, written) : written), info, output);
            }
        }
    }

    private static IEnumerable<(string Name, byte[] Data)> Samples(int size)
    {
        var random = new Random(size);
        var noise = new byte[size];
        random.NextBytes(noise);
        yield return ("noise", noise);
        yield return ("zero", new byte[size]);
        yield return ("ramp", Enumerable.Range(0, size).Select(i => (byte)(i * 3)).ToArray());
        var text = string.Concat(Enumerable.Range(0, size / 8 + 1).Select(i => $"key{i % 97}={random.Next(50)};\n"));
        yield return ("text", System.Text.Encoding.ASCII.GetBytes(text)[..size]);
        var mixed = (byte[])noise.Clone();
        Array.Clear(mixed, 0, size / 2);
        yield return ("half", mixed);
        var records = new byte[size];
        for (var i = 0; i < size; i++)
        {
            records[i] = (byte)(i % 16 < 12 ? i / 16 % 7 + i % 16 : random.Next(256));
        }

        yield return ("records", records);
        yield return ("few", Enumerable.Range(0, size).Select(_ => (byte)random.Next(3)).ToArray());
    }

    [Fact]
    public void SceSysDds_EncodesAndRecognisesItsOwnImage()
    {
        var png = Path.Combine(_root, "icon0.png");
        WritePng(png, 128, 128, 1);
        var other = Path.Combine(_root, "other.png");
        WritePng(other, 128, 128, 90);
        var dds = Path.Combine(_root, "icon0.dds");
        File.WriteAllBytes(dds, SceSysDds.Encode(png, CancellationToken.None));

        Assert.Equal(148 + 32 * 32 * 16, new FileInfo(dds).Length);
        Assert.True(SceSysDds.Matches(png, dds));
        Assert.False(SceSysDds.Matches(other, dds));
        AssertCloseToPicture(png, File.ReadAllBytes(dds), 45);

        // Ảnh nhiều chi tiết có vùng trong suốt: dùng tới mọi chế độ BC7, cỡ không chia hết cho 4.
        var rough = Path.Combine(_root, "rough.png");
        WriteRoughPng(rough, 130, 126);
        AssertCloseToPicture(rough, SceSysDds.Encode(rough, CancellationToken.None), 33);
        File.WriteAllBytes(dds, new byte[500]);
        Assert.False(SceSysDds.Matches(png, dds));
    }

    /// <summary>Giải DDS bằng bộ giải độc lập (BCnEncoder.NET) rồi so với ảnh gốc theo PSNR.</summary>
    private static void AssertCloseToPicture(string pngPath, byte[] dds, double decibels)
    {
        using var image = new ImageMagick.MagickImage(pngPath);
        int width = (int)image.Width, height = (int)image.Height, columns = (width + 3) / 4, rows = (height + 3) / 4;
        using var pixels = image.GetPixels();
        var rgba = pixels.ToByteArray(ImageMagick.PixelMapping.RGBA)!;
        Assert.Equal(148 + columns * rows * 16, dds.Length);
        var decoded = new BCnEncoder.Decoder.BcDecoder().DecodeRaw(dds[148..], columns * 4, rows * 4, BCnEncoder.Shared.CompressionFormat.Bc7);
        double error = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = decoded[y * columns * 4 + x];
                var at = (y * width + x) * 4;
                foreach (var difference in new[] { pixel.r - rgba[at], pixel.g - rgba[at + 1], pixel.b - rgba[at + 2], pixel.a - rgba[at + 3] })
                {
                    error += difference * difference;
                }
            }
        }

        var measured = 10 * Math.Log10(255 * 255 / Math.Max(1e-9, error / (width * height * 4)));
        Assert.True(measured >= decibels, $"{Path.GetFileName(pngPath)}: {measured:F2} dB");
    }

    private static void WriteRoughPng(string path, int width, int height)
    {
        var random = new Random(21);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                pixels[at] = (byte)Math.Clamp(x * 255 / width + random.Next(8), 0, 255);
                pixels[at + 1] = (byte)(128 + 100 * Math.Sin(x / 9.0) * Math.Cos(y / 7.0) + random.Next(8));
                pixels[at + 2] = (byte)((x / 13 + y / 11) % 2 * 200 + random.Next(8));
                pixels[at + 3] = (byte)((x / 17 + y / 19) % 3 == 0 ? 255 * y / height : 255);
            }
        }

        using var image = new ImageMagick.MagickImage();
        image.ReadPixels(pixels, new ImageMagick.PixelReadSettings((uint)width, (uint)height, ImageMagick.StorageType.Char, ImageMagick.PixelMapping.RGBA));
        image.Write(path, ImageMagick.MagickFormat.Png32);
    }

    private static void WritePng(string path, int width, int height, int seed)
    {
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[(y * width + x) * 3] = (byte)(x * 2 + seed);
                pixels[(y * width + x) * 3 + 1] = (byte)(y * 2 + seed * 2);
                pixels[(y * width + x) * 3 + 2] = (byte)(200 - seed * 2);
            }
        }

        using var image = new ImageMagick.MagickImage();
        image.ReadPixels(pixels, new ImageMagick.PixelReadSettings((uint)width, (uint)height, ImageMagick.StorageType.Char, ImageMagick.PixelMapping.RGB));
        image.Write(path, ImageMagick.MagickFormat.Png24);
    }

    // ===================== Tạo gói =====================

    /// <summary>Game có 3 chunk PlayGo / 2 kịch bản theo bảng do Publishing Tools tạo (thoại JP+EN và FR), tệp nhỏ, thư mục rỗng, icon.</summary>
    private string MakeSource(string name, bool withTables = true)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        File.WriteAllText(Path.Combine(folder, "sce_sys", "param.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["contentId"] = ContentId,
            ["contentVersion"] = "01.000.000",
            ["masterVersion"] = "01.00",
            ["titleId"] = "PPSA99999",
            ["sdkVersion"] = "0x0450000000000000",
            ["requiredSystemSoftwareVersion"] = "0x0450000000000000",
            ["applicationCategoryType"] = 0,
            ["applicationDrmType"] = "upgradable",
            ["attribute"] = 0,
            ["attribute2"] = 0,
            ["attribute3"] = 0,
            ["localizedParameters"] = new Dictionary<string, object>
            {
                ["defaultLanguage"] = "en-US",
                ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Native test" },
            },
        }));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "keystone"), new byte[96]);
        WritePng(Path.Combine(folder, "sce_sys", "icon0.png"), 512, 512, 7);
        var eboot = new byte[64 * 1024];
        new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(eboot, 0); // module PS5 thật luôn có magic này: engine lưu nguyên và canh theo sector 64 KiB
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), eboot);
        for (var i = 0; i < 6; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, $"data{i}.bin"), Enumerable.Range(0, 200_000).Select(x => (byte)((x * (i + 1)) ^ (x >> 7))).ToArray());
        }

        Directory.CreateDirectory(Path.Combine(folder, "mount", "dlc0"));
        Directory.CreateDirectory(Path.Combine(folder, "small"));
        for (var i = 0; i < 120; i++)
        {
            File.WriteAllText(Path.Combine(folder, "small", $"s{i:D3}.txt"), string.Join('\n', Enumerable.Range(0, 40 + i).Select(n => $"line {n} of {i}")));
        }

        foreach (var table in withTables ? new[] { "playgo-chunk.dat", "playgo-ficm.dat", "playgo-hash-table.dat" } : [])
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "playgo-multi", table), Path.Combine(folder, "sce_sys", table));
        }

        return folder;
    }

    /// <summary>Có đủ khoá của engine và thư viện nén nhanh.</summary>
    private static bool CanBuild => BuildEngine.KeysAvailable && FastNative.IsAvailable;

    private BuildRequest Request(string source, string output, NativeEngineMode mode) => new()
    {
        NativeEngine = mode,
        SourcePath = source,
        OutputFolder = Path.Combine(_root, output),
        TemporaryFolder = Path.Combine(_root, "tmp-" + output),
        ContentId = ContentId,
        Title = "Native test",
        KrakenLevel = 4,
        SdkCompressionLevel = 4,
        FullVerify = true,
        PreventSleep = false,
    };

    private async Task<(string Package, List<string> Log)> Build(BuildRequest request)
    {
        var log = new List<string>();
        var outcome = await new BuildEngine().BuildAsync(request, entry => { lock (log) { log.Add(entry.Message); } }, null, CancellationToken.None);
        Assert.True(outcome.Verification.Contents?.IsValid ?? true);
        return (outcome.OutputPath, log);
    }

    private Dictionary<string, string> Contents(string package, string name)
    {
        var folder = Path.Combine(_root, name);
        using var reader = PackageReader.Open(package, Passcode, Path.Combine(_root, "read"), CancellationToken.None);
        reader.ExtractAll(folder, null, CancellationToken.None);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(folder, path).Replace('\\', '/'), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    private static HashSet<string> Folders(string package)
    {
        using var reader = PackageReader.Open(package, Passcode, null, CancellationToken.None);
        return reader.Entries.Where(entry => entry.IsDirectory).Select(entry => entry.Path.Trim('/')).ToHashSet();
    }

    private byte[] Metadata(string package, string name)
    {
        var folder = Path.Combine(_root, "cnt-" + Guid.NewGuid().ToString("N")[..6]);
        PackageReader.ExportCntEntries(package, folder, Passcode, CancellationToken.None);
        return File.ReadAllBytes(Directory.EnumerateFiles(folder, name, SearchOption.AllDirectories).First());
    }

    /// <summary>Gói có đủ mọi thứ SDK Sony đưa vào, mỗi chunk PlayGo có dữ liệu, và nguồn không bị đụng tới.</summary>
    [Fact]
    public async Task Build_KeepsPlayGoChunksEmptyFoldersAndSource()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var before = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToDictionary(path => path, path => (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), File.GetLastWriteTimeUtc(path)));
        var (package, log) = await Build(Request(source, "native", NativeEngineMode.Required));

        var files = Contents(package, "x");
        foreach (var path in before.Keys.Where(path => !path.Contains("sce_sys")))
        {
            Assert.Equal(before[path].Item1, files[Path.GetRelativePath(source, path).Replace('\\', '/')]);
        }

        Assert.Contains("mount/dlc0", Folders(package));
        var chunks = Metadata(package, "playgo-chunk.dat");
        Assert.Equal(3, SonySdkPlayGo.ChunkDataSizes(chunks).Count);
        Assert.All(SonySdkPlayGo.ChunkDataSizes(chunks), size => Assert.True(size > 0));
        var structure = SonySdkPlayGo.Parse(chunks, Metadata(package, "playgo-ficm.dat"), Metadata(package, "playgo-hash-table.dat"));
        Assert.Equal(1, structure.ChunkOf("data0.bin"));
        Assert.Equal(2, structure.ChunkOf("data1.bin"));
        Assert.Equal(2, structure.ChunkOf("data2.bin"));
        Assert.Equal(0, structure.ChunkOf("data3.bin"));
        Assert.Equal(["fr-FR"], SonySdkPlayGo.Codes(structure.Chunks[2].LanguageMask));
        var param = JsonNode.Parse(Metadata(package, "param.json"))!;
        Assert.Equal("standard", (string?)param["applicationDrmType"]);
        Assert.True(Metadata(package, "icon0.dds").AsSpan(0, 4).SequenceEqual("DDS "u8));

        Assert.Equal(before.Count, Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Count());
        Assert.All(before, item => Assert.Equal(item.Value, (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(item.Key))), File.GetLastWriteTimeUtc(item.Key))));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "tmp-native")));
        Assert.DoesNotContain(log, line => line.Contains("data set is incomplete"));
    }

    /// <summary>Mỗi chunk PlayGo là một dải liền nhau như Publishing Tools xếp; chunk rỗng của bố cục dự phòng nhận đúng một sector 64 KiB.</summary>
    [Fact]
    public async Task Build_GivesEveryEmptyChunkItsOwnSector()
    {
        if (!CanBuild)
        {
            return;
        }

        var request = Request(MakeSource("plain", withTables: false), "chunks", NativeEngineMode.Required);
        request.PlayGoChunks = 12;
        var (package, _) = await Build(request);
        var sizes = SonySdkPlayGo.ChunkDataSizes(Metadata(package, "playgo-chunk.dat"));
        Assert.Equal(12, sizes.Count);
        Assert.All(sizes.Skip(1), size => Assert.Equal(65536UL, size));
    }

    /// <summary>Số luồng chỉ đổi tốc độ: gói giống hệt từng byte dù chạy một luồng hay mọi nhân.</summary>
    [Fact]
    public async Task Threads_DoNotChangeThePackage()
    {
        if (!CanBuild)
        {
            return;
        }

        NativePackageBuilder.BuildTimeForTests.Value = Moment;
        var source = MakeSource("same");
        var single = Request(source, "one", NativeEngineMode.Required);
        single.Threads = 1;
        var (first, _) = await Build(single);
        var (second, _) = await Build(Request(source, "many", NativeEngineMode.Required));
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(first)), SHA256.HashData(File.ReadAllBytes(second)));
    }

    /// <summary>Cùng nguồn, hai engine: cùng danh sách tệp và nội dung, cùng param.json (trừ dấu thời gian), cùng cấu trúc PlayGo, cùng thư mục.</summary>
    [Fact]
    public async Task Build_MatchesTheSonySdkPackage()
    {
        if (!CanBuild || SonyTool.Missing(_output))
        {
            return;
        }

        var source = MakeSource("both");
        var (native, _) = await Build(Request(source, "by-native", NativeEngineMode.Required));
        var (sony, _) = await Build(Request(source, "by-sony", NativeEngineMode.Off));
        // Phần phụ mang bảng khối ở đúng dạng Publishing Tools ghi, nên gói này cũng làm gốc cho bản cập nhật được.
        Assert.Equal(SonySdkReferenceOrigin.PublishingTools, SonySdkReferenceProbe.Probe(native));
        Assert.Equal(SonySdkReferenceOrigin.PublishingTools, SonySdkReferenceProbe.Probe(sony));

        var left = Contents(native, "nx").OrderBy(item => item.Key, StringComparer.Ordinal).ToList();
        var right = Contents(sony, "sx").OrderBy(item => item.Key, StringComparer.Ordinal).ToList();
        Assert.Equal(right, left);
        Assert.Equal(Folders(sony).Order(StringComparer.Ordinal), Folders(native).Order(StringComparer.Ordinal));

        var nativeParam = JsonNode.Parse(Metadata(native, "param.json"))!.AsObject();
        var sonyParam = JsonNode.Parse(Metadata(sony, "param.json"))!.AsObject();
        sonyParam.Remove("pubtools"); // dấu thời gian tạo gói
        nativeParam.Remove("pubtools");
        Assert.Equal(sonyParam.ToJsonString(), nativeParam.ToJsonString());

        var a = SonySdkPlayGo.Parse(Metadata(native, "playgo-chunk.dat"), Metadata(native, "playgo-ficm.dat"), Metadata(native, "playgo-hash-table.dat"));
        var b = SonySdkPlayGo.Parse(Metadata(sony, "playgo-chunk.dat"), Metadata(sony, "playgo-ficm.dat"), Metadata(sony, "playgo-hash-table.dat"));
        Assert.Equal(b.Chunks.Select(chunk => (chunk.Label, chunk.LanguageMask)), a.Chunks.Select(chunk => (chunk.Label, chunk.LanguageMask)));
        Assert.Equal(b.Scenarios.Select(scenario => string.Join(' ', scenario.ChunkOrder) + "/" + scenario.InitialChunkCount), a.Scenarios.Select(scenario => string.Join(' ', scenario.ChunkOrder) + "/" + scenario.InitialChunkCount));
        foreach (var path in new[] { "data0.bin", "data1.bin", "data2.bin", "data3.bin", "eboot.bin" })
        {
            Assert.Equal(b.ChunkOf(path), a.ChunkOf(path));
        }
    }

    /// <summary>Tự động chuyển sang SDK Sony (hoặc báo rõ khi bắt buộc) với những gì engine .NET không làm được.</summary>
    [Fact]
    public void Automatic_KnowsWhatNeedsTheSonySdk()
    {
        var source = SourceLocator.Resolve(MakeSource("limits"));
        var request = Request(source.Path, "limits-out", NativeEngineMode.Automatic);
        if (CanBuild)
        {
            Assert.True(NativePackageBuilder.Supports(request, source, out _));
        }

        // Bản cập nhật cũng do engine này tạo.
        request.SdkReferencePackage = Path.Combine(_root, "base.pkg");
        Assert.Equal(CanBuild, NativePackageBuilder.Supports(request, source, out _));
        request.SdkReferencePackage = null;
        request.Kind = PackageKind.DlcWithData;
        Assert.False(NativePackageBuilder.Supports(request, source, out _));
        request.Kind = PackageKind.Application;
    }

    /// <summary>
    /// Dự án .gp5 của người dùng: dự án trỏ vào cả thư mục cho đúng gói của thư mục đó, dự án liệt kê từng tệp giữ chunk, kịch bản và thư mục rỗng nó khai
    /// báo. Tệp .gp5 và nguồn chỉ được đọc.
    /// </summary>
    [Fact]
    public async Task Gp5Projects_AreBuiltAsTheySay()
    {
        // Windows: đường này không chạy ở đó và tạo liên kết cần quyền riêng.
        if (!CanBuild || OperatingSystem.IsWindows())
        {
            return;
        }

        NativePackageBuilder.BuildTimeForTests.Value = Moment;
        var source = MakeSource("gp5-source", withTables: false);
        Directory.CreateDirectory(Path.Combine(_root, "projects"));
        var whole = Path.Combine(_root, "projects", "whole.gp5");
        File.WriteAllText(whole, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <psproject fmt="gp5"><volume><volume_type>prospero_app</volume_type><package passcode="{Passcode}" /></volume>
            <global_exclude /><rootdir src_path="{source}" /></psproject>
            """);
        var folder = Request(source, "gp5-folder", NativeEngineMode.Required);
        var project = Request(whole, "gp5-whole", NativeEngineMode.Required);
        folder.PlayGoChunks = project.PlayGoChunks = 3;
        var (expected, _) = await Build(folder);
        var (actual, log) = await Build(project);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(expected)), SHA256.HashData(File.ReadAllBytes(actual)));
        Assert.Contains(log, line => line.Contains("GP5"));

        // Từng tệp một, ba chunk, tệp của chunk 2 nằm ở nơi khác trên đĩa; data0…5 không được liệt kê thì không vào gói.
        var elsewhere = Path.Combine(_root, "voice.bin");
        File.WriteAllBytes(elsewhere, new byte[70_000]);
        var flat = Path.Combine(_root, "projects", "flat.gp5");
        var text = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <psproject fmt="gp5"><volume><volume_type>prospero_app</volume_type><package passcode="{Passcode}" />
            <chunk_info chunk_count="3" scenario_count="2"><chunks supported_languages="en-US ja-JP" default_language="ja-JP">
            <chunk id="0" label="main" /><chunk id="1" label="extra" /><chunk id="2" label="voices" languages="ja-JP" /></chunks>
            <scenarios default_id="1"><scenario id="0" type="playmode" initial_chunk_count="1" label="first">0-2</scenario>
            <scenario id="1" type="playmode" initial_chunk_count="2" label="second">0 2 1</scenario></scenarios></chunk_info></volume>
            <files>
            <file dst_path="eboot.bin" src_path="{source}/eboot.bin" />
            <file dst_path="sce_sys/param.json" src_path="{source}/sce_sys/param.json" />
            <file dst_path="sce_sys/icon0.png" src_path="{source}/sce_sys/icon0.png" />
            <file dst_path="sound/voice.bin" src_path="{elsewhere}" chunk="2" />
            <empty_dir dst_path="mods" />
            </files></psproject>
            """;
        File.WriteAllText(flat, text);
        var (package, _) = await Build(Request(flat, "gp5-flat", NativeEngineMode.Required));
        var files = Contents(package, "gp5-x");
        Assert.DoesNotContain("data0.bin", files.Keys);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(new byte[70_000])), files["sound/voice.bin"]);
        Assert.Contains("playgo-chunks/001.bin", files.Keys); // chunk rỗng vẫn nhận tệp giữ chỗ
        Assert.Contains("mods", Folders(package));
        var playGo = SonySdkPlayGo.Parse(Metadata(package, "playgo-chunk.dat"), Metadata(package, "playgo-ficm.dat"), Metadata(package, "playgo-hash-table.dat"));
        Assert.Equal(["main", "extra", "voices"], playGo.Chunks.Select(chunk => chunk.Label));
        Assert.Equal(["ja-JP"], SonySdkPlayGo.Codes(playGo.Chunks[2].LanguageMask));
        Assert.Equal((1, 2, "0 2 1"), (playGo.DefaultScenarioId, playGo.Scenarios[1].InitialChunkCount, string.Join(' ', playGo.Scenarios[1].ChunkOrder)));
        Assert.Equal((0, 2), (playGo.ChunkOf("eboot.bin"), playGo.ChunkOf("sound/voice.bin")));
        Assert.Equal(text, File.ReadAllText(flat));
    }

    /// <summary>
    /// Quy tắc của chủ dự án: macOS và Linux dùng engine của ứng dụng, Windows giữ nguyên SDK Sony. Chọn SDK Sony hay engine cũ thì không dòng nào
    /// của đường mới chạy.
    /// </summary>
    [Fact]
    public async Task Native_IsTheDefaultOutsideWindowsAndOffLeavesTheOldPathAlone()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? NativeEngineMode.Off : NativeEngineMode.Automatic, BuildRequest.DefaultNativeEngine);
        Assert.Equal(NativeEngineMode.Off, new BuildRequest().NativeEngine);
        Assert.True(new BuildRequest().UseSonySdk);
        Assert.NotEqual(KrakenBackendKind.BuiltIn, new BuildRequest().KrakenBackend);
        if (!CanBuild)
        {
            return;
        }

        var request = Request(MakeSource("off"), "off-out", NativeEngineMode.Off);
        request.UseSonySdk = false;
        request.FullVerify = false;
        var (_, log) = await Build(request);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains(log, line => line.Contains("managed Kraken compressor"));
        }

        Assert.DoesNotContain(log, line => line.Contains("fast Kraken encoder"));
    }

    /// <summary>
    /// Engine cũ nhận ảnh DDS đã mã hoá sẵn khi nguồn thiếu (tự nó mất nửa phút cho một icon); nguồn có DDS thì giữ nguyên tệp đó. Windows không đổi.
    /// Nguồn không bị ghi thêm gì, thư mục tạm được dọn.
    /// </summary>
    [Fact]
    public async Task OldEngine_GetsReadyPicturesOnlyWhereTheyAreMissing()
    {
        if (!CanBuild || OperatingSystem.IsWindows())
        {
            return;
        }

        var source = MakeSource("pictures", withTables: false);
        var png = Path.Combine(source, "sce_sys", "icon0.png");
        var before = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order().ToList();
        BuildRequest Old(string output)
        {
            var request = Request(source, output, NativeEngineMode.Off);
            request.UseSonySdk = false;
            request.FullVerify = false;
            request.PlayGoChunks = 1;
            return request;
        }

        var (package, log) = await Build(Old("pictures-missing"));
        Assert.Equal(SceSysDds.Encode(png, CancellationToken.None), Metadata(package, "icon0.dds"));
        Assert.Contains(log, line => line.Contains("icon0.dds"));
        Assert.Equal(before, Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "tmp-pictures-missing")));

        var own = SceSysDds.Encode(png, CancellationToken.None);
        own[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(source, "sce_sys", "icon0.dds"), own);
        (package, _) = await Build(Old("pictures-present"));
        Assert.Equal(own, Metadata(package, "icon0.dds"));
    }

    /// <summary>
    /// Giá trị cũ của engine cũ (PFS v3, shuffle, "không nén"…) mà người dùng không còn thấy ở chế độ này không được đổi gói; mức nén đi theo ô của
    /// SDK Sony, mặc định 7 như Publishing Tools.
    /// </summary>
    [Fact]
    public void Native_UsesTheSonyLevelAndIgnoresOldEngineOptions()
    {
        BuildRequest Stale() => new()
        {
            KrakenLevel = 1,
            KrakenBackend = KrakenBackendKind.Uncompressed,
            KrakenBlockKiB = 64,
            PfsFormat = PfsFormat.V3,
            ShufflePattern = ShufflePatternKind.Shuffle44,
            ShuffleAnalysis = true,
            ShufflePredictionLevel = 2,
            SkipPfsInputCheck = true,
            LayoutOptimization = false,
        };
        var request = Stale();
        BuildEngine.ApplySonySettings(request);
        Assert.Equal(7, request.KrakenLevel);
        Assert.Equal(KrakenBackendKind.Auto, request.KrakenBackend);
        Assert.Equal(BuildRequest.DefaultKrakenBlockKiB, request.KrakenBlockKiB);
        Assert.Equal((PfsFormat.V2, ShufflePatternKind.None, false, (int?)null, false, true), (request.PfsFormat, request.ShufflePattern, request.ShuffleAnalysis, request.ShufflePredictionLevel, request.SkipPfsInputCheck, request.LayoutOptimization));

        request = Stale();
        request.SdkCompressionLevel = 4;
        BuildEngine.ApplySonySettings(request);
        Assert.Equal(4, request.KrakenLevel);
        request.NativeCompressionLevel = 9;
        BuildEngine.ApplySonySettings(request);
        Assert.Equal(9, request.KrakenLevel);
    }

    /// <summary>Hạ số nhân khi đang chạy: kết quả không đổi.</summary>
    [Fact]
    public async Task LiveThreads_CanChangeWithoutChangingThePackage()
    {
        if (!CanBuild)
        {
            return;
        }

        NativePackageBuilder.BuildTimeForTests.Value = Moment;
        var source = MakeSource("live");
        var (full, _) = await Build(Request(source, "live-full", NativeEngineMode.Required));
        var asked = 0;
        var request = Request(source, "live-low", NativeEngineMode.Required);
        request.LiveThreads = () => Interlocked.Increment(ref asked) % 7 == 0 ? 3 : 1;
        var (low, _) = await Build(request);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(full)), SHA256.HashData(File.ReadAllBytes(low)));
        Assert.True(asked > 0);
    }

    /// <summary>Lưới an toàn: engine gặp dữ liệu nó không xử lý được thì chế độ tự động tạo lại bằng SDK Sony; bắt buộc thì báo lỗi.</summary>
    [Fact]
    public async Task Automatic_FallsBackWhenTheEngineFails()
    {
        if (!CanBuild || SonyTool.Missing(_output))
        {
            return;
        }

        var source = MakeSource("fault");
        // Chỉ làm hỏng lượt của kiểm thử này: các kiểm thử khác chạy song song trong cùng tiến trình.
        var mine = new AsyncLocal<bool> { Value = true };
        BuildEngine.EngineFaultForTests = () =>
        {
            if (mine.Value)
            {
                throw new InvalidDataException("engine fault");
            }
        };
        try
        {
            var required = Request(source, "fault-required", NativeEngineMode.Required);
            await Assert.ThrowsAsync<InvalidDataException>(() => Build(required));
            Assert.Empty(Directory.EnumerateFiles(required.OutputFolder, "*.pkg"));
            var (package, log) = await Build(Request(source, "fault-auto", NativeEngineMode.Automatic));
            Assert.Equal(SonySdkReferenceOrigin.PublishingTools, SonySdkReferenceProbe.Probe(package));
            Assert.Contains(log, line => line.Contains("engine fault"));
            Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(package)!, "*.pkg"));
        }
        finally
        {
            BuildEngine.EngineFaultForTests = null;
        }
    }

    /// <summary>macOS và Linux: engine dừng vì lỗi của chính nó thì gói đầy đủ do engine cũ tạo; bản cập nhật thì không engine nào thay được nên báo lỗi.</summary>
    [Fact]
    public async Task Automatic_UsesTheOlderEngineForFullPackagesWhereSonyToolsDoNotRun()
    {
        if (SonySdkToolchain.IsSupported || SonyTool.EngineMissing(_output))
        {
            return;
        }

        var source = MakeSource("fault-old");
        var (basePackage, _) = await Build(Request(source, "fault-base", NativeEngineMode.Automatic));
        var mine = new AsyncLocal<bool> { Value = true };
        BuildEngine.EngineFaultForTests = () =>
        {
            if (mine.Value)
            {
                throw new InvalidDataException("engine fault");
            }
        };
        try
        {
            var (package, log) = await Build(Request(source, "fault-old-out", NativeEngineMode.Automatic));
            Assert.Equal(SonySdkReferenceOrigin.BuiltInEngine, SonySdkReferenceProbe.Probe(package));
            Assert.Contains(log, line => line.Contains("engine fault"));
            Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(package)!, "*.pkg"));

            var update = Request(source, "fault-old-update", NativeEngineMode.Automatic);
            update.SdkReferencePackage = basePackage;
            update.Version = "01.001.000";
            update.SdkApplyPackageDetails = true;
            Assert.Contains("engine fault", (await Assert.ThrowsAsync<InvalidDataException>(() => Build(update))).Message);
            Assert.Empty(Directory.EnumerateFiles(update.OutputFolder, "*.pkg"));
        }
        finally
        {
            BuildEngine.EngineFaultForTests = null;
        }
    }

    /// <summary>
    /// Lựa chọn "SDK Sony" lưu từ bản cũ (NativeEngine = Off, UseSonySdk = true) là engine của ứng dụng ở nơi công cụ của Sony không chạy; engine cũ chỉ khi được chọn,
    /// hoặc khi loại gói chỉ nó làm được.
    /// </summary>
    [Fact]
    public async Task SonyChoice_MeansTheAppsEngineWhereSonyToolsDoNotRun()
    {
        if (SonySdkToolchain.IsSupported || SonyTool.EngineMissing(_output))
        {
            return;
        }

        NativePackageBuilder.BuildTimeForTests.Value = Moment;
        var source = MakeSource("choice");
        var (expected, _) = await Build(Request(source, "choice-auto", NativeEngineMode.Automatic));
        var (saved, _) = await Build(Request(source, "choice-sony", NativeEngineMode.Off));
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(expected)), SHA256.HashData(File.ReadAllBytes(saved)));

        var old = Request(source, "choice-old", NativeEngineMode.Off);
        old.UseSonySdk = false;
        var (older, _) = await Build(old);
        Assert.Equal(SonySdkReferenceOrigin.BuiltInEngine, SonySdkReferenceProbe.Probe(older));

        var homebrew = Request(source, "choice-homebrew", NativeEngineMode.Automatic);
        homebrew.Kind = PackageKind.Homebrew;
        var (other, _) = await Build(homebrew);
        Assert.Equal(SonySdkReferenceOrigin.BuiltInEngine, SonySdkReferenceProbe.Probe(other));

        // Bản cập nhật với engine cũ: báo lỗi, không cho ra gói đầy đủ thay thế.
        var update = Request(source, "choice-update", NativeEngineMode.Off);
        update.UseSonySdk = false;
        update.SdkReferencePackage = expected;
        await Assert.ThrowsAnyAsync<Exception>(() => Build(update));
        Assert.False(Directory.Exists(update.OutputFolder) && Directory.EnumerateFiles(update.OutputFolder, "*.pkg").Any());
    }

    private sealed class Watcher(Action<BuildProgress> action) : IProgress<BuildProgress>
    {
        public void Report(BuildProgress value) => action(value);
    }

    /// <summary>Huỷ giữa chừng: dừng nhanh, không để lại gói dở hay dự án tạm.</summary>
    [Fact]
    public async Task Cancel_StopsAndCleansUp()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("cancel");
        var noise = new byte[24 << 20];
        new Random(5).NextBytes(noise);
        for (var i = 0; i < 4; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(source, $"big{i}.bin"), noise);
        }

        var request = Request(source, "cancel-out", NativeEngineMode.Required);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BuildEngine().BuildAsync(
            request,
            _ => { },
            new Watcher(value =>
            {
                if (value.Phase == PhaseCatalog.InnerData.Name && value.PhasePercent > 0)
                {
                    cancellation.Cancel();
                }
            }),
            cancellation.Token));
        Assert.Empty(Directory.EnumerateFiles(request.OutputFolder, "*.pkg"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(request.TemporaryFolder));

        var (package, _) = await Build(Request(source, "cancel-again", NativeEngineMode.Required));
        Assert.True(new FileInfo(package).Length > noise.Length); // bốn tệp giống nhau: engine chỉ giữ một bản
    }

    /// <summary>Hai lượt song song (hàng chờ): mỗi gói vẫn giống hệt khi chạy một mình.</summary>
    [Fact]
    public async Task ParallelBuilds_DoNotMixUp()
    {
        if (!CanBuild)
        {
            return;
        }

        NativePackageBuilder.BuildTimeForTests.Value = Moment;
        var first = MakeSource("p1");
        var second = MakeSource("p2");
        File.WriteAllText(Path.Combine(second, "small", "s000.txt"), "khác");
        var alone = new[] { await Build(Request(first, "a1", NativeEngineMode.Required)), await Build(Request(second, "a2", NativeEngineMode.Required)) };
        var together = await Task.WhenAll(Build(Request(first, "b1", NativeEngineMode.Required)), Build(Request(second, "b2", NativeEngineMode.Required)));
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(alone[i].Package)), SHA256.HashData(File.ReadAllBytes(together[i].Package)));
        }
    }
}
