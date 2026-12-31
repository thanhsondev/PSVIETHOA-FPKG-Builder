using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Máy chủ HTTP trên loopback. Tệp thưa có phần đầu chứa dữ liệu và các vùng trống dùng chung một trang toàn số 0.</summary>
internal sealed class PkgLinkServer : IAsyncDisposable
{
    internal sealed record Request(string Path, long Start, long Last, Dictionary<string, string> Headers);

    internal sealed record Reply(int Status = 206, string? Location = null, string? Page = null, int? DropAfter = null,
        long? Total = null, string ETag = "v1", string Modified = "Tue, 02 Jan 2024 01:23:45 GMT", string Extra = "",
        long? WrongStart = null, int StallMs = 0, int Rate = 0);

    private static readonly byte[] Page = new byte[64 << 10];
    private readonly byte[] _data;
    private readonly long _size;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private readonly List<Task> _clients = [];
    private long _bytes;
    private int _active, _peak;

    internal PkgLinkServer(byte[] data, long? size = null)
    {
        _data = data;
        _size = size ?? data.LongLength;
        // Cổng được dùng lại: đừng để những gì học ở bài thử trước dính sang bài này.
        PkgLinkHttp.ForgetPaces();
        PkgLinkCache.ForgetHosts();
        for (var port = 19199; ; port--)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                _listener.Start();
                Url = $"http://127.0.0.1:{port}";
                break;
            }
            catch (SocketException) when (port > 19145)
            {
                _listener.Stop();
            }
        }
        _server = ListenAsync(_stop.Token);
    }

    internal string Url { get; }
    internal string Link => Url + "/test.pkg";
    internal long Bytes => Interlocked.Read(ref _bytes);
    internal int Peak => Volatile.Read(ref _peak);
    internal int Rate { get; set; }

    /// <summary>Mỗi yêu cầu phải đợi chừng này mới có byte đầu, như các kho tệp thật.</summary>
    internal int FirstByteMs { get; set; }

    /// <summary>Kết nối thứ mấy trở đi thì bị từ chối, và từ chối bằng gì.</summary>
    internal (int Connections, Reply Reply)? Most { get; set; }
    internal ConcurrentQueue<Request> Requests { get; } = new();
    internal Func<Request, Reply> Answer { get; set; } = _ => new();

    private async Task ListenAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _clients.Add(ServeAsync(client, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                if (await reader.ReadLineAsync(ct) is not { } line)
                {
                    return;
                }
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(ct) is { Length: > 0 } h)
                {
                    var parts = h.Split(':', 2);
                    headers.Add(parts[0], parts[1].Trim());
                }
                var range = RangeHeaderValue.Parse(headers["Range"]).Ranges.Single();
                var request = new Request(line.Split(' ')[1], range.From!.Value, range.To!.Value, headers);
                Requests.Enqueue(request);
                var active = Interlocked.Increment(ref _active);
                int peak;
                do
                {
                    peak = Peak;
                } while (active > peak && Interlocked.CompareExchange(ref _peak, active, peak) != peak);
                try
                {
                    if (FirstByteMs > 0)
                    {
                        await Task.Delay(FirstByteMs, ct);
                    }

                    await SendAsync(stream, request, Most is { } most && active > most.Connections ? most.Reply : Answer(request), ct);
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // Máy khách có thể cắt kết nối khi gặp lỗi hoặc huỷ tải.
            }
        }
    }

    private async Task SendAsync(NetworkStream stream, Request request, Reply reply, CancellationToken ct)
    {
        var size = reply.Total ?? _size;
        var start = reply.Status == 206 ? request.Start : 0;
        var end = reply.Status == 206 ? Math.Min(request.Last + 1, size) : reply.Status == 200 ? size : 0;
        var page = reply.Page == null ? null : Encoding.UTF8.GetBytes(reply.Page);
        var length = page?.Length ?? end - start;
        var header = new StringBuilder();
        header.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {reply.Status} Test\r\nConnection: close\r\nContent-Length: {length}\r\n");
        if (page != null)
        {
            header.Append("Content-Type: text/html; charset=UTF-8\r\n");
        }
        if (reply.Location != null)
        {
            header.Append("Location: ").Append(reply.Location).Append("\r\n");
        }
        if (reply.Status == 206)
        {
            header.Append(CultureInfo.InvariantCulture, $"Content-Range: bytes {reply.WrongStart ?? start}-{end - 1}/{size}\r\n");
            header.Append("ETag: \"").Append(reply.ETag).Append("\"\r\nLast-Modified: ").Append(reply.Modified).Append("\r\n");
        }
        header.Append(reply.Extra).Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()), ct);
        if (reply.StallMs > 0)
        {
            await Task.Delay(reply.StallMs, ct);
        }
        if (page != null)
        {
            await stream.WriteAsync(page, ct);
            return;
        }

        var watch = Stopwatch.StartNew();
        end = Math.Min(end, start + (reply.DropAfter ?? length));
        for (var pos = start; pos < end;)
        {
            var count = (int)Math.Min(Page.Length, end - pos);
            var data = pos < _data.Length ? _data.AsMemory((int)pos, Math.Min(count, _data.Length - (int)pos)) : Page.AsMemory(0, count);
            if ((reply.Rate > 0 ? reply.Rate : Rate) is > 0 and var rate)
            {
                var left = TimeSpan.FromSeconds((double)(pos + data.Length - start) / rate) - watch.Elapsed;
                if (left > TimeSpan.Zero)
                {
                    await Task.Delay(left, ct);
                }
            }
            await stream.WriteAsync(data, ct);
            pos += data.Length;
            Interlocked.Add(ref _bytes, data.Length);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _server;
        _listener.Stop();
        await Task.WhenAll(_clients);
        _stop.Dispose();
    }
}
