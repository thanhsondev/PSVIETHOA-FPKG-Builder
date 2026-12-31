using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Cách vẽ của một <see cref="LiveControl"/>: bất biến, tạo trên luồng giao diện, vẽ trên luồng dựng hình. Mọi màu đã được đổi sang màu của Skia từ trước.</summary>
internal abstract record LivePainter
{
    /// <summary>Phần vẽ tràn ra ngoài khung (bóng đổ).</summary>
    public virtual double Overflow => 0;

    public abstract void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values);

    /// <summary>
    /// Vẽ khi cần đọc thứ nằm dưới mình (kính). Trả về false = khung hình này chỉ vẽ lại một phần nên hình chưa đúng hẳn, hãy vẽ lại trọn vẹn ở khung kế tiếp.
    /// </summary>
    public virtual bool PaintOver(in LiveSurface surface, Size size, ReadOnlySpan<double> values)
    {
        var count = surface.Fade();
        Paint(surface.Canvas, size, values);
        surface.Canvas.RestoreToCount(count);
        return true;
    }

    /// <summary>Đổi từ bộ giá trị này sang bộ kia thì có thấy khác không? Không thì bỏ khung hình đó.</summary>
    public virtual bool Differs(ReadOnlySpan<double> before, ReadOnlySpan<double> after) => !before.SequenceEqual(after);
}

/// <summary>Bề mặt đang vẽ. <paramref name="Whole"/> = lệnh vẽ này chắc chắn phủ hết phần thấy được của hình; <paramref name="Memory"/> = thứ giữ lại giữa các khung hình.</summary>
internal readonly record struct LiveSurface(ISkiaSharpApiLease Lease, SKCanvas Canvas, bool Offscreen, bool Whole, Frost Memory)
{
    /// <summary>Skia ở đây không biết độ mờ mà Avalonia đang gộp (PushOpacity): khi nhỏ hơn 1 thì vẽ qua một lớp. Trả về mốc để RestoreToCount.</summary>
    public int Fade()
    {
        var count = Canvas.Save();
        if (Lease.CurrentOpacity < 1)
        {
            using var fade = new SKPaint();
            fade.Color = SKColors.White.WithAlpha((byte)Math.Round(Lease.CurrentOpacity * 255));
            Canvas.SaveLayer(fade);
        }

        return count;
    }
}

/// <summary>
/// Control có vài giá trị trôi (ô nền của thanh chọn, núm công tắc, mặt số, vòng tiến độ). Giá trị trôi và được vẽ ngay trên luồng dựng hình: luồng giao diện có bận tạo trang
/// thì nó vẫn mượt, không có bố cục lại, và không có gì chạy khi đã tới nơi. Đổi đích giữa chừng thì đi tiếp từ chỗ đang đứng.
/// </summary>
public abstract class LiveControl : Control
{
    private readonly double[] _targets;
    private readonly List<Move> _pending = [];
    private CompositionCustomVisual? _visual;
    private LivePainter? _painter;
    private bool _queued;

    private protected LiveControl(int channels)
    {
        _targets = new double[channels];
        IsHitTestVisible = false;
    }

    private readonly record struct Move(int Channel, double To, Curve? Curve);

    /// <summary>Được gửi đi trước, được điền ngay trước khi giao cho luồng dựng hình.</summary>
    private sealed class Update
    {
        public LivePainter? Painter { get; set; }

        public Move[] Moves { get; set; } = [];
    }

    /// <summary>Rời cây hình: bỏ những thứ đang giữ trên GPU, ngay trên luồng dựng hình.</summary>
    private sealed record Goodbye;

    private protected abstract LivePainter CreatePainter();

    /// <summary>Màu, độ dày, cỡ… đã đổi: tạo lại cách vẽ.</summary>
    protected void Repaint()
    {
        _painter = null;
        Queue();
    }

    /// <summary>Đưa một giá trị tới đích; <paramref name="curve"/> null hoặc đang giảm chuyển động thì tới ngay.</summary>
    protected void Retarget(int channel, double to, Curve? curve)
    {
        _targets[channel] = to;
        _pending.Add(new Move(channel, to, MotionSettings.Moves ? curve : null));
        Queue();
    }

