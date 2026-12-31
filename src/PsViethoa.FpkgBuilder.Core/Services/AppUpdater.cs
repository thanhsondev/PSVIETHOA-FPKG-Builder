using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Tự cập nhật ứng dụng. Không có giao diện; mọi đường dẫn là tham số để kiểm thử được với thư mục tạm. Trình tự:
/// <list type="number">
/// <item>Ứng dụng đang chạy: <see cref="Detect()"/> → <see cref="DownloadAsync"/> (chỉ từ GitHub, đối chiếu SHA-256) →
/// <see cref="StageAsync"/> (giải nén cạnh bản đang cài, kiểm chữ ký, cho bản mới chạy thử) → <see cref="LaunchInstallerAsync"/> → thoát.</item>
/// <item>Bản MỚI chạy không cửa sổ (<see cref="Apply(string)"/>): chờ bản cũ thoát, chuyển bản cũ sang thư mục lưu, đặt bản mới vào chỗ, mở lại
/// ứng dụng. Lỗi ở bất kỳ tệp nào thì trả bản cũ về chỗ cũ rồi mở bản cũ.</item>
/// <item>Lần mở kế tiếp: <see cref="TakeLastResult"/> báo kết quả đúng một lần, <see cref="CleanUp"/> xoá bản cũ, thư mục chuẩn bị và tệp tải.</item>
/// </list>
/// Bản cài bằng Setup.exe của Windows bỏ qua bước 2: Setup.exe mới (/S /UPDATE) tự chờ, tự cho bản mới chạy thử, cài và mở lại.
/// </summary>
public static partial class AppUpdater
{
    /// <summary>
    /// Giao ước giữa hai phiên bản: bản cũ gọi bản mới với đối số này, bản mới phải in một dòng đúng bằng số phiên bản của nó rồi thoát với
    /// mã 0, không mở cửa sổ. Không đổi tên hay đổi nghĩa — bản đã phát hành vẫn gọi như vậy.
    /// </summary>
    public const string SelfTestArgument = "--update-self-test";

    /// <summary>Giao ước giữa hai phiên bản: bản mới nhận <c>--apply-update &lt;plan.json&gt;</c> do bản cũ ghi (<see cref="UpdatePlan"/>).</summary>
    public const string ApplyArgument = "--apply-update";

    /// <summary>Tên đầu của thư mục chuẩn bị đặt cạnh bản đang cài. Chỉ thư mục mang tên này mới được bộ cập nhật xoá.</summary>
    public const string FolderPrefix = ".psviethoa-update-";

    public const string MacBundleId = "vn.psviethoa.fpkgbuilder";

    private const string AppFolderName = "app";
    private const string CliFolderName = "fpkg-cli";
    private const string LinuxExecutableName = "PsViethoa.FpkgBuilder.App";
    private const string UninstallerName = "Uninstall.exe";

    /// <summary>Thứ luôn đi cùng bản phát hành: thấy một trong số này thì thư mục đúng là bản tải về, không phải tệp chạy bị tách ra chỗ khác.</summary>
    private static readonly string[] WindowsCompanions = ["sony-sdk", "orbis-pub", "redist"];
    private static readonly string[] LinuxCompanions = [CliFolderName, "sony-sdk", "orbis-pub", "README-Linux.txt"];

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static UpdatePlatform CurrentPlatform =>
        OperatingSystem.IsMacOS() ? UpdatePlatform.MacOS : OperatingSystem.IsWindows() ? UpdatePlatform.Windows : UpdatePlatform.Linux;

