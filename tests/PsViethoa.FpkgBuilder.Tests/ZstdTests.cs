using System.Security.Cryptography;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Zstd;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// ZSTD PS5 (ampr_zstd) trên mọi hệ điều hành: đóng gói một game giả lập rồi xả ngược phải trả lại đúng từng byte, file rời phải nằm
/// trong thư mục con thật (trước 3.3.0 macOS / Linux ghi thành file phẳng tên "sce_sys\param.json"), và thư mục xuất không được
/// nằm trong thư mục game (nguồn chỉ đọc).
/// </summary>
public sealed class ZstdTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-zstd-" + Guid.NewGuid().ToString("N"));

    public ZstdTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private string MakeGame()
    {
        var game = Path.Combine(_root, "game");
        void Write(string rel, byte[] data)
        {
            var path = Path.Combine(game, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        }

        var random = new Random(20773);
        byte[] Bytes(int size, bool compressible)
        {
            var data = new byte[size];
            if (compressible)
            {
                for (var i = 0; i < size; i++)
                {
                    data[i] = (byte)("PSVIETHOA "[i % 10]);
                }
            }
            else
            {
                random.NextBytes(data);
            }

            return data;
        }

        Write("eboot.bin", Bytes(4096, false));
        Write("sce_sys/param.json", Encoding.UTF8.GetBytes(
            """{"titleId":"PPSA99999","contentVersion":"01.000.000","localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"ZSTD Test"}}}"""));
        Write("sce_sys/icon0.png", Bytes(2048, false));
        Write("sce_module/libc.prx", Bytes(1024, false));
        Write("fakelib/libSceAppContent.sprx", Bytes(512, false));
        Write("dlc_emu.ini", Encoding.UTF8.GetBytes("[PSAL]\ncontent_id=EP0000-PPSA99999_00-TEST000000000000\n"));
        Write("Media/data/big.bin", Bytes(3 * 1024 * 1024 + 123, true));
        Write("Media/data/noise.bin", Bytes(700 * 1024, false));
        Write("Media/Tên tiếng Việt/âm thanh.bank", Bytes(64 * 1024, true));
        Directory.CreateDirectory(Path.Combine(game, "Media", "empty"));
        return game;
    }

    private static Dictionary<string, string> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/'),
                path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) + "|" + File.GetLastWriteTimeUtc(path).Ticks);

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void PackAndUnpack_RoundTripsWithRealSubfolders(int level)
    {
        var game = MakeGame();
        var before = Snapshot(game);
        var packed = Path.Combine(_root, "packed");

        var result = AmprZstd.Pack(game, packed, new AmprZstd.PackOptions(level, Threads: 2, Verify: true), null, CancellationToken.None);
        Assert.True(result.PackedFiles > 0);

        // File rời nằm trong thư mục con thật; không có tên file nào chứa '\' (lỗi cũ trên macOS / Linux).
        Assert.True(File.Exists(Path.Combine(packed, "sce_sys", "param.json")));
        Assert.True(File.Exists(Path.Combine(packed, "sce_module", "libc.prx")));
        Assert.True(File.Exists(Path.Combine(packed, "fakelib", "libSceAppContent.sprx")));
        Assert.True(Directory.Exists(Path.Combine(packed, "Media", "empty")));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(packed, "*", SearchOption.AllDirectories), path => Path.GetFileName(path).Contains('\\'));

        // Runtime ampr-emu-ng được cài vào fakelib.
        Assert.Equal(AmprZstd.NgRuntime, File.ReadAllBytes(Path.Combine(packed, "fakelib", "libSceAmpr.sprx")));

        var info = AmprZstd.Read(packed);
        Assert.Equal(string.Empty, info.Problem);
        Assert.Equal("PPSA99999", info.TitleId);
        Assert.Equal("ZSTD Test", info.Title);
        Assert.Empty(info.EmuIssues);

        var unpacked = Path.Combine(_root, "unpacked");
        AmprZstd.Unpack(info, unpacked, null, new AmprZstd.UnpackOptions(Threads: 2), null, CancellationToken.None);
        foreach (var (rel, _) in before)
        {
            var original = File.ReadAllBytes(Path.Combine(game, rel.Replace('/', Path.DirectorySeparatorChar)));
            var restored = File.ReadAllBytes(Path.Combine(unpacked, rel.Replace('/', Path.DirectorySeparatorChar)));
            Assert.True(original.AsSpan().SequenceEqual(restored), rel);
        }

        // Nguồn chỉ được đọc.
        Assert.Equal(before, Snapshot(game));
    }

    [Fact]
    public void Pack_RefusesOutputInsideTheGameFolder()
    {
        var game = MakeGame();
        var before = Snapshot(game);
        Assert.Throws<IOException>(() =>
            AmprZstd.Pack(game, Path.Combine(game, "packed"), new AmprZstd.PackOptions(2), null, CancellationToken.None));
        Assert.Throws<IOException>(() =>
            AmprZstd.Pack(game, game + Path.DirectorySeparatorChar, new AmprZstd.PackOptions(2), null, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(game, "packed")));
        Assert.Equal(before, Snapshot(game));
    }

    [Fact]
    public void Unpack_RefusesOutputInsideThePackedFolder()
    {
        var game = MakeGame();
        var packed = Path.Combine(_root, "packed");
        AmprZstd.Pack(game, packed, new AmprZstd.PackOptions(2, Threads: 2), null, CancellationToken.None);
        var info = AmprZstd.Read(packed);
        Assert.Throws<IOException>(() =>
            AmprZstd.Unpack(info, Path.Combine(packed, "out"), null, new AmprZstd.UnpackOptions(), null, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(packed, "out")));
    }
}
