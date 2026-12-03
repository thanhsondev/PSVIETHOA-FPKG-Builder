using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.App.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

[CollectionDefinition("Localization", DisableParallelization = true)]
public sealed class LocalizationCollection;

[Collection("Localization")]
public class LocalizationResourceTests
{
    [Fact]
    public void EmbeddedTablesHaveMatchingKeysAndPlaceholders()
    {
        var assembly = typeof(Loc).Assembly;
        const string prefix = "PsViethoa.FpkgBuilder.Core.Localization.";
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains(prefix + "en.json", resources);
        Assert.Contains(prefix + "vi.json", resources);
        Assert.Contains(prefix + "ru.json", resources);

        var tables = resources.ToDictionary(name => name, name =>
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var json = JsonDocument.Parse(stream);
            var table = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                Assert.True(table.TryAdd(property.Name, property.Value.GetString()!), $"Duplicate key: {name}: {property.Name}");
            }
            return table;
        });
        var english = tables[prefix + "en.json"];
        foreach (var (name, table) in tables)
        {
            Assert.Equal(english.Keys.Order(), table.Keys.Order());
            foreach (var (key, value) in table)
            {
                var expected = Placeholders(english[key]);
                var actual = Placeholders(value);
                Assert.True(expected.SequenceEqual(actual), $"Placeholder mismatch: {name}: {key}");
                if (expected.Length > 0)
                {
                    var originalFormat = CompositeFormat.Parse(english[key]);
                    var translatedFormat = CompositeFormat.Parse(value);
                    Assert.Equal(originalFormat.MinimumArgumentCount, translatedFormat.MinimumArgumentCount);
                }
            }
        }
    }

    [Theory]
    [InlineData("ru", "ru")]
    [InlineData("ru-RU", "ru")]
    [InlineData("RU-ru", "ru")]
    [InlineData("en-US", "en")]
    [InlineData("vi-VN", "vi")]
    public void NormalizesSupportedLanguageCodes(string code, string expected) =>
        Assert.Equal(expected, Loc.Normalize(code));

    [Theory]
    [InlineData("ru-RU", "en")]
    [InlineData("en-US", "en")]
    [InlineData("vi-VN", "vi")]
    public void DefaultCliLanguageRemainsBackwardCompatible(string culture, string expected)
    {
        var original = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, Loc.DetectSystemLanguage());
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void RussianResourceContainsCyrillic()
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream("PsViethoa.FpkgBuilder.Core.Localization.ru.json");
        Assert.NotNull(stream);
        using var document = JsonDocument.Parse(stream!);
        Assert.Equal("Отмена", document.RootElement.GetProperty("Common.Cancel").GetString());
        Assert.Contains(Loc.Languages, language => language.Code == "ru" && language.Name == "Русский");
    }

    [Fact]
    public void SwitchingLanguagesLoadsResourcesAndNotifiesBindings()
    {
        var loc = Loc.Current;
        var original = loc.Language;
        var notifications = new List<string?>();
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => notifications.Add(args.PropertyName);
        loc.PropertyChanged += Changed;
        try
        {
            loc.SetLanguage("ru-RU");
            Assert.Equal("ru", loc.Language);
            Assert.Equal("Отмена", loc.Get("Common.Cancel"));
            Assert.Contains("Item[]", notifications);
            loc.SetLanguage("en");
            Assert.Equal("Cancel", loc.Get("Common.Cancel"));
            loc.SetLanguage("vi");
            Assert.Equal("Huỷ", loc.Get("Common.Cancel"));
        }
        finally
        {
            loc.PropertyChanged -= Changed;
            loc.SetLanguage(original);
        }
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    [InlineData("vi")]
    public void SettingsRoundTripPreservesLanguage(string language)
    {
        var path = Path.Combine(Path.GetTempPath(), "psviethoa-language-test-" + Guid.NewGuid().ToString("N"), "settings.json");
        Assert.True(JsonFileStore.Save(path, new AppSettings { Language = language }));
        Assert.Equal(language, JsonFileStore.Load<AppSettings>(path).Language);
    }

    private static string[] Placeholders(string value) =>
        Regex.Matches(value, @"(?<!\{)\{\d+(?:[^{}]*)\}(?!\})")
            .Select(match => match.Value).Order(StringComparer.Ordinal).ToArray();
}
