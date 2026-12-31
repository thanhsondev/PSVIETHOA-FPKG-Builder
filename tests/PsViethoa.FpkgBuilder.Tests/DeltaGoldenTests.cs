using System.IO.Compression;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Services.Delta;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Bản cập nhật của engine này phải giống bản của Publishing Tools 2.79 tới từng byte. Để so được: cùng một gói gốc (của ta, giờ cố định), cùng giờ tạo, dữ
/// liệu mới không nén (hai bộ nén Kraken khác nhau) và cách chọn khối của Sony. Các tệp Fixtures/golden/ps5-delta/*.json do chính công cụ của Sony cho ra;
/// phép thử thứ nhất chạy ở mọi máy, phép thử thứ hai tạo lại chúng ở máy có công cụ đó. Ghi lại các tệp: đặt PSVIETHOA_WRITE_GOLDEN_DELTA=&lt;thư mục
/// Fixtures/golden/ps5-delta trong mã nguồn&gt; rồi chạy phép thử thứ hai.
/// </summary>
public sealed class DeltaGoldenTests(ITestOutputHelper output) : IDisposable
{
    private const string ContentId = "IV9999-PPSA99803_00-PSVHDELTAGOLDEN0";

    private const string OnPurpose =
        "The app chooses blocks differently on purpose; the values under App are its own. (1) Publishing Tools always writes a file again when it is stored uncompressed from the start of a 64 KiB block (here the modules), " +
        "even if the base has the same bytes; the app takes these from the base too. (2) Publishing Tools looks for data that has moved only in files whose name the base has; the app looks in new files too. " +
        "(3) Publishing Tools uses the last block of a base file only at its old place or at the end of a file; the app uses it anywhere. In all three the app's update is smaller, never larger.";

    /// <summary>
    /// Cách chọn của Publishing Tools, đo trên các trường hợp dưới đây. Nó còn lấy lại khối không đổi của bảng tệp; ứng dụng luôn ghi đủ bảng đó để đọc được bản
    /// cập nhật mà không cần gói gốc, nên mọi trường hợp ở đây đều làm cả bảng thay đổi.
    /// </summary>
    private static readonly DeltaOptions SonyChoice = DeltaOptions.LikePublishingTools;

