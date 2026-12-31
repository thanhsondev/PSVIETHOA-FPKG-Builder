using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Chỉ chuyển các kiểu liên kết chia sẻ đã biết. Giữ nguyên đường dẫn và chuỗi truy vấn đã ký của các máy chủ khác.</summary>
internal static class PkgLinkResolver
{
    private const RegexOptions Html = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Tags = new(@"<(?<tag>/?form|input|a)\b[^>]*>", Html);
    private static readonly Regex Attributes = new("""(?<name>[\w-]+)\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s>]+))""", Html);

    internal static Uri Resolve(Uri uri) => uri.IdnHost switch
    {
        "drive.google.com" or "docs.google.com" => GoogleDrive(uri),
        "dropbox.com" or "www.dropbox.com" => Dropbox(uri),
        "1drv.ms" or "onedrive.live.com" => OneDrive(uri),
        "pixeldrain.com" or "www.pixeldrain.com" or "pixeldrain.net" => PixelDrain(uri),
        _ when uri.IdnHost.EndsWith(".sharepoint.com", StringComparison.Ordinal) => OneDrive(uri),
        _ => uri,
    };

    private static Uri GoogleDrive(Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var id = parts is ["file", "d", var fileId, ..] ? fileId : query["id"];
        if (string.IsNullOrEmpty(id) || query["confirm"] != null)
        {
            return uri;
        }
        var key = query["resourcekey"] is { } k ? "&resourcekey=" + Uri.EscapeDataString(k) : "";
        return new Uri("https://drive.usercontent.google.com/download?id=" + Uri.EscapeDataString(id) + "&export=download" + key);
    }

    private static Uri Dropbox(Uri uri) => SetQuery(uri, "dl", "1");

    private static Uri OneDrive(Uri uri)
    {
        if (uri.IdnHost == "onedrive.live.com" && uri.AbsolutePath is "/" or "/redir" or "/view.aspx")
        {
            var values = HttpUtility.ParseQueryString(uri.Query);
            if ((values["resid"] ?? values["id"]) is { } id)
            {
                return SetQuery(new UriBuilder(uri) { Path = "/download" }.Uri, "resid", Uri.EscapeDataString(id));
            }
        }
        return uri.AbsolutePath == "/download" ? uri : SetQuery(uri, "download", "1");
    }

    private static Uri PixelDrain(Uri uri) =>
        uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is ["u", var id]
            ? new UriBuilder(uri) { Path = "/api/file/" + id, Query = "download" }.Uri : uri;

    private static Uri SetQuery(Uri uri, string key, string value)
    {
        var rest = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
        return new UriBuilder(uri) { Query = string.Join('&', rest.Append(key + "=" + value)) }.Uri;
    }

    internal static bool IsLogin(Uri uri) => uri.IdnHost is "accounts.google.com" or "login.live.com" or "login.microsoftonline.com"
        || uri.AbsolutePath.TrimEnd('/').Split('/').Last().ToLowerInvariant() is "login" or "signin" or "sign-in";

    internal static void CheckRestriction(string page, bool denied = false)
    {
        bool Has(string value) => page.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("captcha"))
        {
            throw new InvalidDataException(Loc.T("Install.LinkCaptcha"));
        }
        if (Has("payment required") || Has("premium required") || Has("premium account required"))
        {
            throw new InvalidDataException(Loc.T("Install.LinkPayment"));
        }
        if (denied && NeedsLogin(page))
        {
            throw new InvalidDataException(Loc.T("Install.LinkLogin"));
        }
    }

    internal static Uri FromPage(Uri uri, string page)
    {
        CheckRestriction(page);
        if (page.Contains("link has expired", StringComparison.OrdinalIgnoreCase)
            || page.Contains("url has expired", StringComparison.OrdinalIgnoreCase)
            || page.Contains("expiredtoken", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Loc.T("Install.LinkExpired"));
        }
        var download = uri.IdnHost switch
        {
            "drive.usercontent.google.com" or "drive.google.com" => DriveConfirmation(uri, page),
            "www.mediafire.com" or "mediafire.com" => MediaFire(uri, page),
            _ => null,
        };
        if (download != null)
        {
            return download;
        }
        if (IsLogin(uri) || NeedsLogin(page))
        {
            throw new InvalidDataException(Loc.T("Install.LinkLogin"));
        }
        throw new InvalidDataException(Loc.T("Install.LinkPage"));
    }

    private static bool NeedsLogin(string page)
    {
        bool Has(string value) => page.Contains(value, StringComparison.OrdinalIgnoreCase);
        return Has("sign in") || Has("login") || Has("log in") || Has("request access") || Has("password");
    }

    // Không chạy JavaScript hoặc gửi biểu mẫu tuỳ ý. Chỉ nhận xác nhận tải tệp công khai của Drive.
    private static Uri? DriveConfirmation(Uri uri, string page)
    {
        var inForm = false;
        Uri? action = null;
        var values = new Dictionary<string, string>();
        foreach (Match tag in Tags.Matches(page))
        {
            var type = tag.Groups["tag"].Value.ToLowerInvariant();
            if (inForm && type == "/form")
            {
                break;
            }
            var attrs = ReadAttributes(tag);
            if (type == "form")
            {
                inForm = attrs.GetValueOrDefault("id") == "download-form"
                    && string.Equals(attrs.GetValueOrDefault("method", "get"), "get", StringComparison.OrdinalIgnoreCase);
                if (inForm && Uri.TryCreate(uri, attrs.GetValueOrDefault("action"), out var target)
                    && target is { Scheme: "https", IdnHost: "drive.google.com" or "drive.usercontent.google.com", AbsolutePath: "/uc" or "/download" })
                {
                    action = target;
                }
            }
            else if (inForm && type == "input" && attrs.GetValueOrDefault("name") is "id" or "export" or "confirm" or "uuid" or "at" or "resourcekey"
                && attrs.TryGetValue("value", out var value))
            {
                values[attrs["name"]] = value;
            }
            else if (attrs.GetValueOrDefault("id") == "uc-download-link" && Uri.TryCreate(uri, attrs.GetValueOrDefault("href"), out var href)
                && href is { Scheme: "https", IdnHost: "drive.google.com" or "drive.usercontent.google.com" })
            {
                return href;
            }
        }

        if (action == null || !values.ContainsKey("confirm"))
        {
            return null;
        }
        foreach (var (key, value) in values)
        {
            action = SetQuery(action, key, Uri.EscapeDataString(value));
        }
        return action;
    }

    private static Uri? MediaFire(Uri uri, string page)
    {
        foreach (Match tag in Tags.Matches(page))
        {
            var attrs = ReadAttributes(tag);
            if (attrs.GetValueOrDefault("id") == "downloadButton" && Uri.TryCreate(uri, attrs.GetValueOrDefault("href"), out var target)
                && target.Scheme == "https" && target.IdnHost.EndsWith(".mediafire.com", StringComparison.Ordinal))
            {
                return target;
            }
        }
        return null;
    }

    private static Dictionary<string, string> ReadAttributes(Match tag)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attr in Attributes.Matches(tag.Value))
        {
            result[attr.Groups["name"].Value] = WebUtility.HtmlDecode(attr.Groups["value"].Value);
        }
        return result;
    }
}
