using Avalonia.Skia;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Ảnh nhoè của thứ nằm dưới một tấm kính, trên luồng dựng hình. Mỗi khung hình: chụp đúng vùng cần trên bề mặt đang vẽ (lúc đó chỉ mới có những thứ nằm dưới) rồi nhoè. Không lấy điểm ảnh ngoài vùng nên giống
/// backdrop-filter của trình duyệt và không cần vẽ rộng hơn.
/// <para>
/// Avalonia chỉ vẽ lại vùng vừa đổi. Nếu vùng đó chỉ chạm một phần của kính thì phần còn lại trên bề mặt là ảnh kính của khung trước, không phải thứ nằm dưới: nhoè tiếp sẽ thành nhoè chồng nhoè. Khi đó dùng lại
/// ảnh nhoè đã có và báo để tấm kính được vẽ lại trọn vẹn ở khung kế tiếp. Không có gì đổi thì không có khung hình nào.
/// </para>
/// </summary>
internal sealed class Frost
{
    // Độ đậm màu 180% như saturate(180%) của CSS.
    private static readonly SKColorFilter Vivid = SKColorFilter.CreateColorMatrix(Saturation(1.8f));

    private SKImage? _image;
    private SKRectI _covered;
    private SKRectI _place;
    private SKRectI _reachable;

    /// <summary>Không có GPU thì nhoè mỗi khung hình bằng CPU quá chậm, nên thôi. Riêng khi chụp cửa sổ ra ảnh thì chỉ nhoè một lần, nên vẫn làm.</summary>
    public static bool Can(in LiveSurface surface) => surface.Lease.SkSurface != null && (surface.Offscreen || surface.Lease.GrContext is { IsAbandoned: false });

    public void Clear()
    {
        _image?.Dispose();
        _image = null;
    }

    /// <summary>
    /// Cập nhật ảnh nhoè của khung <paramref name="local"/> (toạ độ của control). <paramref name="still"/>: thứ ở dưới không đổi, còn ảnh và còn đúng chỗ thì dùng lại. False = khung hình này chỉ vẽ lại một phần của khung, ảnh đang giữ có thể đã cũ.
    /// </summary>
    public bool Refresh(in LiveSurface surface, SKRect local, float blur, bool vivid, bool still = false)
    {
        var canvas = surface.Canvas;
        var mapped = SKRectI.Ceiling(canvas.TotalMatrix.MapRect(local), true);
        var place = new SKRectI(Math.Max(0, mapped.Left), Math.Max(0, mapped.Top), Math.Max(0, mapped.Right), Math.Max(0, mapped.Bottom));
        var clip = SKRectI.Intersect(canvas.DeviceClipBounds, place);
        if (still && !surface.Whole && _image != null && place == _place)
        {
            return true;
        }

        if (surface.Whole)
        {
            // Lệnh vẽ này phủ cả khung: phần thấy được bây giờ là nhiều nhất có thể (khung cha hay mép cửa sổ có thể cắt bớt).
            _place = place;
            _reachable = clip;
        }

        var whole = surface.Whole || clip == place || (place == _place && clip == _reachable);
        if ((whole || _image == null) && !clip.IsEmpty)
        {
            Take(surface.Lease, place, blur * canvas.TotalMatrix.MapRadius(1), vivid);
        }

        return whole;
    }

    /// <summary>Cọ tô bằng ảnh nhoè, đặt đúng vào chỗ nó được chụp. Null = không có ảnh.</summary>
    public SKShader? CreateShader(SKCanvas canvas)
    {
        if (_image is not { } image || !canvas.TotalMatrix.TryInvert(out var toLocal))
        {
            return null;
        }

        var spread = SKMatrix.CreateScaleTranslation((float)_covered.Width / image.Width, (float)_covered.Height / image.Height, _covered.Left, _covered.Top);
        return image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, toLocal.PreConcat(spread));
    }

    /// <summary>Chụp rồi nhoè. Làm ở nửa hay một phần tư độ phân giải khi độ nhoè đủ lớn: mắt không thấy khác mà nhẹ đi nhiều lần.</summary>
    private void Take(ISkiaSharpApiLease lease, SKRectI place, float sigma, bool vivid)
    {
        Clear();
        using var below = lease.SkSurface!.Snapshot(place);
        if (below == null)
        {
            return;
        }

        // Nhoè bằng CPU (chụp ra ảnh) thì Skia coi ngoài ảnh là trong suốt, mép kính bị nhạt: chừa lề ba lần độ nhoè, tô lề bằng cách kẹp mép. Trên GPU thì chính bộ lọc kẹp được mép.
        var step = sigma >= 32 ? 4 : sigma >= 16 ? 2 : 1;
        var pad = lease.GrContext == null ? (int)Math.Ceiling(sigma / step * 3) : 0;
        var (width, height) = ((below.Width + step - 1) / step, (below.Height + step - 1) / step);
        var info = new SKImageInfo(width + (2 * pad), height + (2 * pad), SKImageInfo.PlatformColorType, SKAlphaType.Premul);
        using var surface = lease.GrContext is { } gpu ? SKSurface.Create(gpu, true, info) : SKSurface.Create(info);
        if (surface == null)
        {
            return;
        }

        // Hai lượt: thu nhỏ trước, rồi nhoè ảnh nhỏ. Mép dùng kiểu kẹp (lặp lại điểm ngoài cùng) nên không tối đi ở viền.
        using var paint = new SKPaint();
        paint.FilterQuality = SKFilterQuality.Low;
        paint.BlendMode = SKBlendMode.Src;
        var small = below;
        if (step > 1 || pad > 0)
        {
            using (var shader = below.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.CreateScaleTranslation(1f / step, 1f / step, pad, pad)))
            {
                paint.Shader = shader;
                surface.Canvas.DrawRect(info.Rect, paint);
                paint.Shader = null;
            }

            small = surface.Snapshot();
        }

        using var filter = SKImageFilter.CreateBlur(sigma / step, sigma / step, SKShaderTileMode.Clamp, null, new SKImageFilter.CropRect(info.Rect));
        paint.ImageFilter = filter;
        paint.ColorFilter = vivid ? Vivid : null;
        surface.Canvas.DrawImage(small, 0, 0, paint);
        if (!ReferenceEquals(small, below))
        {
            small.Dispose();
        }

        _image = pad > 0 ? surface.Snapshot(SKRectI.Create(pad, pad, width, height)) : surface.Snapshot();
        _covered = SKRectI.Create(place.Left, place.Top, width * step, height * step);
    }

    private static float[] Saturation(float s)
    {
        const float r = 0.2126f, g = 0.7152f, b = 0.0722f;
        var n = 1 - s;
        return
        [
            (n * r) + s, n * g, n * b, 0, 0,
            n * r, (n * g) + s, n * b, 0, 0,
            n * r, n * g, (n * b) + s, 0, 0,
            0, 0, 0, 1, 0,
        ];
    }
}
