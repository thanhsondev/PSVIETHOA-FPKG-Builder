using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Giữ cấu trúc PlayGo của gói gốc (chunk ngôn ngữ thoại) khi tạo GP5 cho SDK Sony. Bảng mẫu trong Fixtures/playgo-multi do chính
/// Publishing Tools 2.79 tạo từ một GP5 có 3 chunk (chunk 1 = ja-JP en-US, chunk 2 = fr-FR), 2 kịch bản và data0/1/2.bin gán vào
/// chunk 1/2/2 — nên phép thử vòng tròn bảng → GP5 → SDK → bảng kiểm được cả bộ đọc lẫn bộ ghi.
/// </summary>
public sealed class SonySdkPlayGoTests : IDisposable
{
    private const string Passcode = "00000000000000000000000000000000";
    private const string ContentId = "EP9999-PPSA99999_00-PSVIETHOATEST000";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-playgo-sdk-" + Guid.NewGuid().ToString("N"));

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "playgo-multi", name);

    private readonly ITestOutputHelper _output;

    public SonySdkPlayGoTests(ITestOutputHelper output)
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

    /// <summary>Thư mục game giống mẫu đã dựng bảng: data0..5.bin, eboot.bin, sce_sys với keystone, param.json và bảng PlayGo gốc.</summary>
    private string MakeSource(string name, bool withTables = true, bool twoScenarios = false)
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
            ["applicationDrmType"] = "standard",
            ["attribute"] = 0,
            ["attribute2"] = 0,
            ["attribute3"] = 0,
            ["localizedParameters"] = new Dictionary<string, object>
            {
                ["defaultLanguage"] = "en-US",
                ["en-US"] = new Dictionary<string, string> { ["titleName"] = "PlayGo test" },
            },
        }));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "keystone"), new byte[96]);
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), new byte[64 * 1024]);
        for (var i = 0; i < 6; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, $"data{i}.bin"), Enumerable.Range(0, 200_000).Select(x => (byte)(x * (i + 1))).ToArray());
        }

        if (withTables)
        {
            foreach (var table in new[] { "playgo-chunk.dat", "playgo-ficm.dat", "playgo-hash-table.dat" })
            {
                File.Copy(Fixture(table), Path.Combine(folder, "sce_sys", table));
            }
        }

        if (twoScenarios)
        {
            // Bản dump giữ playgo-scenario.json của gói gốc (cùng 2 kịch bản với bảng): script fix15 lấy số kịch bản từ tệp này.
            File.WriteAllText(Path.Combine(folder, "sce_sys", "playgo-scenario.json"),
                "{\"scenarioCount\":2,\"scenarioDefaultId\":0,\"scenarioDefaultLanguage\":\"en-US\",\"scenarios\":[{\"id\":0,\"type\":\"playmode\",\"en-US\":{\"title\":\"Story\"}},{\"id\":1,\"type\":\"playmode\",\"en-US\":{\"title\":\"Extra\"}}]}");
        }

        return folder;
    }

    [Fact]
    public void Parse_ReadsChunksLanguagesScenariosAndFileMap()
    {
        var structure = SonySdkPlayGo.Parse(File.ReadAllBytes(Fixture("playgo-chunk.dat")), File.ReadAllBytes(Fixture("playgo-ficm.dat")), File.ReadAllBytes(Fixture("playgo-hash-table.dat")));

        Assert.Equal(3, structure.ChunkCount);
        Assert.False(structure.IsTrivial);
        Assert.Equal(["ja-JP", "en-US", "fr-FR", "de-DE"], SonySdkPlayGo.Codes(structure.SupportedLanguageMask));
        Assert.Equal(1, structure.DefaultLanguageId);
        Assert.Equal(0, structure.DefaultScenarioId);
        Assert.Equal(["Chunk #0", "Voice JP EN", "Voice FR"], structure.Chunks.Select(chunk => chunk.Label));
        Assert.Equal(structure.SupportedLanguageMask, structure.Chunks[0].LanguageMask);
        Assert.Equal(["ja-JP", "en-US"], SonySdkPlayGo.Codes(structure.Chunks[1].LanguageMask));
        Assert.Equal(["fr-FR"], SonySdkPlayGo.Codes(structure.Chunks[2].LanguageMask));
        Assert.Equal(2, structure.Scenarios.Count);
        Assert.Equal(1, structure.Scenarios[0].InitialChunkCount);
        Assert.Equal([0, 2, 1], structure.Scenarios[0].ChunkOrder);
        Assert.Equal("Scenario #0", structure.Scenarios[0].Label);
        Assert.Equal(2, structure.Scenarios[1].InitialChunkCount);
        Assert.Equal([0, 1, 2], structure.Scenarios[1].ChunkOrder);
        Assert.Equal("Scenario #1", structure.Scenarios[1].Label);
        Assert.Equal(9, structure.FileChunks.Count);
        Assert.Equal(1, structure.ChunkOf("data0.bin"));
        Assert.Equal(2, structure.ChunkOf("data1.bin"));
        Assert.Equal(2, structure.ChunkOf("data2.bin"));
        Assert.Equal(0, structure.ChunkOf("data3.bin"));
        Assert.Equal(0, structure.ChunkOf("eboot.bin"));
        Assert.Null(structure.ChunkOf("sce_sys/param.json"));
        Assert.Null(structure.ChunkOf("missing.bin"));
    }

    [Fact]
    public void ChunkInfoXml_MatchesWhatPublishingToolsWrites()
    {
        var structure = SonySdkPlayGo.Parse(File.ReadAllBytes(Fixture("playgo-chunk.dat")), default, default);
        Assert.Equal(
            "    <chunk_info chunk_count=\"3\" scenario_count=\"2\">\n" +
            "      <chunks supported_languages=\"ja-JP en-US fr-FR de-DE\" default_language=\"en-US\">\n" +
            "        <chunk id=\"0\" label=\"Chunk #0\" />\n" +
            "        <chunk id=\"1\" languages=\"ja-JP en-US\" label=\"Voice JP EN\" />\n" +
            "        <chunk id=\"2\" languages=\"fr-FR\" label=\"Voice FR\" />\n" +
            "      </chunks>\n" +
            "      <scenarios default_id=\"0\">\n" +
            "        <scenario id=\"0\" type=\"playmode\" initial_chunk_count=\"3\" label=\"Scenario #0\">0 2 1</scenario>\n" +
            "        <scenario id=\"1\" type=\"playmode\" initial_chunk_count=\"3\" label=\"Scenario #1\">0 1 2</scenario>\n" +
            "      </scenarios>\n" +
            "    </chunk_info>\n",
            SonySdkPlayGo.ChunkInfoXml(structure));
        Assert.Empty(structure.FileChunks);
    }

    /// <summary>
    /// Gói retail cho mỗi kịch bản chỉ một phần chunk (phần còn lại tải sau). FPKG cài trọn nên mọi kịch bản phải chứa đủ mọi chunk như
    /// engine fpkg-gui ("Every scenario requires every chunk"), không thì game chạy tới đoạn cần chunk ngoài kịch bản đang chạy là lỗi.
    /// </summary>
    [Fact]
    public void ChunkInfoXml_GivesEveryScenarioEveryChunk()
    {
        var mask = SonySdkPlayGo.LanguageBit(1);
        var chunks = Enumerable.Range(0, 4).Select(id => new PlayGoChunk(id, mask, $"Chunk #{id}")).ToList();
        var structure = new PlayGoStructure(mask, 1, 0, chunks,
            [new PlayGoScenario(0, 1, [0, 2], "Story"), new PlayGoScenario(1, 2, [3, 0, 1, 2], "Online")],
            new Dictionary<ulong, int>());

        var xml = SonySdkPlayGo.ChunkInfoXml(structure);

        Assert.Contains("<scenario id=\"0\" type=\"playmode\" initial_chunk_count=\"4\" label=\"Story\">0 2 1 3</scenario>", xml);
        Assert.Contains("<scenario id=\"1\" type=\"playmode\" initial_chunk_count=\"4\" label=\"Online\">3 0 1 2</scenario>", xml);
    }

    [Fact]
    public void Parse_RejectsForeignData()
    {
        Assert.Throws<InvalidDataException>(() => SonySdkPlayGo.Parse(new byte[512], default, default));
        var truncated = File.ReadAllBytes(Fixture("playgo-chunk.dat"))[..300];
        Assert.Throws<InvalidDataException>(() => SonySdkPlayGo.Parse(truncated, default, default));
        Assert.Null(SonySdkPlayGo.TryRead(Path.Combine(_root, "nowhere"), out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public void Create_KeepsTheStructureAndAssignsFilesToTheirChunks()
    {
        var source = MakeSource("gp5");
        var structure = SonySdkPlayGo.TryRead(Path.Combine(source, "sce_sys"), out _)!;
        var plan = SonySdkSourcePlan.Pure with { PlayGo = structure };
        var result = SonySdkProject.Create(source, Path.Combine(_root, "gp5-out", "game.gp5"), Passcode, path => path, plan);

        var gp5 = File.ReadAllText(result.ProjectPath);
        Assert.Contains(SonySdkPlayGo.ChunkInfoXml(structure).Replace("\n", "\r\n"), gp5);
        Assert.Contains("dst_path=\"data0.bin\" src_path=\"" + SonySdkProject.EscapeAttribute(Path.Combine(SonySdkProject.RealPath(source), "data0.bin")) + "\" chunk=\"1\" />", gp5);
        Assert.Contains("dst_path=\"data1.bin\" src_path=\"" + SonySdkProject.EscapeAttribute(Path.Combine(SonySdkProject.RealPath(source), "data1.bin")) + "\" chunk=\"2\" />", gp5);
        Assert.Contains("dst_path=\"data3.bin\" src_path=\"" + SonySdkProject.EscapeAttribute(Path.Combine(SonySdkProject.RealPath(source), "data3.bin")) + "\" />", gp5);
        Assert.Equal(3, result.PlayGoMappedFiles);

        var scenario = JsonDocument.Parse(File.ReadAllText(result.ScenarioPath)).RootElement;
        Assert.Equal(2, scenario.GetProperty("scenarioCount").GetInt32());
        Assert.Equal("en-US", scenario.GetProperty("scenarioDefaultLanguage").GetString());
        Assert.Equal("Scenario #1", scenario.GetProperty("scenarios")[1].GetProperty("en-US").GetProperty("title").GetString());

        // Bảng PlayGo của nguồn vẫn bị loại khỏi gói như script gốc (SDK tạo lại từ chunk_info).
        Assert.Contains("sce_sys/playgo-chunk.dat (reserved/SDK-generated sce_sys artifact)", result.Excluded);
        Assert.DoesNotContain("playgo-chunk.dat\"", gp5);
        Assert.False(result.ScenarioFromSource);
    }

    /// <summary>
    /// Publishing Tools chép nguyên playgo-scenario.json vào gói: nguồn nhiều chunk có tệp khớp cấu trúc (cùng số kịch bản, kịch bản mặc
    /// định, id, kiểu playmode) thì dùng lại từng byte; không khớp thì tạo từ nhãn như trước.
    /// </summary>
    [Fact]
    public void Create_ReusesTheOriginalScenarioJsonOnlyWhenItMatchesTheStructure()
    {
        var source = MakeSource("scenario-original");
        var original = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(
            "{\r\n \"chunkDefaultLanguage\": \"en-US\",\r\n \"scenarioCount\": 2,\r\n \"scenarioDefaultId\": 0,\r\n \"scenarioDefaultLanguage\": \"en-US\",\r\n" +
            " \"scenarios\": [\r\n  {\"id\": 0, \"type\": \"playmode\", \"en-US\": {\"title\": \"Campaign\", \"description\": \"Story mode\"}},\r\n" +
            "  {\"id\": 1, \"type\": \"playmode\", \"en-US\": {\"title\": \"Online\", \"description\": \"Multiplayer\"}}\r\n ]\r\n}"))
            .ToArray();
        var scenarioFile = Path.Combine(source, "sce_sys", "playgo-scenario.json");
        File.WriteAllBytes(scenarioFile, original);
        var structure = SonySdkPlayGo.TryRead(Path.Combine(source, "sce_sys"), out _)!;
        var plan = SonySdkSourcePlan.Pure with { PlayGo = structure };

        var reused = SonySdkProject.Create(source, Path.Combine(_root, "scenario-reused", "game.gp5"), Passcode, path => path, plan);
        Assert.True(reused.ScenarioFromSource);
        Assert.Equal(original, File.ReadAllBytes(reused.ScenarioPath));
        Assert.Contains("sce_sys/playgo-scenario.json (reserved/SDK-generated sce_sys artifact)", reused.Excluded);

        foreach (var mismatch in new[]
        {
            "{\"scenarioCount\": 1, \"scenarioDefaultId\": 0, \"scenarios\": [{\"id\": 0, \"type\": \"playmode\"}]}",
            "{\"scenarioCount\": 2, \"scenarioDefaultId\": 1, \"scenarios\": [{\"id\": 0, \"type\": \"playmode\"}, {\"id\": 1, \"type\": \"playmode\"}]}",
            "{\"scenarioCount\": 2, \"scenarioDefaultId\": 0, \"scenarios\": [{\"id\": 1, \"type\": \"playmode\"}, {\"id\": 0, \"type\": \"playmode\"}]}",
            "not json",
        })
        {
            File.WriteAllText(scenarioFile, mismatch);
            var generated = SonySdkProject.Create(source, Path.Combine(_root, "scenario-generated-" + Guid.NewGuid().ToString("N"), "game.gp5"), Passcode, path => path, plan);
            Assert.False(generated.ScenarioFromSource);
            var scenario = JsonDocument.Parse(File.ReadAllText(generated.ScenarioPath)).RootElement;
            Assert.Equal(2, scenario.GetProperty("scenarioCount").GetInt32());
            Assert.Equal("Scenario #1", scenario.GetProperty("scenarios")[1].GetProperty("en-US").GetProperty("title").GetString());
        }

        // 1 chunk / 1 kịch bản: luôn như script gốc, không dùng tệp của nguồn.
        File.WriteAllBytes(scenarioFile, original);
        var trivial = SonySdkProject.Create(source, Path.Combine(_root, "scenario-trivial", "game.gp5"), Passcode, path => path, SonySdkSourcePlan.Pure);
        Assert.False(trivial.ScenarioFromSource);
        Assert.Equal(SonySdkProject.DefaultScenario("en-US").Replace("\n", "\r\n"), File.ReadAllText(trivial.ScenarioPath));
    }

    /// <summary>
    /// Bản dump đặt nhầm tên bảng PlayGo như Control (PPSA34547): playgo-ficm.dat chứa bảng hash FLT, playgo-hash-table.dat là một bản
    /// param.json, bảng ánh xạ thật đã mất — nên mọi tệp vào chunk 0.
    /// </summary>
    private string MakeMisnamedSource(string name)
    {
        var source = MakeSource(name);
        var sceSys = Path.Combine(source, "sce_sys");
        File.Copy(Fixture("playgo-hash-table.dat"), Path.Combine(sceSys, "playgo-ficm.dat"), overwrite: true);
        File.Copy(Path.Combine(sceSys, "param.json"), Path.Combine(sceSys, "playgo-hash-table.dat"), overwrite: true);
        return source;
    }

    [Fact]
    public void Parse_ExplainsWhyTheFileMapIsUnusable()
    {
        var misnamed = SonySdkPlayGo.TryRead(Path.Combine(MakeMisnamedSource("misnamed"), "sce_sys"), out var problem)!;
        Assert.Null(problem);
        Assert.Equal(3, misnamed.Chunks.Count);
        Assert.Empty(misnamed.FileChunks);
        Assert.Contains("playgo-ficm.dat holds the FLT hash table", misnamed.FileMapProblem);

        Assert.Null(SonySdkPlayGo.TryRead(Path.Combine(MakeSource("valid"), "sce_sys"), out _)!.FileMapProblem);
        var table = File.ReadAllBytes(Fixture("playgo-chunk.dat"));
        Assert.Equal("playgo-ficm.dat is missing", SonySdkPlayGo.Parse(table, default, default).FileMapProblem);
        Assert.Equal("playgo-hash-table.dat is not a valid PlayGo table", SonySdkPlayGo.Parse(table, File.ReadAllBytes(Fixture("playgo-ficm.dat")), new byte[64]).FileMapProblem);
    }

    /// <summary>Chunk không có tệp nào (ở đây chunk 1 và 2) nhận mỗi chunk một tệp giữ chỗ 1 MiB không nén; tắt tuỳ chọn thì GP5 như script.</summary>
    [Fact]
    public void Create_FillsChunksThatHaveNoFiles()
    {
        var source = MakeMisnamedSource("fill");
        var structure = SonySdkPlayGo.TryRead(Path.Combine(source, "sce_sys"), out _)!;
        var filled = SonySdkProject.Create(source, Path.Combine(_root, "fill-on", "game.gp5"), Passcode, path => path, SonySdkSourcePlan.Pure with { PlayGo = structure, FillEmptyChunks = true });
        var plain = SonySdkProject.Create(source, Path.Combine(_root, "fill-off", "game.gp5"), Passcode, path => path, SonySdkSourcePlan.Pure with { PlayGo = structure });

        Assert.Equal([1, 2], filled.FilledChunks);
        Assert.Equal(plain.FileCount + 2, filled.FileCount);
        var gp5 = File.ReadAllText(filled.ProjectPath);
        foreach (var chunk in new[] { 1, 2 })
        {
            var line = System.Text.RegularExpressions.Regex.Match(gp5, $"<file dst_path=\"playgo-chunks/00{chunk}\\.bin\" src_path=\"([^\"]+)\" chunk=\"{chunk}\" pfs_compression=\"disable\" />");
            Assert.True(line.Success, gp5);
            Assert.Equal(SonySdkPlayGo.LanguagePayloadSize, new FileInfo(line.Groups[1].Value).Length);
            Assert.All(File.ReadAllBytes(line.Groups[1].Value), value => Assert.Equal(0, value));
        }

        Assert.Contains("Filled 2 empty PlayGo chunk(s) with uncompressed 1 MiB placeholders: 1, 2", filled.Report);
        Assert.Empty(plain.FilledChunks);
        Assert.DoesNotContain("playgo-chunks", File.ReadAllText(plain.ProjectPath));
    }

    /// <summary>
    /// Chỉ chunk thật sự không có dữ liệu mới được lấp: chunk 1 còn data0.bin; chunk 2 chỉ còn tệp 0 byte (không tạo extent nào). Nguồn đã
    /// có playgo-chunks/002.bin (gói cũ của công cụ giải nén ra) thì tệp giữ chỗ đổi tên để GP5 không có hai tệp cùng đường dẫn.
    /// </summary>
    [Fact]
    public void Create_FillsOnlyChunksWithoutDataAndAvoidsSourceNames()
    {
        var source = MakeSource("fill-partial");
        File.Delete(Path.Combine(source, "data2.bin"));
        File.WriteAllBytes(Path.Combine(source, "data1.bin"), []);
        Directory.CreateDirectory(Path.Combine(source, "playgo-chunks"));
        File.WriteAllBytes(Path.Combine(source, "playgo-chunks", "002.bin"), new byte[16]);
        var structure = SonySdkPlayGo.TryRead(Path.Combine(source, "sce_sys"), out _)!;

        var result = SonySdkProject.Create(source, Path.Combine(_root, "fill-partial-out", "game.gp5"), Passcode, path => path, SonySdkSourcePlan.Pure with { PlayGo = structure, FillEmptyChunks = true });

        Assert.Equal([2], result.FilledChunks);
        var gp5 = File.ReadAllText(result.ProjectPath);
        Assert.Contains("dst_path=\"playgo-chunks/002-2.bin\"", gp5);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(gp5, "dst_path=\"playgo-chunks/002\\.bin\""));
    }

    /// <summary>Bố cục script: game ở chunk 0, ngôn ngữ ở chunk 1..2, các chunk còn lại (3..9) nhận tệp giữ chỗ.</summary>
    [Fact]
    public void Create_FillsTheSpareChunksOfTheScriptLayout()
    {
        var source = MakeSource("fill-script", withTables: false);
        File.WriteAllText(Path.Combine(source, "sce_sys", "playgo-scenario.json"),
            "{\"scenarioCount\":1,\"scenarioDefaultId\":0,\"scenarioDefaultLanguage\":\"en-US\",\"chunkSupportedLanguages\":[\"en-US\",\"vi-VN\"],\"scenarios\":[{\"id\":0,\"type\":\"playmode\",\"en-US\":{\"title\":\"Story\"}}]}");
        var structure = SonySdkPlayGo.ScriptFallback(Path.Combine(source, "sce_sys"), "en-US", out _, chunkCount: 10);

        var result = SonySdkProject.Create(source, Path.Combine(_root, "fill-script-out", "game.gp5"), Passcode, path => path, SonySdkSourcePlan.Pure with { PlayGo = structure, FillEmptyChunks = true });

        Assert.Equal(Enumerable.Range(3, 7), result.FilledChunks);
        Assert.Equal(2, result.PlayGoLanguagePayloads);
        var gp5 = File.ReadAllText(result.ProjectPath);
        Assert.Contains("dst_path=\"playgo-chunks/009.bin\"", gp5);
        // Tệp giữ chỗ chunk đứng ngay sau tệp giữ chỗ ngôn ngữ, trước tệp game (thứ tự tệp quyết định bố cục gói).
        Assert.True(gp5.IndexOf("playgo-languages/02-vi-VN.bin", StringComparison.Ordinal) < gp5.IndexOf("playgo-chunks/003.bin", StringComparison.Ordinal));
        Assert.True(gp5.IndexOf("playgo-chunks/009.bin", StringComparison.Ordinal) < gp5.IndexOf("dst_path=\"data0.bin\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// Control (PPSA34547) qua Publishing Tools: không lấp thì chunk 1 và 2 của gói có 0 byte (PS5 coi là chưa cài — game đứng ở "Đang cài
    /// đặt trò chơi 0GB/0"); mặc định thì mọi chunk có dữ liệu và tệp giữ chỗ nằm đúng chunk của nó.
    /// </summary>
    [Fact]
    public async Task Build_FillsEmptyChunksSoEveryChunkHasData()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeMisnamedSource("control");
        async Task<(IReadOnlyList<ulong> Sizes, PlayGoStructure Rebuilt, List<LogEntry> Log)> BuildAsync(string name, bool fill)
        {
            var log = new List<LogEntry>();
            var outcome = await new BuildEngine().BuildAsync(new BuildRequest
            {
                SourcePath = source,
                OutputFolder = Path.Combine(_root, name + "-out"),
                TemporaryFolder = Path.Combine(_root, name + "-tmp"),
                ContentId = ContentId,
                PreventSleep = false,
                SdkFillEmptyChunks = fill,
            }, log.Add, null, CancellationToken.None);
            var cnt = Path.Combine(_root, name + "-cnt");
            PackageReader.ExportCntEntries(outcome.OutputPath, cnt, Passcode, CancellationToken.None);
            var table = File.ReadAllBytes(Path.Combine(cnt, "playgo-chunk.dat"));
            var rebuilt = SonySdkPlayGo.Parse(table, File.ReadAllBytes(Path.Combine(cnt, "playgo-ficm.dat")), File.ReadAllBytes(Path.Combine(cnt, "playgo-hash-table.dat")));
            return (SonySdkPlayGo.ChunkDataSizes(table), rebuilt, log);
        }

        // Script fix15 dừng hẳn với bảng này ("unrecognized header"); công cụ dùng bố cục dự phòng của script: 3 chunk theo header, ngôn ngữ
        // duy nhất (en-US) vào chunk 1 — không lấp thì chunk 2 vẫn rỗng.
        var (emptySizes, _, emptyLog) = await BuildAsync("control-off", fill: false);
        Assert.Equal(3, emptySizes.Count);
        Assert.True(emptySizes[0] > 0);
        Assert.True(emptySizes[1] > 0);
        Assert.Equal(0UL, emptySizes[2]);
        Assert.Contains(emptyLog, e => e.Level == LogLevel.Warning && e.Message.Contains("unrecognized header", StringComparison.Ordinal));

        var (sizes, rebuilt, log) = await BuildAsync("control-on", fill: true);
        Assert.All(sizes, size => Assert.True(size > 0));
        Assert.Equal(1, rebuilt.ChunkOf("playgo-languages/01-en-US.bin"));
        Assert.Equal(2, rebuilt.ChunkOf("playgo-chunks/002.bin"));
        Assert.Equal(0, rebuilt.ChunkOf("data0.bin"));
        Assert.Contains(log, e => e.Message.Contains("playgo-chunks/", StringComparison.Ordinal) && e.Message.Contains("(2)", StringComparison.Ordinal));
    }

    /// <summary>Gói tạo qua Publishing Tools từ nguồn có bảng gốc phải có đúng 3 chunk, 2 kịch bản và ánh xạ tệp như gói gốc.</summary>
    [Fact]
    public async Task Build_ReproducesTheOriginalChunksInTheNewPackage()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeSource("build", twoScenarios: true);
        var log = new List<LogEntry>();
        var request = new BuildRequest
        {
            SourcePath = source,
            OutputFolder = Path.Combine(_root, "out"),
            TemporaryFolder = Path.Combine(_root, "tmp"),
            ContentId = ContentId,
            PreventSleep = false,
        };

        var outcome = await new BuildEngine().BuildAsync(request, log.Add, null, CancellationToken.None);

        Assert.True(outcome.Verification.Contents!.IsValid);
        Assert.Contains(outcome.Verification.Contents.Checks, check => check.Contains("3 chunks, 2 scenarios", StringComparison.Ordinal));
        Assert.Contains(log, e => e.Message.Contains("3 chunk", StringComparison.Ordinal));

        var cnt = Path.Combine(_root, "cnt");
        PackageReader.ExportCntEntries(outcome.OutputPath, cnt, Passcode, CancellationToken.None);
        var rebuilt = SonySdkPlayGo.Parse(
            File.ReadAllBytes(Path.Combine(cnt, "playgo-chunk.dat")),
            File.ReadAllBytes(Path.Combine(cnt, "playgo-ficm.dat")),
            File.ReadAllBytes(Path.Combine(cnt, "playgo-hash-table.dat")));
        Assert.Equal(["Chunk #0", "Voice JP EN", "Voice FR"], rebuilt.Chunks.Select(chunk => chunk.Label));
        Assert.Equal(["ja-JP", "en-US"], SonySdkPlayGo.Codes(rebuilt.Chunks[1].LanguageMask));
        // Mặc định: mọi kịch bản gồm mọi chunk (bảng retail ghi "0 2 1").
        Assert.Equal([0, 1, 2], rebuilt.Scenarios[0].ChunkOrder);
        Assert.Equal(1, rebuilt.ChunkOf("data0.bin"));
        Assert.Equal(2, rebuilt.ChunkOf("data1.bin"));
        Assert.Equal(2, rebuilt.ChunkOf("data2.bin"));
        Assert.Equal(0, rebuilt.ChunkOf("data5.bin"));
    }

    /// <summary>
    /// Bảng nguồn cho kịch bản 0 chỉ chunk 0 và 2 (như gói retail tải chunk 1 sau). Mặc định gói tạo ra cho mọi kịch bản đủ 3 chunk, đều
    /// initial — chunk 1 không bị coi là chưa cài khi game chạy tới phần dùng nó. Bật kịch bản retail (fix15): Publishing Tools nhận GP5
    /// có kịch bản "0 2" và gói giữ đúng thứ tự / số initial của retail.
    /// </summary>
    [Fact]
    public async Task Build_GivesEveryScenarioEveryChunk()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeSource("subset", twoScenarios: true);
        var table = File.ReadAllBytes(Path.Combine(source, "sce_sys", "playgo-chunk.dat"));
        var scenarios = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(224));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(scenarios + 22), 2);
        File.WriteAllBytes(Path.Combine(source, "sce_sys", "playgo-chunk.dat"), table);
        var parsed = SonySdkPlayGo.Parse(table, default, default);
        Assert.Equal([0, 2], parsed.Scenarios[0].ChunkOrder);

        async Task<PlayGoStructure> BuildAsync(string name, bool retail)
        {
            var outcome = await new BuildEngine().BuildAsync(new BuildRequest
            {
                SourcePath = source,
                OutputFolder = Path.Combine(_root, name + "-out"),
                TemporaryFolder = Path.Combine(_root, name + "-tmp"),
                ContentId = ContentId,
                PreventSleep = false,
                SdkRetailPlayGoScenarios = retail,
            }, _ => { }, null, CancellationToken.None);

            var cnt = Path.Combine(_root, name + "-cnt");
            PackageReader.ExportCntEntries(outcome.OutputPath, cnt, Passcode, CancellationToken.None);
            return SonySdkPlayGo.Parse(File.ReadAllBytes(Path.Combine(cnt, "playgo-chunk.dat")), default, default);
        }

        var rebuilt = await BuildAsync("subset", retail: false);
        Assert.Equal([0, 1, 2], rebuilt.Scenarios[0].ChunkOrder);
        Assert.Equal([0, 1, 2], rebuilt.Scenarios[1].ChunkOrder);
        Assert.All(rebuilt.Scenarios, scenario => Assert.Equal(3, scenario.InitialChunkCount));

        var retail = await BuildAsync("subset-retail", retail: true);
        Assert.Equal([0, 2], retail.Scenarios[0].ChunkOrder);
        Assert.Equal(1, retail.Scenarios[0].InitialChunkCount);
        Assert.Equal([0, 1, 2], retail.Scenarios[1].ChunkOrder);
        Assert.Equal(2, retail.Scenarios[1].InitialChunkCount);
    }

    [Fact]
    public async Task Build_WithoutTablesStillUsesOneChunk()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeSource("single", withTables: false);
        var log = new List<LogEntry>();
        var request = new BuildRequest
        {
            // Không PlayGo dự phòng: hành vi thuần của bộ công cụ gốc (1 chunk / 1 kịch bản).
            SdkPlayGoFallback = false,
            SourcePath = source,
            OutputFolder = Path.Combine(_root, "out-single"),
            TemporaryFolder = Path.Combine(_root, "tmp-single"),
            ContentId = ContentId,
            PreventSleep = false,
        };

        var outcome = await new BuildEngine().BuildAsync(request, log.Add, null, CancellationToken.None);
        Assert.Contains(outcome.Verification.Contents!.Checks, check => check.Contains("1 chunks, 1 scenarios", StringComparison.Ordinal));
        Assert.DoesNotContain(log, e => e.Message.Contains("3 chunk", StringComparison.Ordinal));
    }

    /// <summary>Bố cục script fix6: mỗi ngôn ngữ một chunk + tệp giữ chỗ, các chunk còn lại "mọi ngôn ngữ", kịch bản "0-N", scenario hỏng → mặc định + cảnh báo.</summary>
    [Fact]
    public void ScriptFallback_GivesEveryLanguageItsOwnChunk()
    {
        var sceSys = Path.Combine(_root, "script-fallback", "sce_sys");
        Directory.CreateDirectory(sceSys);
        File.WriteAllText(Path.Combine(sceSys, "playgo-scenario.json"),
            "{\"scenarioCount\":1,\"scenarioDefaultId\":0,\"scenarioDefaultLanguage\":\"EN-us\",\"chunkSupportedLanguages\":[\"en-US\",\"vi-VN\"],\"scenarios\":[{\"id\":0,\"type\":\"playmode\",\"en-US\":{\"title\":\"Story\"}}]}");
        var structure = SonySdkPlayGo.ScriptFallback(sceSys, "ja-JP", out var warning, chunkCount: 4);
        Assert.Null(warning);
        Assert.True(structure.ScriptLayout);
        Assert.Equal(["playgo-languages/01-en-US.bin", "playgo-languages/02-vi-VN.bin"], structure.LanguagePayloads.Select(payload => payload.Destination));
        Assert.Equal(
            "    <chunk_info chunk_count=\"4\" scenario_count=\"1\">\n" +
            "      <chunks supported_languages=\"en-US vi-VN\" default_language=\"en-US\">\n" +
            "        <chunk id=\"0\" label=\"Chunk #0\" layer_no=\"0\" languages=\"en-US vi-VN\" />\n" +
            "        <chunk id=\"1\" label=\"Chunk #1\" layer_no=\"0\" languages=\"en-US\" />\n" +
            "        <chunk id=\"2\" label=\"Chunk #2\" layer_no=\"0\" languages=\"vi-VN\" />\n" +
            "        <chunk id=\"3\" label=\"Chunk #3\" layer_no=\"0\" languages=\"en-US vi-VN\" />\n" +
            "      </chunks>\n" +
            "      <scenarios default_id=\"0\">\n" +
            "        <scenario id=\"0\" type=\"playmode\" initial_chunk_count=\"4\" label=\"Story\">0-3</scenario>\n" +
            "      </scenarios>\n" +
            "    </chunk_info>\n",
            SonySdkPlayGo.ChunkInfoXml(structure));

        // Không có tệp: kịch bản mặc định với ngôn ngữ của param.json. Tệp hỏng: mặc định + cảnh báo (script gốc dừng).
        File.Delete(Path.Combine(sceSys, "playgo-scenario.json"));
        var plain = SonySdkPlayGo.ScriptFallback(sceSys, "ja-JP", out warning);
        Assert.Null(warning);
        Assert.Equal(100, plain.Chunks.Count);
        Assert.Equal("ja-JP", Assert.Single(plain.LanguagePayloads).Language);
        File.WriteAllText(Path.Combine(sceSys, "playgo-scenario.json"), "{\"scenarioCount\":9}");
        var broken = SonySdkPlayGo.ScriptFallback(sceSys, "ja-JP", out warning);
        Assert.NotNull(warning);
        Assert.Single(broken.Scenarios);
    }

    [Fact]
    public void Fallback_WritesChunksAndScenariosWithoutLanguages()
    {
        var fallback = SonySdkPlayGo.Fallback(3, 2);
        Assert.False(fallback.IsTrivial);
        Assert.Equal(
            "    <chunk_info chunk_count=\"3\" scenario_count=\"2\">\n" +
            "      <chunks>\n" +
            "        <chunk id=\"0\" label=\"Chunk #0\" />\n" +
            "        <chunk id=\"1\" label=\"Chunk #1\" />\n" +
            "        <chunk id=\"2\" label=\"Chunk #2\" />\n" +
            "      </chunks>\n" +
            "      <scenarios default_id=\"0\">\n" +
            "        <scenario id=\"0\" type=\"playmode\" initial_chunk_count=\"3\" label=\"Scenario #0\">0 1 2</scenario>\n" +
            "        <scenario id=\"1\" type=\"playmode\" initial_chunk_count=\"3\" label=\"Scenario #1\">0 1 2</scenario>\n" +
            "      </scenarios>\n" +
            "    </chunk_info>\n",
            SonySdkPlayGo.ChunkInfoXml(fallback));
        Assert.True(SonySdkPlayGo.Fallback(1, 1).IsTrivial);
        Assert.Equal(255, SonySdkPlayGo.Fallback(1000, 1).Chunks.Count);
        Assert.Equal(64, SonySdkPlayGo.Fallback(1, 99).Scenarios.Count);

        var sceSys = Path.Combine(_root, "scenario-count", "sce_sys");
        Directory.CreateDirectory(sceSys);
        Assert.Null(SonySdkPlayGo.SourceScenarioCount(sceSys));
        File.WriteAllText(Path.Combine(sceSys, "playgo-scenario.json"), "{\"scenarioCount\": 2, \"scenarios\": [{\"type\": \"playmode\", \"id\": 0}, {\"type\": \"playmode\", \"id\": 1}], \"scenarioDefaultId\": 0}");
        Assert.Equal(2, SonySdkPlayGo.SourceScenarioCount(sceSys));
        File.WriteAllText(Path.Combine(sceSys, "playgo-scenario.json"), "{\"scenarioCount\": 2, \"scenarios\": [{\"id\": 0}]}");
        Assert.Null(SonySdkPlayGo.SourceScenarioCount(sceSys));
    }

    /// <summary>
    /// Nguồn đã mất playgo-chunk.dat nhưng còn playgo-scenario.json 2 kịch bản (kiểu bản dump The Last of Us Part I): tuỳ chọn PlayGo dự
    /// phòng cho gói 100 chunk / 2 kịch bản và giữ nguyên tệp scenario gốc; không bật thì vẫn 1 chunk / 1 kịch bản như script gốc.
    /// </summary>
    [Fact]
    public async Task Build_FallbackCreatesChunksAndKeepsTheSourceScenarios()
    {
        if (SonyTool.StandardMissing(_output))
        {
            return;
        }

        var source = MakeSource("fallback", withTables: false);
        var scenarioJson = System.Text.Encoding.UTF8.GetBytes(
            "{\n    \"scenarioCount\": 2, \n    \"scenarios\": [\n        {\"en-US\": {\"title\": \"Main\", \"description\": \"Story\"}, \"type\": \"playmode\", \"id\": 0}, \n" +
            "        {\"en-US\": {\"title\": \"Extra\", \"description\": \"Side chapter\"}, \"type\": \"playmode\", \"id\": 1}\n    ], \n" +
            "    \"chunkSupportedLanguages\": [\"en-US\", \"fr-FR\"], \n    \"scenarioDefaultLanguage\": \"en-US\", \n    \"chunkDefaultLanguage\": \"en-US\", \n    \"scenarioDefaultId\": 0\n}");
        File.WriteAllBytes(Path.Combine(source, "sce_sys", "playgo-scenario.json"), scenarioJson);
        var log = new List<LogEntry>();
        var request = new BuildRequest
        {
            SourcePath = source,
            OutputFolder = Path.Combine(_root, "out-fallback"),
            TemporaryFolder = Path.Combine(_root, "tmp-fallback"),
            ContentId = ContentId,
            PreventSleep = false,
            SdkPlayGoFallback = true,
        };

        var outcome = await new BuildEngine().BuildAsync(request, log.Add, null, CancellationToken.None);

        Assert.Contains(outcome.Verification.Contents!.Checks, check => check.Contains("100 chunks, 2 scenarios", StringComparison.Ordinal));
        Assert.Contains(log, e => e.Message.Contains("100", StringComparison.Ordinal) && e.Message.Contains("en-US fr-FR", StringComparison.Ordinal));
        var cnt = Path.Combine(_root, "cnt-fallback");
        PackageReader.ExportCntEntries(outcome.OutputPath, cnt, Passcode, CancellationToken.None);
        // Bố cục script fix6: scenario JSON được ghi lại (json.dumps) với đúng nội dung nguồn; mỗi ngôn ngữ một chunk riêng có tệp giữ chỗ.
        var packaged = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(Path.Combine(cnt, "playgo-scenario.json")))!;
        Assert.Equal(2, packaged["scenarioCount"]!.GetValue<int>());
        Assert.Equal(["en-US", "fr-FR"], packaged["chunkSupportedLanguages"]!.AsArray().Select(item => item!.GetValue<string>()));
        var rebuilt = SonySdkPlayGo.Parse(File.ReadAllBytes(Path.Combine(cnt, "playgo-chunk.dat")), default, default);
        Assert.Equal(100, rebuilt.Chunks.Count);
        Assert.Equal(SonySdkPlayGo.LanguageBit(1), rebuilt.Chunks[1].LanguageMask);
        Assert.Equal(SonySdkPlayGo.LanguageBit(2), rebuilt.Chunks[2].LanguageMask);
        Assert.Equal(SonySdkPlayGo.LanguageBit(1) | SonySdkPlayGo.LanguageBit(2), rebuilt.Chunks[3].LanguageMask);
        Assert.All(rebuilt.Scenarios, scenario => Assert.Equal(100, scenario.InitialChunkCount));
        // Chunk 3..99 của bố cục script không có tệp nào: mỗi chunk nhận một tệp giữ chỗ nên không chunk nào rỗng (PS5 coi chunk rỗng là chưa cài).
        Assert.All(SonySdkPlayGo.ChunkDataSizes(File.ReadAllBytes(Path.Combine(cnt, "playgo-chunk.dat"))), size => Assert.True(size > 0));
        Assert.Contains(log, e => e.Message.Contains("97", StringComparison.Ordinal) && e.Message.Contains("playgo-chunks/", StringComparison.Ordinal));
        var listing = PackageInspector.Inspect(outcome.OutputPath, Passcode, CancellationToken.None);
        Assert.NotNull(listing);
    }

    /// <summary>
    /// Cấu trúc kiểu game first-party có gói thoại từng ngôn ngữ (dạng Ghost of Yōtei, nhãn tổng hợp): 35 chunk, nhiều chunk cùng
    /// một mask (es-ES+es-419 hai lần, en-US năm lần), chunk "mọi ngôn ngữ" xen giữa, 1 kịch bản với initial_chunk_count = 32.
    /// Publishing Tools 2.79 phải nhận GP5 này và tạo lại đúng từng chunk, mask, nhãn, kịch bản và ánh xạ tệp.
    /// </summary>
    [Fact]
    public async Task Sdk_RebuildsManyLanguageChunksWithDuplicateMasks()
    {
        if (SonyTool.Missing(_output) || SonySdkToolchain.Resolve(out _) is not { } runtime)
        {
            return;
        }

        string[] all = ["ja-JP", "en-US", "fr-FR", "es-ES", "de-DE", "it-IT", "nl-NL", "pt-PT", "ru-RU", "ko-KR", "zh-Hant", "zh-Hans", "fi-FI", "sv-SE", "da-DK", "no-NO", "pl-PL", "pt-BR", "en-GB", "tr-TR", "es-419", "ar-AE", "fr-CA", "cs-CZ", "hu-HU", "el-GR", "th-TH"];
        ulong Mask(params string[] codes) => codes.Aggregate(0UL, (mask, code) => mask | SonySdkPlayGo.LanguageBit(SonySdkPlayGo.LanguageCodes.ToList().IndexOf(code)));
        var supported = Mask(all);
        ulong[] masks =
        [
            supported, supported, supported, Mask("fr-FR", "fr-CA"), Mask("es-ES", "es-419"), Mask("de-DE"), Mask("it-IT"), Mask("nl-NL"), Mask("pt-PT", "pt-BR"),
            Mask("ru-RU"), Mask("ko-KR"), Mask("zh-Hant"), Mask("zh-Hans"), Mask("fi-FI"), Mask("sv-SE"), Mask("da-DK"), Mask("no-NO"), Mask("pl-PL"),
            Mask("pt-PT", "pt-BR"), Mask("en-US", "en-GB"), Mask("tr-TR"), Mask("es-ES", "es-419"), Mask("ar-AE"), Mask("en-US"), Mask("cs-CZ"), Mask("hu-HU"),
            Mask("el-GR"), Mask("en-US"), Mask("th-TH"), Mask("en-US"), Mask("en-US"), Mask("en-US"), supported, supported, supported,
        ];
        var chunks = masks.Select((mask, id) => new PlayGoChunk(id, mask, id == 0 ? "pgc_base" : $"pgc_part_{id:00}")).ToList();
        var scenario = new PlayGoScenario(0, 32, Enumerable.Range(0, masks.Length).ToList(), "scenario0");

        var source = MakeSource("many-chunks", withTables: false);
        var files = new Dictionary<ulong, int>();
        var expected = new Dictionary<string, int>();
        foreach (var chunk in new[] { 1, 2, 3, 4, 21, 23, 27, 31, 32, 34 })
        {
            var relative = $"voice/part_{chunk:00}.bin";
            Directory.CreateDirectory(Path.Combine(source, "voice"));
            File.WriteAllBytes(Path.Combine(source, "voice", $"part_{chunk:00}.bin"), Enumerable.Range(0, 5000 + chunk).Select(x => (byte)(x * chunk)).ToArray());
            files[LibProsperoPkg.PFS.ProsperoPs5FlatPathTable.HashPath("/" + relative)] = chunk;
            expected[relative] = chunk;
        }

        var structure = new PlayGoStructure(supported, 1, 0, chunks, [scenario], files);
        var project = SonySdkProject.Create(source, Path.Combine(_root, "many-out", "game.gp5"), Passcode, runtime.ToolPath, SonySdkSourcePlan.Pure with { PlayGo = structure });
        Assert.Equal(expected.Count, project.PlayGoMappedFiles);

        var raw = Path.Combine(_root, "many-out", "game.sdk-plaintext.pkg");
        var image = await SonySdkRunner.CreateImageAsync(runtime, runtime.ToolPath, project.ProjectPath, raw, null, _ => { }, _ => { }, CancellationToken.None);
        Assert.True(image.Succeeded, SonySdkRunner.Describe(image));

        var cnt = Path.Combine(_root, "many-cnt");
        PackageReader.ExportCntEntries(raw, cnt, Passcode, CancellationToken.None);
        var rebuilt = SonySdkPlayGo.Parse(
            File.ReadAllBytes(Path.Combine(cnt, "playgo-chunk.dat")),
            File.ReadAllBytes(Path.Combine(cnt, "playgo-ficm.dat")),
            File.ReadAllBytes(Path.Combine(cnt, "playgo-hash-table.dat")));
        Assert.Equal(supported, rebuilt.SupportedLanguageMask);
        Assert.Equal(1, rebuilt.DefaultLanguageId);
        Assert.Equal(masks, rebuilt.Chunks.Select(chunk => chunk.LanguageMask));
        Assert.Equal(chunks.Select(chunk => chunk.Label), rebuilt.Chunks.Select(chunk => chunk.Label));
        var rebuiltScenario = Assert.Single(rebuilt.Scenarios);
        // Mọi chunk initial (35) thay vì 32 của gói gốc — tránh hộp CE-108111-2 khi game hỏi chunk "tải sau".
        Assert.Equal(35, rebuiltScenario.InitialChunkCount);
        Assert.Equal(scenario.ChunkOrder, rebuiltScenario.ChunkOrder);
        Assert.Equal("scenario0", rebuiltScenario.Label);
        foreach (var (relative, chunk) in expected)
        {
            Assert.Equal(chunk, rebuilt.ChunkOf(relative));
        }

        Assert.Equal(0, rebuilt.ChunkOf("eboot.bin"));
    }
}
