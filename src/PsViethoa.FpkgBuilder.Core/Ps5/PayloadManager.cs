using System.Globalization;
using System.Net.Sockets;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Helper trong Payload Manager của một PS5.</summary>
/// <param name="Manager">Phiên bản Payload Manager.</param>
/// <param name="Stored">Bản helper đang lưu ("3.5.0"); rỗng khi có tệp nhưng tên không ghi phiên bản, null khi chưa lưu.</param>
/// <param name="StartsAtBoot">Helper nằm trong danh sách tự chạy.</param>
/// <param name="BootEnabled">Payload Manager đang bật tự chạy; tắt thì danh sách của nó không có tác dụng.</param>
public sealed record ManagerHelper(string Manager, string? Stored, bool StartsAtBoot, bool BootEnabled);

/// <summary>
/// Payload Manager của itsPLK trên PS5 (cổng 8084): lưu payload trên máy, chạy chúng và tự chạy một danh sách sau mỗi lần jailbreak. Nói chuyện bằng đúng các địa
/// chỉ mà trang web của nó dùng, từ bản 0.6. Ở đây chỉ đụng tới mục mang tên helper; payload, thứ tự và quãng nghỉ của người dùng được giữ nguyên.
/// </summary>
public sealed partial class PayloadManager(string host, int port = PayloadManager.DefaultPort)
{
    public const int DefaultPort = 8084;

    private const string Prefix = "psviethoa-helper";

    /// <summary>Mục của helper trong danh sách tự chạy. Payload Manager đặt tên mục theo tên tệp, bỏ phần phiên bản.</summary>
    private const string Slot = "local/" + Prefix;

    /// <summary>Bản gửi lên chỉ để chạy một lần, xoá ngay sau đó: tên riêng để không đụng bản người dùng đang giữ.</summary>
    private const string OnceSlot = Slot + "-once";

