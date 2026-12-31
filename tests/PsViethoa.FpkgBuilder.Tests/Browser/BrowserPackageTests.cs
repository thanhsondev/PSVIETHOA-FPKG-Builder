using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Tests.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Browser;

public sealed partial class BrowserBridgeTests
{
    /// <summary>
    /// App đã mở lại thì không còn biết lượt bắt cũ: phải trả lời là không biết, để tiện ích trả lượt tải về cho trình duyệt. Trả lời "đang chờ" là tiện ích đợi mãi.
    /// </summary>
    [Fact]
    public void CatchTheAppDoesNotKnowIsNotPending()
    {
        Assert.Null(_bridge.GetLinkState(Guid.NewGuid()));
        _bridge.SetLinkResult(new CaughtLink("https://example.com/a.pkg"), true);
        Assert.Null(_bridge.GetLinkState(Guid.Empty));
    }

    /// <summary>Mọi chữ tiện ích dùng phải có ở cả chín thứ tiếng: thiếu thì nút hiện ra trống trơn, trình duyệt không báo lỗi gì.</summary>
    [Fact]
    public void EveryLabelOfTheExtensionExistsInEveryLanguage()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "extension", "_locales")))
        {
            root = root.Parent;
        }

        var folder = Path.Combine(root!.FullName, "extension");
        var source = string.Join('\n', new[] { "popup.html", "popup.js", "worker.js", "manifest.json", "manifest.firefox.json" }.Select(name => File.ReadAllText(Path.Combine(folder, name))));
        var used = System.Text.RegularExpressions.Regex.Matches(source, """data-label(?:-placeholder)?="(\w+)"|(?:text|notify)\("(\w+)"\)|__MSG_(\w+)__""")
            .Select(match => match.Groups.Values.Skip(1).First(group => group.Success).Value).ToHashSet();
        used.UnionWith(["connected", "offline", "denied", "failed", "opened", "sent", "retry", "handed"]);
        Assert.True(used.Count > 20);
        var languages = Directory.GetDirectories(Path.Combine(folder, "_locales"));
        Assert.Equal(10, languages.Length);
        foreach (var language in languages)
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(language, "messages.json")));
            var missing = used.Where(key => !file.RootElement.TryGetProperty(key, out var entry) || string.IsNullOrWhiteSpace(entry.GetProperty("message").GetString()));
            Assert.True(!missing.Any(), Path.GetFileName(language) + ": " + string.Join(", ", missing));
        }
    }

    [Fact]
    public async Task AutomaticCatchAcceptsByMetadataBeforeReadingAndReusesHeadersAtInstall()
    {
        using var file = new TestPackage();
        var data = File.ReadAllBytes(file.Path);
        await using var site = new TestSite(data);
        _bridge.PairingRequested += p => p.Allow();
        var pair = await PairAsync();
        string Message(string file, long size = 1 << 20) => JsonSerializer.Serialize(new
        {
            url = site.Url + file + "?signature=private-query",
            fileName = "download.pkg",
            headers = new Dictionary<string, string>
            {
                ["Cookie"] = "fixture=private-cookie",
                ["User-Agent"] = "Browser/1.0",
                ["Referer"] = site.Url + "/page?key=private-ref",
            },
            size,
            automatic = true,
        });

        var watch = Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.OK, await SendAsync(pair, "link", Message("/mac.pkg")));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"handoff took {watch.Elapsed}");
        Assert.Equal(HttpStatusCode.OK, await SendAsync(pair, "link", Message("/download", 100)));
        Assert.Equal(0, site.Requests.Count);
        _bridge.DrainPendingLinks();
        Assert.Equal(HttpStatusCode.OK, await SendAsync(pair, "link", Message("/download")));
        var link = Assert.Single(_bridge.DrainPendingLinks());
        var oldCount = site.Requests.Count;
        var package = await PkgProbe.ReadLinkAsync(link);
        Assert.True(site.Requests.Count > oldCount);
        Assert.Equal(TestPackage.Id, package.ContentId);
        Assert.Equal("download.pkg", package.Path);
        Assert.DoesNotContain("private-", package.ToString());
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(package));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var install = new PkgLinkHttp(package.Link!, package);
        var bytes = new byte[8192];
        await install.ReadAsync(4096, bytes, timeout.Token);
        Assert.Equal(data[4096..12288], bytes);
        Assert.True(site.Requests.Count > oldCount);
        Assert.All(site.Requests, req =>
        {
            Assert.EndsWith("?signature=private-query", req.Path);
            Assert.Equal("fixture=private-cookie", req.Headers["Cookie"]);
            Assert.Equal("Browser/1.0", req.Headers["User-Agent"]);
            Assert.Equal(site.Url + "/page", req.Headers["Referer"]);
        });
    }

    [Fact]
    public async Task BrowserHeadersCannotFollowADifferentOriginOrLeakOnError()
    {
        using var file = new TestPackage();
        var data = File.ReadAllBytes(file.Path);
        await using var second = new TestSite(data);
        await using var first = new TestSite(data, second.Url + "/download");
        var headers = new Dictionary<string, string>
        {
            ["Cookie"] = "test=private-cookie",
            ["Referer"] = first.Url + "/first",
            ["User-Agent"] = "Browser/1.0",
        };
        var link = new CaughtLink(first.Url + "/download?private-query", Headers: headers);
        var pkg = await PkgProbe.ReadLinkAsync(link);
        headers.Clear();
        using var install = new PkgLinkHttp(pkg.Link!, pkg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await install.ReadAsync(8192, new byte[4096], timeout.Token);
        Assert.Equal(2, first.Requests.Count);
        Assert.All(first.Requests, r => Assert.Equal("test=private-cookie", r.Headers["Cookie"]));
        Assert.NotEmpty(second.Requests);
        Assert.All(second.Requests, r =>
        {
            Assert.Equal("/download", r.Path);
            Assert.Equal("PackageDownloader/1.0", r.Headers["User-Agent"]);
            Assert.False(r.Headers.ContainsKey("Referer"));
            Assert.False(r.Headers.ContainsKey("Cookie"));
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ReadLinkAsync(
            link with { Headers = new Dictionary<string, string> { ["Cookie"] = "private-token\ninvalid" } }));
        Assert.DoesNotContain("private-", error.ToString());
    }

    [Theory]
    [InlineData("https://sub.example.test/game.pkg")]
    [InlineData("https://example.test:9443/game.pkg")]
    [InlineData("http://example.test/game.pkg")]
    [InlineData("https://example.test/other")]
    public void CookieIsLimitedToOriginalOriginAndPath(string target)
    {
        var link = new CaughtLink("https://example.test/game.pkg?x=1",
            Headers: new Dictionary<string, string> { ["Cookie"] = "fixture=allowed" }).Validate();
        using var req = new HttpRequestMessage(HttpMethod.Get, target);
        link.ApplyHeaders(req);
        Assert.False(req.Headers.Contains("Cookie"));
    }

    /// <summary>Máy chủ Range cho dữ liệu giả, chỉ dùng cổng kiểm thử của bộ nhận trình duyệt.</summary>
    private sealed class TestSite : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serve;
        internal string Url { get; }
        internal ConcurrentQueue<(string Path, Dictionary<string, string> Headers)> Requests { get; } = new();

        public TestSite(byte[] data, string? redirect = null)
        {
            for (var port = 19760; ; port++)
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    _listener.Start();
                    Url = $"http://127.0.0.1:{port}";
                    break;
                }
                catch (SocketException) when (port < 19779) { _listener.Stop(); }
            }
            _serve = ServeAsync(data, redirect, _stop.Token);
        }

        private async Task ServeAsync(byte[] data, string? redirect, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(ct);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var path = (await reader.ReadLineAsync(ct))!.Split(' ')[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
                {
                    var parts = line.Split(':', 2);
                    headers[parts[0]] = parts[1].Trim();
                }
                Requests.Enqueue((path, headers));
                if (redirect != null)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: " + redirect
                        + "\r\nSet-Cookie: generated=private; Path=/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                    continue;
                }
                var range = RangeHeaderValue.Parse(headers["Range"]).Ranges.Single();
                var first = (int)range.From!.Value;
                var last = (int)range.To!.Value;
                var bytes = data[first..(last + 1)];
                if (path.StartsWith("/mac.pkg", StringComparison.Ordinal))
                {
                    "xar!"u8.CopyTo(bytes);
                }
                var response = $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {first}-{last}/{data.Length}\r\n" +
                               $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
                await stream.WriteAsync(bytes, ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _serve; } catch (OperationCanceledException) { }
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
