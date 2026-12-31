using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Gói PS5 đầy đủ của engine trong ứng dụng phải giống gói của Publishing Tools 2.79 tới từng byte. Để so được: cùng nguồn (tạo từ hạt giống cố định), cùng
/// giờ tạo, không nén (hai bộ nén Kraken khác nhau) và icon gồm các khối một màu (hai bộ mã hoá BC7 khác nhau). Fixtures/golden/ps5/*.json do chính công cụ
/// của Sony cho ra; phép thử thứ nhất chạy không cần nó, phép thử thứ hai tạo lại chúng ở máy có công cụ đó. Ghi lại các tệp: đặt
/// PSVIETHOA_WRITE_GOLDEN_PS5=&lt;thư mục Fixtures/golden/ps5 trong mã nguồn&gt; rồi chạy phép thử thứ hai; sau khi chỉ đổi bộ nén hay bộ mã hoá ảnh của ta thì
/// chạy phép thử thứ nhất với biến đó là đủ (không cần công cụ của Sony).
/// </summary>
public sealed class Ps5GoldenTests(ITestOutputHelper output) : IDisposable
{
    private const string ContentId = "IV9999-PPSA99804_00-PSVHNATIVEGOLDEN";

    private const string OtherEncoders =
        "Different on purpose: the compressed bytes. The app has its own Kraken encoder and its own BC7 encoder for the pictures, Publishing Tools has Oodle's and its own. The files in the package, their order, flags and names are the same; " +
        "sizes, offsets and digests follow from the compressed bytes. The values under App are the app's own: they change when one of its encoders is improved, and then this file is written again.";

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "psviethoa-gold-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private sealed record Case(Action<string> Fill, int Level = 0, int Chunks = 1, string OnPurpose = "");

