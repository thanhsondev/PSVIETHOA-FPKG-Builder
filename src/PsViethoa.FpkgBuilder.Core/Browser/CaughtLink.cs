using System.Collections.Frozen;
using System.Text.Json.Serialization;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Core.Browser;

/// <summary>Dữ liệu chỉ sống trong hàng đợi. Không đưa địa chỉ đã ký hoặc phiên duyệt web vào nhật ký, JSON.</summary>
public sealed record CaughtLink(
    [property: JsonIgnore] string Url, string? FileName = null, long? Size = null,
    [property: JsonIgnore] string? PageTitle = null, string? PageHost = null,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? Headers = null)
{
    /// <summary>Mã tạm của lượt bắt, chỉ sống trong bộ nhớ của app và tiện ích.</summary>
    [JsonIgnore]
    public Guid CatchId { get; init; } = Guid.NewGuid();

    /// <summary>Lượt này đến từ bắt tải tự động, không phải nút gửi trong popup.</summary>
    [JsonIgnore]
    public bool Automatic { get; init; }

    public DateTimeOffset CaughtAt { get; init; } = DateTimeOffset.UtcNow;
    public override string ToString() => nameof(CaughtLink);

    internal static bool IsAddress(string? url) =>
        url is { Length: > 0 and <= 16384 } && url == url.Trim() && !url.Contains('\\')
        && PkgProbe.IsLink(url) && new Uri(url).UserInfo.Length == 0;

    internal static bool IsFileName(string? name) => name is { Length: > 0 and <= 255 } and not ("." or "..")
        && !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c));

    internal static bool IsPkgName(string? name) => name is { } value && IsFileName(value)
        && value.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase);

    internal CaughtLink Validate()
    {
        if (!IsAddress(Url) || FileName != null && !IsFileName(FileName) || Size < 0
            || PageTitle is { Length: > 512 } || PageTitle?.Any(char.IsControl) == true
            || PageHost != null && (PageHost.Length > 255 || Uri.CheckHostName(PageHost) == UriHostNameType.Unknown))
        {
            throw Invalid();
        }

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Headers ?? FrozenDictionary<string, string>.Empty)
        {
            if (value is not { Length: > 0 and <= 16384 } || value.Any(c => c is < ' ' or > '~')
                || !fields.TryAdd(key, value))
            {
                throw Invalid();
            }

            switch (key.ToLowerInvariant())
            {
                case "cookie":
                case "user-agent":
                    break;
                case "referer" when IsAddress(value):
                    var referer = new Uri(value);
                    // Không chuyển thông tin riêng của trang chứa liên kết cho máy chủ tải khác.
                    fields[key] = referer.GetLeftPart(SameOrigin(referer, new Uri(Url)) ? UriPartial.Path : UriPartial.Authority);
                    break;
                default:
                    throw Invalid();
            }
        }
        return this with { Headers = fields.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase) };

        static InvalidDataException Invalid() => new(Loc.T("Install.LinkInvalid"));
    }

    private static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme && a.IdnHost == b.IdnHost && a.Port == b.Port;

    // Trình duyệt chỉ xác nhận cookie cho đường dẫn ban đầu. Không nới phạm vi khi đổi URL hoặc theo chuyển hướng.
    internal void ApplyHeaders(HttpRequestMessage request)
    {
        var origin = new Uri(Url);
        var target = request.RequestUri!;
        if (!SameOrigin(origin, target) || Headers == null)
        {
            return;
        }

        foreach (var (key, value) in Headers)
        {
            if (!key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || target.AbsolutePath == origin.AbsolutePath)
            {
                // HttpClient đã có UA mặc định của app. Khi tiện ích gửi UA của
                // trình duyệt, thay hẳn giá trị cũ để máy chủ chỉ nhận một UA.
                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.Remove("User-Agent");
                }
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }
    }
}