    /// <summary>
    /// Thư mục trạng thái và tệp tải của bộ cập nhật: dữ liệu riêng của người dùng trên máy này (Windows: LocalAppData, không theo hồ sơ
    /// chuyển vùng), không phải thư mục tạm dùng chung — tệp sắp chạy không được nằm ở nơi người khác ghi được.
    /// </summary>
    public static string DefaultFolder()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        return Path.Combine(string.IsNullOrEmpty(root) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : root, "PSVIETHOA FPKG Builder", "updates");
    }

    public static string CliFileName(UpdatePlatform platform) => platform == UpdatePlatform.Windows ? "fpkg-cli.exe" : "fpkg-cli";

    // ===================== Cách bản này được cài =====================

    /// <summary>Bản đang chạy được cài thế nào và có tự cập nhật được không.</summary>
    public static UpdateLayout Detect() => Detect(CurrentPlatform, Environment.ProcessPath);

    /// <param name="executablePath">Tệp chạy của ứng dụng (<see cref="Environment.ProcessPath"/>).</param>
    public static UpdateLayout Detect(UpdatePlatform platform, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return Unsupported(platform, string.Empty, Loc.F("Updater.Why.Layout", "?"));
        }

        var executable = Path.GetFullPath(executablePath);
        if (IsBuildOutput(executable))
        {
            return Unsupported(platform, executable, Loc.T("Updater.Why.DevBuild"));
        }

        return platform switch
        {
            UpdatePlatform.MacOS => DetectMacBundle(executable),
            UpdatePlatform.Windows => DetectWindows(executable),
            _ => DetectLinux(executable),
        };
    }

    /// <summary>
    /// Lý do (đã dịch) không tự cài được bản <paramref name="info"/> lên <paramref name="layout"/>; null = cài được. Không có SHA-256 thì không
    /// bao giờ cài.
    /// </summary>
    public static string? InstallProblem(UpdateLayout layout, UpdateInfo info)
    {
        if (!layout.CanSelfUpdate)
        {
            return layout.Problem ?? Loc.F("Updater.Why.Layout", layout.AppPath);
        }

        if (info.AssetUrl == null || info.AssetName == null || info.AssetSize <= 0 || !IsUsableAsset(layout.Kind, info.AssetName))
        {
            return Loc.T("Updater.Why.NoAsset");
        }

        return info.AssetSha256 == null ? Loc.T("Updater.Why.NoDigest") : null;
    }

    /// <summary>Bản cài bằng Setup.exe chỉ cập nhật bằng Setup.exe, bản giải nén chỉ bằng gói nén — không dùng lẫn.</summary>
    private static bool IsUsableAsset(UpdateLayoutKind kind, string assetName) => kind switch
    {
        UpdateLayoutKind.MacBundle or UpdateLayoutKind.WindowsPortable => assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
        UpdateLayoutKind.WindowsSetup => assetName.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase),
        UpdateLayoutKind.LinuxFolder => assetName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static UpdateLayout DetectMacBundle(string executable)
    {
        const UpdatePlatform platform = UpdatePlatform.MacOS;

        // Ứng dụng còn dấu cách ly (vừa tải về, chưa được kéo đi đâu) bị macOS chạy từ một ổ tạm chỉ đọc; không biết được bản thật nằm ở đâu.
        if (executable.Contains(Path.DirectorySeparatorChar + "AppTranslocation" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return Unsupported(platform, executable, Loc.T("Updater.Why.Translocated"));
        }

        // <nơi cài>/<tên bất kỳ>.app/Contents/MacOS/<tệp chạy>
        var macOs = Path.GetDirectoryName(executable);
        var contents = Path.GetDirectoryName(macOs);
        var bundle = Path.GetDirectoryName(contents);
        if (bundle == null || Path.GetFileName(macOs) != "MacOS" || Path.GetFileName(contents) != "Contents" ||
            !bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || ReadBundleValue(bundle, "CFBundleIdentifier") != MacBundleId)
        {
            return Unsupported(platform, executable, Loc.F("Updater.Why.Layout", bundle ?? executable));
        }

        // Lối tắt (symlink) tới .app: thay gói thật, không thay lối tắt.
        if (new DirectoryInfo(bundle).ResolveLinkTarget(returnFinalTarget: true) is { } target)
        {
            executable = Path.Combine(target.FullName, Path.GetRelativePath(bundle, executable));
            bundle = target.FullName;
        }

        var parent = Path.GetDirectoryName(bundle)!;
        return CheckWritable(
            new UpdateLayout(UpdateLayoutKind.MacBundle, platform, executable, bundle, parent, FindCli(platform, Path.Combine(parent, CliFolderName))),
            parent);
    }

    private static UpdateLayout DetectWindows(string executable)
    {
        const UpdatePlatform platform = UpdatePlatform.Windows;
        var folder = Path.GetDirectoryName(executable)!;
        if (File.Exists(Path.Combine(folder, UninstallerName)))
        {
            // Setup.exe chạy với quyền quản trị nên không cần ghi được vào Program Files.
            return new UpdateLayout(UpdateLayoutKind.WindowsSetup, platform, executable, folder, folder, FindCli(platform, Path.Combine(folder, CliFolderName)));
        }

        if (!HasAny(folder, WindowsCompanions))
        {
            return Unsupported(platform, executable, Loc.F("Updater.Why.Layout", folder));
        }

        // Gói .zip: app/ và fpkg-cli/ nằm cạnh nhau; người dùng cũng có thể chép fpkg-cli vào trong thư mục ứng dụng như bản Setup.
        var parent = Path.GetDirectoryName(folder);
        var cli = (parent == null ? null : FindCli(platform, Path.Combine(parent, CliFolderName))) ?? FindCli(platform, Path.Combine(folder, CliFolderName));
        return CheckWritable(new UpdateLayout(UpdateLayoutKind.WindowsPortable, platform, executable, folder, folder, cli), folder);
    }

    private static UpdateLayout DetectLinux(string executable)
    {
        const UpdatePlatform platform = UpdatePlatform.Linux;

        // Gói .tar.gz: app/, fpkg-cli/, sony-sdk/, orbis-pub/ và vài tệp rời cùng nằm trong một thư mục.
        var folder = Path.GetDirectoryName(executable)!;
        var root = Path.GetDirectoryName(folder);
        if (root == null || Path.GetFileName(folder) != AppFolderName || !HasAny(root, LinuxCompanions))
        {
            return Unsupported(platform, executable, Loc.F("Updater.Why.Layout", folder));
        }

        return CheckWritable(
            new UpdateLayout(UpdateLayoutKind.LinuxFolder, platform, executable, folder, root, FindCli(platform, Path.Combine(root, CliFolderName))),
            root,
            folder);
    }

    private static UpdateLayout Unsupported(UpdatePlatform platform, string executable, string problem) =>
        new(UpdateLayoutKind.Unsupported, platform, executable, Path.GetDirectoryName(executable) ?? string.Empty, string.Empty, null, problem);

    /// <summary>
    /// Thay một thư mục hay gói .app nghĩa là đổi tên nó sang thư mục khác: cần quyền ghi ở thư mục cha VÀ ở chính nó (macOS / Linux từ chối
    /// đổi cha của thư mục mà người dùng không ghi được — ví dụ .app do tài khoản khác cài).
    /// </summary>
    private static UpdateLayout CheckWritable(UpdateLayout layout, params string[] folders)
    {
        foreach (var folder in layout.CliFolder == null ? folders : [.. folders, layout.CliFolder])
        {
            if (!CanCreateIn(folder))
            {
                return NotWritable(layout, folder);
            }
        }

        return OperatingSystem.IsWindows() || access(layout.AppPath, WriteAccess) == 0 ? layout : NotWritable(layout, layout.AppPath);
    }

    private static UpdateLayout NotWritable(UpdateLayout layout, string folder) =>
        layout with { Kind = UpdateLayoutKind.Unsupported, Problem = Loc.F("Updater.Why.NotWritable", folder) };

    /// <summary>Tạo thử một tệp rồi xoá: cách duy nhất đúng với cả ACL của Windows, ổ chỉ đọc và quyền riêng tư của macOS.</summary>
    private static bool CanCreateIn(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, FolderPrefix + Guid.NewGuid().ToString("N") + ".tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Thư mục fpkg-cli thật (không phải lối tắt sang chỗ khác) có tệp chạy bên trong.</summary>
    private static string? FindCli(UpdatePlatform platform, string folder) =>
        IsRealDirectory(folder) && File.Exists(Path.Combine(folder, CliFileName(platform))) ? folder : null;

    private static bool HasAny(string folder, string[] names) => names.Any(name => Path.Exists(Path.Combine(folder, name)));

    /// <summary>Chạy từ mã nguồn: "dotnet App.dll", hoặc tệp chạy nằm trong bin/Debug, bin/Release.</summary>
    private static bool IsBuildOutput(string executable)
    {
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = executable.Split(Path.DirectorySeparatorChar);
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            if (segments[i].Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                (segments[i + 1].Equals("Debug", StringComparison.OrdinalIgnoreCase) || segments[i + 1].Equals("Release", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRealDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget == null;
    }

    /// <summary>Một giá trị chuỗi trong Contents/Info.plist (dạng XML, như scripts/publish-macos.sh ghi); null nếu không đọc được.</summary>
    private static string? ReadBundleValue(string bundle, string key)
    {
        try
        {
            using var reader = XmlReader.Create(
                Path.Combine(bundle, "Contents", "Info.plist"),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            return XDocument.Load(reader).Root?.Element("dict")?.Elements("key")
                .FirstOrDefault(element => element.Value == key)?.ElementsAfterSelf().FirstOrDefault() is { Name.LocalName: "string" } value
                ? value.Value
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    private const int WriteAccess = 2;

    [DllImport("libc", SetLastError = true)]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
