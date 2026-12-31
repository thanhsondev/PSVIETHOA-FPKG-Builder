using PsViethoa.FpkgBuilder.Tests.Ps5;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Browser;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Browser;

[CollectionDefinition("Browser", DisableParallelization = true)]
public sealed class BrowserCollection;

[Collection("Browser")]
public sealed partial class BrowserBridgeTests : IDisposable
{
    private const string Chromium = BrowserHttp.ChromiumOrigin;
    private const string Firefox = "moz-extension://d23654ab-c893-4c99-965d-f63a588d73a8";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("psvh-browser-");
    private readonly PortLease _ports = PortLease.Rent(20500, 20599, 4);
    private readonly BrowserBridge _bridge;
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false });

    public BrowserBridgeTests()
    {
        BrowserHttp.FirstPort = _ports.Port;
        _bridge = new(_root.FullName);
        Assert.Equal(BrowserBridgeState.Off, _bridge.State);
        Assert.True(_bridge.Start());
        Assert.Equal(BrowserBridgeState.Waiting, _bridge.State);
    }

    public void Dispose()
    {
        _client.Dispose();
        _bridge.Dispose();
        BrowserHttp.FirstPort = 19700;
        _ports.Dispose();
        _root.Delete(true);
    }

    private sealed record Credentials(string Id, byte[] Key, string Origin);

    private async Task<HttpResponseMessage> PostAsync(string path, string origin, string? authorization, string body = "{}", string? host = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_bridge.Port}/{path}");
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("Origin", origin);
        if (authorization != null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        request.Content.Headers.ContentType = new("application/json");
        return await _client.SendAsync(request);
    }

    private async Task<Credentials> PairAsync(string name = "Chrome", string origin = Chromium)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var result = await PostAsync("pair", origin, "Bearer " + Convert.ToHexString(key), JsonSerializer.Serialize(new { name }));
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        using var response = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        return new(response.RootElement.GetProperty("id").GetString()!, key, origin);
    }

    private (string Authorization, string Proof) Sign(Credentials pair, string path, string body)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var message = $"{_bridge.Port}\n/{path}\n{nonce}\n{body}";
        string Tag(string text) => Convert.ToHexStringLower(HMACSHA256.HashData(pair.Key, Encoding.UTF8.GetBytes(text)));
        return ($"PSVIETHOA {pair.Id}.{nonce}.{Tag(message)}", Tag("ok\n" + message));
    }

    private async Task<HttpStatusCode> SendAsync(Credentials pair, string path = "status", string body = "{}")
    {
        var (authorization, proof) = Sign(pair, path, body);
        using var result = await PostAsync(path, pair.Origin, authorization, body);
        if (result.IsSuccessStatusCode)
        {
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            Assert.Equal(proof, json.RootElement.GetProperty("proof").GetString());
        }
        return result.StatusCode;
    }

    [Theory]
    [InlineData("localhost:19700", Chromium)]
    [InlineData("127.0.0.1:19799", Chromium)]
    [InlineData("rebinding.invalid", Chromium)]
    [InlineData(null, "https://web.example")]
    [InlineData(null, "null")]
    [InlineData(null, "moz-extension://invalid")]
    [InlineData(null, Firefox + ".example")]
    [InlineData(null, "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(null, Chromium + "@example.test")]
    public async Task RejectsWrongHostAndNonExtensionOriginBeforePrompt(string? host, string origin)
    {
        var prompts = 0;
        _bridge.PairingRequested += request => { prompts++; request.Allow(); };
        using var response = await PostAsync("pair", origin, "Bearer " + new string('a', 64), """{"name":"Chrome"}""", host);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal(0, prompts);
    }

    [Fact]
    public async Task MissingTokenAndDeniedPairingCannotQueue()
    {
        var prompts = 0;
        _bridge.PairingRequested += request => { prompts++; request.Deny(); };
        foreach (var path in new[] { "status", "link", "pair" })
        {
            using var unauthorized = await PostAsync(path, Chromium, null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }
        Assert.Equal(0, prompts);
        using var denied = await PostAsync("pair", Chromium, "Bearer " + new string('1', 64), """{"name":"Edge"}""");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(_bridge.Browsers);
        Assert.Equal(1, prompts);
        Assert.Empty(_bridge.DrainPendingLinks());
    }

    [Fact]
    public async Task SecondWindowCannotUndoPairingChangesOnClose()
    {
        _bridge.PairingRequested += request => request.Allow();
        var first = await PairAsync();
        using var other = new BrowserBridge(_root.FullName);
        Assert.True(other.Start());
        var second = await PairAsync("Firefox", Firefox);
        Assert.True(_bridge.Revoke(first.Id));
        other.Stop();
        using var restored = new BrowserBridge(_root.FullName);
        Assert.Equal(second.Id, Assert.Single(restored.Browsers).Id);
    }

    [Fact]
    public void TwoWindowsKeepBothNewPairings()
    {
        var first = new BrowserPairings(_root.FullName);
        var second = new BrowserPairings(_root.FullName);
        Assert.NotNull(first.Add(Chromium, "Chrome", RandomNumberGenerator.GetBytes(32)));
        Assert.NotNull(second.Add(Firefox, "Firefox", RandomNumberGenerator.GetBytes(32)));
        using var restored = new BrowserBridge(_root.FullName);
        Assert.Equal(["Chrome", "Firefox"], restored.Browsers.Select(b => b.Name));
    }

    [Fact]
    public async Task TwoBrowsersKeepTheirOwnTokenAcrossRestartsAndRevocation()
    {
        var names = new List<string>();
        _bridge.PairingRequested += request => { names.Add(request.BrowserName); request.Allow(); };
        var chrome = await PairAsync();
        var firefox = await PairAsync("Firefox", Firefox);
        Assert.Equal(["Chrome", "Firefox"], names);
        Assert.NotEqual(chrome.Id, firefox.Id);
        Assert.Equal(BrowserBridgeState.Connected, _bridge.State);
        Assert.All(_bridge.Browsers, p => Assert.True(p.LastContact > DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(chrome with { Origin = Firefox }));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(chrome with { Key = firefox.Key }));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(chrome));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(firefox));
        Assert.True(_bridge.Revoke(chrome.Id));
        Assert.False(_bridge.Revoke(chrome.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(chrome));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(firefox));
        _bridge.Stop();
        Assert.Null(_bridge.Port);
        Assert.Equal(BrowserBridgeState.Off, _bridge.State);
        var file = Assert.Single(_root.GetFiles());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.FullName));
        }
        using var restored = new BrowserBridge(_root.FullName);
        Assert.Equal(firefox.Id, Assert.Single(restored.Browsers).Id);
        Assert.True(_bridge.Start());
        Assert.Equal(BrowserBridgeState.Waiting, _bridge.State);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(firefox));
    }

    [Fact]
    public async Task ManualShareIsDeliveredOnlyOnceAndSecretsStayOutOfFilesAndDisplay()
    {
        _bridge.PairingRequested += request => request.Allow();
        var pair = await PairAsync("Cốc Cốc");
        var links = new List<CaughtLink>();
        _bridge.LinkCaught += links.Add;
        const string body = """
            {"url":"https://host.invalid/share?id=secret-query","fileName":"game.pkg","size":5000,
            "pageTitle":"Đường dẫn","pageHost":"example.org","headers":{"Cookie":"sid=private-cookie","User-Agent":"test",
            "Referer":"https://example.org/path?q=secret-ref"}}
            """;
        var (authorization, _) = Sign(pair, "link", body);
        using var changed = await PostAsync("link", Chromium, authorization, body.Replace("5000", "5500"));
        Assert.Equal(HttpStatusCode.Unauthorized, changed.StatusCode);
        using var ok = await PostAsync("link", Chromium, authorization, body);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var replay = await PostAsync("link", Chromium, authorization, body);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        var link = Assert.Single(links);
        Assert.Equal("game.pkg", link.FileName);
        Assert.Equal(5000L, link.Size);
        Assert.Equal("Đường dẫn", link.PageTitle);
        Assert.Equal("example.org", link.PageHost);
        Assert.Equal("sid=private-cookie", link.Headers!["Cookie"]);
        Assert.Equal("https://example.org", link.Headers!["Referer"]);
        _bridge.Stop();
        foreach (var value in new[] { link.ToString(), JsonSerializer.Serialize(link),
                     await ok.Content.ReadAsStringAsync(), File.ReadAllText(Assert.Single(_root.GetFiles()).FullName) })
        {
            Assert.DoesNotContain("secret-query", value);
            Assert.DoesNotContain("private-cookie", value);
            Assert.DoesNotContain("secret-ref", value);
        }
    }

    [Fact]
    public async Task InvalidHeadersAndAddressesAreRejected()
    {
        _bridge.PairingRequested += request => request.Allow();
        var pair = await PairAsync();
        foreach (var bad in new[]
        {
            """{"url":"file:///test.pkg"}""",
            """{"url":"http://user:pass@example.test/"}""",
            """{"url":"https://example.test/","headers":{"Host":"other.invalid"}}""",
            """{"url":"https://example.test/","headers":{"Cookie":"a=1\r\nX-test: 1"}}""",
            """{"url":"https://example.test/","fileName":"../test.pkg"}""",
            """{"url":"https://example.test/","pageHost":"example.test?secret"}""",
            """{"url":"https://example.test/","url":"https://example.test/share"}""",
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(pair, "link", bad));
        }
        Assert.Empty(_bridge.DrainPendingLinks());
    }

    [Fact]
    public async Task OversizedBodyDuplicateHostAndSlowClientDoNotOccupyReceiver()
    {
        async Task<string> RawAsync(string headers)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, _bridge.Port!.Value);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /link HTTP/1.1\r\nHost: 127.0.0.1:" + _bridge.Port
                + "\r\nOrigin: " + Chromium + "\r\nContent-Type: application/json\r\n" + headers));
            using var reader = new StreamReader(stream);
            return (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!;
        }

        var slow = RawAsync("Content-Length: 42\r\nAuthorization: incomplete\r\n\r\n{");
        Assert.Contains(" 413 ", await RawAsync("Content-Length: 50000000\r\n\r\n"));
        Assert.Contains(" 400 ", await RawAsync("Host: bad\r\nContent-Length: 2\r\n\r\n{}"));
        Assert.Contains(" 400 ", await RawAsync("Transfer-Encoding: chunked\r\nContent-Length: 2\r\n\r\n{}"));
        _bridge.PairingRequested += request => request.Allow();
        Assert.Equal(HttpStatusCode.OK, await SendAsync(await PairAsync()));
        Assert.Contains(" 408 ", await slow);
    }

    [Fact]
    public void FallbackPortIsReleasedOnStop()
    {
        using var other = new BrowserBridge(Path.Combine(_root.FullName, "other"));
        Assert.True(other.Start());
        Assert.True(other.Port > _bridge.Port);
        _bridge.Stop();
        using var next = new BrowserBridge(Path.Combine(_root.FullName, "next"));
        Assert.True(next.Start());
        Assert.True(next.Port < other.Port);
    }

    [Fact]
    public async Task StoppingDuringPairingDoesNotSaveALateDecision()
    {
        var pending = new TaskCompletionSource<PairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.PairingRequested += p => pending.SetResult(p);
        var post = PostAsync("pair", Chromium, "Bearer " + new string('1', 64), """{"name":"Edge"}""");
        var request = await pending.Task.WaitAsync(TimeSpan.FromSeconds(3));
        _bridge.Stop();
        request.Allow();
        try { using var result = await post; Assert.False(result.IsSuccessStatusCode); }
        catch (HttpRequestException) { }
        Assert.Empty(_bridge.Browsers);
    }
}
