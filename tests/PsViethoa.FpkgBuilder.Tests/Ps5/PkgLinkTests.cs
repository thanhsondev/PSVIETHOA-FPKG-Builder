using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

[CollectionDefinition(nameof(PkgLinkTests), DisableParallelization = true)]
public sealed class PkgLinkCollection;

[Collection(nameof(PkgLinkTests))]
public sealed partial class PkgLinkTests(ITestOutputHelper output)
{
    private const string Local = "127.0.0.1";
    private const int Edge = 64 << 10;
    private const int MiB = 1 << 20;
    private static readonly HttpClient Client = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(45) };

    private static async Task<byte[]> RangeAsync(string url, long start, long length)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
        using var response = await Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static byte[] Sample(int size = MiB)
    {
        using var file = new TestPackage(size: size);
        var data = File.ReadAllBytes(file.Path);
        if (size > 4 * MiB)
        {
            new Random(123).NextBytes(data.AsSpan(4 * MiB));
        }
        return data;
    }

    [Fact]
    public async Task ProbeReadsOnlyMetadataAndKeepsTheOriginalLink()
    {
        const long total = (63L << 30) + 313;
        await using var host = new PkgLinkServer(Sample(), total);
        var link = host.Url + "/file?sig=a%2Bb%3D&val=xy+z";
        host.Answer = request => request.Path.StartsWith("/file", StringComparison.Ordinal)
            ? new(302, "/redirect?sig=1%2F2+3") : new(Extra: "Content-Disposition: attachment; filename*=UTF-8''B%E1%BA%A3n%20th%E1%BB%AD.pkg\r\n");
        var pkg = await PkgProbe.ReadLinkAsync(link);
        Assert.Equal(link, pkg.Link);
        Assert.Equal("Bản thử.pkg", pkg.Path);
        Assert.Equal(TestPackage.Title, pkg.Title);
        Assert.Equal(TestPackage.Version, pkg.Version);
        Assert.Equal(TestPackage.Icon, pkg.Icon);
        Assert.Equal(TestPackage.Id, pkg.ContentId);
        Assert.Equal(SavePlatform.Ps5, pkg.Platform);
        Assert.Equal(total, pkg.Size);
        Assert.Equal(new DateTime(2024, 1, 2, 1, 23, 45, DateTimeKind.Utc), pkg.ModifiedUtc);
        Assert.InRange(host.Bytes, 8192, 128 * 1024);
        Assert.Equal("/file?sig=a%2Bb%3D&val=xy+z", host.Requests.First().Path);
        Assert.All(host.Requests.Skip(1), r => Assert.Equal("/redirect?sig=1%2F2+3", r.Path));
        using var file = new TestPackage(flags: 0x40000000);
        var patch = file.Read();
        Assert.Null(patch.Link);
        Assert.Equal([pkg, patch], PkgProbe.Order([patch, pkg]));
    }

    [Fact]
    public async Task LinkSaysWhichVersionAnUpdateInstallsOver()
    {
        using var file = new TestPackage(flags: 0x40000000, version: "01.010.003", installsOver: "01.010.002");
        await using var host = new PkgLinkServer(File.ReadAllBytes(file.Path));
        var package = await PkgProbe.ReadLinkAsync(host.Link);
        Assert.Equal((PackageRole.Patch, "01.010.003", "01.010.002"), (package.Role, package.Version, package.InstallsOver));
    }

    [Theory]
    [InlineData(OuterImageMode.PlaintextNoAuth)]
    [InlineData(OuterImageMode.Native)]
    public async Task BuiltFixtureMatchesFileProbe(OuterImageMode mode)
    {
        MacCryptoGuard.Install();
        using var fixture = new PackageExtractionFixture();
        if (fixture.GetPackage(mode) is not { } path)
        {
            output.WriteLine("Không có bộ tạo gói.");
            return;
        }
        var file = PkgProbe.Read(path);
        await using var host = new PkgLinkServer(File.ReadAllBytes(path));
        var package = await PkgProbe.ReadLinkAsync(host.Link);
        output.WriteLine($"Đã đọc {host.Bytes} byte trên {file.Size} byte.");
        Assert.Equal(file.ContentId, package.ContentId);
        Assert.Equal(file.Title, package.Title);
        Assert.Equal(file.Version, package.Version);
        Assert.Equal(file.Icon, package.Icon);
        Assert.True(host.Bytes < file.Size);
    }

    [Fact]
    public async Task Ps4ParameterAndIconAreReadFromCnt()
    {
        using var file = new TestPackage("CNT", 0x1A);
        var bytes = File.ReadAllBytes(file.Path);
        var sfo = new Ps4SfoDocument();
        sfo.Add("TITLE", Ps4SfoDocument.Utf8, TestPackage.Title);
        sfo.Add("APP_VER", Ps4SfoDocument.Utf8, "01.04");
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x10), 2);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x18), 0x1000);

        void Entry(int at, uint id, int start, byte[] data)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at), id);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at + 16), start);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at + 20), data.Length);
            data.CopyTo(bytes, start);
        }

        Entry(0x1000, 0x1000, 0x2000, sfo.ToBytes());
        Entry(0x1020, 0x1200, 0x3000, TestPackage.Icon);
        await using var host = new PkgLinkServer(bytes);
        var package = await PkgProbe.ReadLinkAsync(host.Link);
        Assert.Equal(SavePlatform.Ps4, package.Platform);
        Assert.Equal(TestPackage.Title, package.Title);
        Assert.Equal("01.04", package.Version);
        Assert.Equal(TestPackage.Icon, package.Icon);
    }

    [Fact]
    public async Task OnlyHttpAndHttpsAndCancellationPropagates()
    {
        Assert.True(PkgProbe.IsLink("HTTPS://example.com/abc"));
        Assert.True(PkgProbe.IsLink(" http://[::1]:8081/path?q=abc "));
        foreach (var invalid in new[] { "", "ftp://host/file", "file:///dir/example.pkg", "/file.pkg", "https://", "http://a\nhttps://b" })
        {
            Assert.False(PkgProbe.IsLink(invalid));
            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ReadLinkAsync(invalid));
            Assert.Equal(Loc.T("Install.LinkInvalid"), ex.Message);
        }
        await using var host = new PkgLinkServer(Sample()) { Answer = _ => new(StallMs: 60000) };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PkgProbe.ReadLinkAsync(host.Link, cancel.Token));
    }

    [Theory]
    [InlineData(200, null, "Install.LinkNoRange")]
    [InlineData(200, "<html>index</html>", "Install.LinkPage")]
    [InlineData(200, "<form>Please sign in</form>", "Install.LinkLogin")]
    [InlineData(200, "<html>CAPTCHA</html>", "Install.LinkCaptcha")]
    [InlineData(200, "<html>payment required</html>", "Install.LinkPayment")]
    [InlineData(401, null, "Install.LinkLogin")]
    [InlineData(402, null, "Install.LinkPayment")]
    [InlineData(403, null, "Install.LinkDenied")]
    [InlineData(403, "<p>Login required</p>", "Install.LinkLogin")]
    [InlineData(429, "<p>CAPTCHA</p>", "Install.LinkCaptcha")]
    [InlineData(503, "<p>Premium account required</p>", "Install.LinkPayment")]
    [InlineData(410, null, "Install.LinkExpired")]
    [InlineData(429, null, "Install.LinkBusy")]
    [InlineData(206, null, "Install.InvalidPackage")]
    public async Task ReportsLocalizedProblemWithoutDisclosingLink(int status, string? page, string key)
    {
        await using var host = new PkgLinkServer(new byte[4096], 2L << 30) { Answer = _ => new(status, Page: page) };
        var error = await Record.ExceptionAsync(() => PkgProbe.ReadLinkAsync(host.Link + "?sig=s3cr3t-7f1c"));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Equal(Loc.T(key), error.Message);
        Assert.DoesNotContain("s3cr3t-7f1c", error.ToString());
        Assert.True(host.Bytes < 32L * MiB);
    }

    [Fact]
    public async Task RejectsMalformedRangesAndEncodedContent()
    {
        await using var host = new PkgLinkServer(Sample());
        foreach (var reply in new PkgLinkServer.Reply[] { new(WrongStart: 42), new(Extra: "Content-Encoding: gzip\r\n") })
        {
            host.Answer = _ => reply;
            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ReadLinkAsync(host.Link));
            Assert.Equal(Loc.T("Install.LinkNoRange"), ex.Message);
        }
    }

    [Fact]
    public async Task BasicAndCookiesStayScoped()
    {
        var data = Sample();
        await using var host = new PkgLinkServer(data);
        var link = host.Url.Replace("://", "://reader:p%40ss%3Aword@") + "/go";
        host.Answer = r => r.Path switch
        {
            "/go" => new(302, "/signed", Extra: "Set-Cookie: download=ok; Path=/\r\n"),
            "/signed" => new(302, host.Link.Replace("127.0.0.1", "localhost")),
            _ => new(),
        };
        var pkg = await PkgProbe.ReadLinkAsync(link);
        await using var pipe = new PkgStreamServer();
        using var session = pipe.Serve(pkg, Local);
        Assert.Equal(data[..Edge], await RangeAsync(session.Url, 0, Edge));
        Assert.DoesNotContain("reader", session.Url);
        Assert.DoesNotContain("@", pkg.Path);
        Assert.Equal(2, host.Requests.Count(r => r.Path == "/go"));
        foreach (var req in host.Requests)
        {
            Assert.Equal("identity", req.Headers["Accept-Encoding"]);
            Assert.Equal("PackageDownloader/1.0", req.Headers["User-Agent"]);
            Assert.False(req.Headers.ContainsKey("Referer"));
            if (req.Path == "/test.pkg")
            {
                Assert.False(req.Headers.ContainsKey("Authorization"));
                Assert.False(req.Headers.ContainsKey("Cookie"));
            }
            else
            {
                Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("reader:p@ss:word")), req.Headers["Authorization"]);
                Assert.Equal(req.Path == "/go" ? null : "download=ok", req.Headers.GetValueOrDefault("Cookie"));
            }
        }
    }
}
