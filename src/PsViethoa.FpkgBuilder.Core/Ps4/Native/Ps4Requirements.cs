namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Phiên bản hệ thống tối thiểu mà các tính năng trong gói cần. Publishing Tools ghi vào SYSTEM_VER khi cao hơn SDK của game; bảng đo từng tính năng
/// một với bản 3.87.
/// </summary>
internal static class Ps4Requirements
{
    private const uint Lowest = 0x01000000;

    /// <summary>Bit của ATTRIBUTE và ATTRIBUTE2 cần hệ thống mới hơn 1.00 (chỉ cần có trường ATTRIBUTE2 là đã cần 4.00).</summary>
    private static readonly (int Bit, uint Version)[] Attribute = [(14, 0x03550000), (15, 0x03000000), (16, 0x03000000), (17, 0x03000000), (22, 0x03100000), (23, 0x03700000), (29, 0x04000000)];
    private static readonly (int Bit, uint Version)[] Attribute2 =
    [
        (6, 0x05000000), (11, 0x04700000), (12, 0x04700000), (13, 0x05000000), (14, 0x05500000), (15, 0x05500000), (16, 0x05500000), (17, 0x05500000), (18, 0x06000000),
        (20, 0x06500000), (21, 0x06700000), (22, 0x07000000), (23, 0x05050000), (24, 0x05050000), (25, 0x05050000), (26, 0x05050000),
    ];

    /// <summary>Ngôn ngữ thêm sau: 21–22 từ 2.50, 23–29 từ 5.00.</summary>
    private static uint Language(uint index) => index switch
    {
        21 or 22 => 0x02500000,
        >= 23 and <= 29 => 0x05000000,
        _ => Lowest,
    };

    public static uint SystemVersion(IEnumerable<uint> entries, Ps4SystemParameters parameters)
    {
        var version = Lowest;
        void Need(uint value) => version = Math.Max(version, value);
        foreach (var id in entries)
        {
            Need(id switch
            {
                >= 0x1201 and <= 0x121F => Language(id - 0x1201),
                >= 0x1241 and <= 0x125F => Math.Max(0x01700000, Language(id - 0x1241)),
                >= 0x1261 and <= 0x127F => Language(id - 0x1261),
                0x1004 or 0x1005 => 0x02000000, // pronunciation
                0x100B => 0x03500000,           // shareparam.json
                >= 0x1600 and <= 0x17FF => 0x01500000, // keymap_rp
                _ => Lowest,
            });
        }

        foreach (var key in parameters.Keys)
        {
            if (key.StartsWith("TITLE_", StringComparison.Ordinal) && uint.TryParse(key.AsSpan(6), out var language))
            {
                Need(Language(language));
            }
            else if (key == "ATTRIBUTE2")
            {
                Need(0x04000000);
            }
            else if (key == "REMOTE_PLAY_KEY_ASSIGN" || key.StartsWith("USER_DEFINED_PARAM_", StringComparison.Ordinal))
            {
                Need(0x01500000);
            }
        }

        void Bits(uint value, (int Bit, uint Version)[] table)
        {
            foreach (var (bit, needed) in table)
            {
                Need((value >> bit & 1) != 0 ? needed : Lowest);
            }
        }

        Bits(parameters.Integer("ATTRIBUTE"), Attribute);
        var second = parameters.Integer("ATTRIBUTE2");
        Bits(second, Attribute2);
        return version;
    }
}
