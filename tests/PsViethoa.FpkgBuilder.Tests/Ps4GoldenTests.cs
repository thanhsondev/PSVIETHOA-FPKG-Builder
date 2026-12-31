using System.Diagnostics;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Ps4.Native;
using Xunit;
using Xunit.Abstractions;
using Source = PsViethoa.FpkgBuilder.Tests.Ps4SyntheticSource;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Engine PS4 tự viết phải ra đúng gói mà orbis-pub-cmd 3.87 ra. Bản tham chiếu (Fixtures/golden/ps4/*.json) do chính công cụ đó tạo từ nguồn tổng
/// hợp; phép thử thứ nhất chạy ở mọi máy, phép thử thứ hai tạo lại bản tham chiếu ở máy có công cụ của Sony để tệp JSON không bao giờ sai mà không ai
/// biết. Ghi lại các tệp: đặt PSVIETHOA_WRITE_GOLDEN=&lt;thư mục Fixtures/golden/ps4 trong mã nguồn&gt; rồi chạy phép thử thứ hai.
/// </summary>
public sealed class Ps4GoldenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-golden-" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ITestOutputHelper _output;

    public Ps4GoldenTests(ITestOutputHelper output)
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

    private const string DisableCompression = "pfs_compression=\"disable\"";

    /// <summary>Tên trường hợp → có digest đầy đủ không, gói base (tên trường hợp khác) và nguồn.</summary>
    private static readonly Dictionary<string, (bool Full, string? Base, Action<Source> Fill)> Cases = new()
    {
        // Không có phiên bản SDK: định dạng cũ nhất, không DDS.
        ["base-old"] = (true, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Noise(4096, 1)).Add("data/a.txt", Source.Text(200_000, 2))),
        // Chế độ nhanh, có ảnh nền, ELF chưa ký và thư viện.
        ["base-sdk505"] = (false, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1)).Add("sce_module/libc.prx", Source.Elf(5, library: true))
            .Add("sce_sys/pic1.png", Source.Png(1920, 1080, 3)).Add("sce_sys/pic1_00.png", Source.Png(1920, 1080, 6)).Add("sce_sys/icon0_22.png", Source.Png(512, 512, 9))
            .Add("data/a.txt", Source.Text(700_000, 2)).Add("data/b.bin", Source.Noise(300_000, 3))),
        // Ranh giới khối 64 KiB, dữ liệu không nén được, toàn số 0, tệp rỗng, tệp tắt nén.
        ["base-blocks"] = (true, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1, 0x02500001)).Add("empty.bin", []).Add("b65535.bin", Source.Text(65535, 4)).Add("b65536.bin", Source.Text(65536, 5))
            .Add("b65537.bin", Source.Text(65537, 6)).Add("noise.bin", Source.Noise(200_000, 7)).Add("zero.bin", new byte[300_000]).Add("limit.bin", [.. Source.Noise(61_300, 8), .. new byte[4_236]])
            .Add("stored.txt", Source.Text(100_000, 9), DisableCompression)),
        // Nhiều tệp nhỏ, thư mục sâu và rỗng, một thư mục vượt quá một khối, hai đường dẫn trùng băm.
        ["base-many"] = (true, null, s =>
        {
            s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1, 0x11508001)).Add("A_", [1]).Add("B@", [2, 2]).AddDirectory("empty/inside").Add("d1/d2/d3/d4/d5/d6/d7/deep.txt", Source.Text(5000, 3));
            for (var i = 0; i < 2300; i++)
            {
                s.Add($"many/file_{i:d5}.dat", Source.Noise(16 + i % 40, (uint)i + 100));
            }
        }),
        // Bảng inode và bảng đường dẫn nén ra hơn một khối: phần máy đọc trước khi gắn ảnh dài hơn. Thư mục g0 có các mục 32 byte lấp vừa khít một khối.
        ["base-directories"] = (false, null, s =>
        {
            s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1));
            for (var i = 0; i < 6000; i++)
            {
                s.AddDirectory($"g{(i < 5000 ? 0 : i % 7)}/dir_{i * 7919 % 100_003:x5}");
            }
        }),
        // Dấu cách, ký tự lạ được phép, tên dài nhất. (Chữ có dấu bị từ chối: xem phép thử từ chối.)
        ["base-names"] = (true, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1)).Add("a b/c d.bin", [1]).Add("x#y!$%&'()+,-=@[]^_`{}~.bin", [2]).Add(new string('n', 251) + ".bin", [3])
            .Add("UPPER/lower.TXT", [4]).Add("upper2/LOWER.txt", [5]).Add(".hidden", [6]).Add("end.", [7])),
        ["base-chunks"] = (true, null, s =>
        {
            s.Chunks = "<chunk_info chunk_count=\"5\" scenario_count=\"2\"><chunks supported_languages=\"en-US en-GB fr vi\" default_language=\"en-US\"><chunk id=\"0\" label=\"Base\"/><chunk id=\"1\" label=\"English\" languages=\"en-US en-GB\"/>" +
                "<chunk id=\"2\" label=\"Fr\" languages=\"fr\"/><chunk id=\"3\" label=\"Vi &amp; co\" languages=\"vi\"/></chunks><scenarios default_id=\"1\"><scenario id=\"0\" type=\"sp\" initial_chunk_count=\"1\" label=\"Story\">0 1 2 3</scenario>" +
                "<scenario id=\"1\" type=\"mp\" initial_chunk_count=\"2\" label=\"Multi\">0 3 1-2</scenario></scenarios></chunk_info>";
            const string On = "pfs_compression=\"enable\"";
            s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1)).Add("c1.bin", Source.Noise(300_000, 2), On + " chunks=\"1\"").Add("c2.txt", Source.Text(300_000, 3), On + " chunks=\"2\"")
                .Add("c23.bin", Source.Noise(90_000, 4), On + " chunks=\"2-3\"").Add("c3.bin", Source.Noise(70_000, 5), On + " chunks=\"3\"").Add("d.bin", Source.Noise(70_000, 6), On);
        }),
        ["dlc-data"] = (true, null, s =>
        {
            Dlc(s, "pkg_ps4_ac_data");
            s.Add("dlc/a.txt", Source.Text(200_000, 2)).Add("dlc/b.bin", Source.Noise(100_000, 3));
        }),
        ["dlc-nodata"] = (true, null, s => Dlc(s, "pkg_ps4_ac_nodata")),
        ["update-base"] = (true, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1)).Add("a.bin", Source.Noise(900_000, 2)).Add("moved.bin", Source.Noise(400_000, 3)).Add("t.txt", Source.Text(1_500_000, 4))),
        ["update-fast"] = (false, "update-base", Update),
        ["update-full"] = (true, "update-base", Update),
        // SDK của update và của base khác nhau (gặp ở game thật: base 11.50, update 5.05).
        ["base-sdk1150"] = (false, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1, 0x11508001)).Add("a.bin", Source.Noise(200_000, 2))),
        ["update-older-sdk"] = (false, "base-sdk1150", s =>
        {
            Patch(s);
            s.AddMetadata("gp", "01.01", keystone: false).Add("eboot.bin", Source.Elf(2, 0x05050001)).Add("a.bin", Source.Noise(200_000, 3));
        }),
        ["update-newer-sdk"] = (true, "update-base", s =>
        {
            Patch(s);
            s.AddMetadata("gp", "01.01", keystone: false).Add("eboot.bin", Source.Elf(2, 0x11508001)).Add("a.bin", Source.Noise(900_000, 2));
        }),
        ["update-nothing-shared"] = (true, "update-base", s =>
        {
            Patch(s);
            s.AddMetadata("gp", "01.01", keystone: false).Add("eboot.bin", Source.Elf(9)).Add("new.txt", Source.Text(100_000, 40));
        }),
        // Tệp thưa hơn 4 GiB: số khối vượt 16 bit, hai cấp bảng, nhiều bản ghi discmap.
        ["base-over-4gib"] = (false, null, s => s.AddMetadata("gd").Add("eboot.bin", Source.Elf(1)).AddSparse("huge.bin", (4L << 30) + 1)),
    };

    private static void Dlc(Source s, string type)
    {
        s.VolumeType = type;
        s.PackageAttributes = "entitlement_key=\"00112233445566778899aabbccddeeff\"";
        s.AddMetadata("ac");
    }

    private static void Patch(Source s)
    {
        s.VolumeType = "pkg_ps4_patch";
        s.PackageAttributes = "storage_type=\"digital25\" app_type=\"full\"";
    }

    private static void Update(Source s)
    {
        Patch(s);
        var changed = Source.Noise(900_000, 2);
        changed[500_000] ^= 1;
        s.AddMetadata("gp", "01.01", keystone: false).Add("eboot.bin", Source.Elf(1)).Add("a.bin", changed).Add("sub/moved_here.bin", Source.Noise(400_000, 3)).Add("t.txt", Source.Text(1_500_000, 4))
            .Add("twice.bin", Source.Noise(400_000, 3)).Add("new.bin", Source.Noise(150_000, 41));
    }

    public static TheoryData<string> Names => new(Cases.Keys);

    /// <summary>Một nguồn của mỗi trường hợp, dùng cho cả hai engine.</summary>
    private string Project(string name, string engine, string? basePackage)
    {
        var source = new Source(Path.Combine(_root, engine + "-" + name));
        Cases[name].Fill(source);
        return source.WriteProject(name, basePackage);
    }

    private string BuildNative(string name)
    {
        var (full, origin, _) = Cases[name];
        var project = Project(name, "native", origin == null ? null : BuildNative(origin));
        var folder = Directory.CreateDirectory(Path.Combine(_root, "native-" + name, "out")).FullName;
        return Ps4NativeBuilder.Build(project, folder, new Ps4NativeOptions
        {
            FullDigest = full,
            Threads = 4,
            RightModule = Ps4RightModule.Load(),
            Seed = Convert.FromHexString(Ps4GoldenReference.Load(name).Fixed["pfs_seed"]) is { Length: 16 } seed ? seed : new byte[16],
        }, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void NativePackage_EqualsTheReferenceFromSonysTool(string name)
    {
        var expected = Ps4GoldenReference.Load(name);
        var package = BuildNative(name);
        Assert.Empty(expected.Differences(Ps4GoldenReference.Describe(name, package)));
        Ps4NativeVerifier.Verify(package, Ps4Defaults.Passcode, 4, null, CancellationToken.None);
    }

    /// <summary>Chỉ trên Windows có orbis-pub-cmd và runtime VC++ x86; nơi khác bản tham chiếu đã ghi là thứ giữ engine tự viết đúng như Sony.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public async Task Reference_IsStillWhatSonysToolWrites(string name)
    {
        if (Ps4Engine.Resolve(out var problem) is not { } runtime || Ps4Engine.MissingVcRuntimes().Count > 0)
        {
            _output.WriteLine("SKIPPED, orbis-pub-cmd did not run: " + (problem ?? "VC++ x86"));
            return;
        }

        var actual = Ps4GoldenReference.Describe(name, await BuildSonyAsync(runtime, name));
        if (Environment.GetEnvironmentVariable("PSVIETHOA_WRITE_GOLDEN") is { Length: > 0 } target)
        {
            await File.WriteAllTextAsync(Path.Combine(target, name + ".json"), actual.ToJson());
            return;
        }

        Assert.Empty(Ps4GoldenReference.Load(name).Differences(actual));
    }

    private async Task<string> BuildSonyAsync(Ps4Runtime runtime, string name)
    {
        var (full, origin, _) = Cases[name];
        var project = Project(name, "sony", origin == null ? null : await BuildSonyAsync(runtime, origin));
        var folder = Directory.CreateDirectory(Path.Combine(_root, "sony-" + name, "out")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(_root, "sony-" + name, "tmp")).FullName;
        var arguments = new List<string> { "img_create", "--oformat", "pkg", "--no_progress_bar" };
        if (!full)
        {
            arguments.Add("--skip_digest");
        }

        arguments.AddRange(["--tmp_path", temp, project, folder]);
        var tool = Path.Combine(runtime.ToolDirectory, full ? Ps4Engine.ToolFileName : Ps4Engine.FastToolFileName);
        using var process = Process.Start(Ps4Engine.StartInfo(tool, arguments))!;
        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await output);
        return Assert.Single(Ps4Files.Packages(folder));
    }
}