    protected double TargetOf(int channel) => _targets[channel];

    /// <summary>
    /// Gộp mọi thay đổi trong cùng một lượt thành một lần gửi. Hai việc phải được xếp hàng ngay bây giờ: điền nội dung (sau khi bố cục xong) rồi mới tới gửi. Nếu để tới lúc điền mới gửi thì Avalonia dời nó sang lượt giao sau, và hình xuất hiện
    /// trễ một khung hình so với phần còn lại của trang, đúng khung hình mà PageStage chụp.
    /// </summary>
    private void Queue()
    {
        if (_visual is { } visual && !_queued)
        {
            _queued = true;
            var update = new Update();
            visual.Compositor.RequestCompositionUpdate(() => Fill(visual, update));
            visual.SendHandlerMessage(update);
        }
    }

    private void Fill(CompositionCustomVisual visual, Update update)
    {
        if (ReferenceEquals(visual, _visual))
        {
            _queued = false;
            visual.Size = new Vector(Bounds.Width, Bounds.Height);
            update.Painter = _painter ??= CreatePainter();
            update.Moves = [.. _pending];
            _pending.Clear();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (ElementComposition.GetElementVisual(this) is { } own)
        {
            _visual = own.Compositor.CreateCustomVisual(new Handler([.. _targets]));

            // Lớp hình của Avalonia mặc định cắt theo cỡ của nó; bóng đổ nằm ở ngoài.
            _visual.ClipToBounds = false;
            _pending.Clear();
            _queued = false;
            ElementComposition.SetElementChildVisual(this, _visual);
            Queue();
        }

        ActualThemeVariantChanged += OnLookChanged;
        MotionSettings.Changed += OnLookChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ActualThemeVariantChanged -= OnLookChanged;
        MotionSettings.Changed -= OnLookChanged;
        _visual?.SendHandlerMessage(new Goodbye());
        ElementComposition.SetElementChildVisual(this, null);
        _visual = null;
    }

    private void OnLookChanged(object? sender, EventArgs e) => Repaint();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            Repaint();
        }
    }

    /// <summary>
    /// Bình thường ở đây không vẽ gì: hình nằm ở lớp con trên luồng dựng hình. Chụp cửa sổ ra ảnh (RenderTargetBitmap) thì lớp con đó không có mặt, nên vẽ thẳng trạng thái đích.
    /// </summary>
    public sealed override void Render(DrawingContext context)
    {
        if (Offscreen.Is(context) && Bounds.Width > 0 && Bounds.Height > 0)
        {
            context.Custom(new Still(_painter ??= CreatePainter(), Bounds.Size, [.. _targets]));
        }
    }

    /// <summary>Số lần các control này tính hoặc vẽ; đứng yên thì không được tăng (phòng trưng bày kiểm tra).</summary>
    internal static long Work;

    private sealed class Handler(double[] start) : CompositionCustomVisualHandler
    {
        private readonly Glider[] _gliders = [.. start.Select(v => new Glider(v))];
        private readonly double[] _drawn = [.. start];
        private readonly double[] _values = [.. start];
        private readonly Frost _memory = new();
        private LivePainter? _painter;
        private bool _whole;

        private void InvalidateAll()
        {
            _whole = true;
            Invalidate();
        }

        public override void OnMessage(object message)
        {
            if (message is not Update update)
            {
                _memory.Clear();
                return;
            }

            _painter = update.Painter ?? _painter;
            var now = CompositionNow.TotalSeconds;
            foreach (var (channel, to, curve) in update.Moves)
            {
                if (curve == null)
                {
                    _gliders[channel].Jump(to);
                }
                else
                {
                    _gliders[channel].Go(to, curve, now);
                }
            }

            InvalidateAll();
            RegisterForNextAnimationFrameUpdate();
        }

        public override void OnAnimationFrameUpdate()
        {
            Work++;
            var now = CompositionNow.TotalSeconds;
            var moving = false;
            for (var i = 0; i < _gliders.Length; i++)
            {
                _values[i] = _gliders[i].At(now).Value;
                moving |= _gliders[i].IsMoving(now);
            }

            if (_painter?.Differs(_drawn, _values) != false)
            {
                InvalidateAll();
            }

            if (moving)
            {
                RegisterForNextAnimationFrameUpdate();
            }
        }

        public override Rect GetRenderBounds() => base.GetRenderBounds().Inflate(_painter?.Overflow ?? 0);

        public override void OnRender(ImmediateDrawingContext context)
        {
            Work++;
            if (_painter is { } painter && context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is { } feature)
            {
                var now = CompositionNow.TotalSeconds;
                for (var i = 0; i < _gliders.Length; i++)
                {
                    _drawn[i] = _gliders[i].At(now).Value;
                }

                using var lease = feature.Lease();
                GpuCache.Raise(lease.GrContext);
                var whole = _whole;
                _whole = false;
                var canvas = lease.SkCanvas;
                var count = canvas.Save();
                try
                {
                    if (!painter.PaintOver(new LiveSurface(lease, canvas, false, whole, _memory), new Size(EffectiveSize.X, EffectiveSize.Y), _drawn))
                    {
                        InvalidateAll();
                    }
                }
                finally
                {
                    // Một cách vẽ có lỗi thì chỉ mất hình của nó: phần cắt và phép biến đổi nó để lại không được làm hỏng những gì vẽ sau.
                    canvas.RestoreToCount(count);
                }
            }
        }
    }

    private sealed class Still(LivePainter painter, Size size, double[] values) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = new Rect(size).Inflate(painter.Overflow);

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is { } feature)
            {
                using var lease = feature.Lease();
                var memory = new Frost();
                painter.PaintOver(new LiveSurface(lease, lease.SkCanvas, true, true, memory), size, values);
                memory.Clear();
            }
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Bộ nhớ đệm GPU của Skia. Avalonia mặc định chỉ cho khoảng 28 MB, trong khi một lớp vẽ của cửa sổ 1320 × 876 ở 2× đã là 18 MB: có kính và ảnh bìa thì ảnh, bóng và chữ bị đẩy ra rồi nạp lại ở mỗi khung hình. Nới lên một lần cho mỗi
/// ngữ cảnh GPU; đây là mức trần, chỉ dùng khi cần và Skia tự trả lại.
/// </summary>
internal static class GpuCache
{
    private const long Limit = 192L * 1024 * 1024;

