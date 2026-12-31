using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Ảnh bìa nhoè và tối làm nền của thẻ đang chạy. Nhoè đúng một lần vào một bitmap nhỏ rồi kéo giãn ra khi vẽ, nên mặt số chạy ở trên không làm nó phải nhoè lại. Không có ảnh thì để trống, thấy nền của thẻ.
/// </summary>
public class BlurredCover : Control
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<IImage?> SourceProperty = AvaloniaProperty.Register<BlurredCover, IImage?>(nameof(Source));
    public static readonly StyledProperty<double> BlurProperty = AvaloniaProperty.Register<BlurredCover, double>(nameof(Blur), 38);
    public static readonly StyledProperty<double> DimProperty = AvaloniaProperty.Register<BlurredCover, double>(nameof(Dim), 0.5);

    /// <summary>Ảnh nhỏ hơn khung hiển thị chừng này lần: độ nhoè lớn nên không ai thấy, mà nhanh hơn 16 lần.</summary>
    private const double Reduce = 4;

    private const float Vivid = 1.25f;

    private Bitmap? _blurred;
    private (IImage? Source, double Blur, double Dim, Size Size) _made;

    static BlurredCover()
    {
        AffectsRender<BlurredCover>(SourceProperty, BlurProperty, DimProperty);
        ClipToBoundsProperty.OverrideDefaultValue<BlurredCover>(true);
    }

    public BlurredCover() => IsHitTestVisible = false;

    public IImage? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Độ nhoè tính như blur() của CSS.</summary>
    public double Blur { get => GetValue(BlurProperty); set => SetValue(BlurProperty, value); }

    /// <summary>Độ sáng còn lại, 0..1.</summary>
    public double Dim { get => GetValue(DimProperty); set => SetValue(DimProperty, value); }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Forget();
    }

    private void Forget()
    {
        // Luồng dựng hình có thể còn đang vẽ ảnh cũ: Avalonia tự giữ một tham chiếu riêng nên bỏ ở đây là an toàn.
        _blurred?.Dispose();
        _blurred = null;
        _made = default;
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (Source is not { Size: { Width: > 0, Height: > 0 } } source || size.Width < 1 || size.Height < 1)
        {
            return;
        }

        // Kéo giãn cửa sổ vài px thì dùng lại ảnh cũ.
        var (made, blur, dim, at) = _made;
        if (_blurred == null || !ReferenceEquals(made, source) || blur != Blur || dim != Dim || Math.Abs(at.Width - size.Width) > 24 || Math.Abs(at.Height - size.Height) > 24)
        {
            Forget();
            _blurred = Make(source, size);
            _made = (source, Blur, Dim, size);
        }

        if (_blurred is { } image)
        {
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.MediumQuality }))
            {
                context.DrawImage(image, new Rect(image.Size), new Rect(size));
            }
        }
    }

    private Bitmap Make(IImage source, Size size)
    {
        // Skia nhoè bằng CPU thì coi ngoài ảnh là trong suốt nên mép bị nhạt đi: vẽ rộng thêm ba lần độ nhoè ở mỗi phía rồi cắt bỏ. Ảnh phủ rộng hơn thẻ 30% nên phần thêm vẫn có hình.
        var sigma = (float)(Blur / Reduce);
        var pad = (int)Math.Ceiling(sigma * 3);
        var shown = new PixelSize(Math.Max(8, (int)Math.Ceiling(size.Width / Reduce)), Math.Max(8, (int)Math.Ceiling(size.Height / Reduce)));
        var pixels = new PixelSize(shown.Width + (2 * pad), shown.Height + (2 * pad));
        using var small = new RenderTargetBitmap(pixels);
        using (var draw = small.CreateDrawingContext())
        {
            // Bản mẫu: ảnh phủ một khung rộng hơn thẻ 30% ở mỗi phía (inset: -30%), cắt vừa khung.
            var frame = new Rect(-0.3 * shown.Width, -0.3 * shown.Height, 1.6 * shown.Width, 1.6 * shown.Height).Translate(new Vector(pad, pad)).Union(new Rect(pixels.ToSize(1)));
            var scale = Math.Max(frame.Width / source.Size.Width, frame.Height / source.Size.Height);
            var crop = new Size(frame.Width / scale, frame.Height / scale);
            using (draw.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            {
                draw.DrawImage(source, new Rect(new Point((source.Size.Width - crop.Width) / 2, (source.Size.Height - crop.Height) / 2), crop), frame);
            }
        }

        var info = new SKImageInfo(pixels.Width, pixels.Height, SKImageInfo.PlatformColorType, SKAlphaType.Premul);
        var stride = info.RowBytes;
        var bytes = stride * pixels.Height;
        var buffer = Marshal.AllocHGlobal(bytes * 2);
        try
        {
            small.CopyPixels(new PixelRect(pixels), buffer, bytes, stride);
            using var surface = SKSurface.Create(info, buffer + bytes, stride);
            using var picture = SKImage.FromPixels(info, buffer, stride);
            using var paint = new SKPaint();
            using var tone = SKColorFilter.CreateColorMatrix(Tone(Vivid, (float)Math.Clamp(Dim, 0, 1)));
            using var filter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp, null);
            paint.ColorFilter = tone;
            paint.ImageFilter = filter;
            paint.BlendMode = SKBlendMode.Src;
            surface.Canvas.DrawImage(picture, 0, 0, paint);
            surface.Flush();

            // Phải là Bitmap bất biến: WriteableBitmap và RenderTargetBitmap bị nạp lại lên GPU ở mỗi lần vẽ.
            var format = SKImageInfo.PlatformColorType == SKColorType.Rgba8888 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888;
            return new Bitmap(format, AlphaFormat.Premul, buffer + bytes + (pad * stride) + (pad * 4), shown, new Vector(96, 96), stride);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>saturate() rồi brightness() của CSS.</summary>
    private static float[] Tone(float saturation, float light)
    {
        const float r = 0.2126f, g = 0.7152f, b = 0.0722f;
        var n = 1 - saturation;
        return
        [
            light * ((n * r) + saturation), light * n * g, light * n * b, 0, 0,
            light * n * r, light * ((n * g) + saturation), light * n * b, 0, 0,
            light * n * r, light * n * g, light * ((n * b) + saturation), 0, 0,
            0, 0, 0, 1, 0,
        ];
    }
}
