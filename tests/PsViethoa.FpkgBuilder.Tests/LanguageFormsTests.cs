using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Đổi ngôn ngữ là đổi cho cả tiến trình: chạy một mình, không cùng lúc với các phép thử so chuỗi.</summary>
[CollectionDefinition("Language", DisableParallelization = true)]
public class LanguageCollection;

/// <summary>Số, đơn vị và phần trăm theo lối của từng ngôn ngữ.</summary>
[Collection("Language")]
public class LanguageFormsTests : IDisposable
{
    private readonly string _before = Loc.Current.Language;

    public void Dispose() => Loc.Current.SetLanguage(_before);

    [Theory]
    [InlineData("en", "1.4 GB", "78.3 MB/s", "34%", "12,345")]
    [InlineData("vi", "1.4 GB", "78.3 MB/s", "34%", "12,345")]
    [InlineData("zh", "1.4 GB", "78.3 MB/s", "34%", "12,345")]
    [InlineData("ko", "1.4 GB", "78.3 MB/s", "34%", "12,345")]
    [InlineData("ru", "1,4 ГБ", "78,3 МБ/с", "34\u00A0%", "12\u00A0345")]
    [InlineData("fr", "1,4 Go", "78,3 Mo/s", "34\u00A0%", "12\u202F345")]
    [InlineData("de", "1,4 GB", "78,3 MB/s", "34\u00A0%", "12.345")]
    [InlineData("it", "1,4 GB", "78,3 MB/s", "34%", "12.345")]
    [InlineData("es", "1,4 GB", "78,3 MB/s", "34\u00A0%", "12.345")]
    [InlineData("ar", "1.4 غ.ب", "78.3 م.ب/ث", "34%", "12,345")]
    public void Forms(string language, string size, string rate, string percent, string count)
    {
        Loc.Current.SetLanguage(language);

        Assert.Equal(language, Loc.Current.Language);
        Assert.Equal(size, Formatters.Size((long)(1.4 * (1L << 30))));
        Assert.Equal(rate, Formatters.Rate(78.3 * (1 << 20)));
        Assert.Equal(percent, Formatters.Percent(34));
        Assert.Equal(count, Formatters.Count(12345));
    }
}
