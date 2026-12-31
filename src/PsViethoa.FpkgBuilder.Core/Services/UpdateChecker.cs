using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Kết quả kiểm tra bản mới trên GitHub Releases.</summary>
/// <param name="AssetSha256">SHA-256 (64 ký tự hex thường) mà GitHub công bố cho tệp tải; null = không có hoặc sai dạng — khi đó không bao giờ tự cài.</param>
public sealed record UpdateInfo(
    string LatestVersion,
    string TagName,
    string ReleaseUrl,
    string? AssetName,
    string? AssetUrl,
    long AssetSize,
    DateTimeOffset? PublishedAt,
    bool IsNewer,
    string? AssetSha256 = null);

/// <summary>
/// Kiểm tra bản mới qua GitHub API (releases/latest): chỉ báo phiên bản mới, đường dẫn tải và SHA-256 của tệp cho đúng nền tảng
/// (macOS Apple Silicon / Intel, Windows x64, Linux x64 / arm64). Việc tải và cài do <see cref="AppUpdater"/> làm.
/// </summary>
public static class UpdateChecker
{
    public const string Repository = "thanhsondev/PSVIETHOA-FPKG-Builder";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases";
    public const string LatestApi = "https://api.github.com/repos/" + Repository + "/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PSVIETHOA-FPKG-Builder", "2"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    /// <summary>Đoạn tên tệp phát hành cho nền tảng hiện tại (khớp tên zip trên Releases).</summary>
    public static string PlatformAssetHint()
    {
        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "macOS-AppleSilicon" : "macOS-Intel";
        }

