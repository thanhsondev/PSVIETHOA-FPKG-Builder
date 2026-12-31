using System.Buffers.Binary;
using LibProsperoPkg.GP5;
using LibProsperoPkg.PKG;
using LibProsperoPkg.PlayGo;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Nội dung gói PS5 dựng từ đúng dự án GP5 mà công cụ đưa cho SDK Sony.</summary>
/// <param name="ProjectPath">Dự án GP5 của SDK Sony (phần chunk PlayGo).</param>
/// <param name="TemplateProjectPath">Dự án thu nhỏ chỉ có sce_sys: LibProsperoPkg dựng phần CNT từ đó.</param>
/// <param name="Files">Tệp của ảnh trong, theo thứ tự ghi.</param>
/// <param name="Folders">Thư mục rỗng phải có mặt.</param>
/// <param name="ConvertedElfs">Tệp ELF trần đã đổi thành SELF ký giả.</param>
/// <param name="EncodedDds">Ảnh DDS phải mã hoá lại từ PNG (nguồn thiếu hoặc không khớp PNG).</param>
public sealed record NativePackageProject(
    string ProjectPath,
    string TemplateProjectPath,
    IReadOnlyList<InnerFile> Files,
    IReadOnlyList<string> Folders,
    IReadOnlyList<string> EncodedDds,
    IReadOnlyList<string> ConvertedElfs,
    byte[] ParamJson,
    byte[] ScenarioJson,
    bool HasSound)
{
    private const uint SelfMagic = 0xEEF51454;
    private const uint ElfMagic = 0x464C457F;
    private const ushort GpuMachine = 0xE0;

    /// <summary>
    /// Danh sách tệp như Publishing Tools ghi: hai tệp hệ thống nó tự thêm, sce_sys, rồi các tệp theo đúng thứ tự của dự án, gom theo chunk PlayGo. Những tệp
    /// thuộc CNT (param.json, ảnh, bảng PlayGo, UCP…) đi vào dự án thu nhỏ.
    /// </summary>
    public static NativePackageProject Create(SonySdkProjectResult source, string appFolder, string? sceSysOverlay, CancellationToken cancellationToken)
    {
        var project = Gp5Project.ReadFrom(source.ProjectPath);
        var assets = Path.GetDirectoryName(Path.GetDirectoryName(source.ParamJsonPath))!;
        var param = File.ReadAllBytes(source.ParamJsonPath);
        var files = new List<InnerFile>
        {
            new("sce_sys/about/right.sprx", null, ProsperoPlayGo.GetRightSprx() ?? throw new InvalidDataException("right.sprx"), 0, 0, true),
            new("sce_sys/pfs-version.dat", null, System.Text.Encoding.ASCII.GetBytes(ContentVersion(param)), 0, 0, false),
        };
        for (var index = 0; index < files.Count; index++)
        {
            files[index] = files[index] with { Length = files[index].Data!.LongLength };
        }

        var system = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var container = new List<Gp5File>();
        var converted = new List<string>();
        byte[]? scenario = null;
        foreach (var file in project.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = file.DestinationPath.Replace('\\', '/').Trim('/');
            if (path == "sce_sys/playgo-scenario.json")
            {
                scenario = File.ReadAllBytes(file.SourcePath!);
            }
            else if (IsContainerEntry(path))
            {
                container.Add(new Gp5File { DestinationPath = path, SourcePath = file.SourcePath });
            }
            else if (!system.Contains(path))
            {
                files.Add(AddFile(path, file.SourcePath!, file.Chunk, converted));
            }
        }

        var encoded = AddDds(container, assets, appFolder, sceSysOverlay, cancellationToken);
        return new NativePackageProject(
            source.ProjectPath,
            WriteTemplateProject(project, container, source.ProjectPath),
            files.OrderBy(file => file.Chunk).ThenBy(file => file.Path.StartsWith("sce_sys/", StringComparison.Ordinal) ? 0 : 1).ToList(),
            // Thư mục con của sce_sys vẫn có mặt trong ảnh trong dù mọi tệp của nó nằm ở CNT (trophy2, uds).
            source.KeptEmptyDirectories.Concat(container.Select(file => Path.GetDirectoryName(file.DestinationPath)!.Replace('\\', '/')).Where(folder => folder != "sce_sys")).Distinct(StringComparer.Ordinal).ToList(),
            encoded,
            converted,
            param,
            scenario ?? throw new InvalidDataException("GP5: no playgo-scenario.json."),
            container.Exists(file => file.DestinationPath.Equals("sce_sys/snd0.at9", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Dự án chỉ có các tệp của CNT, một chunk, một kịch bản. Kịch bản thật và mọi bảng PlayGo được thay vào sau.
    /// </summary>
    private static string WriteTemplateProject(Gp5Project project, List<Gp5File> container, string projectPath)
    {
        var folder = Path.Combine(Path.GetDirectoryName(projectPath)!, "container");
        Directory.CreateDirectory(folder);
        var scenario = Path.Combine(folder, "scenario.json");
        File.WriteAllBytes(scenario, ProsperoPlayGo.BuildScenarioJson(1));
        container.Add(new Gp5File { DestinationPath = "sce_sys/playgo-scenario.json", SourcePath = scenario });
        project.Files.Clear();
        project.Files.AddRange(container);
        project.Folders.Clear();
        project.Volume.ChunkInfo = null;
        var path = Path.Combine(folder, "container.gp5");
        Gp5Project.WriteTo(project, path);
        return path;
    }

    private static string ContentVersion(byte[] param) =>
        (string?)System.Text.Json.Nodes.JsonNode.Parse(param)?["contentVersion"] ?? "01.000.000";

    private static List<string> AddDds(List<Gp5File> container, string assets, string appFolder, string? overlay, CancellationToken cancellationToken)
    {
        var encoded = new List<string>();
        foreach (var (png, dds) in SceSysDds.Images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = "sce_sys/" + dds;
            var image = container.Find(file => file.DestinationPath.Equals("sce_sys/" + png, StringComparison.OrdinalIgnoreCase))?.SourcePath;
            if (image == null || container.Exists(file => file.DestinationPath.Equals(destination, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var existing = new[] { overlay == null ? null : Path.Combine(overlay, dds), Path.Combine(appFolder, "sce_sys", dds) }.FirstOrDefault(File.Exists);
            if (existing == null || !SceSysDds.Matches(image, existing))
            {
                existing = Path.Combine(assets, "sce_sys", dds);
                File.WriteAllBytes(existing, SceSysDds.Encode(image, cancellationToken));
                encoded.Add(dds);
            }

            container.Add(new Gp5File { DestinationPath = destination, SourcePath = existing });
        }

        return encoded;
    }

    /// <summary>Tệp sce_sys nằm trong CNT của gói thay vì ảnh trong.</summary>
    private static bool IsContainerEntry(string path)
    {
        if (!path.StartsWith("sce_sys/", StringComparison.Ordinal))
        {
            return false;
        }

        var name = path["sce_sys/".Length..];
        return name is "param.json" or "pfs-region-hints.json" || EntryNames.NameToId.ContainsKey(name);
    }

    /// <summary>
    /// Module chạy được, nhận theo nội dung (SELF của PS5) ở bất kỳ đường dẫn nào như Publishing Tools. Shader đã biên dịch cũng là tệp ELF (máy đích là
    /// GPU) và chỉ là dữ liệu; ELF trần của CPU được đổi thành SELF ký giả.
    /// </summary>
    internal static InnerFile AddFile(string path, string source, int chunk, List<string> converted)
    {
        Span<byte> header = stackalloc byte[20];
        using var handle = File.OpenHandle(source);
        var length = RandomAccess.Read(handle, header, 0);
        var magic = length < 4 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (magic != ElfMagic || (length == 20 && BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) == GpuMachine))
        {
            return new InnerFile(path, source, null, RandomAccess.GetLength(handle), chunk, magic == SelfMagic);
        }

        if (!SelfConverter.TryConvert(File.ReadAllBytes(source), out var self))
        {
            throw new InvalidDataException(Loc.F("Native.LooseElf", path));
        }

        converted.Add(path);
        return new InnerFile(path, null, self, self.Length, chunk, true);
    }
}
