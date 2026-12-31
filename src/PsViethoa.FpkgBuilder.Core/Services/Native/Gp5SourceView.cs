using System.Xml.Linq;
using LibProsperoPkg.GP5;
using LibProsperoPkg.PFS;
using LibProsperoPkg.Util;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// Dự án .gp5 của người dùng bày ra như một thư mục game: mỗi tệp mà dự án liệt kê là một liên kết tới tệp nguồn (sce_sys: bản sao), ở đúng chỗ của nó trong gói. Từ đó mọi
/// bước sau (chuẩn hoá param.json, sửa UCP/SELF, ảnh DDS…) chạy như với một thư mục. Chunk và kịch bản PlayGo dự án khai báo được giữ nguyên.
/// </summary>
public sealed class Gp5SourceView
{
    private readonly XElement? _chunkInfo;

    private Gp5SourceView(string folder, XElement? chunkInfo)
    {
        Folder = folder;
        _chunkInfo = chunkInfo;
    }

    public string Folder { get; }

    /// <summary>Chunk, ngôn ngữ, kịch bản và chunk của từng tệp mà dự án tự khai báo; null = dự án không khai báo.</summary>
    public PlayGoStructure? PlayGo { get; private set; }

    /// <summary>Dự án không có keystone: đã tạo từ passcode như engine cũ vẫn làm.</summary>
    public bool KeystoneCreated { get; private set; }

    /// <summary>Loại dự án mà engine này đóng gói được.</summary>
    public static bool IsApplication(string projectPath) =>
        Gp5Project.ReadFrom(projectPath)?.Volume?.Type == Gp5VolumeType.prospero_app;

    public static Gp5SourceView Create(string projectPath, string folder, string passcode, CancellationToken cancellationToken)
    {
        var project = Gp5ProjectInfo.Load(projectPath);
        var document = XDocument.Load(projectPath);
        var info = document.Descendants("chunk_info").FirstOrDefault();
        var chunks = new Dictionary<ulong, int>();
        var view = new Gp5SourceView(folder, info?.Element("chunks")?.Elements("chunk").Any() == true && info.Element("scenarios")?.Elements("scenario").Any() == true ? info : null);
        foreach (var entry in project.EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.GetFullPath(Path.Combine(folder, entry.DestinationPath));
            if (!target.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException("GP5: " + entry.DestinationPath);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (entry.DestinationPath.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase))
            {
                // Metadata nhỏ và được nhiều bước đọc thẳng (có bước hỏi cỡ tệp, mà cỡ của liên kết là cỡ của chính liên kết): bản sao thật.
                File.Copy(entry.SourcePath, target);
            }
            else
            {
                File.CreateSymbolicLink(target, entry.SourcePath);
            }

            chunks[ProsperoPs5FlatPathTable.HashPath("/" + entry.DestinationPath)] = entry.Chunk;
        }

        // Thư mục rỗng: của các mục thư mục trong dự án, và phần tử empty_dir mà Publishing Tools (và chính công cụ này) ghi.
        foreach (var empty in project.EnumerateEmptyFolders().Concat(document.Descendants("empty_dir").Select(item => ((string?)item.Attribute("dst_path") ?? string.Empty).Replace('\\', '/').Trim('/'))))
        {
            Directory.CreateDirectory(Path.Combine(folder, empty));
        }

        view.PlayGo = view._chunkInfo == null ? null : PlayGoTable.Structure(view._chunkInfo, chunks);

        var keystone = Path.Combine(folder, SonySdkProject.KeystonePath);
        if (!File.Exists(keystone))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keystone)!);
            File.WriteAllBytes(keystone, Crypto.CreateKeystone(passcode, 3));
            view.KeystoneCreated = true;
        }

        return view;
    }

    /// <summary>Ghi lại nguyên văn chunk_info của người dùng (nhãn, kiểu, thứ tự chunk) vào dự án đã chuẩn hoá.</summary>
    public void ApplyPlayGo(string normalizedProject)
    {
        if (_chunkInfo == null)
        {
            return;
        }

        var project = XDocument.Load(normalizedProject);
        var volume = project.Descendants("volume").First();
        volume.Element("chunk_info")?.Remove();
        volume.Add(new XElement(_chunkInfo));
        project.Save(normalizedProject);
    }
}
