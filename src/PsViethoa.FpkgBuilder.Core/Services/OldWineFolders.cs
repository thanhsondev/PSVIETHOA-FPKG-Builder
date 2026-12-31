using System.Diagnostics;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Xoá những tiền tố Wine cũ của ứng dụng. Việc đi qua cây được viết riêng ở đây vì tiền tố có thể chứa liên kết ra ngoài thư mục ứng dụng.
/// </summary>
public static class OldWineFolders
{
    private static readonly string[] Names = ["wine-prefix", "wine-prefix-ps4", "wine-prefix-runs"];

    /// <summary>Prefix cũ mà một bản trước đã đổi tên để dựng lại, có lúc còn sót: wine-prefix-old-11.17-1798639039.</summary>
    private const string RenamedStart = "wine-prefix-old-";

    private static int _started;

    /// <summary>Kết quả một lần dọn dẹp; <see cref="Skipped"/> cho biết không có gì được phép đụng tới.</summary>
    public readonly record struct CleanupReport(long BytesFreed, int EntriesRemoved, bool Skipped, string Reason);

    /// <summary>
    /// Nơi các bản trước để prefix. Trên macOS là thư mục dữ liệu của ứng dụng; trên Linux là ~/.local/share/psviethoa-fpkg-builder, khác nơi lưu cài đặt.
    /// </summary>
    public static string DefaultFolder => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "PSVIETHOA FPKG Builder")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "psviethoa-fpkg-builder");

    /// <summary>
    /// Bắt đầu dọn dẹp một lần trong nền. Windows không có thư mục cũ này. Lỗi của nền được giữ trong kết quả và không thoát ra ngoài.
    /// </summary>
    public static void Start(string? dataFolder, Action<CleanupReport>? completed = null)
    {
        if ((!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            CleanupReport result;
            try
            {
                result = Clean(dataFolder);
            }
            catch (Exception ex)
            {
                // Không để việc dọn dẹp cũ làm hỏng lần mở ứng dụng hiện tại.
                result = new CleanupReport(0, 0, true, ex.GetType().Name);
            }

            try
            {
                completed?.Invoke(result);
            }
            catch (Exception)
            {
                // Ghi log chỉ là việc phụ; callback của bên gọi không được làm hỏng worker.
            }
        });
    }

    /// <summary>Chạy đồng bộ để kiểm thử hoặc để bên gọi tự quản lý task nền.</summary>
    public static CleanupReport Clean(string? dataFolder) => Clean(dataFolder, WineServerRunning());

    /// <param name="busy">Có Wine đang chạy: có thể một bản cũ đang đóng gói, để lần mở sau.</param>
    internal static CleanupReport Clean(string? dataFolder, bool busy)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return new CleanupReport(0, 0, true, "unsupported-platform");
        }

        if (busy)
        {
            return new CleanupReport(0, 0, true, "wineserver-running");
        }

        if (!SafeDataFolder(dataFolder, out var folder))
        {
            return new CleanupReport(0, 0, true, "unsafe-data-folder");
        }

        var report = new MutableReport();
        foreach (var path in Names.Select(name => Path.Combine(folder, name)).Concat(Renamed(folder)))
        {
            try
            {
                if (KindOf(path) == EntryKind.Directory)
                {
                    RemoveDirectory(path, report);
                }
                // Tiền tố là liên kết, là tệp thường, hoặc đã mất đều được cố ý giữ nguyên.
            }
            catch (Exception)
            {
                // Một tiền tố hỏng hoặc đang bị khoá không được ngăn hai tiền tố còn lại được dọn.
            }
        }

        return report.ToResult();
    }

    private static string[] Renamed(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder).Where(entry => Path.GetFileName(entry).StartsWith(RenamedStart, StringComparison.Ordinal)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool SafeDataFolder(string? value, out string folder)
    {
        folder = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value))
        {
            return false;
        }

        try
        {
            folder = Path.GetFullPath(value);
            var root = Path.GetPathRoot(folder);
            if (string.IsNullOrEmpty(root) || SamePath(folder, root))
            {
                return false;
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home) && SamePath(folder, Path.GetFullPath(home)))
            {
                return false;
            }

            return KindOf(folder) == EntryKind.Directory;
        }
        catch (Exception)
        {
            folder = string.Empty;
            return false;
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool WineServerRunning()
    {
        foreach (var name in new[] { "wineserver", "wineserver64" })
        {
            try
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    if (processes.Length > 0)
                    {
                        return true;
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }
            }
            catch (Exception)
            {
                // Liệt kê tiến trình chỉ là cố gắng tốt nhất; bị từ chối không được chặn dọn dẹp mãi.
            }
        }

        return false;
    }

    private enum EntryKind
    {
        Missing,
        Link,
        Directory,
        File,
    }

    private static EntryKind KindOf(string path)
    {
        try
        {
            // LinkTarget đọc ngay mục trong thư mục và không đi theo nơi liên kết trỏ tới.
            if (new DirectoryInfo(path).LinkTarget != null || new FileInfo(path).LinkTarget != null)
            {
                return EntryKind.Link;
            }

            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return EntryKind.Link;
            }

            return (attributes & FileAttributes.Directory) != 0 ? EntryKind.Directory : EntryKind.File;
        }
        catch (FileNotFoundException)
        {
            return EntryKind.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return EntryKind.Missing;
        }
        catch (IOException)
        {
            return EntryKind.Missing;
        }
        catch (UnauthorizedAccessException)
        {
            return EntryKind.Missing;
        }
    }

    private static void RemoveDirectory(string path, MutableReport report)
    {
        string[] entries;
        try
        {
            // Đọc hết danh sách trước khi xoá để một mục đang bận không làm hỏng bộ liệt kê.
            entries = Directory.EnumerateFileSystemEntries(path).ToArray();
        }
        catch (Exception)
        {
            return;
        }

        foreach (var entry in entries)
        {
            try
            {
                switch (KindOf(entry))
                {
                    case EntryKind.Link:
                        RemoveLink(entry, report);
                        break;
                    case EntryKind.Directory:
                        RemoveDirectory(entry, report);
                        break;
                    case EntryKind.File:
                        RemoveFile(entry, report);
                        break;
                }
            }
            catch (Exception)
            {
                // Mục bị từ chối, ổ vừa biến mất, hoặc đang bận được để lại cho lần mở sau.
            }
        }

        try
        {
            Directory.Delete(path);
            report.EntriesRemoved++;
        }
        catch (Exception)
        {
            // Chỉ xoá thư mục khi nó đã rỗng; không bao giờ dùng Directory.Delete đệ quy.
        }
    }

    /// <summary>Gỡ chính liên kết. Trên Unix, unlink gỡ được cả liên kết tới thư mục và liên kết chết; nơi nó trỏ tới không hề được mở.</summary>
    private static void RemoveLink(string path, MutableReport report)
    {
        File.Delete(path);
        report.EntriesRemoved++;
    }

    private static void RemoveFile(string path, MutableReport report)
    {
        var bytes = new FileInfo(path).Length;
        File.Delete(path);
        report.BytesFreed += bytes;
        report.EntriesRemoved++;
    }

    private sealed class MutableReport
    {
        public long BytesFreed { get; set; }

        public int EntriesRemoved { get; set; }

        public CleanupReport ToResult() => new(BytesFreed, EntriesRemoved, false, string.Empty);
    }
}
