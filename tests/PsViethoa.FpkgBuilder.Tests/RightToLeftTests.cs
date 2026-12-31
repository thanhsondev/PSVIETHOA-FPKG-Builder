using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Tiếng Ả Rập viết từ phải sang: tên tệp, đường dẫn, mã chèn vào câu phải giữ nguyên thứ tự, và những gì người dùng chép ra không được lẫn ký tự vô hình.</summary>
[Collection("Language")]
public class RightToLeftTests : IDisposable
{
    private const string Ltr = "\u200e", Rtl = "\u200f";
    private readonly string _before = Loc.Current.Language;

    public void Dispose()
    {
        Loc.MarksDirection = false;
        Loc.Current.SetLanguage(_before);
    }

    [Theory]
    [InlineData("/data/games/a.pkg", Rtl + Ltr + "/data/games/a.pkg" + Ltr + Rtl)] // dấu / đầu nhảy sang cuối
    [InlineData("3.5.0-test1", Rtl + Ltr + "3.5.0-test1" + Ltr + Rtl)] // đảo thành test1-3.5.0
    [InlineData("[PS5] Game", Rtl + Ltr + "[PS5] Game" + Ltr + Rtl)]
    [InlineData("Hades II", Rtl + "Hades II" + Rtl)] // tự nó không đảo, nhưng con số đứng sau bị kéo dính vào nó
    [InlineData("12,345", "12,345")]
    [InlineData("34%", "34%")]
    [InlineData("1.4 غ.ب", "1.4 غ.ب")]
    [InlineData("", "")]
    public void Keep_GuardsForeignPiecesInArabic(string piece, string expected)
    {
        Loc.Current.SetLanguage("ar");
        Assert.Equal(piece, Loc.Keep(piece)); // CLI: không bật thì không bao giờ có dấu
        Loc.MarksDirection = true;

        Assert.Equal(expected, Loc.Keep(piece));
        Assert.Equal(piece, Loc.Plain(Loc.Keep(piece)));
    }

    [Fact]
    public void Sentences_CarryTheMarksOnlyInArabic()
    {
        Loc.MarksDirection = true;
        const string path = "/data/a.pkg";
        foreach (var language in Loc.Languages)
        {
            Loc.Current.SetLanguage(language.Code);
            var sentence = Loc.F("Update.Failed", path);

            Assert.Contains(path, sentence);
            Assert.Equal(language.Code == "ar", sentence.Contains(Ltr));
            Assert.Equal(language.Code == "ar", Loc.Current.IsRightToLeft);
            Assert.False(Loc.Plain(sentence).Any(c => c is '\u200e' or '\u200f')); // so từng ký tự: phép so chuỗi theo ngôn ngữ bỏ qua các dấu này
        }
    }

    /// <summary>
    /// Bản dịch: không dùng các dấu mà phông của macOS không có (hiện thành ô vuông), không chen dấu vào giữa một tên hay địa chỉ, và chữ của cửa sổ dòng lệnh thì sạch hoàn toàn vì người dùng chép tham số từ đó.
    /// </summary>
    [Fact]
    public void ArabicTexts_UseOnlyMarksThatFontsHave()
    {
        var texts = Loc.TableResources("ar").SelectMany(resource =>
        {
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream(resource)!;
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        }).ToList();
        Assert.True(texts.Count > 3000);
        foreach (var (key, text) in texts)
        {
            Assert.False(text.Any(c => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'), key);
            Assert.False(Regex.IsMatch(text, "[A-Za-z0-9/._-][\u200e\u200f]+[A-Za-z0-9/_-]"), key);
            if (Regex.IsMatch(key, @"^(Cli\.|Install\.Usage\.|\w+\.Cli\.)"))
            {
                Assert.Equal(text, Loc.Plain(text));
            }
        }
    }
}
