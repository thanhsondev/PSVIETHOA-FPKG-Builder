using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Thứ vừa thả là của PS5 hay PS4: nhìn thư mục sce_sys hoặc đầu tệp .pkg. null = không nhận ra, để trang đang mở tự xử lý.</summary>
public static class ContentPlatform
{
    public static SavePlatform? Detect(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                foreach (var root in new[] { path, Path.Combine(path, "image0"), Path.Combine(path, "Image0") })
                {
                    var system = Path.Combine(root, "sce_sys");
                    if (File.Exists(Path.Combine(system, "param.json")))
                    {
                        return SavePlatform.Ps5;
                    }

                    if (File.Exists(Path.Combine(system, "param.sfo")))
                    {
                        return SavePlatform.Ps4;
                    }
                }

                return null;
            }

            return path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? PkgProbe.Read(path).Platform : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
