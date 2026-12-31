using ImageMagick;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Ảnh DDS còn thiếu của sce_sys cho engine cũ: engine tự mã hoá chúng bằng một nhân (nửa phút cho một icon, hàng chục phút cho ảnh 4K), bộ mã hoá của
/// công cụ làm việc đó trong một giây và giống ảnh gốc hơn. Chỉ trên macOS và Linux; Windows giữ nguyên cách làm cũ.
/// </summary>
internal sealed class PictureFiles : IDisposable
{
    private readonly string? _folder;

    private PictureFiles(string? folder, IReadOnlyList<string> encoded) => (_folder, Encoded) = (folder, encoded);

    /// <summary>Tên các ảnh đã mã hoá (icon0.dds…).</summary>
    public IReadOnlyList<string> Encoded { get; }

    /// <summary>Mã hoá những ảnh thiếu và thêm chúng vào <paramref name="add"/> (đường dẫn trong gói → tệp). Dispose xoá các tệp tạm.</summary>
    /// <param name="project">Dự án .gp5: chỉ làm cho ảnh PNG mà nó liệt kê; null = nguồn là thư mục.</param>
    public static PictureFiles Create(BuildRequest request, string appFolder, Gp5ProjectInfo? project, MetadataOverlay? metadata, Dictionary<string, string> add, Action<LogEntry> log)
    {
        // Dự án kiểu rootdir: engine chỉ thấy tệp sce_sys lọt qua mặt nạ của dự án, thêm ảnh vào danh sách cũng không có tác dụng.
        if (OperatingSystem.IsWindows() || !FastNative.IsAvailable || project is { IsFlat: false })
        {
            return new PictureFiles(null, []);
        }

        var listed = project?.EnumerateFiles().Select(entry => entry.DestinationPath).Where(path => path.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? folder = null;
        var encoded = new List<string>();
        foreach (var (png, dds) in SceSysDds.Images)
        {
            var (source, target) = ("sce_sys/" + png, "sce_sys/" + dds);
            var image = add.GetValueOrDefault(source) ?? Path.Combine(appFolder, "sce_sys", png);
            // Dự án thường loại *.dds: ảnh nằm sẵn trong thư mục mà không được liệt kê thì engine cũng không thấy.
            var present = listed?.Contains(target) ?? File.Exists(Path.Combine(appFolder, "sce_sys", dds));
            if (!File.Exists(image) || add.ContainsKey(target) || present || (listed != null && !listed.Contains(source)))
            {
                continue;
            }

            try
            {
                folder ??= Directory.CreateDirectory(Path.Combine(request.TemporaryFolder, "dds-" + Guid.NewGuid().ToString("N")[..8])).FullName;
                var path = Path.Combine(folder, dds);
                File.WriteAllBytes(path, SceSysDds.Encode(image, CancellationToken.None));
                add[target] = path;
                encoded.Add(dds);
            }
            catch (Exception ex) when (ex is MagickException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Ảnh lạ hoặc không ghi được: để engine tự xử lý và tự báo lỗi như trước.
            }
        }

        if (encoded.Count > 0)
        {
            log(new LogEntry(LogLevel.Info, Loc.F("Native.DdsEncoded", string.Join(", ", encoded))));
        }

        return new PictureFiles(folder, encoded);
    }

    public void Dispose()
    {
        if (_folder != null)
        {
            BuildEngine.TryDeleteDirectory(_folder);
        }
    }
}
