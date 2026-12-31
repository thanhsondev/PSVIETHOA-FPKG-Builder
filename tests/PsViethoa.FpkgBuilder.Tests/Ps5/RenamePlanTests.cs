using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Kiểm thử hàm thuần lập kế hoạch đổi tên theo mẫu (<see cref="RenamePlan"/>) và thực thi trên trình giả lập (kể cả hoán đổi &amp; vòng).</summary>
public sealed class RenamePlanTests
{
    [Fact]
    public void Build_SubstitutesAllTokensAndNumberFormatting()
    {
        var sources = new[]
        {
            new RenameSource("UP9000-PPSA26344_00-GAME-v01.512.000.pkg", IsFolder: false, Title: "Ghost of Yotei"),
            new RenameSource("CUSA12345_base_01.02.pkg", IsFolder: false, Title: "Bloodborne", TitleId: "CUSA12345", Version: "01.09"),
            new RenameSource("Game.v1.2", IsFolder: true, Title: "Folder Game", TitleId: "PPSA00001", Version: "1.20"),
        };

        var rule = new RenameRule(
            Pattern: "{n:000}_{title}_{id}_{version}_{name}{ext}",
            StartNumber: 5,
            Step: 2);

        var plan = RenamePlan.Build(sources, rule);

        Assert.False(plan.HasErrors);
        Assert.Equal(3, plan.ChangeCount);
        Assert.Equal("005_Ghost of Yotei_PPSA26344_01.512.000_UP9000-PPSA26344_00-GAME-v01.512.000.pkg", plan.Steps[0].NewName);
        Assert.Equal("007_Bloodborne_CUSA12345_01.09_CUSA12345_base_01.02.pkg", plan.Steps[1].NewName);
        // Thư mục giữ nguyên toàn bộ tên trong {name} và không có {ext}.
        Assert.Equal("009_Folder Game_PPSA00001_1.20_Game.v1.2", plan.Steps[2].NewName);
    }

    [Fact]
    public void Build_AppliesFindReplaceAndCase()
    {
        var sources = new[]
        {
            new RenameSource("My_Old_Save_01.BIN"),
            new RenameSource(".gitignore"),
        };

        var lower = RenamePlan.Build(sources, new RenameRule(Pattern: "{name}{ext}", Find: "old", Replace: "new", FindIgnoreCase: true, Case: RenameCase.Lower));
        Assert.Equal("my_new_save_01.bin", lower.Steps[0].NewName);
        Assert.Equal(".gitignore", lower.Steps[1].NewName);
        Assert.Equal(RenameProblem.Unchanged, lower.Steps[1].Problem);

        var upper = RenamePlan.Build([new RenameSource("hello.txt")], new RenameRule(Pattern: "{name}_{n}{ext}", Case: RenameCase.Upper));
        Assert.Equal("HELLO_1.TXT", upper.Steps[0].NewName);
        Assert.Equal(RenameProblem.None, upper.Steps[0].Problem);
    }

    [Fact]
    public void Build_DetectsAllProblemKinds()
    {
        var sources = new[]
        {
            new RenameSource("keep.txt"),           // Unchanged
            new RenameSource("dup1.txt"),           // Duplicate -> same.txt
            new RenameSource("dup2.txt"),           // Duplicate -> same.txt
            new RenameSource("clash.txt"),          // AlreadyExists -> taken.txt
            new RenameSource("bad.txt"),            // NotAllowed -> bad/name.txt
        };

        var plan1 = RenamePlan.Build(
            [sources[0]],
            new RenameRule(Pattern: "{name}{ext}"));
        Assert.Equal(RenameProblem.Unchanged, plan1.Steps[0].Problem);
        Assert.False(plan1.HasErrors);
        Assert.Equal(0, plan1.ChangeCount);

        var dupPlan = RenamePlan.Build(
            [sources[1], sources[2]],
            new RenameRule(Pattern: "same{ext}"));
        Assert.True(dupPlan.HasErrors);
        Assert.All(dupPlan.Steps, s => Assert.Equal(RenameProblem.Duplicate, s.Problem));

        var existsPlan = RenamePlan.Build(
            [sources[3]],
            new RenameRule(Pattern: "taken{ext}"),
            existingNames: ["clash.txt", "taken.txt"]);
        Assert.True(existsPlan.HasErrors);
        Assert.Equal(RenameProblem.AlreadyExists, existsPlan.Steps[0].Problem);

        var badPlan = RenamePlan.Build(
            [sources[4]],
            new RenameRule(Pattern: "sub/{name}{ext}"));
        Assert.True(badPlan.HasErrors);
        Assert.Equal(RenameProblem.NotAllowed, badPlan.Steps[0].Problem);

        var exFatBad = RenamePlan.Build(
            [new RenameSource("game.pkg")],
            new RenameRule(Pattern: "God:War{ext}", ExFat: true));
        Assert.Equal(RenameProblem.NotAllowed, exFatBad.Steps[0].Problem);
    }