    private static nint _raised;

    public static void Raise(GRContext? context)
    {
        if (context != null && context.Handle != _raised)
        {
            _raised = context.Handle;
            if (context.GetResourceCacheLimit() < Limit)
            {
                context.SetResourceCacheLimit(Limit);
            }
        }
    }
}

/// <summary>Đang vẽ ra ảnh (RenderTargetBitmap) chứ không phải ghi lệnh cho bộ dựng hình.</summary>
internal static class Offscreen
{
    public static bool Is(DrawingContext context) => context.GetType().Name != "RenderDataDrawingContext";
}

/// <summary>Đổi cọ, bóng và hình của Avalonia sang Skia.</summary>
internal static class SkiaTools
{
    public static SKColor ToSk(this Color color, double opacity = 1) => new(color.R, color.G, color.B, (byte)Math.Clamp(Math.Round(color.A * opacity), 0, 255));

    public static SKColor ToSk(this IBrush? brush) => brush switch
    {
        ISolidColorBrush solid => solid.Color.ToSk(solid.Opacity),
        IGradientBrush { GradientStops: { Count: > 0 } stops } gradient => stops[0].Color.ToSk(gradient.Opacity),
        _ => SKColors.Transparent,
    };

    public static SKRect ToSk(this Rect rect) => new((float)rect.X, (float)rect.Y, (float)rect.Right, (float)rect.Bottom);

