using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Dấu vết DLC emu (drakmor/dlc_emu) trong nguồn: tệp cấu hình dlc_emu.ini và các module thay thế trong fakelib.</summary>
public sealed record DlcEmuInfo(bool Config, IReadOnlyList<string> Paths)
{
    public static readonly DlcEmuInfo Empty = new(false, Array.Empty<string>());

    public bool Present => Paths.Count > 0;
}

/// <summary>
/// Tìm bộ giả lập DLC của Drakmor trong nguồn: <c>dlc_emu.ini</c> ở gốc ứng dụng và các module thay thế
/// (<c>libSceAppContent</c>, <c>libSceNpEntitlementAccess</c>, <c>libSceGameUpdate</c>) trong <c>fakelib</c>/<c>fakelib2</c>.
/// <para>
/// Bộ này mở khoá DLC cho bản dump: công cụ backport trên máy (ShadowMount+, BackPork) gắn fakelib đè lên common/lib trong hộp cát của game, kể cả game cài từ gói. Từ lúc
/// đó game hỏi DLC ở bộ giả lập chứ không hỏi PS5, nên gói DLC đã cài bao nhiêu nó cũng không thấy (đo trên PS5 Pro FW 10.20: gói DLC cài xong, game có bộ giả lập nhận
/// 0 DLC, game không có thì nhận đủ và đọc được dữ liệu). Máy không chạy công cụ nào thì bộ giả lập không có tác dụng, và cộng đồng báo một số game (Stellar Blade) đứng
/// ở màn hình splash cho tới khi xoá các tệp này. Muốn DLC là nội dung thêm của PS5 thì gói game phải không có nó: <see cref="BuildRequest.DlcAsPackages"/>.
/// </para>
/// </summary>
public static partial class DlcEmuInspector
{
    public const string ConfigName = "dlc_emu.ini";

    private static readonly string[] FakeLibFolders = { "fakelib", "fakelib2" };

    private static readonly string[] ModuleNames =
    {
        "libSceAppContent",
        "libSceNpEntitlementAccess",
        "libSceGameUpdate",
    };

    private static readonly string[] ModuleExtensions = { ".sprx", ".prx" };

    /// <summary>Phần của bộ giả lập trả lời thay PS5 khi game hỏi DLC; còn nó trong gói thì game không thấy gói DLC nào.</summary>
    /// <remarks>
    /// Không kể <c>libSceGameUpdate</c>: nó chỉ trả lời "không có bản update", không đụng tới DLC, và firmware thấp có thể thiếu thư viện này nên bỏ đi thì game không mở được.
    /// </remarks>
    public static IEnumerable<string> DlcCandidates() => Candidates().Where(path => !path.Contains("libSceGameUpdate", StringComparison.Ordinal));

    /// <summary>Các đường dẫn (tương đối thư mục ứng dụng) bị loại khỏi gói khi bỏ DLC emu.</summary>
    public static IEnumerable<string> Candidates()
    {
        yield return ConfigName;
        foreach (var folder in FakeLibFolders)
        {
            foreach (var module in ModuleNames)
            {
                foreach (var extension in ModuleExtensions)
                {
                    yield return folder + "/" + module + extension;
                }
            }
        }
    }

    public static DlcEmuInfo ScanFolder(string sourceFolder, CancellationToken cancellationToken)
    {
        try
        {
            var found = new List<string>();
            var config = false;
            foreach (var relative in Candidates())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(Path.Combine(sourceFolder, relative.Replace('/', Path.DirectorySeparatorChar))))
                {
                    continue;
                }

                found.Add(relative);
                config |= relative == ConfigName;
            }

