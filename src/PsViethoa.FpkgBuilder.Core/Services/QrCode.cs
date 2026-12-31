using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Mã QR cho một chuỗi ngắn (địa chỉ để điện thoại quét): chế độ byte, bản 1 tới 5, mức sửa lỗi M, theo ISO/IEC 18004. Đủ cho 84 byte; dài hơn thì ném lỗi chứ không tạo mã thiếu. Không cần thư viện ngoài.
/// </summary>
public sealed class QrCode
{
    /// <summary>Mỗi bản ở mức M: số khối, byte dữ liệu mỗi khối, byte sửa lỗi mỗi khối, tâm ô canh góc dưới phải (0 = không có).</summary>
    private static readonly (int Blocks, int Data, int Check, int Align)[] Versions = [(1, 16, 10, 0), (1, 28, 16, 18), (1, 44, 26, 22), (2, 32, 18, 26), (2, 43, 24, 30)];

    /// <summary>Số byte dài nhất mã hoá được.</summary>
    public const int Longest = 84;

    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];

    private readonly bool[] _dark;
    private readonly bool[] _fixed;

    static QrCode()
    {
        // Trường GF(256) với đa thức 0x11D.
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = Exp[i + 255] = (byte)x;
            Log[x] = (byte)i;
            x = (x << 1) ^ (x >= 128 ? 0x11D : 0);
        }
    }

    private QrCode(int version)
    {
        Version = version;
        Size = 17 + (4 * version);
        _dark = new bool[Size * Size];
        _fixed = new bool[Size * Size];
    }

    public int Version { get; }

    /// <summary>Số ô mỗi cạnh, chưa kể lề trắng (phải chừa 4 ô mỗi bên).</summary>
    public int Size { get; }

    /// <summary>Mẫu mặt nạ đã dùng, 0..7.</summary>
    public int Mask { get; private set; }

    public bool this[int x, int y] => _dark[(y * Size) + x];

    public static QrCode Encode(string text) => Encode(text, null);

    /// <param name="mask">Bắt dùng một mặt nạ (chỉ để kiểm tra); null = chọn mặt nạ ít điểm phạt nhất theo chuẩn.</param>
    internal static QrCode Encode(string text, int? mask)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var version = Array.FindIndex(Versions, v => bytes.Length <= (v.Blocks * v.Data) - 2) + 1;
        if (version == 0)
        {
            throw new ArgumentException($"QR: {bytes.Length} > {Longest} byte", nameof(text));
        }

        var code = new QrCode(version);
        code.DrawPatterns();
        code.DrawData(Protect(Pack(bytes, version), version));
        code.Apply(mask ?? code.BestMask());
        return code;
    }

    /// <summary>4 bit chế độ, 8 bit độ dài, dữ liệu, dấu hết, rồi lấp bằng EC 11.</summary>
    private static byte[] Pack(byte[] bytes, int version)
    {
        var (blocks, size, _, _) = Versions[version - 1];
        var data = new byte[blocks * size];
        data[0] = (byte)(0x40 | (bytes.Length >> 4));
        data[1] = (byte)(bytes.Length << 4);
        for (var i = 0; i < bytes.Length; i++)
        {
            data[i + 1] |= (byte)(bytes[i] >> 4);
            data[i + 2] = (byte)(bytes[i] << 4);
        }

        for (int i = bytes.Length + 2, n = 0; i < data.Length; i++, n++)
        {
            data[i] = (byte)(n % 2 == 0 ? 0xEC : 0x11);
        }

        return data;
    }

    /// <summary>Thêm mã Reed–Solomon cho từng khối rồi xếp xen kẽ các khối.</summary>
    private static byte[] Protect(byte[] data, int version)
    {
        var (blocks, size, check, _) = Versions[version - 1];
        var generator = new byte[check];
        generator[^1] = 1;
        for (var (i, root) = (0, 1); i < check; i++, root = Multiply(root, 2))
        {
            for (var j = 0; j < check; j++)
            {
                generator[j] = (byte)(Multiply(generator[j], root) ^ (j + 1 < check ? generator[j + 1] : 0));
            }
        }

        var result = new byte[blocks * (size + check)];
        for (var b = 0; b < blocks; b++)
        {
            var rest = new byte[check];
            for (var i = 0; i < size; i++)
            {
                var value = data[(b * size) + i];
                result[(i * blocks) + b] = value;
                var factor = value ^ rest[0];
                Array.Copy(rest, 1, rest, 0, check - 1);
                rest[^1] = 0;
                for (var j = 0; j < check; j++)
                {
                    rest[j] ^= (byte)Multiply(generator[j], factor);
                }
            }

            for (var i = 0; i < check; i++)
            {
                result[(blocks * size) + (i * blocks) + b] = rest[i];
            }
        }

        return result;
    }

    private static int Multiply(int a, int b) => a == 0 || b == 0 ? 0 : Exp[Log[a] + Log[b]];

    // ───────── Vẽ ─────────

    private void Set(int x, int y, bool dark)
    {
        _dark[(y * Size) + x] = dark;
        _fixed[(y * Size) + x] = true;
    }

    private void DrawPatterns()
    {
        for (var i = 0; i < Size; i++)
        {
            Set(6, i, i % 2 == 0);
            Set(i, 6, i % 2 == 0);
        }

        foreach (var (cx, cy) in ((int, int)[])[(3, 3), (Size - 4, 3), (3, Size - 4)])
        {
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var (x, y) = (cx + dx, cy + dy);
                    if (x >= 0 && y >= 0 && x < Size && y < Size)
                    {
                        var ring = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        Set(x, y, ring is not (2 or 4));
                    }
                }
            }
        }

        if (Versions[Version - 1].Align is > 0 and var centre)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    Set(centre + dx, centre + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            }
        }

        // Giữ chỗ cho thông tin định dạng; giá trị thật viết sau khi chọn mặt nạ.
        DrawFormat(0);
    }

    /// <summary>Mức M (00) và số mặt nạ, bảo vệ bằng BCH(15,5), viết hai lần.</summary>
    private void DrawFormat(int mask)
    {
        var rest = mask;
        for (var i = 0; i < 10; i++)
        {
            rest = (rest << 1) ^ ((rest >> 9) * 0x537);
        }

        var bits = ((mask << 10) | rest) ^ 0x5412;
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        for (var i = 0; i < 15; i++)
        {
            // Quanh ô tìm trên trái, tránh hàng và cột định thời.
            var (x, y) = i < 6 ? (8, i) : i < 8 ? (8, i + 1) : i == 8 ? (7, 8) : (14 - i, 8);
            Set(x, y, Bit(i));

            // Bản thứ hai: dưới ô tìm trên phải, rồi cạnh ô tìm dưới trái.
            (x, y) = i < 8 ? (Size - 1 - i, 8) : (8, Size - 15 + i);
            Set(x, y, Bit(i));
        }

        Set(8, Size - 8, true);
    }

    /// <summary>Đi từng cặp cột từ phải sang trái, lên rồi xuống, bỏ qua các ô cố định.</summary>
    private void DrawData(byte[] data)
    {
        var bit = 0;
        for (var right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (var step = 0; step < Size; step++)
            {
                var y = ((right + 1) & 2) == 0 ? Size - 1 - step : step;
                for (var x = right; x > right - 2; x--)
                {
                    if (!_fixed[(y * Size) + x] && bit < data.Length * 8)
                    {
                        _dark[(y * Size) + x] = ((data[bit >> 3] >> (7 - (bit & 7))) & 1) != 0;
                        bit++;
                    }
                }
            }
        }
    }

    private static bool Flips(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => ((x / 3) + (y / 2)) % 2 == 0,
        5 => (x * y % 2) + (x * y % 3) == 0,
        6 => ((x * y % 2) + (x * y % 3)) % 2 == 0,
        _ => (((x + y) % 2) + (x * y % 3)) % 2 == 0,
    };

    private void Toggle(int mask)
    {
        for (var i = 0; i < _dark.Length; i++)
        {
            _dark[i] ^= !_fixed[i] && Flips(mask, i % Size, i / Size);
        }
    }

    private void Apply(int mask)
    {
        Mask = mask;
        Toggle(mask);
        DrawFormat(mask);
    }

    private int BestMask()
    {
        var (best, least) = (0, int.MaxValue);
        for (var mask = 0; mask < 8; mask++)
        {
            Apply(mask);
            var points = Penalty();
            Toggle(mask);
            if (points < least)
            {
                (best, least) = (mask, points);
            }
        }

        return best;
    }

    /// <summary>Bốn luật phạt của chuẩn: dãy cùng màu, khối 2×2, hình giống ô tìm, và lệch xa tỉ lệ một nửa tối.</summary>
    private int Penalty()
    {
        var points = 0;
        for (var line = 0; line < Size; line++)
        {
            points += Runs(i => this[i, line]) + Runs(i => this[line, i]);
        }

        for (var y = 0; y < Size - 1; y++)
        {
            for (var x = 0; x < Size - 1; x++)
            {
                var color = this[x, y];
                points += color == this[x + 1, y] && color == this[x, y + 1] && color == this[x + 1, y + 1] ? 3 : 0;
            }
        }

        var share = _dark.Count(dark => dark) * 100.0 / _dark.Length;
        return points + ((int)(Math.Abs(share - 50) / 5) * 10);
    }

    private int Runs(Func<int, bool> at)
    {
        var (points, run, bits) = (0, 0, 0);
        for (var i = 0; i < Size; i++)
        {
            run = i > 0 && at(i) == at(i - 1) ? run + 1 : 1;
            points += run == 5 ? 3 : run > 5 ? 1 : 0;
            bits = ((bits << 1) | (at(i) ? 1 : 0)) & 0x7FF;
            // 1:1:3:1:1 có bốn ô sáng ở một bên.
            points += i >= 10 && bits is 0b10111010000 or 0b00001011101 ? 40 : 0;
        }

        return points;
    }
}
