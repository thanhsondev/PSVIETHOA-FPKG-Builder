using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Kiểm tra dọn tiền tố cũ mà không bao giờ đi xuyên qua liên kết ra dữ liệu thật.</summary>
public sealed class OldWineFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-old-wine-" + Guid.NewGuid().ToString("N"));

    public OldWineFoldersTests() => Directory.CreateDirectory(_root);

    public void Dispose() => DeleteTree(_root);

    [Fact]
    public void Clean_RemovesOnlyRealPrefixesAndLeavesEveryLinkTargetAlone()
    {
        if (!CanCreateLinks())
        {
            return;
        }

        var data = Path.Combine(_root, "dữ liệu của app");
        var outside = Path.Combine(_root, "thư mục thật có dấu");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "must-survive.txt"), "survive");

        foreach (var name in new[] { "wine-prefix", "wine-prefix-ps4", "wine-prefix-runs" })
        {
            Directory.CreateDirectory(Path.Combine(data, name));
        }

        var prefix = Path.Combine(data, "wine-prefix");
        Directory.CreateDirectory(Path.Combine(prefix, "dosdevices"));
        Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "users", "người dùng", "Documents"));
        Directory.CreateDirectory(Path.Combine(prefix, "deep", "one", "two"));
        File.WriteAllText(Path.Combine(prefix, "keep.txt"), "remove");
        Directory.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "z:"), outside);
        Directory.CreateSymbolicLink(Path.Combine(prefix, "drive_c", "users", "người dùng", "Documents", "MyFiles"), outside);
        Directory.CreateSymbolicLink(Path.Combine(prefix, "deep", "one", "two", "external"), outside);
        Directory.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "root:"), Path.DirectorySeparatorChar.ToString());
        Directory.CreateSymbolicLink(Path.Combine(prefix, "deep", "loop-a"), "loop-b");
        Directory.CreateSymbolicLink(Path.Combine(prefix, "deep", "loop-b"), "loop-a");
        File.CreateSymbolicLink(Path.Combine(prefix, "deep", "external-file"), Path.Combine(outside, "must-survive.txt"));
        File.CreateSymbolicLink(Path.Combine(prefix, "deep", "dead"), Path.Combine(outside, "gone.txt"));

        var report = OldWineFolders.Clean(data, busy: false);

        Assert.False(Directory.Exists(Path.Combine(data, "wine-prefix")));
        Assert.False(Directory.Exists(Path.Combine(data, "wine-prefix-ps4")));
        Assert.False(Directory.Exists(Path.Combine(data, "wine-prefix-runs")));
        Assert.Equal("survive", File.ReadAllText(Path.Combine(outside, "must-survive.txt")));
        Assert.True(report.EntriesRemoved >= 3);
        Assert.True(report.BytesFreed >= "remove"u8.Length);
    }

    [Fact]
    public void Clean_LeavesARealPrefixLinkAndItsTarget()
    {
        if (!CanCreateLinks())
        {
            return;
        }

        var data = Path.Combine(_root, "data");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "must-survive.txt"), "survive");
        Directory.CreateSymbolicLink(Path.Combine(data, "wine-prefix"), outside);

        var report = OldWineFolders.Clean(data, busy: false);

        Assert.False(report.EntriesRemoved > 0);
        Assert.NotNull(new DirectoryInfo(Path.Combine(data, "wine-prefix")).LinkTarget);
        Assert.Equal("survive", File.ReadAllText(Path.Combine(outside, "must-survive.txt")));
    }

    [Fact]
    public void Clean_TakesRenamedPrefixesAndNothingElse()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var name in new[] { "wine-prefix-old-11.17-1798639039", "wine-prefix-của-tôi", "ps4-logs", "wine-prefix" })
        {
            Directory.CreateDirectory(Path.Combine(_root, name, "drive_c"));
            File.WriteAllText(Path.Combine(_root, name, "drive_c", "a.txt"), "a");
        }

        Assert.True(OldWineFolders.Clean(_root, busy: true).Skipped);
        Assert.True(Directory.Exists(Path.Combine(_root, "wine-prefix")));

        var report = OldWineFolders.Clean(_root, busy: false);

        Assert.False(report.Skipped);
        Assert.Equal(["ps4-logs", "wine-prefix-của-tôi"], Directory.EnumerateDirectories(_root).Select(path => Path.GetFileName(path).Normalize()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Clean_RefusesRootRelativeAndHomeFolders()
    {
        Assert.True(OldWineFolders.Clean(null).Skipped);
        Assert.True(OldWineFolders.Clean(string.Empty).Skipped);
        Assert.True(OldWineFolders.Clean("relative-folder").Skipped);
        Assert.True(OldWineFolders.Clean(Path.GetPathRoot(Path.GetFullPath("."))).Skipped);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            Assert.True(OldWineFolders.Clean(home).Skipped);
        }
    }

    [Fact]
    public void Clean_ContinuesPastBusyDirectoryAndHandlesManyFiles()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return;
        }

        var data = Path.Combine(_root, "data-many");
        Directory.CreateDirectory(data);
        var prefix = Path.Combine(data, "wine-prefix");
        Directory.CreateDirectory(Path.Combine(prefix, "busy"));
        Directory.CreateDirectory(Path.Combine(prefix, "many"));
        for (var i = 0; i < 5000; i++)
        {
            File.WriteAllBytes(Path.Combine(prefix, "many", $"f{i:D4}"), [1, 2, 3, 4]);
        }

        var busy = Path.Combine(prefix, "busy");
        var changed = false;
        try
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
#pragma warning disable CA1416
                File.SetUnixFileMode(busy, UnixFileMode.None);
#pragma warning restore CA1416
                changed = true;
            }

            var report = OldWineFolders.Clean(data, busy: false);
            Assert.True(report.EntriesRemoved >= 5000);
        }
        finally
        {
            if (changed)
            {
#pragma warning disable CA1416
                File.SetUnixFileMode(busy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            }
        }
    }

    private static bool CanCreateLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        var root = Path.Combine(Path.GetTempPath(), "psviethoa-link-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), root);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.Delete(Path.Combine(root, "link"));
                Directory.Delete(root);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path) && new FileInfo(path).LinkTarget == null)
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path).ToArray())
        {
            if (new FileInfo(entry).LinkTarget != null || new DirectoryInfo(entry).LinkTarget != null)
            {
                File.Delete(entry);
            }
            else if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
            {
                DeleteTree(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }

        Directory.Delete(path);
    }
}
