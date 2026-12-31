using System.Security.Cryptography;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Localization;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Browser;

[Collection("Browser")]
public sealed class BrowserActivationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("psvh-protocol-");
    private const string Link = "https://example.invalid/download?signature=a%2Bb&space=x+y";
    private static string Address => "psviethoa://install?url=" + Uri.EscapeDataString(Link);

    [Fact]
    public void ColdLaunchQueuesOnceAndHotLaunchUsesEventEvenWithoutHttp()
    {
        using var b = new BrowserBridge(_root.FullName);
        Assert.True(b.HandleAddress(Address));
        var pending = Assert.Single(b.DrainPendingLinks());
        Assert.Equal(Link, pending.Url);
        Assert.Null(pending.Headers);
        Assert.Empty(b.DrainPendingLinks());
        CaughtLink? received = null;
        b.LinkCaught += link => received = link;
        Assert.True(b.HandleAddress(Address));
        Assert.Equal(Link, received?.Url);
        Assert.Empty(b.DrainPendingLinks());
        Assert.Empty(_root.GetFiles());
        Assert.Null(b.Port);
    }

    [Theory]
    [InlineData("psviethoa://install?url=javascript:alert()")]
    [InlineData("psviethoa://install?url=file:///tmp/x")]
    [InlineData("psviethoa://install?url=https://user:pass@host/")]
    [InlineData("psviethoa://install?url=https://example.org/&auto=1")]
    [InlineData("psviethoa://install?url=https://example.org/%0d%0ax")]
    [InlineData("psviethoa://other?url=https://host/")]
    [InlineData("https://install?url=https://host/")]
    [InlineData("psviethoa://install?url=")]
    public void RejectsUnsafeOrAmbiguousActivations(string address)
    {
        using var b = new BrowserBridge(_root.FullName);
        Assert.False(b.HandleAddress(address));
        Assert.Empty(b.DrainPendingLinks());
    }

    [Fact]
    public void SecondLaunchHandsLinkToFirstWithoutWritingIt()
    {
        using var owner = new BrowserBridge(_root.FullName);
        using var receiver = new BrowserActivation();
        Assert.False(receiver.TryForward(owner, null));
        for (var i = 0; i < 2; i++)
        {
            using var other = new BrowserBridge(_root.FullName);
            using var sender = new BrowserActivation();
            Assert.True(sender.TryForward(other, Address));
            Assert.Equal(Link, Assert.Single(owner.DrainPendingLinks()).Url);
            Assert.Empty(other.DrainPendingLinks());
        }
        Assert.Empty(_root.GetFiles());
    }

    [Fact]
    public void ExtractsBothManifestsAndRepairsChangedOrMissingFiles()
    {
        var extension = new BrowserExtension(_root.FullName);
        Assert.False(extension.IsCurrent);
        extension.Extract();
        Assert.True(extension.IsCurrent);
        string PathIn(string folder, string name) => Path.Combine(folder, name);
        using var chromium = JsonDocument.Parse(File.ReadAllBytes(PathIn(extension.Folder, "manifest.json")));
        using var firefox = JsonDocument.Parse(File.ReadAllBytes(PathIn(extension.FirefoxFolder, "manifest.json")));
        var key = Convert.FromBase64String(chromium.RootElement.GetProperty("key").GetString()!);
        var id = string.Concat(Convert.ToHexString(SHA256.HashData(key))[..32].Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))));
        Assert.Equal(BrowserHttp.ChromiumOrigin, "chrome-extension://" + id);
        Assert.True(firefox.RootElement.GetProperty("background").TryGetProperty("scripts", out _));
        Assert.True(chromium.RootElement.GetProperty("background").TryGetProperty("service_worker", out _));
        foreach (var manifest in new[] { chromium.RootElement, firefox.RootElement })
        {
            Assert.Equal(3, manifest.GetProperty("manifest_version").GetInt32());
            Assert.Equal("cookies", Assert.Single(manifest.GetProperty("optional_permissions").EnumerateArray()).GetString());
        }
        // Chromium: phải thấy câu trả lời của mọi trang thì mới bắt được link trước trình quản lý tải khác. Firefox giữ cách cũ, không cần quyền đó.
        Assert.Equal(["http://*/*", "https://*/*"], chromium.RootElement.GetProperty("host_permissions").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("http://127.0.0.1/*", Assert.Single(firefox.RootElement.GetProperty("host_permissions").EnumerateArray()).GetString());
        var from = PathIn(extension.Folder, "worker.js");
        var copy = PathIn(extension.FirefoxFolder, "worker.js");
        Assert.Equal(File.ReadAllBytes(from), File.ReadAllBytes(copy));
        var data = File.ReadAllBytes(copy);
        data[0] ^= 1;
        File.WriteAllBytes(copy, data);
        Assert.False(extension.IsCurrent);
        extension.Extract();
        Assert.True(extension.IsCurrent);
        File.Delete(from);
        Assert.False(extension.IsCurrent);
        extension.Extract();
        Assert.True(extension.IsCurrent);
        Assert.All(extension.InstalledBrowsers(), b =>
        {
            Assert.True(b.Steps.Length > 0);
            Assert.Equal(b.Name != "Safari", b.Supported);
        });
        Dictionary<string, string> Texts(string locale)
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(extension.Folder, "_locales", locale, "messages.json")));
            return file.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("message").GetString() ?? "");
        }

        var english = Texts("en");
        Assert.All(Loc.Languages, language =>
        {
            var texts = Texts(language.Code == "zh" ? "zh_CN" : language.Code);
            Assert.Equal(english.Keys.Order(), texts.Keys.Order());
            Assert.DoesNotContain(texts.Values, string.IsNullOrWhiteSpace);
        });
    }

    [Fact]
    public void ExtractedExtensionCarriesTheFullAndManifestVersions()
    {
        var extension = new BrowserExtension(Path.Combine(_root.FullName, "versioned"), "3.5.0-test5");
        extension.Extract();
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(extension.Folder, "manifest.json")));
        Assert.Equal("3.5.0", manifest.RootElement.GetProperty("version").GetString());
        Assert.Equal("3.5.0-test5", manifest.RootElement.GetProperty("version_name").GetString());
        Assert.Contains("3.5.0-test5", File.ReadAllText(Path.Combine(extension.Folder, "common.js")));
        using var firefox = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(extension.FirefoxFolder, "manifest.json")));
        Assert.Equal("3.5.0", firefox.RootElement.GetProperty("version").GetString());
    }

    public void Dispose() => _root.Delete(true);
}