    private static readonly Dictionary<string, Case> Cases = new()
    {
        // Tệp rỗng, đúng một khối, hơn kém một byte quanh 64, 128 và 256 KiB; dữ liệu không nén được; một giá trị; module.
        ["block-boundaries"] = new(root =>
        {
            foreach (var size in new[] { 0, 1, 255, 257, 65_535, 65_536, 65_537, 131_071, 131_072, 131_073, 262_143, 262_144, 262_145, 524_288, 700_001 })
            {
                Put(root, $"edge/{size:d6}.txt", Text(size, size));
                Put(root, $"noise/{size:d6}.bin", Noise(size + 1, size));
            }

            Put(root, "edge/zeros.bin", new byte[900_000]);
            Put(root, "sce_module/libc.prx", Module(3, 150_000));
            Put(root, "sce_module/libSceFios2.prx", Module(4, 70_000));
        }),
        // Hơn 390 inode (bảng inode nhiều sector), nhiều khối trong một cửa sổ 256 KiB (chỗ bỏ trống trong bảng tệp), thư mục sâu, tên có dấu cách và dấu câu.
        ["many-small-files"] = new(root =>
        {
            for (var i = 0; i < 900; i++)
            {
                Put(root, $"many/{i % 11}/file {i:d4} (copy).txt", Text(i, 20 + i * 7 % 3_000));
            }

            Put(root, "one/two/three/four/five/six/seven/eight/nine/ten/deep.bin", Noise(5, 5_000));
            Put(root, "Names/UPPER.TXT", Text(6, 100));
            Put(root, "Names/upper.dat", Text(7, 100));
            Put(root, "Names/~ !@#$&()_+-={}[],.txt", Text(8, 100));
            Put(root, "Names/no extension", Text(9, 100));
            Put(root, "Names/.hidden", Text(10, 100));
            Directory.CreateDirectory(Path.Combine(root, "empty", "folder"));
        }),
        // Khối giống nhau: trong một tệp, giữa các tệp, ở đầu và cuối.
        ["duplicates"] = new(root =>
        {
            var block = Noise(20, 262_144);
            Put(root, "a.bin", [.. block, .. block, .. Noise(21, 1_000)]);
            Put(root, "b.bin", [.. Noise(22, 262_144), .. block, .. Noise(21, 1_000)]);
            for (var i = 0; i < 60; i++)
            {
                Put(root, $"same/{i:d2}.bin", Noise(i % 3, 3_000 + i % 5));
            }

            Put(root, "c.bin", [.. Module(1, 65_536), .. block]);
        }),
        // Ba chunk PlayGo, thoại theo ngôn ngữ, hai kịch bản: theo bảng do Publishing Tools tạo.
        ["playgo-languages"] = new(root =>
        {
            for (var i = 0; i < 6; i++)
            {
                Put(root, $"data{i}.bin", Noise(30 + i, 200_000 + i));
            }

            foreach (var table in new[] { "playgo-chunk.dat", "playgo-ficm.dat", "playgo-hash-table.dat" })
            {
                Put(root, "sce_sys/" + table, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "playgo-multi", table)));
            }
        }),
        // Bố cục dự phòng: chunk rỗng nhận tệp giữ chỗ.
        ["playgo-fallback"] = new(root => Put(root, "data.bin", Text(40, 400_000)), Chunks: 12),
        // ELF trần được đổi thành SELF; shader (ELF của GPU) thì không.
        ["plain-elf"] = new(root =>
        {
            Put(root, "plugins/tool.elf", Elf(2, 0x3E, 50, 0x9001, 0x4000, 0x123));
            Put(root, "plugins/library.bin", Elf(0xFE18, 0x3E, 51, 0x100, 0x10001));
            Put(root, "shaders/light.frag", Elf(2, 0xE0, 52, 0x700));
        }),
        // Tính năng cần phiên bản hệ thống cao hơn được ghi vào license.info; param.json thiếu các khoá không bắt buộc.
        ["param-attributes"] = new(root =>
        {
            Put(root, "data.bin", Text(60, 1_000));
            var path = Path.Combine(root, "sce_sys", "param.json");
            var param = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            param["attribute3"] = 0x41000044;
            param["contentVersion"] = "02.345.678";
            param["ageLevel"] = new JsonObject { ["default"] = 0, ["US"] = 17 };
            param["contentBadgeType"] = 1;
            param.Remove("masterVersion");
            File.WriteAllText(path, param.ToJsonString());
        }),
        // Hoạt động (UDS) và cúp: npbind.dat được mã hoá trong CNT, các tệp .ucp có digest chung.
        ["trophies-and-activities"] = new(root =>
        {
            Put(root, "sce_sys/uds/npbind.dat", SonySdkFix15Tests.Npbind(["NPWR11111_00", "NPWR22222_00"]));
            Put(root, "sce_sys/uds/uds00.ucp", SonySdkFix15Tests.Ucp("NPWR11111_00"));
            Put(root, "sce_sys/uds/uds01.ucp", SonySdkFix15Tests.Ucp("NPWR22222_00"));
            Put(root, "sce_sys/trophy2/npbind.dat", SonySdkFix15Tests.Npbind(["NPWR11111_00"]));
            Put(root, "sce_sys/trophy2/trophy00.ucp", SonySdkFix15Tests.Ucp("NPWR11111_00"));
            Put(root, "data.bin", Text(65, 5_000));
        }),
        // Tệp trên 4 GiB (thưa trên đĩa, toàn số 0 trừ hai đầu).
        ["file-above-4-gib"] = new(root =>
        {
            var path = Path.Combine(root, "big.bin");
            using var big = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite);
            RandomAccess.SetLength(big, (4L << 30) + 300_000);
            RandomAccess.Write(big, Noise(70, 1_000), 0);
            RandomAccess.Write(big, Noise(71, 1_000), (4L << 30) + 299_000);
        }),
        // Nén mức 7 và icon nhiều màu: nơi duy nhất hai công cụ khác nhau.
        ["compressed"] = new(root =>
        {
            Put(root, "text.txt", Text(80, 1_500_000));
            Put(root, "half.bin", [.. Noise(81, 131_072), .. Text(82, 131_072)]);
            Put(root, "noise.bin", Noise(83, 300_000));
            Put(root, "zeros.bin", new byte[700_000]);
            for (var i = 0; i < 80; i++)
            {
                Put(root, $"small/{i:d2}.txt", Text(90 + i, 300 + i * 211));
            }

            Put(root, "sce_sys/icon0.png", Png(512, 512, (x, y) => ((byte)(x / 2), (byte)(y / 2), (byte)((x ^ y) / 2))));
        }, Level: 7, OnPurpose: OtherEncoders),
    };

    public static TheoryData<string> Names => new(Cases.Keys);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (Exception)
        {
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Package_EqualsTheStoredReference(string name)
    {
        if (!BuildEngine.KeysAvailable || !FastNative.IsAvailable)
        {
            return;
        }

        var golden = Ps5GoldenReference.Load(name);
        NativePackageBuilder.BuildTimeForTests.Value = DateTimeOffset.FromUnixTimeMilliseconds(golden.BuildTime);
        var parts = Ps5GoldenReference.Describe(await Build(name, MakeSource(name), NativeEngineMode.Required));
        if (Environment.GetEnvironmentVariable("PSVIETHOA_WRITE_GOLDEN_PS5") is { Length: > 0 } folder && golden.OnPurpose.Length > 0)
        {
            // Bộ nén hay bộ mã hoá ảnh của ta vừa được cải tiến: chỉ ghi lại phần của ta, phần của Sony giữ nguyên.
            var written = new Ps5GoldenReference { Case = golden.Case, BuildTime = golden.BuildTime, Sony = golden.Sony, OnPurpose = golden.OnPurpose, App = Ps5GoldenReference.Changed(golden.Sony, parts) };
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), written.ToJson());
            return;
        }

        Assert.Empty(Ps5GoldenReference.Differences(golden.Expected(), parts));
        Assert.Equal(golden.OnPurpose.Length > 0, golden.App.Count > 0);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task PublishingTools_StillWriteTheStoredReference(string name)
    {
        if (SonyTool.Missing(output))
        {
            return;
        }

        var source = MakeSource(name);
        var package = await Build(name, source, NativeEngineMode.Off);
        var sony = Ps5GoldenReference.Describe(package);
        var time = Ps5GoldenReference.ReadBuildTime(package);
        SortedDictionary<string, string>? app = null;
        if (BuildEngine.KeysAvailable && FastNative.IsAvailable)
        {
            NativePackageBuilder.BuildTimeForTests.Value = DateTimeOffset.FromUnixTimeMilliseconds(time);
            app = Ps5GoldenReference.Describe(await Build(name, source, NativeEngineMode.Required));
        }

        if (Environment.GetEnvironmentVariable("PSVIETHOA_WRITE_GOLDEN_PS5") is { Length: > 0 } folder && app != null)
        {
            Directory.CreateDirectory(folder);
            var written = new Ps5GoldenReference { Case = name, BuildTime = time, Sony = sony, OnPurpose = Cases[name].OnPurpose, App = Ps5GoldenReference.Changed(sony, app) };
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), written.ToJson());
            return;
        }

        // Lượt mới của công cụ Sony so với tệp đã lưu, trừ những phần mang giờ tạo gói…
        var golden = Ps5GoldenReference.Load(name);
        Assert.Empty(Ps5GoldenReference.Differences(golden.Sony, sony).Where(line => !Ps5GoldenReference.CarriesTime(line[..line.IndexOf(": ", StringComparison.Ordinal)], Cases[name].Level != 0)));
        // …và những phần đó so với gói của ta tạo ở đúng giờ ấy.
        if (app != null && golden.OnPurpose.Length == 0)
        {
            Assert.Empty(Ps5GoldenReference.Differences(sony, app));
        }
    }

    /// <summary>Tên ngoài ASCII: Publishing Tools từ chối, engine của ta cũng vậy thay vì lặng lẽ đổi tên tệp.</summary>
    [Fact]
    public async Task NamesOutsideAscii_AreRefused()
    {
        if (!BuildEngine.KeysAvailable || !FastNative.IsAvailable)
        {
            return;
        }

        var source = MakeSource("playgo-fallback");
        Put(source, "data/tên có dấu.txt", Text(1, 10));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Build("names", source, NativeEngineMode.Required));
        Assert.Contains("tên có dấu.txt", error.Message);
    }

    private async Task<string> Build(string name, string source, NativeEngineMode mode)
    {
        var output = Path.Combine(_root, mode == NativeEngineMode.Off ? "sony" : "app");
        var level = Cases.TryGetValue(name, out var setup) ? setup.Level : 0;
        var request = new BuildRequest
        {
            NativeEngine = mode,
            SourcePath = source,
            OutputFolder = output,
            TemporaryFolder = output + "-tmp",
            ContentId = ContentId,
            Title = "Golden reference",
            SdkCompressionLevel = level,
            NativeCompressionLevel = level,
            PlayGoChunks = setup?.Chunks ?? 1,
            PreventSleep = false,
        };
        return (await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None)).OutputPath;
    }

    // ───────── Nguồn ─────────

    private string MakeSource(string name)
    {
        var root = Path.Combine(_root, "source");
        Put(root, "sce_sys/param.json", Encoding.UTF8.GetBytes(new JsonObject
        {
            ["contentId"] = ContentId,
            ["contentVersion"] = "01.000.000",
            ["masterVersion"] = "01.00",
            ["titleId"] = "PPSA99804",
            ["sdkVersion"] = "0x0450000000000000",
            ["requiredSystemSoftwareVersion"] = "0x0450000000000000",
            ["applicationCategoryType"] = 0,
            ["applicationDrmType"] = "standard",
            ["attribute"] = 0,
            ["attribute2"] = 0,
            ["attribute3"] = 0,
            ["localizedParameters"] = new JsonObject { ["defaultLanguage"] = "en-US", ["en-US"] = new JsonObject { ["titleName"] = "Golden reference" } },
        }.ToJsonString()));
        Put(root, "sce_sys/keystone", new byte[96]);
        Put(root, "sce_sys/icon0.png", Png(512, 512, (x, y) => (x / 64 + y / 64) % 3 == 0 ? ((byte)0, (byte)0, (byte)0) : (x / 64 + y / 64) % 3 == 1 ? ((byte)255, (byte)255, (byte)255) : ((byte)128, (byte)128, (byte)128)));
        Put(root, "eboot.bin", Module(1, 100_000));
        Cases[name].Fill(root);
        return root;
    }

    private static void Put(string root, string path, byte[] data)
    {
        var target = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, data);
    }

    private static byte[] Noise(int seed, int size)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] Text(int seed, int size)
    {
        var random = new Random(seed);
        var text = new StringBuilder(size + 40);
        while (text.Length < size)
        {
            text.Append("item").Append(random.Next(400)).Append(" = { value = ").Append(random.Next(20)).Append(", weight = ").Append(random.Next(9)).Append(" }\n");
        }

        return Encoding.ASCII.GetBytes(text.ToString(0, size));
    }

    /// <summary>Module PS5 giả: chỉ có magic của SELF.</summary>
    private static byte[] Module(int seed, int size)
    {
        var data = Noise(seed, size);
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xEEF51454);
        data.AsSpan(4, 252).Clear();
        return data;
    }

    private static byte[] Elf(ushort type, ushort machine, int seed, params int[] segments)
    {
        const int Page = 0x4000;
        var offsets = new List<int>();
        var size = Page;
        foreach (var segment in segments)
        {
            offsets.Add(size);
            size = (size + segment + Page - 1) / Page * Page;
        }

        var elf = new byte[offsets[^1] + segments[^1]];
        new byte[] { 0x7F, 0x45, 0x4C, 0x46, 2, 1, 1, 9 }.CopyTo(elf, 0);
        void W(int at, int count, long value)
        {
            for (var i = 0; i < count; i++)
            {
                elf[at + i] = (byte)(value >> (i * 8));
            }
        }

        W(16, 2, type);
        W(18, 2, machine);
        W(20, 4, 1);
        W(24, 8, Page);
        W(32, 8, 64);
        W(52, 2, 64);
        W(54, 2, 56);
        W(56, 2, segments.Length);
        W(58, 2, 64);
        for (var i = 0; i < segments.Length; i++)
        {
            var header = 64 + i * 56;
            W(header, 4, 1);
            W(header + 4, 4, i == 0 ? 5 : 6);
            W(header + 8, 8, offsets[i]);
            W(header + 16, 8, offsets[i]);
            W(header + 24, 8, offsets[i]);
            W(header + 32, 8, segments[i]);
            W(header + 40, 8, segments[i]);
            W(header + 48, 8, Page);
            Noise(seed + i, segments[i]).CopyTo(elf, offsets[i]);
        }

        return elf;
    }

    /// <summary>PNG 24 bit không nén, tự ghi để mọi máy ra đúng một tệp.</summary>
    private static byte[] Png(int width, int height, Func<int, int, (byte R, byte G, byte B)> color)
    {
        var rows = new byte[height * (1 + width * 3)];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var at = y * (1 + width * 3) + 1 + x * 3;
                (rows[at], rows[at + 1], rows[at + 2]) = color(x, y);
            }
        }

        using var zlib = new MemoryStream();
        zlib.Write([0x78, 0x01]);
        uint a = 1, b = 0;
        foreach (var value in rows)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        for (var at = 0; at < rows.Length; at += 65535)
        {
            var count = Math.Min(65535, rows.Length - at);
            zlib.Write([(byte)(at + count == rows.Length ? 1 : 0), (byte)count, (byte)(count >> 8), (byte)~count, (byte)(~count >> 8)]);
            zlib.Write(rows, at, count);
        }

        zlib.Write([(byte)(b >> 8), (byte)b, (byte)(a >> 8), (byte)a]);
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 2;
        Chunk("IHDR", header);
        Chunk("IDAT", zlib.ToArray());
        Chunk("IEND", []);
        return png.ToArray();

        void Chunk(string kind, byte[] data)
        {
            byte[] body = [.. Encoding.ASCII.GetBytes(kind), .. data];
            var number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            png.Write(number);
            png.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(number, SonySdkConverter.ZipCrc32(body));
            png.Write(number);
        }
    }
}
