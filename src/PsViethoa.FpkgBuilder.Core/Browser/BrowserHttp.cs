using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PsViethoa.FpkgBuilder.Core.Browser;

/// <summary>Mỗi kết nối chỉ được gửi một POST có Content-Length trên IPv4 loopback. Không có CORS hoặc chuyển hướng.</summary>
internal sealed class BrowserHttp : IDisposable
{
    internal const string ChromiumOrigin = "chrome-extension://fceglnhcpepcnbeoablfjffbgnfigjfj";
    private const string Firefox = "moz-extension://";
    private const int MaxBody = 32768;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(16);
    private readonly TcpListener _listener;
    internal int Port { get; }

    internal sealed record Request(int Port, string Path, string Origin, string Authorization, string Body)
    {
        public override string ToString() => Path;
    }

    internal readonly record struct Response(int Status, object? Data = null);

    private BrowserHttp(TcpListener listener, Func<Request, CancellationToken, Task<Response>> handle)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = ListenAsync(handle, _stop.Token);
    }

    /// <summary>Cổng đầu của dãy thử. Bộ kiểm thử đổi sang cổng riêng, bản chạy thật dùng 19700.</summary>
    internal static int FirstPort { get; set; } = 19700;

    internal static BrowserHttp? Start(Func<Request, CancellationToken, Task<Response>> handle)
    {
        for (var port = FirstPort; port < FirstPort + 4; port++)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start(16);
                return new(listener, handle);
            }
            catch (SocketException)
            {
                listener.Stop();
            }
        }
        return null;
    }

    private async Task ListenAsync(Func<Request, CancellationToken, Task<Response>> handle, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = ServeAsync(client, handle, ct);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client, Func<Request, CancellationToken, Task<Response>> handle, CancellationToken ct)
    {
        try
        {
            using var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            Response response;
            try
            {
                var request = await ReadAsync(stream, timeout.Token).ConfigureAwait(false);
                timeout.CancelAfter(TimeSpan.FromSeconds(request.Path == "/pair" ? 60 : 3));
                response = await handle(request, timeout.Token).ConfigureAwait(false);
            }
            catch (HttpError ex) { response = new(ex.Status); }
            catch (OperationCanceledException) { response = new(408); }
            catch (Exception) { response = new(400); }

            var json = response.Status == 204 ? [] : JsonSerializer.SerializeToUtf8Bytes(response.Data ?? new { });
            var header = $"HTTP/1.1 {response.Status} Result\r\nConnection: close\r\nCache-Control: no-store\r\n" +
                (response.Status == 204 ? "\r\n" : $"Content-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
            await stream.WriteAsync(json, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Tắt ứng dụng hoặc trình duyệt đã tiếp tục tải.
        }
        finally
        {
            client.Dispose();
            _slots.Release();
        }
    }

    private sealed class HttpError(int status) : Exception
    {
        public int Status { get; } = status;
    }

    private async Task<Request> ReadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int count = 0, end;
        while (true)
        {
            if (count == buffer.Length)
            {
                throw new HttpError(431);
            }
            var read = await stream.ReadAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new HttpError(400);
            }
            var from = Math.Max(0, count - 3);
            count += read;
            end = buffer.AsSpan(from, count - from).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                end += from;
                break;
            }
        }

        var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        // Tiện ích chuyển lượt mở một tệp gói tới đây thay cho lượt tải. "Không có gì" thì trình duyệt giữ nguyên trang đang xem.
        if (lines[0] == "GET /caught HTTP/1.1")
        {
            throw new HttpError(204);
        }

        if (lines[0].Split(' ') is not ["POST", var path, "HTTP/1.1"] || path is not ("/pair" or "/status" or "/link"))
        {
            throw new HttpError(404);
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.Any(char.IsControl) || line[..colon].Contains(' ')
                || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()))
            {
                throw new HttpError(400);
            }
        }
        if (headers.GetValueOrDefault("Host") != $"127.0.0.1:{Port}"
            || headers.GetValueOrDefault("Origin") is not { } origin
            || origin != ChromiumOrigin && !(origin.StartsWith(Firefox, StringComparison.Ordinal)
                && origin.Length == Firefox.Length + 36 && Guid.TryParseExact(origin[Firefox.Length..], "D", out _)))
        {
            throw new HttpError(403);
        }
        if (headers.ContainsKey("Transfer-Encoding") || headers.ContainsKey("Content-Encoding")
            || headers.GetValueOrDefault("Content-Type") != "application/json"
            || !int.TryParse(headers.GetValueOrDefault("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            throw new HttpError(400);
        }
        if (length > MaxBody)
        {
            throw new HttpError(413);
        }
        if (!headers.TryGetValue("Authorization", out var auth))
        {
            throw new HttpError(401);
        }

        var body = new byte[length];
        var copied = count - end - 4;
        if (copied > length)
        {
            throw new HttpError(400);
        }
        buffer.AsSpan(end + 4, copied).CopyTo(body);
        await stream.ReadExactlyAsync(body.AsMemory(copied), ct).ConfigureAwait(false);
        return new(Port, path, origin, auth, new UTF8Encoding(false, true).GetString(body));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
