using System.Net;
using System.Net.Http.Headers;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed class PkgResolverTests
{
    // Không phân giải DNS. Mọi địa chỉ, kể cả URL ký và trang xác nhận, đều kết thúc ở máy chủ giả này.
    private sealed class Host(byte[] data, string expected, string? page = null, string? first = null) : HttpMessageHandler
    {
        internal readonly List<Uri> Seen = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Seen.Add(uri);
            Assert.Equal(HttpMethod.Get, request.Method);
            var range = Assert.Single(request.Headers.Range!.Ranges);
            if (Seen.Count == 1 && page != null)
            {
                Assert.Equal(first, uri.AbsoluteUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(page, System.Text.Encoding.UTF8, "text/html"),
                });
            }
            Assert.Equal(expected, uri.AbsoluteUri);
            var start = (int)range.From!.Value;
            var last = (int)range.To!.Value;
            var body = new ByteArrayContent(data, start, last - start + 1);
            body.Headers.ContentRange = new ContentRangeHeaderValue(start, last, data.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body });
        }
    }

    [Theory]
    [InlineData("https://www.dropbox.com/scl/fi/abc/test.pkg?rlkey=xyz&dl=0", "https://www.dropbox.com/scl/fi/abc/test.pkg?rlkey=xyz&dl=1")]
    [InlineData("https://1drv.ms/u/s!abcd?e=xyz", "https://1drv.ms/u/s!abcd?e=xyz&download=1")]
    [InlineData("https://onedrive.live.com/?id=B%211&authkey=X", "https://onedrive.live.com/download?id=B%211&authkey=X&resid=B%211")]
    [InlineData("https://files.sharepoint.com/:u:/g/f?id=abc", "https://files.sharepoint.com/:u:/g/f?id=abc&download=1")]
    [InlineData("https://pixeldrain.com/u/abc", "https://pixeldrain.com/api/file/abc?download")]
    [InlineData("https://drive.google.com/open?id=abcd&resourcekey=q", "https://drive.usercontent.google.com/download?id=abcd&export=download&resourcekey=q")]
    [InlineData("https://cdn.example/file.pkg?sig=a%2Fb+cd%3D&x=9&x=8", "https://cdn.example/file.pkg?sig=a%2Fb+cd%3D&x=9&x=8")]
    [InlineData("https://dropbox.com.example/s/x?dl=0", "https://dropbox.com.example/s/x?dl=0")]
    public async Task DirectOrSharedAddress(string input, string expected)
    {
        using var file = new TestPackage();
        var host = new Host(File.ReadAllBytes(file.Path), expected);
        var package = await PkgProbe.ProbeLinkAsync(input, host, default);
        Assert.Equal(input, package.Link);
        Assert.Equal(TestPackage.Title, package.Title);
        Assert.Equal(TestPackage.Version, package.Version);
        Assert.Equal(TestPackage.Icon, package.Icon);
    }

    [Fact]
    public async Task GoogleDriveUsesOnlyTheDownloadConfirmation()
    {
        const string page = """
            <html><body><form id="download-form" method="get" action="https://drive.usercontent.google.com/download">
            <input type="hidden" name="id" value="abc_DEF"><input name='export' type='hidden' value='download'>
            <input value="t" name="confirm" type="hidden"><input name="uuid" value="u&amp;v"><input name="password" value="ignored">
            </form></body></html>
            """;
        using var file = new TestPackage();
        var host = new Host(File.ReadAllBytes(file.Path), "https://drive.usercontent.google.com/download?id=abc_DEF&export=download&confirm=t&uuid=u%26v",
            page, "https://drive.usercontent.google.com/download?id=abc_DEF&export=download");
        var package = await PkgProbe.ProbeLinkAsync("https://drive.google.com/file/d/abc_DEF/view?usp=sharing", host, default);
        Assert.Equal(TestPackage.Title, package.Title);
        Assert.Equal(1, host.Seen.Count(uri => !uri.Query.Contains("confirm=t")));
    }

    [Fact]
    public async Task MediaFireUsesPublicButtonAndDecodesEntities()
    {
        const string input = "https://www.mediafire.com/file/example/test.pkg/file";
        const string page = """<html><a href='https://download23.mediafire.com/r/test.pkg?sig=x&amp;y=z' id="downloadButton">Download</a></html>""";
        using var file = new TestPackage();
        var host = new Host(File.ReadAllBytes(file.Path), "https://download23.mediafire.com/r/test.pkg?sig=x&y=z", page, input);
        var package = await PkgProbe.ProbeLinkAsync(input, host, default);
        Assert.Equal("test.pkg", package.Path);
        Assert.Equal(TestPackage.Title, package.Title);
    }

    [Theory]
    [InlineData("https://drive.google.com/open?id=a", "https://drive.usercontent.google.com/download?id=a&export=download",
        "<form id='download-form' action='https://example.com/download'><input name='confirm' value='t'></form>", "Install.LinkPage")]
    [InlineData("https://www.mediafire.com/file/a", "https://www.mediafire.com/file/a",
        "<a id='downloadButton' href='https://download.mediafire.com.example/file.pkg'>Download</a>", "Install.LinkPage")]
    [InlineData("https://www.mediafire.com/file/a", "https://www.mediafire.com/file/a",
        "<p>Complete the CAPTCHA</p><a id='downloadButton' href='https://d.mediafire.com/x'>Download</a>", "Install.LinkCaptcha")]
    public async Task RefusesUntrustedOrRestrictedForms(string input, string first, string page, string key)
    {
        var host = new Host([], "", page, first);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => PkgProbe.ProbeLinkAsync(input, host, default));
        Assert.Equal(Loc.T(key), ex.Message);
        Assert.Single(host.Seen);
    }
}