        if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "Linux-arm64" : "Linux-x64";
        }

        return OperatingSystem.IsWindows() ? "Windows-x64" : string.Empty;
    }

    /// <summary>
    /// Tên riêng của gói mà bản macOS tự tải khi cập nhật, từ 4.0.0. Các bản tới 3.4.0 chỉ mở liên kết tải trong trình duyệt và chọn tệp có "macOS-AppleSilicon" với đuôi .zip: gói .zip mang tên này thì chúng
    /// không thấy, và đưa cho người dùng bộ cài .dmg. Bản phát hành đặt tên theo lối cũ vẫn cập nhật được.
    /// </summary>
    private static string? MacUpdateName(string platformAssetHint) => platformAssetHint switch
    {
        "macOS-AppleSilicon" => "Update-Mac-AppleSilicon",
        "macOS-Intel" => "Update-Mac-Intel",
        _ => null,
    };

    /// <summary>
    /// Đoạn tên tệp ưu tiên trong số các tệp khớp nền tảng: bản cài bằng Setup.exe (có Uninstall.exe cạnh ứng dụng) thì lấy
    /// "-Setup.exe" để cập nhật cũng qua bộ cài; bản portable/macOS lấy ".zip".
    /// </summary>
    public static string PreferredAssetToken()
    {
        if (OperatingSystem.IsWindows() && IsInstalledViaSetup)
        {
            return "Setup";
        }

        return OperatingSystem.IsLinux() ? ".tar.gz" : ".zip";
    }

    /// <summary>Ứng dụng được cài bằng bộ cài Windows (Uninstall.exe nằm cạnh tệp thực thi).</summary>
    public static bool IsInstalledViaSetup
    {
        get
        {
            try
            {
                return OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "Uninstall.exe"));
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <param name="apiUrl">Địa chỉ JSON khác <see cref="LatestApi"/> (kiểm thử với máy chủ trên máy này); null = GitHub.</param>
    public static async Task<UpdateInfo> CheckAsync(string currentVersion, string platformAssetHint, CancellationToken cancellationToken, string? preferredToken = null, string? apiUrl = null)
    {
        string json;
        try
        {
            json = await Http.GetStringAsync(apiUrl ?? LatestApi, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException)
        {
            throw new InvalidOperationException(Loc.F("Update.Network", ex.Message), ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(Loc.F("Update.Network", Loc.T("Update.Timeout")), ex);
        }

        return Parse(json, currentVersion, platformAssetHint, preferredToken);
    }

    /// <summary>
    /// Đọc JSON của GitHub releases/latest (tách ra để kiểm thử không cần mạng). Trong các tệp khớp <paramref name="platformAssetHint"/>,
    /// ưu tiên tệp chứa <paramref name="preferredToken"/> (Setup.exe hay .zip); không có thì lấy tệp khớp đầu tiên.
    /// </summary>
    public static UpdateInfo Parse(string json, string currentVersion, string platformAssetHint, string? preferredToken = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tagElement) || tagElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException(Loc.T("Update.BadResponse"));
        }

        var tag = tagElement.GetString() ?? string.Empty;
        // Giữ hậu tố bản thử ("2.2.0-test3") để hiển thị và so sánh; bỏ hậu tố thì bản thử tự thấy chính nó là "bản mới".
        var latest = tag.Trim().TrimStart('v', 'V');
        var url = root.TryGetProperty("html_url", out var htmlUrl) && htmlUrl.ValueKind == JsonValueKind.String ? htmlUrl.GetString()! : ReleasesPage;
        DateTimeOffset? published = root.TryGetProperty("published_at", out var publishedAt) && publishedAt.ValueKind == JsonValueKind.String &&
                                    publishedAt.TryGetDateTimeOffset(out var stamp)
            ? stamp
            : null;

        string? assetName = null, assetUrl = null, assetSha256 = null;
        long assetSize = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            static string NameOf(JsonElement asset) => asset.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
            if (MacUpdateName(platformAssetHint) is { } own &&
                assets.EnumerateArray().Any(asset => NameOf(asset).Contains(own, StringComparison.OrdinalIgnoreCase) && NameOf(asset).EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            {
                platformAssetHint = own;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var name = NameOf(asset);
                if (platformAssetHint.Length == 0 || !name.Contains(platformAssetHint, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Không chọn tệp kiểm tra như .zip.sha256 chỉ vì tên chứa đuôi gói.
                var preferred = preferredToken switch
                {
                    ".zip" or ".tar.gz" => name.EndsWith(preferredToken, StringComparison.OrdinalIgnoreCase),
                    "Setup" => name.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase),
                    _ => !string.IsNullOrEmpty(preferredToken) && name.Contains(preferredToken, StringComparison.OrdinalIgnoreCase),
                };
                if (assetName != null && !preferred)
                {
                    continue;
                }

                assetName = name;
                assetUrl = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                assetSize = asset.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var value) ? value : 0;
                assetSha256 = asset.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String ? ParseSha256(dg.GetString()) : null;
                if (preferred || string.IsNullOrEmpty(preferredToken))
                {
                    break;
                }
            }
        }

        return new UpdateInfo(latest, tag, url, assetName, assetUrl, assetSize, published, IsNewer(tag, currentVersion), assetSha256);
    }

    /// <summary>
    /// Trường "digest" của GitHub ("sha256:" + 64 ký tự hex) → 64 ký tự hex thường. Thuật toán khác, thiếu ký tự hay có ký tự lạ → null:
    /// tệp đó coi như không có gì để đối chiếu.
    /// </summary>
    public static string? ParseSha256(string? digest)
    {
        const string prefix = "sha256:";
        if (digest == null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hex = digest[prefix.Length..];
        return hex.Length == 64 && hex.All(char.IsAsciiHexDigit) ? hex.ToLowerInvariant() : null;
    }

    /// <summary>"v2.1.4" / "2.1.4+abc" → "2.1.4".</summary>
    public static string NormalizeVersion(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var cut = trimmed.IndexOfAny(['+', '-', ' ']);
        return cut >= 0 ? trimmed[..cut] : trimmed;
    }

    /// <summary>
    /// Bản mới hơn khi số phiên bản lớn hơn; cùng số thì bản chính thức (không hậu tố) mới hơn bản thử ("2.2.0-test3" → "2.2.0"),
    /// và giữa hai bản thử so hậu tố theo thứ tự chữ/số tự nhiên ("test2" < "test3" < "test10").
    /// </summary>
    public static bool IsNewer(string latest, string current)
    {
        if (!Version.TryParse(NormalizeVersion(latest), out var a) || !Version.TryParse(NormalizeVersion(current), out var b))
        {
            return false;
        }

        var comparison = Pad(a).CompareTo(Pad(b));
        if (comparison != 0)
        {
            return comparison > 0;
        }

        var latestSuffix = PrereleaseSuffix(latest);
        var currentSuffix = PrereleaseSuffix(current);
        if (latestSuffix.Length == 0)
        {
            return currentSuffix.Length > 0;
        }

        return currentSuffix.Length > 0 && CompareNatural(latestSuffix, currentSuffix) > 0;
    }

    /// <summary>Hai chuỗi chỉ cùng một phiên bản ("v3.5" = "3.5.0", "3.5.0+abc" = "3.5.0"; "3.5.0-test1" khác "3.5.0"). Không đọc được thì false.</summary>
    public static bool IsSameVersion(string a, string b) =>
        Version.TryParse(NormalizeVersion(a), out var left) && Version.TryParse(NormalizeVersion(b), out var right) &&
        Pad(left).Equals(Pad(right)) && string.Equals(PrereleaseSuffix(a), PrereleaseSuffix(b), StringComparison.Ordinal);

    /// <summary>Phần sau dấu '-' của "v2.2.0-test3" ("test3"); rỗng với bản chính thức. Metadata sau '+' bị bỏ.</summary>
    private static string PrereleaseSuffix(string text)
    {
        var trimmed = text.Trim();
        var plus = trimmed.IndexOf('+');
        if (plus >= 0)
        {
            trimmed = trimmed[..plus];
        }

        var dash = trimmed.IndexOf('-');
        return dash >= 0 ? trimmed[(dash + 1)..].Trim().ToLowerInvariant() : string.Empty;
    }

    private static int CompareNatural(string left, string right)
    {
        var i = 0;
        var j = 0;
        while (i < left.Length && j < right.Length)
        {
            if (char.IsAsciiDigit(left[i]) && char.IsAsciiDigit(right[j]))
            {
                var startI = i;
                var startJ = j;
                while (i < left.Length && char.IsAsciiDigit(left[i])) i++;
                while (j < right.Length && char.IsAsciiDigit(right[j])) j++;
                var a = left.AsSpan(startI, i - startI).TrimStart('0');
                var b = right.AsSpan(startJ, j - startJ).TrimStart('0');
                var numberComparison = a.Length == b.Length ? a.SequenceCompareTo(b) : a.Length.CompareTo(b.Length);
                if (numberComparison != 0)
                {
                    return numberComparison;
                }

                continue;
            }

            var charComparison = left[i].CompareTo(right[j]);
            if (charComparison != 0)
            {
                return charComparison;
            }

            i++;
            j++;
        }

        return (left.Length - i).CompareTo(right.Length - j);
    }

    private static Version Pad(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));
}
