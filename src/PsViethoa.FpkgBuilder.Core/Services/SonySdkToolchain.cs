using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Bộ công cụ SDK Sony đã tìm thấy (chỉ trên Windows).</summary>
/// <param name="Directory">Thư mục chứa prospero-pub-cmd.exe (kèm libScePubTools.dll và ext/) — thư mục "toolchain" của bộ sdk-fpkg729-fix.</param>
public sealed record SonySdkRuntime(string Directory)
{
    public string PublisherPath => Path.Combine(Directory, SonySdkToolchain.PublisherFileName);

    /// <summary>Thư mục gốc của bộ sdk-fpkg729-fix (README, build.bat, scripts/) khi bộ công cụ giữ nguyên bố cục gốc; nếu không thì chính <see cref="Directory"/>.</summary>
    public string ToolkitRoot =>
        string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(Directory)), SonySdkToolchain.ToolchainFolderName, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Directory)) ?? Directory
            : Directory;

    /// <summary>Đường dẫn đưa cho các chương trình của bộ công cụ.</summary>
    public string ToolPath(string path) => Path.GetFullPath(path);
}

/// <summary>
/// Tìm bộ công cụ Publishing Tools 2.79 đã vá (profile <c>sdk279-plaintext-unsigned-v2</c>) đóng gói kèm ứng dụng Windows. Mọi tệp của nó là chương trình Windows
/// x86-64 và cần Visual C++ 2015-2022 x64. Trên macOS và Linux engine của ứng dụng làm mọi việc của nó (<see cref="NativePackageBuilder"/>).
/// </summary>
public static class SonySdkToolchain
{
    public const string PublisherFileName = "prospero-pub-cmd.exe";

    /// <summary>Thư mục bộ sdk-fpkg729-fix kèm ứng dụng, giữ nguyên bố cục gốc: README.md, build.bat, build-from-folder.ps1, scripts/, toolchain/.</summary>
    public const string FolderName = "sony-sdk";

    /// <summary>Thư mục con chứa prospero-pub-cmd.exe trong bộ gốc.</summary>
    public const string ToolchainFolderName = "toolchain";

    public const string ToolchainEnvironmentVariable = "PSVIETHOA_SONY_SDK";

    /// <summary>Profile của bộ công cụ kèm theo (sdk-fpkg279-fix15): lớp PFS ngoài không mã hoá, chữ ký RIF development gốc, mục CNT được bảo vệ.</summary>
    public const string Profile = "sdk279-plaintext-direct-v6";

    public const string VcRedistFileName = "vc_redist.x64.exe";

    /// <summary>
    /// Thư mục chứa prospero-pub-cmd.exe, null nếu gói ứng dụng không kèm. Nhận cả bố cục gốc (sony-sdk/toolchain/) lẫn thư mục
    /// toolchain đặt thẳng (biến môi trường <see cref="ToolchainEnvironmentVariable"/> trỏ vào một trong hai).
    /// </summary>
    public static string? FindToolchain()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(ToolchainEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && ToolchainIn(fromEnvironment) is { } explicitDirectory)
        {
            return explicitDirectory;
        }

