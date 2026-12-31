using ImageMagick;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Ảnh trình bày của sce_sys mà Publishing Tools không nhận và nguồn không có .dds để dựng lại: icon tự làm lưu ở chế độ RGBA, JPEG đổi đuôi thành .png, ảnh xám,
/// 16 bit, hoặc tệp bị cụt. Script gốc dừng ở đây; ghi một bản đúng chuẩn vào .gp5-assets thì gói vẫn tạo được bằng cách chính, nguồn không đổi.
/// </summary>
internal static class PictureRepair
{
    /// <summary>Đọc được thành ảnh không (mọi định dạng quen thuộc, bất kể đuôi tệp).</summary>
    public static bool CanRead(string path)
    {
        try
        {
            using var image = new MagickImage(path);
            return image is { Width: > 0, Height: > 0 };
        }
        catch (MagickException)
        {
            return false;
        }
    }

    /// <summary>Ghi PNG 8 bit: RGBA khi <paramref name="alpha"/>, không thì RGB trên nền đen.</summary>
    /// <param name="size">Cỡ bắt buộc: phóng cho phủ kín rồi cắt phần thừa ở giữa; null = giữ cỡ của ảnh.</param>
    public static void Convert(string source, string destination, bool alpha, (int Width, int Height)? size = null)
    {
        using var image = new MagickImage(source);
        image.ColorSpace = ColorSpace.sRGB;
        image.Depth = 8;
        if (size is { } wanted && (image.Width != wanted.Width || image.Height != wanted.Height))
        {
            var (width, height) = ((uint)wanted.Width, (uint)wanted.Height);
            image.Resize(new MagickGeometry(width, height) { FillArea = true });
            image.Crop(width, height, Gravity.Center);
            image.ResetPage();
        }

        if (!alpha)
        {
            image.BackgroundColor = MagickColors.Black;
            image.Alpha(AlphaOption.Remove);
        }

        Write(image, destination, alpha);
    }

    /// <summary>icon0 hỏng hẳn: một ảnh trơn đúng cỡ, để game vẫn có ô của nó trên màn hình chính.</summary>
    public static void WritePlain(string destination)
    {
        using var image = new MagickImage(new MagickColor("#2B2F3A"), 512, 512);
        Write(image, destination, alpha: false);
    }

    private static void Write(MagickImage image, string destination, bool alpha)
    {
        image.Strip();
        image.Write(destination, alpha ? MagickFormat.Png32 : MagickFormat.Png24);
    }
}