    /// <summary>Loader vừa được thay thì đóng cổng vài giây, payload ngay sau nó trong danh sách không vào được.</summary>
    private const string PauseAfterLoader = "!5000";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        // Máy này nằm trong mạng nhà: không đi vòng qua proxy của hệ thống, không theo chuyển hướng ra chỗ khác.
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromSeconds(20),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 4 << 20,
    };

    private readonly string _base = $"http://{host}:{port}";

    /// <summary>Phiên bản Payload Manager; null khi không có nó ở cổng này.</summary>
    public async Task<string?> VersionAsync(CancellationToken ct = default)
    {
        try
        {
            var text = (await AskAsync(HttpMethod.Get, "/version", null, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false)).Trim();
            return VersionText().IsMatch(text) ? text : null;
        }
        catch (Exception ex) when (ex is IOException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Helper đang ở đâu trong Payload Manager; null khi máy không có Payload Manager.</summary>
    public async Task<ManagerHelper?> LookAsync(CancellationToken ct = default)
    {
        if (await VersionAsync(ct).ConfigureAwait(false) is not { } version)
        {
            return null;
        }

        var stored = await StoredAsync(Slot, ct).ConfigureAwait(false);
        var (enabled, list) = await BootAsync(ct).ConfigureAwait(false);
        return new ManagerHelper(version, stored == null ? null : VersionIn(stored), list.Contains(Slot), enabled);
    }

    /// <summary>
    /// Lưu helper rồi bảo Payload Manager chạy ngay. Payload Manager nạp qua cổng 9021 của chính PS5, nên vẫn được khi loader không nhận payload từ mạng, nhưng không
    /// được khi loader đang đứng. Gọi xong thì đợi helper trả lời rồi <see cref="ForgetAsync"/>.
    /// </summary>
    public async Task LaunchAsync(ReadOnlyMemory<byte> elf, string helperVersion, TimeSpan wait, CancellationToken ct = default)
    {
        await UploadAsync(OnceSlot, elf, helperVersion, ct).ConfigureAwait(false);
        try
        {
            await AskAsync(HttpMethod.Post, "/loadpayload:" + OnceSlot, null, wait, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await ForgetAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Xoá bản đã gửi lên chỉ để chạy một lần. Không xoá được cũng không sao: nó chỉ là một dòng thừa trong danh sách.</summary>
    public async Task ForgetAsync()
    {
        try
        {
            await AskAsync(HttpMethod.Post, "/manage:delete?slot=" + Uri.EscapeDataString(OnceSlot), null, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Payload Manager vừa tắt, hoặc bản đó chưa từng được lưu.
        }
    }

    /// <summary>
    /// Bật: lưu helper vào Payload Manager và thêm vào cuối danh sách tự chạy. Tắt: lấy ra khỏi danh sách rồi xoá bản đã lưu. Danh sách được đọc lại sau khi ghi.
    /// </summary>
    public async Task<ManagerHelper> SetBootAsync(bool on, ReadOnlyMemory<byte> elf, string helperVersion, CancellationToken ct = default)
    {
        if (on)
        {
            await UploadAsync(Slot, elf, helperVersion, ct).ConfigureAwait(false);
        }

        var (_, list) = await BootAsync(ct).ConfigureAwait(false);
        if (list.Contains(Slot) != on)
        {
            var wanted = on ? WithHelper(list) : list.Where(entry => entry != Slot).ToList();
            await AskAsync(HttpMethod.Post, "/set_config", Json("AUTOLOAD_LIST", string.Join(',', wanted)), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!(await BootAsync(ct).ConfigureAwait(false)).List.SequenceEqual(wanted))
            {
                throw new IOException(Loc.T("Manager.Error.List"));
            }
        }

        if (!on && await StoredAsync(Slot, ct).ConfigureAwait(false) != null)
        {
            await AskAsync(HttpMethod.Post, "/manage:delete?slot=" + Uri.EscapeDataString(Slot), null, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }

        return await LookAsync(ct).ConfigureAwait(false) ?? throw new IOException(Loc.F("Manager.Error.Gone", port));
    }

    /// <summary>Thay bản đang lưu bằng bản này. Chỉ gọi khi helper đã được lưu từ trước.</summary>
    public Task UpdateStoredAsync(ReadOnlyMemory<byte> elf, string helperVersion, CancellationToken ct = default) => UploadAsync(Slot, elf, helperVersion, ct);

    /// <summary>Danh sách mới có helper ở cuối. Ngay trước nó là loader thì chèn một quãng nghỉ.</summary>
    internal static List<string> WithHelper(IReadOnlyList<string> list)
    {
        var wanted = list.ToList();
        if (wanted.Count > 0 && wanted[^1].Contains("elfldr", StringComparison.OrdinalIgnoreCase))
        {
            wanted.Add(PauseAfterLoader);
        }

        wanted.Add(Slot);
        return wanted;
    }

    /// <summary>"psviethoa-helper-3.5.0-test8.elf" → "3.5.0-test8"; rỗng khi tên không ghi phiên bản.</summary>
    internal static string VersionIn(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file.Trim());
        return StoredName().Match(name) is { Success: true } match ? match.Groups[1].Value : string.Empty;
    }

    private async Task UploadAsync(string slot, ReadOnlyMemory<byte> elf, string helperVersion, CancellationToken ct)
    {
        if (!ElfLoader.IsElf(elf.Span))
        {
            throw new InvalidDataException(Loc.T("Ps5.Error.NotElf"));
        }

        var name = $"{slot["local/".Length..]}-{helperVersion}.elf";
        // Hỏi trước nó sẽ nằm ở mục nào: sai mục nghĩa là Payload Manager này đặt tên theo cách khác, ghi vào đó có thể đè payload của người dùng.
        if (await CheckAsync(name, ct).ConfigureAwait(false) is var (key, _) && "local/" + key != slot)
        {
            throw new IOException(Loc.T("Manager.Error.Old"));
        }

        using var content = new ReadOnlyMemoryContent(elf);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        await AskAsync(HttpMethod.Post, "/manage:upload?filename=" + Uri.EscapeDataString(name) + "&mode=replace", content, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
    }

    /// <summary>Tên tệp đang nằm ở một mục; null khi mục trống.</summary>
    private async Task<string?> StoredAsync(string slot, CancellationToken ct) => (await CheckAsync(slot["local/".Length..] + ".elf", ct).ConfigureAwait(false)).File;

    private async Task<(string Key, string? File)> CheckAsync(string name, CancellationToken ct)
    {
        using var reply = Parse(await AskAsync(HttpMethod.Get, "/manage:check?filename=" + Uri.EscapeDataString(name), null, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false));
        var root = reply.RootElement;
        if (!root.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String)
        {
            // Trước 0.6 chưa có mục, và danh sách tự chạy ghi theo tên tệp.
            throw new IOException(Loc.T("Manager.Error.Old"));
        }

        var file = root.TryGetProperty("existing", out var existing) && existing.ValueKind == JsonValueKind.Object && existing.TryGetProperty("filename", out var stored) ? stored.GetString() : null;
        return (key.GetString()!, file);
    }

    private async Task<(bool Enabled, List<string> List)> BootAsync(CancellationToken ct)
    {
        using var reply = Parse(await AskAsync(HttpMethod.Get, "/get_config", null, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false));
        var root = reply.RootElement;
        if (!root.TryGetProperty("AUTOLOAD_LIST", out var list) || list.ValueKind != JsonValueKind.String)
        {
            throw new IOException(Loc.T("Manager.Error.Old"));
        }

        return (root.TryGetProperty("AUTOLOAD_ENABLED", out var enabled) && enabled.ValueKind == JsonValueKind.True,
            list.GetString()!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList());
    }

    private static JsonDocument Parse(string text)
    {
        try
        {
            var reply = JsonDocument.Parse(text);
            if (reply.RootElement.ValueKind == JsonValueKind.Object)
            {
                return reply;
            }

            reply.Dispose();
        }
        catch (JsonException)
        {
            // Rơi xuống câu lỗi chung.
        }

        throw new IOException(Loc.T("Manager.Error.Old"));
    }

    private static StringContent Json(string key, string value) =>
        new(JsonSerializer.Serialize(new Dictionary<string, string> { [key] = value }), Encoding.UTF8, "application/json");

    private async Task<string> AskAsync(HttpMethod method, string path, HttpContent? content, TimeSpan wait, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        using var request = new HttpRequestMessage(method, _base + path) { Content = content };
        // Từ 0.6 mọi lệnh thay đổi phải tự khai là không đến từ một trang web lạ.
        request.Headers.Add("X-PLDMGR-Request", "1");
        try
        {
            using var response = await Http.SendAsync(request, limit.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new IOException(path.StartsWith("/loadpayload:", StringComparison.Ordinal)
                    ? Loc.T("Manager.Error.Launch")
                    : Loc.F("Manager.Error.Refused", ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)));
            }

            return text;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException(path.StartsWith("/loadpayload:", StringComparison.Ordinal) ? Loc.T("Manager.Error.Launch") : Loc.F("Manager.Error.Gone", port), ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException)
        {
            throw new IOException(Loc.F("Manager.Error.Gone", port), ex);
        }
    }

    [GeneratedRegex(@"^\d{1,4}(\.\d{1,4}){1,3}[-+.\w]{0,24}$")]
    private static partial Regex VersionText();

    [GeneratedRegex(@"^psviethoa-helper(?:-once)?[-_]v?(\d.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex StoredName();
}