    private static readonly DateTimeOffset BaseTime = DateTimeOffset.FromUnixTimeMilliseconds(1_767_225_600_123);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "psviethoa-dgold-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    /// <summary>Tên trường hợp → nguồn của gói gốc, rồi thay đổi cho từng bản cập nhật.</summary>
    private static readonly Dictionary<string, (bool Chunks, Action<string> Base, Action<string>[] Updates)> Cases = new()
    {
        // Sửa vài byte, thêm tệp; tệp không nén được và module không đổi.
        ["change-and-add"] = (false, root =>
        {
            Put(root, "data/a.txt", Text(1, 900_000));
            Put(root, "data/b.txt", Text(2, 1_200_000));
            Put(root, "data/c.bin", Noise(3, 400_000));
        }, [root =>
        {
            Put(root, "data/a.txt", Edit(Text(1, 900_000), 500_000));
            Put(root, "data/new file.txt", Text(4, 36_000));
        }]),
        // Cỡ tệp quanh ranh giới 64 KiB, 128 KiB và 256 KiB; tệp rỗng; dữ liệu một giá trị.
        ["block-boundaries"] = (false, root =>
        {
            foreach (var size in Sizes)
            {
                Put(root, $"edge/{size:d6}.txt", Text(size, size));
            }

            Put(root, "edge/zeros.bin", new byte[300_000]);
        }, [root =>
        {
            foreach (var size in Sizes.Where(size => size % 2 == 1))
            {
                Put(root, $"edge/{size:d6}.txt", Text(size, size + 1));
            }

            Put(root, "edge/empty too.bin", []);
            Put(root, "edge/ones.bin", Enumerable.Repeat((byte)0xFF, 200_000).ToArray());
        }]),
        // Dữ liệu chèn vào, bớt đi, nối thêm: mọi thứ phía sau dời chỗ và phải được tìm lại. Các cỡ nằm hai bên những ngưỡng 128 và 256 KiB.
        ["moved-data"] = (false, root =>
        {
            foreach (var (name, _, _) in Moves)
            {
                Put(root, $"moved/{name}.txt", Text(name.Length + 60, 900_000));
            }

            Put(root, "moved/twin.txt", Text(91, 700_000));
        }, [root =>
        {
            foreach (var (name, at, insert) in Moves)
            {
                var old = Text(name.Length + 60, 900_000);
                Put(root, $"moved/{name}.txt", insert >= 0 ? [.. old[..at], .. Text(at + insert + 7, insert), .. old[at..]] : [.. old[..at], .. old[(at - insert)..]]);
            }

            Put(root, "moved/twin.txt", [.. "0123456789"u8, .. Text(91, 700_000)]);
            Put(root, "moved/new name.txt", [.. "0123456789"u8, .. Text(91, 700_000)]);
        }]),
        // Nhiều tệp nhỏ, thư mục sâu, tên có dấu cách; bản mới xoá, sửa, thêm, đổi tên.
        ["many-files"] = (false, root =>
        {
            for (var i = 0; i < 400; i++)
            {
                Put(root, $"many/{i % 7}/file {i:d3}.txt", Text(i + 10, 200 + i * 53));
            }

            Put(root, "one/two/three/four/five/six/deep.txt", Text(5, 5_000));
        }, [root =>
        {
            for (var i = 0; i < 400; i += 11)
            {
                File.Delete(Path.Combine(root, "many", $"{i % 7}", $"file {i:d3}.txt"));
            }

            for (var i = 5; i < 400; i += 37)
            {
                Put(root, $"many/{i % 7}/file {i:d3}.txt", Text(i + 5000, 200 + i * 53));
            }

            File.Move(Path.Combine(root, "one", "two", "three", "four", "five", "six", "deep.txt"), Path.Combine(root, "one", "two", "renamed.txt"));
            Put(root, "many/new/z.txt", Text(6, 70_000));
        }]),
        // Ba chunk PlayGo, hai kịch bản, chunk theo ngôn ngữ (bảng của Publishing Tools trong Fixtures/playgo-multi).
        ["playgo-chunks"] = (true, root =>
        {
            for (var i = 0; i < 6; i++)
            {
                Put(root, $"data{i}.bin", Text(20 + i, 300_000 + i * 1000));
            }
        }, [root =>
        {
            Put(root, "data0.bin", Edit(Text(20, 300_000), 100_000));
            Put(root, "data1.bin", Edit(Text(21, 301_000), 290_000));
            Put(root, "data9.bin", Text(29, 100_000));
            Put(root, "more/inside/x.txt", Text(30, 3_000));
            Put(root, "more/y.txt", Text(31, 2_000));
        }]),
        // Hoạt động và danh hiệu: npbind.dat là mục CNT mã hoá, khoá phụ thuộc vị trí của mục, mà bản cập nhật thêm mục nên mọi mục đều dời chỗ.
        ["activities"] = (false, root =>
        {
            foreach (var folder in new[] { "uds", "trophy2" })
            {
                Put(root, $"sce_sys/{folder}/npbind.dat", SonySdkFix15Tests.Npbind(["NPWR99999_00"]));
            }

            Put(root, "sce_sys/uds/uds00.ucp", SonySdkFix15Tests.Ucp("NPWR99999_00"));
            Put(root, "data/a.txt", Text(1, 300_000));
        }, [root =>
        {
            Put(root, "data/a.txt", Edit(Text(1, 300_000), 1_000));
            Put(root, "data/b.txt", Text(2, 10_000));
        }]),
        // Ba bản cập nhật liên tiếp, bản sau đứng trên bản trước.
        ["three-in-a-row"] = (false, root =>
        {
            Put(root, "data/a.txt", Text(1, 700_000));
            Put(root, "data/b.txt", Text(2, 800_000));
        }, [
            root =>
            {
                Put(root, "data/a.txt", Edit(Text(1, 700_000), 10_000));
                Put(root, "data/first.txt", Text(7, 40_000));
            },
            root =>
            {
                Put(root, "data/b.txt", Edit(Text(2, 800_000), 700_000));
                Put(root, "data/second.txt", Text(8, 90_000));
            },
            root =>
            {
                File.Delete(Path.Combine(root, "data", "first.txt"));
                Put(root, "data/third.txt", Text(9, 20_000));
                Put(root, "data/fourth.txt", Text(10, 1_000));
                Put(root, "data/more/fifth.txt", Text(11, 1_000));
            },
        ]),
    };

