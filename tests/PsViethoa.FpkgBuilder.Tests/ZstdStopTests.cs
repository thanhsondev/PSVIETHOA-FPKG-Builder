using System.Security.Cryptography;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Zstd;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Dừng giữa chừng khi vá, hoàn tác, lập kế hoạch và ghi lại index của gói ZSTD. Đây là những việc sửa thẳng vào thư mục game của người dùng, nên dừng, hỏng hay mất điện ở bất cứ bước nào
/// cũng phải còn đường về đúng từng byte.
/// </summary>
public sealed class ZstdStopTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-zstdstop-" + Guid.NewGuid().ToString("N"));

    public ZstdStopTests() => Directory.CreateDirectory(_root);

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

    /// <summary>Ba khối nén trọn vẹn, không nén được: tệp vá cùng cỡ luôn ghi đè tại chỗ được.</summary>
    private const int Solid = 3 * 256 * 1024;

    private static byte[] Words(int size, string word)
    {
        var data = new byte[size];
        for (var i = 0; i < size; i++)
        {
            data[i] = (byte)word[i % word.Length];
        }

        return data;
    }

    private static byte[] Noise(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void Write(string root, string rel, byte[] data)
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
    }

    /// <summary>Game đã đóng ZSTD: ba tệp trong gói (d.pak không nén được nên nằm nguyên khối), vài tệp rời.</summary>
    private string PackedGame()
    {
        var raw = Path.Combine(_root, "raw");
        Write(raw, "eboot.bin", Noise(4096, 1));
        Write(raw, "sce_sys/param.json", Encoding.UTF8.GetBytes("{\"titleId\":\"PPSA00001\",\"contentVersion\":\"01.000.000\"}"));
        Write(raw, "data/a.pak", [.. Noise(300_000, 2), .. Words(900_000, "PSVIETHOA ")]);
        Write(raw, "data/b.pak", [.. Noise(300_000, 3), .. Words(900_000, "FPKG ")]);
        Write(raw, "data/c.pak", Noise(Solid, 4));
        Write(raw, "data/d.pak", Noise(Solid, 5));
        var packed = Path.Combine(_root, "game");
        AmprZstd.Pack(raw, packed, new AmprZstd.PackOptions(3, 2), null, CancellationToken.None);
        return packed;
    }

    /// <summary>Mọi tệp của một thư mục: đường dẫn → SHA-256.</summary>
    private static Dictionary<string, string> Tree(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(file => Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    private static string Packed(AmprZstd.Info info, string name) => info.Index!.Files.Single(file => file.Path.EndsWith(name, StringComparison.Ordinal)).Path;

    [Fact]
    public void Undo_AfterAPatchThatFailedWhileOverwriting_BringsEveryByteBack()
    {
        var game = PackedGame();
        var before = Tree(game);
        var info = AmprZstd.Read(game);
        var patch = Path.Combine(_root, "patch");
        Write(patch, Packed(info, "c.pak"), Noise(Solid, 14));
        Write(patch, Packed(info, "d.pak"), Noise(Solid, 15));
        var plan = AmprZstd.PlanPatch(info, patch, 3, CancellationToken.None);
        Assert.Equal(2, plan.Count(AmprZstd.PatchKind.InPlace));

        // Tệp vá thứ hai bị cụt sau khi lập kế hoạch: việc vá hỏng khi tệp thứ nhất đã bị ghi đè xong.
        Write(patch, Packed(info, "d.pak"), Noise(Solid / 2, 15));
        Assert.ThrowsAny<IOException>(() => AmprZstd.Patch(plan, null, CancellationToken.None));
        Assert.NotEqual(before, Tree(game));

        AmprZstd.Undo(AmprZstd.UndoFolders(game).Single());
        Assert.Equal(before, Tree(game));
    }

    [Fact]
    public void Undo_CanBeRunAgainAfterItWasCutOff()
    {
        var game = PackedGame();
        var before = Tree(game);
        var info = AmprZstd.Read(game);
        var patch = Path.Combine(_root, "patch");
        // Dài hơn bản cũ: phải viết lại đuôi gói, volume cũ được chuyển vào thư mục hoàn tác.
        Write(patch, Packed(info, "b.pak"), [.. Noise(500_000, 5), .. Words(2_000_000, "LONGER ")]);
        var plan = AmprZstd.PlanPatch(info, patch, 3, CancellationToken.None);
        Assert.True(plan.RewriteFromFile >= 0);
        AmprZstd.Patch(plan, null, CancellationToken.None);
        var undo = AmprZstd.UndoFolders(game).Single();

        // Máy tắt ngay sau khi volume cũ đã về chỗ: nó không còn trong thư mục hoàn tác nữa.
        var moved = Directory.EnumerateFiles(Path.Combine(undo, "volumes")).Single();
        File.Move(moved, Path.Combine(game, Path.GetFileName(moved)), overwrite: true);

        AmprZstd.Undo(undo);
        Assert.Equal(before, Tree(game));
    }

    /// <summary>Vá vừa ghi đè tại chỗ (c.pak), vừa viết lại đuôi gói (d.pak dài hơn), vừa thay và thêm tệp rời.</summary>
    private AmprZstd.PatchPlan EverythingAtOnce(string game)
    {
        var info = AmprZstd.Read(game);
        var patch = Path.Combine(_root, "patch");
        Write(patch, Packed(info, "c.pak"), Noise(Solid, 24));
        Write(patch, Packed(info, "d.pak"), Noise(Solid * 2, 25));
        Write(patch, "sce_sys/param.json", Encoding.UTF8.GetBytes("{\"titleId\":\"PPSA00001\",\"contentVersion\":\"01.001.000\"}"));
        Write(patch, "vi/font.bin", Noise(5000, 26));
        var plan = AmprZstd.PlanPatch(info, patch, 3, CancellationToken.None);
        Assert.Equal((1, 1, 1, 1), (plan.Count(AmprZstd.PatchKind.InPlace), plan.Count(AmprZstd.PatchKind.Rewrite), plan.Count(AmprZstd.PatchKind.LooseReplace), plan.Count(AmprZstd.PatchKind.LooseNew)));
        return plan;
    }

    [Theory]
    [InlineData(1)] // vừa tạo thư mục hoàn tác
    [InlineData(2)] // tệp rời và phần ghi đè đã xong, sắp viết lại đuôi gói
    public void Patch_Stopped_PutsTheGameBackAndLeavesNothing(int stopAtLine)
    {
        var game = PackedGame();
        var before = Tree(game);
        var plan = EverythingAtOnce(game);
        using var stop = new CancellationTokenSource();
        var lines = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => AmprZstd.Patch(plan, null, stop.Token, _ =>
        {
            if (++lines == stopAtLine)
            {
                stop.Cancel();
            }
        }));
        Assert.Equal(before, Tree(game));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, "game_zstd_undo_*"));
    }

    [Fact]
    public void PatchThenUndo_StillWorksAsBefore()
    {
        var game = PackedGame();
        var before = Tree(game);
        var plan = EverythingAtOnce(game);
        var result = AmprZstd.Patch(plan, null, CancellationToken.None);
        Assert.Equal((4, 1, 1, 2), (result.Files, result.InPlace, result.Rewritten, result.Loose));
        Assert.NotEqual(before, Tree(game));
        AmprZstd.Undo(result.UndoDir);
        Assert.Equal(before, Tree(game));
        Assert.Empty(AmprZstd.UndoFolders(game));
    }

    [Fact]
    public void Undo_StoppedBeforeItStarts_ChangesNothingAndCanRunLater()
    {
        var game = PackedGame();
        var before = Tree(game);
        var undo = AmprZstd.Patch(EverythingAtOnce(game), null, CancellationToken.None).UndoDir;
        var patched = Tree(game);
        Assert.ThrowsAny<OperationCanceledException>(() => AmprZstd.Undo(undo, null, new CancellationToken(true)));
        Assert.Equal(patched, Tree(game));
        AmprZstd.Undo(undo);
        Assert.Equal(before, Tree(game));
    }

    [Fact]
    public void Undo_StoppedOnceItHasStarted_RunsToTheEnd()
    {
        var game = PackedGame();
        var before = Tree(game);
        var undo = AmprZstd.Patch(EverythingAtOnce(game), null, CancellationToken.None).UndoDir;
        using var stop = new CancellationTokenSource();
        AmprZstd.Undo(undo, null, stop.Token, stop.Cancel);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(before, Tree(game));
    }

    [Fact]
    public void Undo_WhenThePatchDiedBeforeMovingTheOldVolumes_KeepsThem()
    {
        var game = PackedGame();
        var before = Tree(game);
        var copy = Path.Combine(_root, "copy");
        foreach (var file in before.Keys)
        {
            Write(copy, file, File.ReadAllBytes(Path.Combine(game, file)));
        }

        var undo = AmprZstd.Patch(EverythingAtOnce(game), null, CancellationToken.None).UndoDir;
        // undo.json đã ghi "chuyển từ volume 0", nhưng máy tắt trước khi tệp đầu tiên được chuyển đi: game còn y nguyên, kèm một tệp đang viết dở.
        Directory.Delete(game, true);
        Directory.Move(copy, game);
        Directory.Delete(Path.Combine(undo, "volumes"), true);
        File.Delete(Path.Combine(undo, "chunks.bin"));
        File.WriteAllBytes(Path.Combine(game, "ampr_zstd-000.pak.vhnew"), Noise(1000, 1));

        AmprZstd.Undo(undo);
        Assert.Equal(before, Tree(game));
    }

    [Fact]
    public void Undo_WithoutTheOldVolume_SaysSoBeforeTouchingTheGame()
    {
        var game = PackedGame();
        var undo = AmprZstd.Patch(EverythingAtOnce(game), null, CancellationToken.None).UndoDir;
        File.Delete(Path.Combine(undo, "ampr_zstd.index"));
        var patched = Tree(game);
        Assert.ThrowsAny<IOException>(() => AmprZstd.Undo(undo));
        Assert.Equal(patched, Tree(game));
    }

    [Fact]
    public void Plan_Stopped_ChangesNothing()
    {
        var game = PackedGame();
        var before = Tree(game);
        var info = AmprZstd.Read(game);
        var patch = Path.Combine(_root, "patch");
        Write(patch, Packed(info, "c.pak"), Noise(Solid, 31));
        Write(patch, Packed(info, "d.pak"), Noise(Solid, 32));
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => AmprZstd.PlanPatch(info, patch, 3, stop.Token, new Now(stop.Cancel)));
        Assert.Equal(before, Tree(game));
    }

    [Fact]
    public void Reindex_Stopped_ChangesNothing()
    {
        var game = PackedGame();
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), Noise(5000, 40));
        var before = Tree(game);
        Assert.ThrowsAny<OperationCanceledException>(() => AmprZstd.RepairEmuIndex(game, null, new CancellationToken(true)));
        Assert.Equal(before, Tree(game));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.bak"));

        var backup = AmprZstd.RepairEmuIndex(game);
        Assert.True(File.Exists(backup));
        Assert.Empty(AmprZstd.Read(game).EmuIssues);
    }

    /// <summary>Báo ngay trên luồng đang làm, không qua hàng đợi như Progress.</summary>
    private sealed class Now(Action act) : IProgress<AmprZstd.Progress>
    {
        public void Report(AmprZstd.Progress value) => act();
    }
}
