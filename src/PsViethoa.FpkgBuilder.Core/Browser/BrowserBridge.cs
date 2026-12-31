using System.IO;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Ps5;
using static PsViethoa.FpkgBuilder.Core.Browser.BrowserHttp;

namespace PsViethoa.FpkgBuilder.Core.Browser;

public enum BrowserBridgeState { Off, Waiting, Connected }
public enum BrowserLinkState { Pending, Accepted, Rejected }
public sealed record PairedBrowser(string Id, string Name, DateTimeOffset LastContact, string Version = "");

public sealed class PairingRequest(string browserName)
{
    public string BrowserName { get; } = browserName;
    internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Allow() => Decision.TrySetResult(true);
    public void Deny() => Decision.TrySetResult(false);
}

/// <summary>Nhận liên kết cho trang Cài đặt. Không có quyền khởi động trình cài hoặc thao tác với máy PS5.</summary>
public sealed class BrowserBridge : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 4, AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
    };
    private readonly Lock _gate = new();
    private readonly BrowserPairings _pairs;
    private readonly List<CaughtLink> _pending = [];
    private readonly Dictionary<Guid, BrowserLinkState> _linkStates = [];
    private BrowserHttp? _http;
    private Timer? _expiry;
    private bool _pairing;
    private DateTimeOffset _started;
    public string Version { get; }

    public static BrowserBridge Current { get; private set; } = null!;
    public static void Initialize(string dataDirectory, string? version = null) => Current = new(dataDirectory, version);

    public BrowserBridge(string dataDirectory, string? version = null)
    {
        Version = BrowserExtension.NormalizeVersion(version);
        Extension = new(dataDirectory, Version);
        _pairs = new(dataDirectory);
        // Khi thư mục tiện ích đã tồn tại, thay bản mới trước khi trình duyệt nạp nó.
        if (Directory.Exists(Extension.Folder) || Directory.Exists(Extension.FirefoxFolder))
        {
            try { Extension.Extract(); } catch (Exception) { }
        }
    }

    public BrowserExtension Extension { get; }

    public BrowserBridgeState State
    {
        get
        {
            lock (_gate)
            {
                if (_http == null)
                {
                    return BrowserBridgeState.Off;
                }
                var cutoff = DateTimeOffset.UtcNow.AddSeconds(-100);
                return _pairs.Browsers.Any(b => b.LastContact >= _started && b.LastContact > cutoff)
                    ? BrowserBridgeState.Connected : BrowserBridgeState.Waiting;
            }
        }
    }

    public int? Port { get { lock (_gate) { return _http?.Port; } } }
    public IReadOnlyList<PairedBrowser> Browsers { get { lock (_gate) { return _pairs.Browsers; } } }

    /// <summary>Các sự kiện có thể đến từ luồng nền. Giao diện cần chuyển về luồng UI.</summary>
    public event Action? StateChanged;
    public event Action<CaughtLink>? LinkCaught;
    public event Action<PairingRequest>? PairingRequested;

    public bool Start()
    {
        lock (_gate)
        {
            if (_http != null)
            {
                return true;
            }
            _started = DateTimeOffset.UtcNow;
            _http = BrowserHttp.Start(HandleAsync);
            if (_http == null)
            {
                return false;
            }
            _expiry = new Timer(_ => StateChanged?.Invoke());
        }
        StateChanged?.Invoke();
        return true;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_http == null)
            {
                return;
            }
            _http.Dispose();
            _http = null;
            _expiry?.Dispose();
            _expiry = null;
            if (_pairs.Browsers.Length != 0)
            {
                _pairs.Save();
            }
        }
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        Stop();
        lock (_gate) { _pending.Clear(); }
    }

    public bool Revoke(string id)
    {
        lock (_gate)
        {
            if (!_pairs.Revoke(id))
            {
                return false;
            }
        }
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Ghi kết quả đọc đầu gói để tiện ích biết có cần tải lại bản gốc không.</summary>
    public void SetLinkResult(CaughtLink link, bool accepted)
    {
        lock (_gate)
        {
            if (_linkStates.ContainsKey(link.CatchId))
            {
                _linkStates[link.CatchId] = accepted ? BrowserLinkState.Accepted : BrowserLinkState.Rejected;
            }
        }
    }

    /// <summary>null khi app không biết lượt này (đã mở lại từ lúc bắt): tiện ích trả lượt tải về cho trình duyệt thay vì đợi mãi.</summary>
    public BrowserLinkState? GetLinkState(Guid id)
    {
        lock (_gate) { return _linkStates.TryGetValue(id, out var state) ? state : null; }
    }

    /// <summary>Địa chỉ hệ điều hành không được mang cookie, thông tin đăng nhập hay lệnh cài.</summary>
    public bool HandleAddress(string address)
    {
        const string prefix = "psviethoa://install?url=";
        const string withSlash = "psviethoa://install/?url=";
        var start = address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? prefix.Length
            : address.StartsWith(withSlash, StringComparison.OrdinalIgnoreCase) ? withSlash.Length : 0;
        if (start == 0 || address.Length > 49177 || address.AsSpan(start).ContainsAny('&', '#') || address.Any(char.IsControl))
        {
            return false;
        }
        var url = Uri.UnescapeDataString(address[start..]);
        return CaughtLink.IsAddress(url) && Offer(new(url));
    }

    /// <summary>Đăng ký LinkCaught trước, rồi lấy các liên kết đã đến trước khi giao diện sẵn sàng.</summary>
    public IReadOnlyList<CaughtLink> DrainPendingLinks()
    {
        lock (_gate)
        {
            var pending = _pending.ToArray();
            _pending.Clear();
            return pending;
        }
    }

    private bool Offer(CaughtLink link)
    {
        Action<CaughtLink>? receive;
        lock (_gate)
        {
            receive = LinkCaught;
            if (receive == null)
            {
                if (_pending.Count >= 64)
                {
                    return false;
                }
                _pending.Add(link);
                return true;
            }
        }
        receive(link);
        return true;
    }

    private sealed class Message
    {
        public required string Url { get; init; }
        public string? FileName { get; init; }
        public long? Size { get; init; }
        public string? PageTitle { get; init; }
        public string? PageHost { get; init; }
        public Dictionary<string, string>? Headers { get; init; }
        public bool Automatic { get; init; }
    }

    private async Task<Response> HandleAsync(Request request, CancellationToken ct)
    {
        if (request.Path == "/pair")
        {
            return await PairAsync(request, ct).ConfigureAwait(false);
        }

        (string Id, string Proof)? auth;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            auth = _pairs.Authenticate(request);
        }
        if (auth == null)
        {
            return new(401);
        }
        Contact();
        if (request.Path == "/link")
        {
            var input = JsonSerializer.Deserialize<Message>(request.Body, Json)!;
            var link = new CaughtLink(input.Url, input.FileName, input.Size, input.PageTitle, input.PageHost, input.Headers)
                { Automatic = input.Automatic, CatchId = Guid.NewGuid() }.Validate();
            // Bắt kiểu IDM trả lời từ tên và cỡ ngay, việc đọc header làm sau trong app.
            var urlName = Path.GetFileName(Uri.UnescapeDataString(new Uri(link.Url).AbsolutePath));
            if (input.Automatic && !CaughtLink.IsPkgName(input.FileName) && !CaughtLink.IsPkgName(urlName))
            {
                return new(422, new { proof = auth.Value.Proof, error = "not-pkg", version = Version });
            }
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!_pairs.Refresh() || !_pairs.Browsers.Any(p => p.Id == auth.Value.Id))
                {
                    return new(401);
                }
                if (input.Automatic)
                {
                    _linkStates[link.CatchId] = BrowserLinkState.Pending;
                }
            }
            if (!Offer(link))
            {
                return new(503);
            }
            return new(200, new { proof = auth.Value.Proof, version = Version, catchId = link.CatchId.ToString("N") });
        }
        if (request.Path == "/status")
        {
            var status = ReadStatus(request.Body);
            if (status.Version is { Length: > 0 })
            {
                lock (_gate) { _pairs.UpdateVersion(auth.Value.Id, status.Version); }
            }
            return new(200, new
            {
                proof = auth.Value.Proof,
                version = Version,
                linkState = status.Id is { } id ? GetLinkState(id)?.ToString().ToLowerInvariant() : null,
            });
        }
        return new(200, new { proof = auth.Value.Proof, version = Version });
    }

    private static (Guid? Id, string? Version) ReadStatus(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var id = root.TryGetProperty("catchId", out var value) && Guid.TryParse(value.GetString(), out var parsed) ? (Guid?)parsed : null;
            var version = root.TryGetProperty("version", out var ver) ? ver.GetString() : null;
            return (id, version);
        }
        catch (JsonException) { return (null, null); }
    }

    private void Contact()
    {
        lock (_gate) { _expiry?.Change(TimeSpan.FromSeconds(101), Timeout.InfiniteTimeSpan); }
        StateChanged?.Invoke();
    }

    // Chỉ thao tác Kết nối trong tiện ích mới đi qua đây. Trình duyệt bị thu hồi không được tự động xin lại.
    private async Task<Response> PairAsync(Request request, CancellationToken ct)
    {
        if (!request.Authorization.StartsWith("Bearer ", StringComparison.Ordinal) || request.Authorization.Length != 71)
        {
            return new(401);
        }
        var secret = Convert.FromHexString(request.Authorization[7..]);
        var pairing = JsonSerializer.Deserialize<Dictionary<string, string>>(request.Body);
        var name = pairing?.GetValueOrDefault("name");
        var version = pairing?.GetValueOrDefault("version") ?? string.Empty;
        if (request.Origin == ChromiumOrigin
                ? name is not ("Chrome" or "Edge" or "Brave" or "Opera" or "Vivaldi" or "Cốc Cốc" or "Chromium")
                : name != "Firefox")
        {
            return new(400);
        }
        var prompt = new PairingRequest(name);
        lock (_gate)
        {
            if (_pairing || _pairs.Browsers.Length >= 32)
            {
                return new(429);
            }
            _pairing = true;
        }
        try
        {
            if (PairingRequested is not { } ask)
            {
                return new(403);
            }
            ask(prompt);
            if (!await prompt.Decision.Task.WaitAsync(ct).ConfigureAwait(false))
            {
                return new(403);
            }
            string? id;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                id = _pairs.Add(request.Origin, name, secret, version);
            }
            if (id == null)
            {
                return new(500);
            }
            Contact();
            return new(200, new { id, version = Version });
        }
        finally
        {
            lock (_gate) { _pairing = false; }
        }
    }
}
