using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Browser;

public sealed record InstalledBrowser(string Name, string Steps, string Folder, bool Supported);

/// <summary>Hai thư mục cố định để trình duyệt vẫn tìm được tiện ích sau khi cập nhật ứng dụng.</summary>
public sealed class BrowserExtension(string dataDirectory, string? version = null)
{
    public string Folder { get; } = Path.Combine(dataDirectory, "extension");
    public string FirefoxFolder { get; } = Path.Combine(dataDirectory, "extension-firefox");
    public string Version { get; } = NormalizeVersion(version);

    public static string NormalizeVersion(string? version)
    {
        var value = version;
        if (string.IsNullOrWhiteSpace(value))
        {
            value = typeof(BrowserExtension).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        }

        value = value?.Split('+')[0] ?? "0.0.0";
        return value;
    }

    public static string ManifestVersion(string version)
    {
        var match = Regex.Match(version, @"^(\d+)\.(\d+)\.(\d+)");
        return match.Success ? $"{match.Groups[1].Value}.{match.Groups[2].Value}.{match.Groups[3].Value}" : "0.0.0";
    }

    public bool IsCurrent
    {
        get
        {
            try { return CheckOrWrite(write: false); }
            catch (Exception) { return false; }
        }
    }

    public void Extract()
    {
        try
        {
            CheckOrWrite(write: true);
        }
        catch (Exception)
        {
            throw new IOException(Loc.T("BrowserBridge.ExtractFailed"));
        }
    }

    private bool CheckOrWrite(bool write)
    {
        using var archive = new ZipArchive(typeof(BrowserExtension).Assembly.GetManifestResourceStream("PsViethoa.Browser.zip")!);
        foreach (var entry in archive.Entries.Where(e => e.Name.Length > 0))
        {
            using var stream = entry.Open();
            var data = new byte[entry.Length];
            stream.ReadExactly(data);
            if (entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || entry.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                || entry.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                || entry.Name.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
            {
                data = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data)
                    .Replace("__PSVIETHOA_VERSION__", ManifestVersion(Version), StringComparison.Ordinal)
                    .Replace("__PSVIETHOA_VERSION_NAME__", Version, StringComparison.Ordinal)
                    .Replace("__PSVIETHOA_EXTENSION_VERSION__", Version, StringComparison.Ordinal));
            }
            foreach (var folder in new[] { Folder, FirefoxFolder })
            {
                if (entry.FullName == (folder == Folder ? "manifest.firefox.json" : "manifest.json"))
                {
                    continue;
                }
                var relative = entry.FullName == "manifest.firefox.json" ? "manifest.json" : entry.FullName;
                var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!write)
                {
                    if (!File.Exists(path) || new FileInfo(path).Length != data.Length
                        || !File.ReadAllBytes(path).AsSpan().SequenceEqual(data))
                    {
                        return false;
                    }
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(temp, data);
                    File.Move(temp, path, true);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
        }
        return true;
    }

    private sealed record Product(string Name, string Extensions, string Mac, string Windows, string Linux);

    private static readonly Product[] Products =
    [
        new("Chrome", "chrome://extensions", "Google Chrome", @"Google\Chrome\Application\chrome.exe", "google-chrome|google-chrome-stable"),
        new("Edge", "edge://extensions", "Microsoft Edge", @"Microsoft\Edge\Application\msedge.exe", "microsoft-edge|microsoft-edge-stable"),
        new("Brave", "brave://extensions", "Brave Browser", @"BraveSoftware\Brave-Browser\Application\brave.exe", "brave-browser|brave"),
        new("Opera", "opera://extensions", "Opera", @"Programs\Opera\opera.exe|Opera\opera.exe", "opera"),
        new("Vivaldi", "vivaldi://extensions", "Vivaldi", @"Vivaldi\Application\vivaldi.exe", "vivaldi|vivaldi-stable"),
        new("Cốc Cốc", "coccoc://extensions", "Cốc Cốc|CocCoc", @"CocCoc\Browser\Application\browser.exe", "coccoc|coccoc-browser"),
        new("Chromium", "chrome://extensions", "Chromium", @"Chromium\Application\chrome.exe", "chromium|chromium-browser"),
        new("Firefox", "", "Firefox", @"Mozilla Firefox\firefox.exe", "firefox|firefox-esr"),
        new("Safari", "", "Safari", "", ""),
    ];

    public IReadOnlyList<InstalledBrowser> InstalledBrowsers() =>
        Products.Where(IsInstalled).Select(p => new InstalledBrowser(p.Name, p.Name switch
        {
            "Safari" => Loc.T("BrowserBridge.Safari"),
            "Firefox" => Loc.F("BrowserBridge.Firefox", FirefoxFolder),
            _ => Loc.F("BrowserBridge.Chromium", p.Extensions, Folder),
        }, p.Name switch { "Safari" => "", "Firefox" => FirefoxFolder, _ => Folder }, p.Name != "Safari")).ToList();

    private static bool IsInstalled(Product p)
    {
        if (OperatingSystem.IsMacOS())
        {
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return p.Mac.Split('|').Any(name => Directory.Exists("/Applications/" + name + ".app")
                || Directory.Exists("/System/Applications/" + name + ".app")
                || Directory.Exists(Path.Combine(user, "Applications", name + ".app")));
        }
        if (OperatingSystem.IsWindows() && p.Windows.Length > 0)
        {
            var folders = new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86 };
            foreach (var file in p.Windows.Split('|'))
            {
                if (folders.Any(f => File.Exists(Path.Combine(Environment.GetFolderPath(f), file))))
                {
                    return true;
                }
                if (p.Name == "Chromium")
                {
                    continue;
                }
                try
                {
                    var key = @"\Software\Microsoft\Windows\CurrentVersion\App Paths\" + Path.GetFileName(file);
                    if (File.Exists(Registry.GetValue(@"HKEY_CURRENT_USER" + key, "", null) as string)
                        || File.Exists(Registry.GetValue(@"HKEY_LOCAL_MACHINE" + key, "", null) as string))
                    {
                        return true;
                    }
                }
                catch (Exception) { }
            }
        }
        return OperatingSystem.IsLinux() && p.Linux.Length > 0
            && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathRooted).Any(dir => p.Linux.Split('|').Any(exe => File.Exists(Path.Combine(dir, exe))));
    }
}