    [Fact]
    public void Build_AllowsSwapsAndChains_BlocksChainedCollision()
    {
        // Hoán đổi A <-> B không báo lỗi AlreadyExists.
        var swap = RenamePlan.Build(
            [new RenameSource("a.txt", Title: "b"), new RenameSource("b.txt", Title: "a")],
            new RenameRule(Pattern: "{title}{ext}"),
            existingNames: ["a.txt", "b.txt", "c.txt"]);
        Assert.False(swap.HasErrors);
        Assert.Equal(2, swap.ChangeCount);

        // Chuỗi A -> B -> C (C chưa có): cả hai đều hợp lệ.
        var chainOk = RenamePlan.Build(
            [new RenameSource("a.txt", Title: "b"), new RenameSource("b.txt", Title: "c")],
            new RenameRule(Pattern: "{title}{ext}"),
            existingNames: ["a.txt", "b.txt"]);
        Assert.False(chainOk.HasErrors);
        Assert.Equal(2, chainOk.ChangeCount);

        // Chuỗi bị chặn A -> B -> C khi C đã tồn tại và không nằm trong kế hoạch: cả B và A đều báo AlreadyExists.
        var chainBlocked = RenamePlan.Build(
            [new RenameSource("a.txt", Title: "b"), new RenameSource("b.txt", Title: "c")],
            new RenameRule(Pattern: "{title}{ext}"),
            existingNames: ["a.txt", "b.txt", "c.txt"]);
        Assert.True(chainBlocked.HasErrors);
        Assert.All(chainBlocked.Steps, s => Assert.Equal(RenameProblem.AlreadyExists, s.Problem));

        // Đổi hoa/thường chính mình trên hệ tệp không phân biệt hoa thường là hợp lệ.
        var selfCase = RenamePlan.Build(
            [new RenameSource("readme.txt")],
            new RenameRule(Pattern: "{name}{ext}", Case: RenameCase.Upper, CaseInsensitive: true),
            existingNames: ["readme.txt"]);
        Assert.False(selfCase.HasErrors);
        Assert.Equal(RenameProblem.None, selfCase.Steps[0].Problem);
    }

    [Fact]
    public async Task ApplyRenamePlan_ExecutesSwapCycleChainAndSkipsUnchangedOnSimulator()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string dir = "/data/ren_test";
        await files.CreateFolderAsync(dir);

        var hostDir = sim.HostPath(dir);
        await File.WriteAllTextAsync(Path.Combine(hostDir, "a.txt"), "CONTENT_A");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "b.txt"), "CONTENT_B");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "x.txt"), "CONTENT_X");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "y.txt"), "CONTENT_Y");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "z.txt"), "CONTENT_Z");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "c1.txt"), "CONTENT_C1");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "c2.txt"), "CONTENT_C2");
        await File.WriteAllTextAsync(Path.Combine(hostDir, "same.txt"), "CONTENT_SAME");

        // Kết hợp trong cùng một kế hoạch: hoán đổi 2 phần tử (a<->b), vòng 3 phần tử (x->y->z->x), chuỗi (c1->c2->c3), và mục không đổi (same).
        var sources = new[]
        {
            new RenameSource("a.txt", Title: "b"),
            new RenameSource("b.txt", Title: "a"),
            new RenameSource("x.txt", Title: "y"),
            new RenameSource("y.txt", Title: "z"),
            new RenameSource("z.txt", Title: "x"),
            new RenameSource("c1.txt", Title: "c2"),
            new RenameSource("c2.txt", Title: "c3"),
            new RenameSource("same.txt", Title: "same"),
        };

        var plan = RenamePlan.Build(
            sources,
            new RenameRule(Pattern: "{title}{ext}"),
            existingNames: sources.Select(s => s.Name).ToList());
        Assert.False(plan.HasErrors);
        Assert.Equal(7, plan.ChangeCount);

        var result = await files.ApplyRenamePlanAsync(dir, plan);
        Assert.Empty(result.Failed);
        Assert.Equal(7, result.Files);
        Assert.Equal(1, result.Skipped);

        Assert.Equal("CONTENT_B", await File.ReadAllTextAsync(Path.Combine(hostDir, "a.txt")));
        Assert.Equal("CONTENT_A", await File.ReadAllTextAsync(Path.Combine(hostDir, "b.txt")));
        Assert.Equal("CONTENT_Z", await File.ReadAllTextAsync(Path.Combine(hostDir, "x.txt")));
        Assert.Equal("CONTENT_X", await File.ReadAllTextAsync(Path.Combine(hostDir, "y.txt")));
        Assert.Equal("CONTENT_Y", await File.ReadAllTextAsync(Path.Combine(hostDir, "z.txt")));
        Assert.False(File.Exists(Path.Combine(hostDir, "c1.txt")));
        Assert.Equal("CONTENT_C1", await File.ReadAllTextAsync(Path.Combine(hostDir, "c2.txt")));
        Assert.Equal("CONTENT_C2", await File.ReadAllTextAsync(Path.Combine(hostDir, "c3.txt")));
        Assert.Equal("CONTENT_SAME", await File.ReadAllTextAsync(Path.Combine(hostDir, "same.txt")));
        // Không để sót tệp tạm .psvh-ren-*.
        Assert.Empty(Directory.GetFiles(hostDir, ".psvh-ren-*"));
    }
}
