using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

public sealed class GermanLocalizationTests
{
    private static Dictionary<string, string> Table(string code)
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream($"PsViethoa.FpkgBuilder.Core.Localization.{code}.json");
        Assert.NotNull(stream);
        using var document = JsonDocument.Parse(stream!);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
    }

    private static readonly Regex Placeholder = new(@"\{(\d+)(?::[^}]*)?\}", RegexOptions.Compiled);

    private static List<string> Placeholders(string text) =>
        Placeholder.Matches(text).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToList();

    [Fact]
    public void German_HasEveryEnglishKey()
    {
        var en = Table("en");
        var de = Table("de");
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), de.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void German_KeepsPlaceholders()
    {
        var en = Table("en");
        var de = Table("de");
        // Column alignment ({0,8:N0}) may differ between languages; index and format must not.
        static List<string> Normalized(string text) => Placeholders(Regex.Replace(text, @"\{(\d+),-?\d+", "{$1"));
        var broken = en.Keys
            .Where(key => de.TryGetValue(key, out var text) && !Normalized(en[key]).SequenceEqual(Normalized(text)))
            .ToList();
        Assert.Empty(broken);
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("en-US", "en")]
    [InlineData("vi", "vi")]
    [InlineData("xx", "vi")]
    [InlineData(null, "vi")]
    public void Normalize_KeepsVietnameseFallback(string? input, string expected) => Assert.Equal(expected, Loc.Normalize(input));
}
