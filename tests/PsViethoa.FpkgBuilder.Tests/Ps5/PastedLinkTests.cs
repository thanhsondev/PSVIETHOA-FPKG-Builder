using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Tách liên kết khỏi chữ người dùng dán vào. Liên kết ký sẵn (S3, R2) hỏng ngay khi mất một phần tham số.</summary>
public class PastedLinkTests
{
    private const string Signed = "?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=abc%2F20260101%2Fauto%2Fs3%2Faws4_request&X-Amz-Signature=0011aabb&response-content-disposition=attachment%3B filename%3D%22My Game v1.01 %5BSITE.com%5D.pkg%22%3B filename%2A%3DUTF-8%27%27My%2520Game.pkg&x-id=GetObject";

    /// <summary>Đúng kiểu người dùng gặp: tên tệp và tham số đều còn dấu cách. Cắt ở dấu cách đầu tiên thì máy chủ trả HTTP 400.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("  [Image #46] thử link này xem sao")]
    [InlineData("\r\nmật khẩu: 123")]
    public void SignedLinkWithSpaces_IsKeptWhole(string after)
    {
        var link = "https://files.example.com/users/1/1798-My-Game-CUSA00001-v1.01-12.00 _SITE.com_.pkg" + Signed;
        Assert.Equal([link.Replace(" ", "%20")], PkgProbe.LinksIn(link + after));
    }

    [Theory]
    [InlineData("https://h.example/a.pkg", "https://h.example/a.pkg")]
    [InlineData("  https://h.example/a.pkg  ", "https://h.example/a.pkg")]
    [InlineData("tải ở đây: https://h.example/a.pkg pass 123", "https://h.example/a.pkg")]
    [InlineData("https://h.example/a.pkg (bản USA.pkg)", "https://h.example/a.pkg")]
    [InlineData("https://h.example/My Game  v2.pkg mật khẩu abc", "https://h.example/My%20Game%20%20v2.pkg")]
    [InlineData("https://h.example/My Game.zip", "https://h.example/My%20Game.zip")]
    [InlineData("https://h.example/f/abc123?token=x%3D%3D rồi giải nén", "https://h.example/f/abc123?token=x%3D%3D")]
    [InlineData("https://h.example/f/abc123 lấy bản này", "https://h.example/f/abc123")]
    [InlineData("<https://h.example/a b.pkg>", "https://h.example/a%20b.pkg")]
    [InlineData("\"https://h.example/a.pkg\", ok", "https://h.example/a.pkg")]
    [InlineData("(https://h.example/a.pkg)", "https://h.example/a.pkg")]
    [InlineData("https://h.example/a.pkg, https://h.example/b.pkg;", "https://h.example/a.pkg|https://h.example/b.pkg")]
    [InlineData("https://h.example/a b.pkg https://h.example/c.pkg\nhttps://h.example/d.pkg", "https://h.example/a%20b.pkg|https://h.example/c.pkg|https://h.example/d.pkg")]
    [InlineData("https://h.example/go?url=https://x.example/a.pkg&k=1", "https://h.example/go?url=https://x.example/a.pkg&k=1")]
    [InlineData("HTTP://H.example/A.PKG", "HTTP://H.example/A.PKG")]
    [InlineData("https://h.example/a.pkg?X-Sig=ab12 xem file.zip nhe", "https://h.example/a.pkg?X-Sig=ab12")]
    [InlineData("https://h.example/My Game.pkg?X-Sig=ab12 pass 50%25", "https://h.example/My%20Game.pkg?X-Sig=ab12")]
    [InlineData("https://h.example/a.pkg?X-Sig=ab12&response-content-disposition=attachment; filename=\"My Game v1.pkg\"", "https://h.example/a.pkg?X-Sig=ab12&response-content-disposition=attachment;%20filename=\"My%20Game%20v1.pkg\"")]
    [InlineData("https://h.example/a.pkg?response-content-disposition=attachment; filename=My Game v1.pkg&X-Sig=ab12 cảm ơn", "https://h.example/a.pkg?response-content-disposition=attachment;%20filename=My%20Game%20v1.pkg&X-Sig=ab12")]
    [InlineData("https://h.example/Game #1.pkg?X-Sig=ab12", "https://h.example/Game%20%231.pkg?X-Sig=ab12")]
    [InlineData("https://h.example/page#top", "https://h.example/page#top")]
    [InlineData("(https://h.example/Game [PS5] (USA) v1.pkg?X-Sig=ab12)", "https://h.example/Game%20[PS5]%20(USA)%20v1.pkg?X-Sig=ab12")]
    [InlineData("[https://h.example/Game [PS5].pkg] nhé", "https://h.example/Game%20[PS5].pkg")]
    [InlineData("https://h.example/a.pkg\" target", "https://h.example/a.pkg")]
    [InlineData("không có link nào.pkg", "")]
    [InlineData("", "")]
    public void OtherText_GivesTheLinksInIt(string text, string expected) => Assert.Equal(expected.Length == 0 ? [] : expected.Split('|'), PkgProbe.LinksIn(text));
}
