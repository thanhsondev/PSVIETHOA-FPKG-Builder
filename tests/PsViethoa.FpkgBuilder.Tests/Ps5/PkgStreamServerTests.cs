using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed class PkgStreamServerTests
{
    private const string Local = "127.0.0.1";
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };

    private static async Task<HttpResponseMessage> FetchAsync(string url, string? range = null, bool head = false)
    {
        using var query = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, url + "?product=0290&serverIpAddr=127.0.0.1&r=00000004");
        if (range != null)
        {
            query.Headers.TryAddWithoutValidation("Range", range);
        }
        return await Client.SendAsync(query);
    }

    [Theory]
    [InlineData(null, 200, 0, 1048576)]
    [InlineData("bytes=123-456", 206, 123, 334)]
    [InlineData("bytes=0-1048575", 206, 0, 1048576)]
    [InlineData("bytes=1048575-", 206, 1048575, 1)]
    [InlineData("bytes=-123", 206, 1048453, 123)]
    [InlineData("bytes=-3000000", 206, 0, 1048576)]
    [InlineData("bytes=1048500-999999999999999999999", 206, 1048500, 76)]
    [InlineData("bytes=1048576-", 416, 0, 0)]
    [InlineData("bytes=-0", 416, 0, 0)]
    [InlineData("bytes=81-20", 416, 0, 0)]
    [InlineData("bytes=1-2, 3-4", 200, 0, 1048576)]
    public async Task RangesAndExactHeaders(string? range, int status, int start, int length)
    {
        using var file = new TestPackage();
        await using var server = new PkgStreamServer();
        server.Start();
        using var session = server.Serve(file.Read(), Local);
        using var response = await FetchAsync(session.Url, range);
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(length, response.Content.Headers.ContentLength);
        Assert.NotNull(response.Headers.Date);
        Assert.True(response.Content.Headers.LastModified < DateTimeOffset.UtcNow);
        Assert.Contains("bytes", response.Headers.AcceptRanges);
        var expected = status switch
        {
            206 => $"bytes {start}-{start + length - 1}/1048576",
            416 => "bytes */1048576",
            _ => null,
        };
        Assert.Equal(expected, response.Content.Headers.ContentRange?.ToString());
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.True(File.ReadAllBytes(file.Path).AsSpan(start, length).SequenceEqual(body));
        Assert.Equal(length, session.Stats.Covered);
        Assert.Null(session.Failure);
    }

    [Fact]
    public async Task HeadIconAndCrcNeverCountTowardsDelivery()
    {
        using var file = new TestPackage();
        var package = file.Read();
        Assert.Equal(IPAddress.Loopback, PkgStreamServer.LocalAddressFor(Local));
        Assert.Null(PkgStreamServer.LocalAddressFor(""));
        await using var server = new PkgStreamServer();
        using var session = server.Serve(package, Local);
        Assert.EndsWith("/" + package.ContentId + ".pkg", session.Url);
        Assert.InRange(Encoding.UTF8.GetByteCount(session.Url), 1, 127);
        Assert.InRange(Encoding.UTF8.GetByteCount(session.IconUrl!), 1, 127);
        using var head = await FetchAsync(session.Url, head: true);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(package.Size, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        using var partial = await FetchAsync(session.Url, "bytes=8-14", head: true);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal(7, partial.Content.Headers.ContentLength);
        Assert.Empty(await partial.Content.ReadAsByteArrayAsync());
        using var icon = await FetchAsync(session.IconUrl!);
        Assert.Equal("image/png", icon.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TestPackage.Icon, await icon.Content.ReadAsByteArrayAsync());
        using var absent = await FetchAsync(session.Url[..^4] + ".crc");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(0, session.Stats.Covered);

        File.WriteAllBytes(Path.ChangeExtension(file.Path, ".crc"), [7, 8, 9]);
        using var other = server.Serve(package with { Icon = null }, Local);
        Assert.NotEqual(session.Url, other.Url);
        Assert.Null(other.IconUrl);
        using var crc = await FetchAsync(other.Url[..^4] + ".crc");
        Assert.Equal(HttpStatusCode.OK, crc.StatusCode);
        Assert.Equal(new byte[] { 7, 8, 9 }, await crc.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, other.Stats.Covered);
    }

    [Fact]
    public async Task KeepAliveHandlesFragmentedAndPipelinedHeadersThenGone()
    {
        using var file = new TestPackage();
        await using var server = new PkgStreamServer();
        using var session = server.Serve(file.Read(), Local);
        using var socket = new TcpClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await socket.ConnectAsync(IPAddress.Loopback, server.Port, limit.Token);
        var stream = socket.GetStream();
        var path = new Uri(session.Url).AbsolutePath;
        var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\nrange: bytes=0-3\r\n\r\n");
        await stream.WriteAsync(request.AsMemory(0, request.Length - 1), limit.Token);
        await stream.WriteAsync(new byte[] { 10 }.Concat(request).ToArray(), limit.Token);

        async Task<string> ReadHeaderAsync()
        {
            var header = new List<byte>();
            var b = new byte[1];
            while (header.Count < 4 || !header.TakeLast(4).SequenceEqual("\r\n\r\n"u8.ToArray()))
            {
                await stream.ReadExactlyAsync(b, limit.Token);
                header.Add(b[0]);
            }
            return Encoding.ASCII.GetString(header.ToArray());
        }

        for (var i = 0; i < 2; i++)
        {
            Assert.StartsWith("HTTP/1.1 206", await ReadHeaderAsync());
            var bytes = new byte[4];
            await stream.ReadExactlyAsync(bytes, limit.Token);
            Assert.True(bytes.AsSpan().SequenceEqual("\u007fFIH"u8));
        }
        Assert.Equal(2, session.Stats.Requests);
        Assert.Equal(4, session.Stats.Covered);
        session.Dispose();
        await stream.WriteAsync(request, limit.Token);
        Assert.StartsWith("HTTP/1.1 410", await ReadHeaderAsync());
        using var gone = await FetchAsync(session.Url);
        Assert.Equal(HttpStatusCode.Gone, gone.StatusCode);
    }

    [Fact]
    public async Task DisjointAndOverlappingRangesAreExactAcrossSessions()
    {
        using var a = new TestPackage(size: (5 << 20) + 27);
        using var b = new TestPackage("CNT", 0x1A, size: (6 << 20) + 359);
        await using var server = new PkgStreamServer();
        using var first = server.Serve(a.Read(), Local);
        using var second = server.Serve(b.Read(), Local);

        async Task DownloadAsync(ServedPackage session, byte[] data)
        {
            const int piece = 384 * 1024;
            var blocks = Enumerable.Range(0, (data.Length + piece - 1) / piece).Reverse();
            await Parallel.ForEachAsync(blocks, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (index, ct) =>
            {
                var start = Math.Max(0, piece * index - 1024);
                var end = Math.Min(data.Length, piece * (index + 1));
                using var response = await FetchAsync(session.Url, $"bytes={start}-{end - 1}");
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                Assert.True(data.AsSpan(start, end - start).SequenceEqual(bytes));
            });

            // Máy chủ cộng sổ sau khi byte cuối đã rời socket: máy bận thì bên nhận có đủ trước.
            for (var wait = 0; wait < 100 && !session.Stats.IsComplete; wait++)
            {
                await Task.Delay(20);
            }

            Assert.Equal(data.Length, session.Stats.Covered);
            Assert.True(session.Stats.IsComplete);
            Assert.Null(session.Failure);
        }

        await Task.WhenAll(DownloadAsync(first, File.ReadAllBytes(a.Path)), DownloadAsync(second, File.ReadAllBytes(b.Path)));
    }

    [Theory]
    [InlineData("truncate")]
    [InlineData("delete")]
    [InlineData("touch")]
    public async Task ChangedOrRemovedSourceFailsOnlyThatSession(string action)
    {
        using var file = new TestPackage();
        using var other = new TestPackage();
        await using var server = new PkgStreamServer();
        using var session = server.Serve(file.Read(), Local);
        using var healthy = server.Serve(other.Read(), Local);
        using var first = await FetchAsync(session.Url, "bytes=0-63");
        Assert.Equal(HttpStatusCode.PartialContent, first.StatusCode);
        switch (action)
        {
            case "truncate":
                using (var write = new FileStream(file.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    write.SetLength(1024);
                }
                break;
            case "touch":
                File.SetLastWriteTimeUtc(file.Path, DateTime.UtcNow.AddMinutes(-2));
                break;
            default:
                File.Delete(file.Path);
                break;
        }
        using var response = await FetchAsync(session.Url);
        Assert.False(response.IsSuccessStatusCode);
        Assert.NotNull(session.Failure);
        Assert.Equal(64, session.Stats.Covered);
        using var ok = await FetchAsync(healthy.Url);
        Assert.True(ok.IsSuccessStatusCode);
    }

    [Fact]
    public async Task OnlyConsoleAndLoopbackCanFetch()
    {
        // Hai địa chỉ đều thuộc máy chạy test, không liên lạc với thiết bị khác.
        var local = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip));
        if (local == null) return;
        using var file = new TestPackage();
        await using var server = new PkgStreamServer();
        using var loopback = server.Serve(file.Read(), Local);
        using var console = server.Serve(file.Read(), local.ToString());
        using var forbidden = await FetchAsync(new UriBuilder(loopback.Url) { Host = local.ToString() }.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(0, loopback.Stats.Covered);
        using var allowed = await FetchAsync(console.Url);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var debug = await FetchAsync(new UriBuilder(console.Url) { Host = Local }.ToString());
        Assert.Equal(HttpStatusCode.OK, debug.StatusCode);
    }
}
