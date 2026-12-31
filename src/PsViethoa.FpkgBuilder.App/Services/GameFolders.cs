using PsViethoa.FpkgBuilder.Core.Ps4;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>param.sfo của một thư mục PS4 nói nó là gì.</summary>
public enum Ps4Content
{
    Unknown,
    Base,
    Update,
    Dlc,
}

/// <summary>Một thư mục game PS4 dùng được: thư mục để chọn, thư mục image thật sự được đọc, và param.sfo của nó.</summary>
public sealed record Ps4GameFolder(string Folder, string Image, string Title, string TitleId, string Version, string Category)
{
    public Ps4Content Content => GameFolders.ContentOf(Category);

    /// <summary>Thư mục được đọc là image0 nằm trong thư mục đã chọn.</summary>
    public bool UsesInner => !Path.TrimEndingDirectorySeparator(Folder).Equals(Path.TrimEndingDirectorySeparator(Image), StringComparison.OrdinalIgnoreCase);

    public string Name => SourceFormats.NameOf(Folder);
}

/// <summary>
/// Người dùng hay chọn lệch một bậc: thư mục mẹ chứa mấy game, image0, Sc0, sce_sys. Tìm thư mục đúng ngay trên hoặc ngay dưới chỗ đã chọn. Luật nhận thư mục vẫn là của Core
/// (Ps4ProjectBuilder.ResolveImage; có sce_sys với PS5): ở đây chỉ thử các thư mục lân cận. Chỉ đọc.
/// </summary>
public static class GameFolders
{
    private const int LevelsBelow = 2, LevelsAbove = 3, MostFolders = 400, MostFound = 40;

    public static Ps4Content ContentOf(string category) => category.Trim().ToLowerInvariant() switch
    {
        "gp" => Ps4Content.Update,
        "ac" => Ps4Content.Dlc,
        { Length: > 0 } other when other.StartsWith('g') => Ps4Content.Base,
        _ => Ps4Content.Unknown,
    };

    // ───────── PS4 ─────────

    /// <summary>Thư mục này tự nó dùng được thì trả về, không thì null.</summary>
    public static Ps4GameFolder? ReadPs4(string folder, Ps4JobKind kind)
    {
        try
        {
            var image = Ps4ProjectBuilder.ResolveImage(folder);
            var info = Ps4ProjectBuilder.InspectFolder(folder, kind);
            var category = info["CATEGORY"];
            // image0 của bản update có thể mang param.sfo của base; bản ngoài (Sc0) mới là của gói. Core cũng đọc theo cách đó.
            if (kind is Ps4JobKind.Patch or Ps4JobKind.Merge && ContentOf(category) != Ps4Content.Update && Path.GetDirectoryName(info["VERSION_SOURCE"]) is { } where && Path.GetFileName(where).Equals("Sc0", StringComparison.OrdinalIgnoreCase))
            {
                category = "gp";
            }

            return new Ps4GameFolder(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), image, info["TITLE"], info["TITLE_ID"], info["APP_VER"], category);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Các thư mục game PS4 quanh chỗ đã chọn: trước hết là thư mục chứa nó, không có thì các thư mục bên trong.</summary>
    public static IReadOnlyList<Ps4GameFolder> FindPs4(string selected, Ps4JobKind kind)
    {
        foreach (var above in Above(selected))
        {
            if (ReadPs4(above, kind) is { } found)
            {
                // Đứng trong image0 thì lấy thư mục ngoài (có cả Sc0), như khi người dùng chọn đúng ngay từ đầu.
                return Path.GetFileName(found.Folder).Equals("image0", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(found.Folder) is { } outer && ReadPs4(outer, kind) is { } whole ? [whole] : [found];
            }
        }

        return Below(selected, folder => ReadPs4(folder, kind));
    }

    // ───────── PS5 ─────────

    /// <summary>Thư mục game PS5: có sce_sys với param.json, hoặc sce_sys cạnh eboot.bin mà không có param.sfo (tệp đó là của PS4).</summary>
    public static bool IsPs5(string folder)
    {
        var system = Path.Combine(folder, "sce_sys");
        return Directory.Exists(system) && (File.Exists(Path.Combine(system, "param.json")) || (File.Exists(Path.Combine(folder, "eboot.bin")) && !File.Exists(Path.Combine(system, "param.sfo"))));
    }

    public static IReadOnlyList<string> FindPs5(string selected) => Find(selected, IsPs5);

    /// <summary>Thư mục hợp ngay trên chỗ đã chọn; không có thì những thư mục hợp bên trong.</summary>
    public static IReadOnlyList<string> Find(string selected, Func<string, bool> fits) =>
        Above(selected).FirstOrDefault(fits) is { } above ? [above] : Below(selected, folder => fits(folder) ? folder : null);

    /// <summary>Tệp mở đầu bằng 7F "CNT" là gói PS4, dù tên gì.</summary>
    public static bool IsPs4Package(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> magic = stackalloc byte[4];
            return stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic.SequenceEqual("\u007FCNT"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Các gói .pkg nằm ngay trong thư mục, bỏ tệp "._" của macOS.</summary>
    public static IReadOnlyList<string> PackagesIn(string folder) =>
        Directory.EnumerateFiles(folder, "*.pkg").Where(file => !Path.GetFileName(file).StartsWith("._", StringComparison.Ordinal)).Order(StringComparer.OrdinalIgnoreCase).ToList();

    // ───────── Đi quanh ─────────

    private static IEnumerable<string> Above(string selected)
    {
        var folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected)));
        for (var level = 0; level < LevelsAbove && folder != null && Path.GetDirectoryName(folder) != null; level++)
        {
            yield return folder;
            folder = Path.GetDirectoryName(folder);
        }
    }

    private static IReadOnlyList<T> Below<T>(string selected, Func<string, T?> read) where T : class
    {
        var found = new List<T>();
        var level = new List<string> { selected };
        var looked = 0;
        for (var depth = 0; depth < LevelsBelow && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var folder in level.SelectMany(Children))
            {
                if (++looked > MostFolders || found.Count >= MostFound)
                {
                    return found;
                }

                if (read(folder) is { } game)
                {
                    found.Add(game);
                }
                else
                {
                    next.Add(folder);
                }
            }

            level = next;
        }

        return found;
    }

    private static IReadOnlyList<string> Children(string folder)
    {
        try
        {
            return Directory.EnumerateDirectories(folder).Where(child => !Path.GetFileName(child).StartsWith('.')).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
