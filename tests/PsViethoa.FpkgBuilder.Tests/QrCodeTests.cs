using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Mã QR của ta so từng ô với mã do CoreImage của macOS tạo cho cùng chuỗi (mức M), đủ bản 1 tới 5. Mỗi số là một hàng, viết hệ 16, bit cao nhất ở bên trái.</summary>
public class QrCodeTests
{
    public static TheoryData<string, int, string> Known => new()
    {
        { "psviethoa", 1,
            "1fdc7f 105241 174c5d 175e5d 174a5d 104b41 1fd57f 1300 16e34b ba7f7 1b42a7 14861a 7f178 1e52 1fdb34 10542e 17496c 175666 17594c 1048a1 1fd8b4" },
        { "psviethoa helper media", 2,
            "1fdf47f 1051841 1754f5d 174095d 175845d 1045541 1fd557f 2a00 13fa697 142f61e 14763fd 3910cc 97436b 1b11716 1c6cb17 133916d 115bbff 1a31c 1fddd55 105ab18 175ebf3 175ddcf 17469bb 104f84f 1fdb969" },
        { "http://psviethoa.local/page/media", 3,
            "1fd43e7f 10586541 1740e75d 175e1a5d 174c8e5d 104a4341 1fd5557f 17c900 16e8de4b 15bd3771 11486886 1230e469 10fb080c 16938a43 15484f2f e99a382 1a5a07b2 9aea126 114a304c 7be0cc4 e5bb9fc 13dd1f 1fd9875a 105f0513 174a69fe 17557095 17570529 104c71aa 1fd3c5aa" },
        { "http://[fe80::a:b:c:d]/psviethoa/helper/page/cheats", 4,
            "1fc81177f 104724541 175071f5d 175b2475d 1751f935d 105502041 1fd55557f 1c13800 17c0de47c 17869fb8d 1e5bf8116 1c2fbed5f 1dcb7251b 1a3aaca43 1dc579846 1d15e2ecc 17e0690b1 1995276d a4db59d4 e9d629de 66bc57b8 1625f32cd 17c3840ae 12b65596f 155f085f0 1e9bb15 1fc6a8f56 10575ed17 1759f35fb 1758a7bbb 17513d364 104c2083c 1fd47933a" },
        { "http://psviethoa.local/page/media/cheats/games/files/saves/settings/phone", 5,
            "1fd35db07f 1057973541 174a252f5d 17524a5a5d 174a9b9f5d 104c838441 1fd555557f 145d6300 16ebb3964b 1ab7b0eda2 16ca20f9b8 a0da638cc ee5884ef7 a3df2177b 2f84f5126 9bedca683 13f27fca8d 15991b7247 185536d6c7 8eca57e2 84e9ce591 79e873128 1d67992060 1196775cd6 194e247fd5 a15d9b7f a4877944a 1729d1d6d3 66cb5c9f7 17e9fb11 1fdc29455f 1056106711 174b4685f2 175da724d1 1753596ed4 1049951c1c 1fd2ba5cbf" },
    };

    [Theory]
    [MemberData(nameof(Known))]
    public void Encode_MatchesKnownCode(string text, int version, string rows)
    {
        var code = QrCode.Encode(text);

        Assert.Equal(version, code.Version);
        Assert.Equal(17 + (4 * version), code.Size);
        var drawn = Enumerable.Range(0, code.Size).Select(y => Enumerable.Range(0, code.Size).Aggregate(0L, (row, x) => (row << 1) | (code[x, y] ? 1L : 0)).ToString("x"));
        Assert.Equal(rows.Split(' '), drawn);
    }

    /// <summary>Bản nhỏ nhất vừa đủ chỗ, tính cả 12 bit đầu.</summary>
    [Theory]
    [InlineData(14, 1)]
    [InlineData(15, 2)]
    [InlineData(26, 2)]
    [InlineData(27, 3)]
    [InlineData(42, 3)]
    [InlineData(43, 4)]
    [InlineData(62, 4)]
    [InlineData(63, 5)]
    [InlineData(QrCode.Longest, 5)]
    public void Encode_TakesSmallestVersion(int length, int version) => Assert.Equal(version, QrCode.Encode(new string('x', length)).Version);

    [Fact]
    public void Encode_RefusesWhatDoesNotFit()
    {
        Assert.Throws<ArgumentException>(() => QrCode.Encode(new string('x', QrCode.Longest + 1)));
        // Đếm theo byte UTF-8 chứ không theo chữ.
        Assert.Throws<ArgumentException>(() => QrCode.Encode(new string('ệ', 29)));
    }
}
