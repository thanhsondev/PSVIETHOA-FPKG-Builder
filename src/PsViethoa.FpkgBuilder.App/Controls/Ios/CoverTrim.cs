using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Bỏ viền trơn quanh ảnh bìa (ảnh ngang nằm giữa hai dải trắng hay đen, ảnh có khung trắng) để ảnh lấp đầy hộp như các game khác. Chỉ bỏ khi chắc là viền: hai phía đối diện cùng một màu trơn, và ngay sau viền phần lớn hàng ảnh đã khác màu.
/// Logo nằm giữa nền trơn thì không phải viền, giữ nguyên.
/// </summary>
internal static class CoverTrim
{
    private const int Near = 14;

    public static Bitmap Trim(Bitmap picture)
    {
        var size = picture.PixelSize;
        if (size.Width < 32 || size.Height < 32)
        {
            return picture;
        }

        var stride = size.Width * 4;
        var bytes = Marshal.AllocHGlobal(stride * size.Height);
        try
        {
            picture.CopyPixels(new PixelRect(size), bytes, stride * size.Height, stride);
            var (top, bottom) = Bands(bytes, stride, size.Height, size.Width, true);
            var (left, right) = Bands(bytes, stride, size.Width, size.Height, false);
            if (top + bottom + left + right == 0)
            {
                return picture;
            }

            var (width, height) = (size.Width - left - right, size.Height - top - bottom);
            return new Bitmap(picture.Format ?? PixelFormats.Bgra8888, picture.AlphaFormat ?? AlphaFormat.Premul, bytes + (top * stride) + (left * 4), new PixelSize(width, height), new Vector(96, 96), stride);
        }
        catch (NotSupportedException)
        {
            return picture;
        }
        finally
        {
            Marshal.FreeHGlobal(bytes);
        }
    }

    /// <summary>Bề dày của viền ở đầu và cuối một chiều; (0, 0) khi không phải viền.</summary>
    private static unsafe (int First, int Last) Bands(nint bytes, int stride, int count, int length, bool rows)
    {
        var data = (byte*)bytes;
        byte* At(int line, int along) => rows ? data + (line * stride) + (along * 4) : data + (along * stride) + (line * 4);
        static bool Same(byte* a, byte* b) => Math.Abs(a[0] - b[0]) <= Near && Math.Abs(a[1] - b[1]) <= Near && Math.Abs(a[2] - b[2]) <= Near;

        // Bao nhiêu phần của một hàng (hay cột) khác màu viền.
        double Other(int line, byte* color)
        {
            var other = 0;
            for (var i = 0; i < length; i++)
            {
                other += Same(At(line, i), color) ? 0 : 1;
            }

            return (double)other / length;
        }

        var ground = At(0, 0);
        if (!Same(ground, At(count - 1, 0)))
        {
            return default;
        }

        var (first, last) = (0, 0);
        while (first < count / 2 && Other(first, ground) < 0.004)
        {
            first++;
        }

        while (last < count / 2 && Other(count - 1 - last, ground) < 0.004)
        {
            last++;
        }

        // Viền thật thì hai bên dày gần bằng nhau; phía trong viền ảnh bắt đầu ngay chứ không lác đác như một logo.
        if (first < count * 0.015 || last < count * 0.015 || Math.Abs(first - last) > count * 0.06 || first + last > count * 0.55)
        {
            return default;
        }

        var inside = Math.Max(2, count / 100);
        return Other(first + inside, ground) > 0.6 && Other(count - 1 - last - inside, ground) > 0.6 ? (first + 1, last + 1) : default;
    }
}