    private static readonly (string Name, int At, int Insert)[] Moves =
    [
        ("i", 300_000, 23), ("at-start", 0, 10), ("near-the-end", 850_000, 5), ("a-gap-too-short", 262_144, 100_000), ("a-gap-just-enough", 262_144, 131_072), ("two-and-a-half-pieces", 524_288, 393_300),
        ("three-pieces-in-the-gap-x", 262_144, 524_400), ("removed-a-hundred-bytes-in-it", 400_000, -100), ("removed-more-than-one-whole-block", 300_000, -270_000), ("only-appended-at-the-end-of-the-file", 900_000, 272_144),
    ];

    private static readonly int[] Sizes = [0, 1, 15, 16, 65_535, 65_536, 65_537, 131_071, 131_072, 131_073, 262_143, 262_144, 262_145, 524_289];

    private static bool CanBuild => BuildEngine.KeysAvailable && FastNative.IsAvailable;

    public static TheoryData<string> Names => [.. Cases.Keys];

    public void Dispose()
    {
        // PSVIETHOA_KEEP_GOLDEN=<thư mục>: giữ các gói lại đó để xem khi có phần lệch.
        if (Environment.GetEnvironmentVariable("PSVIETHOA_KEEP_GOLDEN") is { Length: > 0 } keep)
        {
            Directory.Move(_root, Path.Combine(keep, Path.GetFileName(_root)));
            return;
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Update_IsWhatPublishingToolsWrites(string name)
    {
        if (!CanBuild)
        {
            return;
        }

        var golden = DeltaGoldenReference.Load(name);
        var like = await BuildAll(name, "like", NativeEngineMode.Required, golden.BuildTimes, SonyChoice);
        var app = await BuildAll(name, "app", NativeEngineMode.Required, golden.BuildTimes, new DeltaOptions());
        for (var step = 0; step < golden.Sony.Count; step++)
        {
            Same(golden.Sony[step], like[step], step);
            Same(golden.App[step], Chosen(app[step]), step);
            Assert.True(long.Parse(app[step]["update.bytes"]) <= long.Parse(golden.Sony[step]["update.bytes"]));
        }
    }

    /// <summary>
    /// Tạo lại bằng công cụ của Sony. Giờ tạo khác lần ghi nên so với bản của ta cùng giờ đó (phải giống hệt), và mọi phần không phụ thuộc giờ phải bằng bản đã lưu.
    /// </summary>
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Reference_IsStillWhatPublishingToolsWrites(string name)
    {
        if (!CanBuild || SonyTool.Missing(output))
        {
            return;
        }

        List<long> times = [];
        var sony = await BuildAll(name, "sony", NativeEngineMode.Off, times, null);
        var like = await BuildAll(name, "like", NativeEngineMode.Required, times, SonyChoice);
        if (Environment.GetEnvironmentVariable("PSVIETHOA_WRITE_GOLDEN_DELTA") is { Length: > 0 } folder)
        {
            var app = await BuildAll(name, "app", NativeEngineMode.Required, times, new DeltaOptions());
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), new DeltaGoldenReference { Case = name, BuildTimes = times, Sony = sony, OnPurpose = OnPurpose, App = app.Select(Chosen).ToList() }.ToJson());
        }

        for (var step = 0; step < sony.Count; step++)
        {
            Same(sony[step], like[step], step);
        }

        if (!File.Exists(DeltaGoldenReference.PathOf(name)))
        {
            return;
        }

        var golden = DeltaGoldenReference.Load(name);
        var other = await BuildAll(name, "other", NativeEngineMode.Required, times.Select(time => time + 86_461_001).ToList(), SonyChoice);
        for (var step = 0; step < sony.Count; step++)
        {
            var timeless = like[step].Where(part => other[step].GetValueOrDefault(part.Key) == part.Value).Select(part => part.Key).ToHashSet();
            Assert.True(timeless.Count > 20);
            Assert.DoesNotContain(DeltaGoldenReference.Differences(golden.Sony[step], sony[step]), line => timeless.Contains(line[..line.IndexOf(": ", StringComparison.Ordinal)]));
        }
    }

