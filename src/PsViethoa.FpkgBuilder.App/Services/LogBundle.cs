using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Gom nhật ký thành một tệp .zip để gửi cho người giúp: nhật ký ứng dụng, error.log, nhật ký các lượt chạy, helper.log của PS5, phiên bản và cài đặt. Mã tài khoản, địa
/// chỉ link và địa chỉ máy được che trước khi ghi; không có cookie hay dữ liệu save nào trong gói.
/// </summary>
public static partial class LogBundle
{
    private const long MaxFile = 4 * 1024 * 1024;

    [GeneratedRegex(@"\b(?:https?|ftp|psviethoa)://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"\b(?:0x)?[0-9a-fA-F]{16}\b")]
    private static partial Regex Account();

    [GeneratedRegex(@"\b\d{1,3}(?:\.\d{1,3}){3}\b")]
    private static partial Regex Address();

    [GeneratedRegex("account|userid|host|console|password|passcode|entitlement|url|cookie|recent", RegexOptions.IgnoreCase)]
    private static partial Regex PrivateSetting();

    public static string Clean(string text) => Address().Replace(Account().Replace(Link().Replace(text, "(link)"), "(16 hex)"), "(ip)");

    /// <param name="helperLog">helper.log vừa đọc từ PS5; null khi không nối được.</param>
    public static void Write(string target, string? helperLog)
    {
        using var file = File.Create(target);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        Add(zip, "versions.txt", Versions());
        Add(zip, "settings.json", Settings());
        AddFile(zip, DebugLog.FilePath, "app.log");
        AddFile(zip, CrashLog.Path, "error.log");
        if (helperLog != null)
        {
            Add(zip, "helper.log", Clean(helperLog));
        }

        if (Directory.Exists(LogHistory.Root))
        {
            foreach (var path in Directory.EnumerateFiles(LogHistory.Root, "*.log", SearchOption.AllDirectories).Where(path => !Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal)))
            {
                AddFile(zip, path, "jobs/" + Path.GetRelativePath(LogHistory.Root, path).Replace('\\', '/'));
            }
        }
    }

    private static string Versions() => string.Join(Environment.NewLine,
        AppInfo.Version + " " + AppInfo.PlatformLabel, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription);

    /// <summary>Cài đặt để biết người dùng bật gì; giá trị của những mục riêng tư chỉ còn "có" hay "không".</summary>
    private static string Settings()
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(SettingsService.Path)) is not JsonObject settings)
            {
                return "{}";
            }

            foreach (var name in settings.Select(pair => pair.Key).Where(name => PrivateSetting().IsMatch(name)).ToList())
            {
                settings[name] = settings[name] is null or JsonArray { Count: 0 } || settings[name]!.ToJsonString() == "\"\"" ? "(empty)" : "(set)";
            }

            return Clean(settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static void AddFile(ZipArchive zip, string path, string name)
    {
        if (!File.Exists(path))
        {
            return;
        }

        // Tệp đang được ghi vẫn đọc được; tệp quá lớn chỉ lấy phần cuối, chỗ có lỗi mới nhất.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(Math.Max(0, stream.Length - MaxFile), SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        Add(zip, name, Clean(reader.ReadToEnd()));
    }
}