    public static SKColor Mix(SKColor from, SKColor to, double part)
    {
        var p = Math.Clamp(part, 0, 1);
        byte Between(byte a, byte b) => (byte)Math.Round(a + ((b - a) * p));
        return new SKColor(Between(from.Red, to.Red), Between(from.Green, to.Green), Between(from.Blue, to.Blue), Between(from.Alpha, to.Alpha));
    }

    /// <summary>
    /// Bóng đổ kiểu CSS của một hình bo tròn: chỉ ở ngoài hình, không nằm dưới nó. Độ nhoè của CSS bằng hai lần sigma. Vẽ bằng mặt nạ nhoè (SKMaskFilter): Skia có đường tắt cho hình bo tròn, chỉ kéo giãn một ảnh nhỏ đã
    /// nhoè sẵn trong bộ nhớ đệm, không mở lớp vẽ riêng như bộ lọc ảnh.
    /// </summary>
    public static void Shadow(SKCanvas canvas, SKRoundRect shape, IReadOnlyList<BoxShadow> shadows, double opacity = 1)
    {
        if (shadows.Count == 0)
        {
            return;
        }

        canvas.Save();
        canvas.ClipRoundRect(shape, SKClipOperation.Difference, true);
        using var paint = new SKPaint();
        paint.IsAntialias = true;
        foreach (var shadow in shadows)
        {
            if (shadow.IsInset || shadow.Color.A == 0)
            {
                continue;
            }

            using var grown = new SKRoundRect(shape);
            if (shadow.Spread != 0)
            {
                grown.Inflate((float)shadow.Spread, (float)shadow.Spread);
            }

            grown.Offset((float)shadow.OffsetX, (float)shadow.OffsetY);
            paint.Color = shadow.Color.ToSk(opacity);
            using var blur = shadow.Blur > 0 ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)shadow.Blur / 2) : null;
            paint.MaskFilter = blur;
            canvas.DrawRoundRect(grown, paint);
            paint.MaskFilter = null;
        }

        canvas.Restore();
    }

    /// <summary>Vạch sáng nằm trong mép (inset không nhoè, ví dụ "inset 0 .5px 0"): phần của hình không bị che bởi chính nó khi dời đi.</summary>
    public static void InnerLines(SKCanvas canvas, SKRoundRect shape, IReadOnlyList<BoxShadow> shadows, double opacity = 1)
    {
        canvas.Save();
        canvas.ClipRoundRect(shape, antialias: true);
        foreach (var shadow in shadows)
        {
            if (shadow.IsInset)
            {
                InnerLine(canvas, shape, (float)shadow.OffsetX, (float)shadow.OffsetY, shadow.Color.ToSk(opacity));
            }
        }

        canvas.Restore();
    }

    /// <summary>Một vạch của <see cref="InnerLines"/>; nơi gọi đã cắt theo hình.</summary>
    public static void InnerLine(SKCanvas canvas, SKRoundRect shape, float x, float y, SKColor color)
    {
        using var edge = new SKPath();
        edge.FillType = SKPathFillType.EvenOdd;
        edge.AddRoundRect(shape);
        using var moved = new SKRoundRect(shape);
        moved.Offset(x, y);
        edge.AddRoundRect(moved);
        using var paint = new SKPaint();
        paint.IsAntialias = true;
        paint.Color = color;
        canvas.DrawPath(edge, paint);
    }

    public static BoxShadow[] ToArray(this BoxShadows shadows)
    {
        var all = new BoxShadow[shadows.Count];
        for (var i = 0; i < all.Length; i++)
        {
            all[i] = shadows[i];
        }

        return all;
    }

    /// <summary>Phần bóng tràn ra ngoài hình, để vùng vẽ lại đủ rộng.</summary>
    public static double Reach(this BoxShadows shadows)
    {
        var reach = 0d;
        for (var i = 0; i < shadows.Count; i++)
        {
            var shadow = shadows[i];
            if (!shadow.IsInset)
            {
                reach = Math.Max(reach, Math.Max(Math.Abs(shadow.OffsetX), Math.Abs(shadow.OffsetY)) + shadow.Blur + Math.Max(0, shadow.Spread));
            }
        }

        return Math.Ceiling(reach) + 1;
    }
}