    private static void Same(SortedDictionary<string, string> expected, SortedDictionary<string, string> actual, int step)
    {
        var differences = DeltaGoldenReference.Differences(expected, actual);
        Assert.True(differences.Count == 0, $"update {step + 1}:\n" + string.Join('\n', differences));
    }

    /// <summary>Từ cách chọn khối của ứng dụng chỉ giữ những gì nói lên cách chọn đó.</summary>
    private static SortedDictionary<string, string> Chosen(SortedDictionary<string, string> parts) =>
        new(parts.Where(part => part.Key is "update.sha256" or "update.bytes" or "full.sha256" or "blocks.table" or "cnt.header.generation").ToDictionary(), StringComparer.Ordinal);

    /// <summary>Gói gốc của ta rồi từng bản cập nhật. <paramref name="times"/> rỗng = công cụ của Sony tự ghi giờ, và giờ đó được thêm vào.</summary>
    private async Task<List<SortedDictionary<string, string>>> BuildAll(string name, string run, NativeEngineMode engine, List<long> times, DeltaOptions? options)
    {
        var (chunks, fill, updates) = Cases[name];
        var work = Path.Combine(_root, run);
        var source = Path.Combine(work, "game");
        MakeMetadata(source, chunks);
        fill(source);
        var record = times.Count == 0;
        NativePackageBuilder.BuildTimeForTests.Value = BaseTime;
        NativePackageBuilder.UpdateOptionsForTests.Value = options;
        var basePackage = await Build(Request(work, source, "base", "01.000.000", null, [], NativeEngineMode.Required, 4));
        List<string> installed = [];
        List<SortedDictionary<string, string>> result = [];
        for (var step = 1; step <= updates.Length; step++)
        {
            updates[step - 1](source);
            if (!record)
            {
                NativePackageBuilder.BuildTimeForTests.Value = DateTimeOffset.FromUnixTimeMilliseconds(times[step - 1]);
            }

            var request = Request(work, source, "u" + step, $"01.00{step}.000", basePackage, installed.ToList(), engine, 0);
            var update = await Build(request);
            if (record)
            {
                times.Add(DeltaGoldenReference.BuildTime(update));
            }

            result.Add(DeltaGoldenReference.Describe(update, Path.Combine(request.OutputFolder, SonySdkBuilder.CompanionFileName(ContentId, request.Version))));
            installed.Add(update);
        }

        return result;
    }

