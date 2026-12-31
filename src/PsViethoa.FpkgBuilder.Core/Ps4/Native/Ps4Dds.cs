using System.Buffers.Binary;
using ImageMagick;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Ảnh DDS (DXT1, không mipmap) mà PS4 dùng thay PNG của icon và nền. Publishing Tools luôn tạo lại chúng từ PNG.</summary>
internal static class Ps4Dds
{
    /// <summary>Mục DDS ứng với một mục PNG (icon0, pic0, pic1 và các bản theo ngôn ngữ), null nếu mục đó không có DDS.</summary>
    public static uint? TargetId(uint id) => id switch
    {
        >= 0x1200 and <= 0x121F => id + 0x80,
        0x1220 => 0x12A0,
        0x1006 => 0x12C0,
        >= 0x1241 and <= 0x125F => id + 0x80,
        _ => null,
    };

    public static byte[] Encode(byte[] png, string name, CancellationToken token)
    {
        using var image = new MagickImage(png);
        int width = (int)image.Width, height = (int)image.Height;
        using var pixels = image.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.RGB) ?? throw new InvalidDataException(name);
        return Encode(rgb, width, height, token);
    }

    public static byte[] Encode(byte[] rgb, int width, int height, CancellationToken token)
    {
        int columns = (width + 3) / 4, rows = (height + 3) / 4;
        var data = new byte[128 + columns * rows * 8];
        void Put(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), value);
        "DDS "u8.CopyTo(data);
        Put(4, 124);
        Put(8, 0x000A1007);
        Put(12, height);
        Put(16, width);
        Put(20, columns * rows * 8);
        Put(28, 1);
        Put(76, 32);
        Put(80, 4);
        "DXT1"u8.CopyTo(data.AsSpan(84));
        Put(108, 0x00401008);
        Parallel.For(0, rows, new ParallelOptions { CancellationToken = token }, row =>
        {
            Span<byte> block = stackalloc byte[48];
            for (var column = 0; column < columns; column++)
            {
                for (var i = 0; i < 16; i++)
                {
                    var y = Math.Min(height - 1, row * 4 + i / 4);
                    var x = Math.Min(width - 1, column * 4 + i % 4);
                    rgb.AsSpan((y * width + x) * 3, 3).CopyTo(block[(i * 3)..]);
                }

                Ps4Dxt1.EncodeBlock(block, data.AsSpan(128 + (row * columns + column) * 8, 8));
            }
        });
        return data;
    }
}