            return found.Count == 0 ? DlcEmuInfo.Empty : new DlcEmuInfo(config, found);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DlcEmuInfo.Empty;
        }
    }

    public static DlcEmuInfo ScanImage(ExFatImage image, ExFatEntry appRoot, CancellationToken cancellationToken)
    {
        try
        {
            var found = new List<string>();
            var config = false;
            foreach (var relative in Candidates())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = image.Find(relative, appRoot);
                if (entry == null || entry.IsDirectory)
                {
                    continue;
                }

                found.Add(relative);
                config |= relative == ConfigName;
            }

            return found.Count == 0 ? DlcEmuInfo.Empty : new DlcEmuInfo(config, found);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return DlcEmuInfo.Empty;
        }
    }

    /// <summary>
    /// Thư mục dữ liệu của từng DLC, tính từ gốc game; null = DLC không có dữ liệu riêng. Bản dump hay để dữ liệu DLC dưới tên khác với <c>mount_point</c> (Cyberpunk 2077: ini ghi
    /// addcont0, dữ liệu nằm ở PLDLC). Thư mục lấy ra từ một DLC có <c>sce_sys</c> riêng của nó, nên khi chỉ còn đúng một DLC thiếu dữ liệu và đúng một thư mục như thế thì chúng là của nhau.
    /// </summary>
    /// <param name="hasFiles">Thư mục này có trong nguồn và có tệp không.</param>
    /// <param name="dumps">Các thư mục ngay dưới gốc game có <c>sce_sys</c> bên trong.</param>
    public static IReadOnlyList<string?> MatchData(IReadOnlyList<DlcEmuEntry> entries, Func<string, bool> hasFiles, IEnumerable<string> dumps)
    {
        var paths = entries.Select(entry => entry.IsAdditionalContent && entry.DataPath is { } path && hasFiles(path) ? path : null).ToList();
        var missing = Enumerable.Range(0, entries.Count).Where(index => paths[index] == null && entries[index].IsAdditionalContent && entries[index].ExpectsData).ToList();
        var free = dumps.Where(dump => !paths.Contains(dump, StringComparer.OrdinalIgnoreCase)).Take(2).ToList();
        if (missing.Count == 1 && free.Count == 1 && hasFiles(free[0]))
        {
            paths[missing[0]] = free[0];
        }

        return paths;
    }

    internal static IReadOnlyList<string?> MatchData(IReadOnlyList<DlcEmuEntry> entries, GameTree tree) =>
        MatchData(entries, tree.HasFiles, tree.Folders.Where(name => !name.Equals("sce_sys", StringComparison.OrdinalIgnoreCase) && tree.HasFiles(name + "/sce_sys")));

    /// <summary>Như trên cho một thư mục game trên đĩa; trả về đường dẫn đầy đủ.</summary>
    public static IReadOnlyList<string?> MatchData(IReadOnlyList<DlcEmuEntry> entries, string? gameFolder)
    {
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            return new string?[entries.Count];
        }

        using var tree = GameTree.OfFolder(gameFolder);
        return MatchData(entries, tree).Select(path => path == null ? null : Path.GetFullPath(Path.Combine(gameFolder, path.Replace('/', Path.DirectorySeparatorChar)))).ToList();
    }

    public static string Describe(DlcEmuInfo info) => info.Present ? string.Join(", ", info.Paths) : "—";

    /// <summary>
    /// Thư mục gắn DLC (<c>mount_point</c> dưới <c>/app0</c> trong dlc_emu.ini) của nguồn. DLC-emu không tự tạo thư mục này (README của
    /// drakmor/dlc_emu: "DLC-emu does not create the directory") nên nó phải có trong gói dù rỗng — bản dump thường để rỗng vì nội dung
    /// DLC đã nằm sẵn trong game. <paramref name="overlayFolder"/>: thư mục update của bản vá (ini của nó được ưu tiên, thư mục tìm ở cả
    /// hai bên). Đường dẫn trả về dùng đúng tên trên đĩa (a/b).
    /// </summary>
    public static DlcEmuMounts FindMounts(string appFolder, string? overlayFolder = null)
    {
        var iniFolder = overlayFolder != null && File.Exists(Path.Combine(overlayFolder, ConfigName)) ? overlayFolder : appFolder;
        var existing = new List<string>();
        var missing = new List<string>();
        foreach (var entry in DlcEmuIni.Read(iniFolder, CancellationToken.None))
        {
            if (RelativeMountPoint(entry.MountPoint) is not { } relative)
            {
                continue;
            }

            var actual = ResolveDirectory(appFolder, relative) ?? (overlayFolder == null ? null : ResolveDirectory(overlayFolder, relative));
            var list = actual == null ? missing : existing;
            var path = actual ?? relative;
            if (!list.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(path);
            }
        }

        // Mục gắn được không ghi mount_point thì DLC-emu dùng mặc định /app0/addcontN: giữ mọi thư mục addcontN ở gốc game.
        foreach (var folder in new[] { appFolder, overlayFolder })
        {
            if (folder == null || !Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                foreach (var directory in new DirectoryInfo(folder).EnumerateDirectories())
                {
                    if (DefaultMountName().IsMatch(directory.Name) && !existing.Contains(directory.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Add(directory.Name);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
            }
        }

        return new DlcEmuMounts(existing, missing);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^addcont[0-9]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex DefaultMountName();

    /// <summary><c>/app0/addcont0</c> → <c>addcont0</c>; null khi không nằm dưới /app0 hoặc không hợp lệ (rỗng, "..", ký tự lạ).</summary>
    public static string? RelativeMountPoint(string? mountPoint)
    {
        if (string.IsNullOrWhiteSpace(mountPoint))
        {
            return null;
        }

        var mount = mountPoint.Trim().Replace('\\', '/').TrimEnd('/');
        const string prefix = "/app0/";
        if (!mount.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = mount[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 || parts.Any(part => part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            ? null
            : string.Join('/', parts);
    }

    /// <summary>Thư mục <paramref name="relative"/> trong <paramref name="root"/> với đúng hoa thường trên đĩa; null khi không có.</summary>
    private static string? ResolveDirectory(string root, string relative)
    {
        try
        {
            var current = new DirectoryInfo(root);
            var names = new List<string>();
            foreach (var part in relative.Split('/'))
            {
                var children = current.EnumerateDirectories().ToList();
                var match = children.FirstOrDefault(child => child.Name == part) ??
                            children.FirstOrDefault(child => string.Equals(child.Name, part, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    return null;
                }

                names.Add(match.Name);
                current = match;
            }

            return string.Join('/', names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}

/// <summary>Thư mục gắn DLC của dlc_emu.ini: có trong nguồn (<paramref name="Existing"/>) và bị thiếu (<paramref name="Missing"/>).</summary>
public sealed record DlcEmuMounts(IReadOnlyList<string> Existing, IReadOnlyList<string> Missing)
{
    public static readonly DlcEmuMounts None = new(Array.Empty<string>(), Array.Empty<string>());
}