        return CandidateDirectories(FolderName).Select(ToolchainIn).FirstOrDefault(directory => directory != null);
    }

    /// <summary>Thư mục toolchain bên trong <paramref name="root"/> (bố cục gốc) hoặc chính nó (đặt thẳng); null nếu không có SDK.</summary>
    public static string? ToolchainIn(string root)
    {
        var nested = Path.Combine(root, ToolchainFolderName);
        if (File.Exists(Path.Combine(nested, PublisherFileName)))
        {
            return Path.GetFullPath(nested);
        }

        return File.Exists(Path.Combine(root, PublisherFileName)) ? Path.GetFullPath(root) : null;
    }

    /// <summary>Công cụ của Sony chỉ chạy trên Windows; nơi khác engine của ứng dụng thay cho nó.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// Kiểm tra đủ điều kiện chạy SDK Sony. Trả về bộ công cụ, hoặc null kèm lý do (đã dịch) để ghi nhật ký / hiển thị.
    /// </summary>
    public static SonySdkRuntime? Resolve(out string? problem)
    {
        problem = null;
        if (!IsSupported)
        {
            problem = Loc.T("Sdk.WindowsOnly");
            return null;
        }

        if (FindToolchain() is { } directory)
        {
            return new SonySdkRuntime(directory);
        }

        problem = Loc.T("Sdk.ToolchainMissing");
        return null;
    }

    /// <summary>Thư viện Visual C++ 2015-2022 x64 mà prospero-pub-cmd.exe cần (MSVCP140 / VCRUNTIME140).</summary>
    public static bool VcRuntimeInstalled
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return true;
            }

            foreach (var name in new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" })
            {
                if (!NativeLibrary.TryLoad(name, out var handle))
                {
                    return false;
                }

                NativeLibrary.Free(handle);
            }

            return true;
        }
    }

    /// <summary>Bộ cài Visual C++ x64 kèm ứng dụng (redist/vc_redist.x64.exe), null nếu không kèm.</summary>
    public static string? BundledVcRedist =>
        CandidateDirectories("redist")
            .Select(directory => Path.Combine(directory, VcRedistFileName))
            .FirstOrDefault(File.Exists);

    /// <summary>
    /// Cài Visual C++ x64 kèm theo ở chế độ im lặng với quyền quản trị (một hộp UAC). Trả về true khi thư viện đã dùng được.
    /// </summary>
    public static bool InstallVcRuntime(Action<string> log, TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows() || VcRuntimeInstalled)
        {
            return true;
        }

        var installer = BundledVcRedist;
        if (installer == null)
        {
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(installer)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = "/install /quiet /norestart",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process == null || !process.WaitForExit(timeout))
            {
                return false;
            }

            // 0 = xong, 1638 = đã có bản mới hơn, 3010 = cần khởi động lại (thư viện vẫn dùng được ngay).
            log(Loc.F("Sdk.VcRedistExit", process.ExitCode));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log(Loc.T("Sdk.VcRedistCancelled"));
            return false;
        }
        catch (Exception ex)
        {
            log(ex.Message);
            return false;
        }

        return VcRuntimeInstalled;
    }

    /// <summary>
    /// Các thư mục có thể chứa <paramref name="name"/>: cạnh ứng dụng, Contents/Resources của .app, thư mục "app" cạnh fpkg-cli,
    /// .app nằm cạnh fpkg-cli, và libs/ của repo khi chạy bản build tay.
    /// </summary>
    internal static IEnumerable<string> CandidateDirectories(string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var roots = new List<string>();
        foreach (var directory in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath) })
        {
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            var trimmed = Path.TrimEndingDirectorySeparator(directory);
            var parent = Path.GetDirectoryName(trimmed);
            roots.Add(trimmed);
            if (parent != null)
            {
                // fpkg-cli cài trong thư mục con của ứng dụng (bộ cài Windows): bộ công cụ nằm ở thư mục cha.
                roots.Add(parent);
                roots.Add(Path.Combine(parent, "Resources"));
                roots.Add(Path.Combine(parent, "app"));
                roots.Add(Path.Combine(parent, "PSVIETHOA FPKG Builder.app", "Contents", "Resources"));
            }
        }

        foreach (var ancestor in AncestorDirectories())
        {
            roots.Add(Path.Combine(ancestor, "libs"));
        }

        foreach (var root in roots)
        {
            var candidate = Path.Combine(root, name);
            if (seen.Add(candidate) && Directory.Exists(candidate))
            {
                yield return candidate;
            }
        }
    }

    private static IEnumerable<string> AncestorDirectories()
    {
        var current = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(current); depth++)
        {
            yield return current;
            current = Path.GetDirectoryName(current);
        }
    }
}