    private static async Task<string> Build(BuildRequest request) => (await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None)).OutputPath;

    private static BuildRequest Request(string work, string source, string output, string version, string? reference, IReadOnlyList<string> installed, NativeEngineMode engine, int level) => new()
    {
        NativeEngine = engine,
        SourcePath = source,
        OutputFolder = Path.Combine(work, output),
        TemporaryFolder = Path.Combine(work, "tmp"),
        ContentId = ContentId,
        Title = "Golden",
        Version = version,
        SdkApplyPackageDetails = true,
        SdkReferencePackage = reference,
        InstalledUpdates = installed,
        SdkPatchExactSource = true,
        SdkPlayGoFallback = false,
        SdkCompressionLevel = level,
        Threads = 2,
        PreventSleep = false,
    };

    private static void MakeMetadata(string root, bool chunks)
    {
        Put(root, "sce_sys/param.json", JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["contentId"] = ContentId,
            ["contentVersion"] = "01.000.000",
            ["masterVersion"] = "01.00",
            ["titleId"] = "PPSA99803",
            ["sdkVersion"] = "0x0450000000000000",
            ["requiredSystemSoftwareVersion"] = "0x0450000000000000",
            ["applicationCategoryType"] = 0,
            ["applicationDrmType"] = "standard",
            ["attribute"] = 0,
            ["attribute2"] = 0,
            ["attribute3"] = 0,
            ["localizedParameters"] = new Dictionary<string, object> { ["defaultLanguage"] = "en-US", ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Golden" } },
        }));
        Put(root, "sce_sys/keystone", new byte[96]);

        // Ảnh một màu, tệp cố định. Bộ mã hoá BC7 của Sony và của ta khác nhau, nên nguồn mang sẵn đúng ảnh DDS mà bộ công cụ tạo ra từ PNG này.
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "solid-icon0.png"), Path.Combine(root, "sce_sys", "icon0.png"), true);

        var dds = new byte[148 + 512 * 512];
        Convert.FromHexString("444453207C00000007100A0000020000000200000000040000000000010000000000000000000000000000000000000000000000000000000000000000000000").CopyTo(dds, 0);
        dds[76] = 32;
        dds[80] = 4;
        "DX10"u8.CopyTo(dds.AsSpan(84));
        dds[109] = 0x10;
        dds[128] = 98;
        dds[132] = 3;
        dds[140] = 1;
        for (var at = 148; at < dds.Length; at += 16)
        {
            Convert.FromHexString("0890C964B2C7E3F15028140AACAAAAAA").CopyTo(dds, at);
        }

        Put(root, "sce_sys/icon0.dds", dds);
        var module = Noise(77, 100_000);
        new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(module, 0);
        module.AsSpan(4, 60).Clear();
        Put(root, "eboot.bin", module);
        if (chunks)
        {
            foreach (var table in new[] { "playgo-chunk.dat", "playgo-ficm.dat", "playgo-hash-table.dat" })
            {
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "playgo-multi", table), Path.Combine(root, "sce_sys", table), true);
            }
        }
    }

    private static void Put(string root, string path, byte[] data)
    {
        var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }

    private static byte[] Edit(byte[] data, int position)
    {
        data[position] ^= 1;
        return data;
    }

    /// <summary>xorshift: cùng dãy ở mọi phiên bản .NET, khác với <see cref="System.Random"/>.</summary>
    private static byte[] Noise(int seed, int size)
    {
        var data = new byte[size];
        var state = (uint)seed * 2_654_435_761u + 1;
        for (var i = 0; i < size; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = (byte)(state >> 11);
        }

        return data;
    }

    private static byte[] Text(int seed, int size)
    {
        var words = Noise(seed + 1000, 1200);
        var picks = Noise(seed, size / 3 + 8);
        var data = new byte[size];
        for (int at = 0, pick = 0; at < size; pick++)
        {
            var start = picks[pick % picks.Length] * 4;
            for (var i = 0; i < 3 + words[start] % 6 && at < size; i++)
            {
                data[at++] = (byte)('a' + words[start + i % 4 + 1] % 20);
            }

            if (at < size)
            {
                data[at++] = (byte)' ';
            }
        }

        return data;
    }
}
