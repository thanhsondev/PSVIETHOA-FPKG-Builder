using System.Buffers.Binary;
using BCnEncoder.Decoder;
using ImageMagick;
using LibProsperoPkg.PKG;

namespace PsViethoa.FpkgBuilder.Core.Fast;

/// <summary>
/// Ảnh DDS (BC7) của sce_sys mà PS5 đọc cho icon/pic. Publishing Tools luôn tạo lại chúng từ PNG; engine tích hợp dùng DDS có sẵn, thiếu thì mã
/// hoá bằng bộ .NET một luồng (hơn một phút cho ba ảnh 4K). Ở đây: DDS của nguồn được giữ khi khớp PNG, còn lại mã hoá bằng mọi nhân.
/// </summary>
public static unsafe class SceSysDds
{
    /// <summary>PNG → DDS engine ghi vào gói (cùng danh sách với Publishing Tools).</summary>
    public static readonly IReadOnlyList<(string Png, string Dds)> Images =
        [("icon0.png", "icon0.dds"), ("pic0.png", "pic0.dds"), ("pic1.png", "pic1.dds"), ("pic2.png", "pic2.dds")];

    private const int HeaderSize = 148;
    private const int SampledRows = 48;
    private const double SameImageThreshold = 10;

    /// <summary>Mã hoá một tệp PNG thành DDS DX10 BC7_UNORM, không mipmap.</summary>
    public static byte[] Encode(string pngPath, CancellationToken cancellationToken)
    {
        using var image = new MagickImage(pngPath);
        var width = (int)image.Width;
        var height = (int)image.Height;
        using var pixels = image.GetPixels();
        var rgba = pixels.ToByteArray(PixelMapping.RGBA) ?? throw new InvalidDataException(Path.GetFileName(pngPath));
        if (FastNative.Native is not { } native)
        {
            return ProsperoDdsEncoder.EncodeRgbaToDds(rgba, width, height);
        }

        var columns = (width + 3) / 4;
        var rows = (height + 3) / 4;
        var output = new byte[HeaderSize + columns * rows * 16];
        WriteHeader(output, width, height);
        const int Band = 8;
        Parallel.For(0, (rows + Band - 1) / Band, new ParallelOptions { CancellationToken = cancellationToken }, band =>
        {
            var first = band * Band;
            fixed (byte* source = rgba)
            fixed (byte* target = output)
            {
                native.Bc7(source, width, height, first, Math.Min(Band, rows - first), target + HeaderSize + (long)first * columns * 16);
            }
        });
        return output;
    }

    /// <summary>
    /// DDS của nguồn có đúng là ảnh PNG này không: cùng kích thước, BC7, và các hàng lấy mẫu gần giống nhau. Người dùng thay icon0.png mà quên
    /// icon0.dds thì trả về false — PS5 hiện ảnh DDS, nên gói phải mang bản mã hoá từ PNG mới như Publishing Tools làm.
    /// </summary>
    public static bool Matches(string pngPath, string ddsPath)
    {
        try
        {
            var dds = File.ReadAllBytes(ddsPath);
            if (dds.Length < HeaderSize || !dds.AsSpan(0, 4).SequenceEqual("DDS "u8) || !dds.AsSpan(84, 4).SequenceEqual("DX10"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(128)) is not (98 or 99))
            {
                return false;
            }

            using var image = new MagickImage(pngPath);
            var width = (int)image.Width;
            var height = (int)image.Height;
            var columns = (width + 3) / 4;
            var rows = (height + 3) / 4;
            if (BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(12)) != height || BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(16)) != width ||
                dds.Length < HeaderSize + (long)columns * rows * 16)
            {
                return false;
            }

            using var pixels = image.GetPixels();
            var rgba = pixels.ToByteArray(PixelMapping.RGBA)!;
            var stride = columns * 16;
            var step = Math.Max(1, rows / SampledRows);
            var picked = Enumerable.Range(0, rows).Where(row => row % step == step / 2).ToArray();
            var sample = new byte[picked.Length * stride];
            for (var i = 0; i < picked.Length; i++)
            {
                dds.AsSpan(HeaderSize + picked[i] * stride, stride).CopyTo(sample.AsSpan(i * stride));
            }

            var decoded = new BcDecoder().DecodeRaw(sample, columns * 4, picked.Length * 4, BCnEncoder.Shared.CompressionFormat.Bc7);
            double difference = 0, weight = 0;
            for (var i = 0; i < picked.Length; i++)
            {
                for (var y = 0; y < 4 && picked[i] * 4 + y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var actual = decoded[(i * 4 + y) * columns * 4 + x];
                        var at = ((picked[i] * 4 + y) * width + x) * 4;
                        var alpha = rgba[at + 3];
                        difference += alpha * (Math.Abs(actual.r - rgba[at]) + Math.Abs(actual.g - rgba[at + 1]) + Math.Abs(actual.b - rgba[at + 2])) / 3.0;
                        weight += alpha;
                    }
                }
            }

            return weight == 0 || difference / weight < SameImageThreshold;
        }
        catch (Exception ex) when (ex is IOException or MagickException or InvalidDataException or ArgumentException or NotSupportedException or FormatException)
        {
            return false;
        }
    }

    private static void WriteHeader(Span<byte> header, int width, int height)
    {
        "DDS "u8.CopyTo(header);
        void Put(Span<byte> target, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(target[offset..], value);
        Put(header, 4, 124);
        Put(header, 8, 0xA1007); // CAPS | HEIGHT | WIDTH | PIXELFORMAT | MIPMAPCOUNT | LINEARSIZE
        Put(header, 12, (uint)height);
        Put(header, 16, (uint)width);
        Put(header, 20, (uint)((width + 3) / 4 * ((height + 3) / 4) * 16));
        Put(header, 28, 1);
        Put(header, 76, 32);
        Put(header, 80, 4);
        "DX10"u8.CopyTo(header[84..]);
        Put(header, 108, 0x1000);
        Put(header, 128, 98); // DXGI_FORMAT_BC7_UNORM
        Put(header, 132, 3);
        Put(header, 140, 1);
    }
}
