using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Lệnh cho một trang trên sân khấu. <paramref name="From"/> null = đi tiếp từ chỗ đang đứng.</summary>
internal sealed record StageMove(int Page, (double X, double Y, double Opacity)? From, (double X, double Y, double Opacity) To, Point Still, Curve Scale, Curve Fade);

/// <summary>
/// Sân khấu của <see cref="PageHost"/>: trong lúc chuyển trang, thứ chuyển động là ảnh chụp của trang chứ không phải trang thật, như iOS làm. Phóng trang thật thì mỗi khung hình phải vẽ lại mọi chữ ở một cỡ mới và gộp cả trang qua một lớp
/// phụ, không kịp 8,3 ms; phóng một tấm ảnh thì chỉ là một hình chữ nhật.
/// <para>
/// Ảnh được chụp trên GPU, ngay trong một khung hình, bằng ba lớp xen giữa các trang: [nền] [trang cũ] [giữa] [trang mới] [trên]. Lớp nền chụp thứ nằm dưới các trang; lớp giữa chụp trang cũ rồi phủ nền lại; lớp trên chụp trang mới, phủ nền lại, rồi
/// vẽ ảnh trang cũ lên. Người dùng chỉ thấy trang cũ đứng yên. Không đọc gì về CPU, không chậm thêm khung hình nào.
/// </para>
/// </summary>
internal sealed class PageStage
{
    private readonly Scene _scene = new();

    public PageStage()
    {
        Bottom = new Layer(_scene, 0) { ZIndex = 0 };
        Middle = new Layer(_scene, 1) { ZIndex = 2 };
        Top = new Layer(_scene, 2) { ZIndex = 4 };
    }

    public Layer Bottom { get; }

    public Layer Middle { get; }

    public Layer Top { get; }

    /// <summary>Khung hình tới: chụp trang cũ và trang mới (trang nào có ảnh rồi thì thôi), và cứ hiện trang cũ.</summary>
    public void Arm(int old, int page) => Top.Send(new ArmMessage(old, page));

    /// <summary>Bắt đầu chuyển động. Trang không được nhắc tới thì biến mất ngay; vẽ theo thứ tự trong danh sách.</summary>
    public void Go(params StageMove[] moves) => Top.Send(moves);

    /// <summary>Xong: bỏ mọi ảnh, trang thật hiện ra ở cùng khung hình đó.</summary>
    public void Clear() => Top.Send(new ClearMessage());

    private sealed record ArmMessage(int Old, int Page);

    private sealed record ClearMessage;

    /// <summary>Trạng thái dùng chung của ba lớp; chỉ luồng dựng hình đụng tới.</summary>
    private sealed class Scene
    {
        private readonly Dictionary<int, SKImage> _images = [];
        private readonly List<Actor> _actors = [];
        private SKImage? _under;
        private ArmMessage? _armed;

        public bool IsBusy => _armed != null || _actors.Count > 0;

        public void Arm(ArmMessage message)
        {
            _armed = message;
            _under?.Dispose();
            _under = null;
        }

        public void Go(StageMove[] moves, double now)
        {
            _armed = null;
            _under?.Dispose();
            _under = null;
            var next = new List<Actor>();
            foreach (var move in moves)
            {
                var actor = move.From == null ? _actors.Find(a => a.Page == move.Page) : null;
                actor ??= new Actor(move.Page, move.From ?? move.To);
                actor.Go(move, now);
                next.Add(actor);
            }

            _actors.Clear();
            _actors.AddRange(next);
        }

        public void Clear()
        {
            _armed = null;
            _actors.Clear();
            _under?.Dispose();
            _under = null;
            foreach (var image in _images.Values)
            {
                image.Dispose();
            }

            _images.Clear();
        }

        public bool IsMoving(double now) => _actors.Exists(a => a.IsMoving(now));

        public void Render(int layer, ISkiaSharpApiLease lease, Rect area, double now)
        {
            if (!IsBusy || lease.SkSurface is not { } surface)
            {
                return;
            }

            var canvas = lease.SkCanvas;
            if (_armed is { } armed)
            {
                switch (layer)
                {
                    case 0:
                        _under ??= Shoot(surface, canvas, area);
                        return;
                    case 1:
                        Keep(armed.Old, surface, canvas, area);
                        Lay(canvas, _under, area);
                        return;
                }

                Keep(armed.Page, surface, canvas, area);
                Lay(canvas, _under, area);
                if (_actors.Count == 0)
                {
                    Lay(canvas, _images.GetValueOrDefault(armed.Old), area);
                    return;
                }
            }

            if (layer == 2)
            {
                foreach (var actor in _actors)
                {
                    actor.Draw(canvas, _images.GetValueOrDefault(actor.Page), area, now);
                }
            }
        }

        private void Keep(int page, SKSurface surface, SKCanvas canvas, Rect area)
        {
            if (page != 0 && !_images.ContainsKey(page) && Shoot(surface, canvas, area) is { } image)
            {
                _images[page] = image;
            }
        }

        private static SKImage? Shoot(SKSurface surface, SKCanvas canvas, Rect area) => surface.Snapshot(SKRectI.Round(canvas.TotalMatrix.MapRect(area.ToSk())));

        private static void Lay(SKCanvas canvas, SKImage? image, Rect area)
        {
            if (image != null)
            {
                using var paint = new SKPaint();
                paint.BlendMode = SKBlendMode.Src;
                canvas.DrawImage(image, area.ToSk(), paint);
            }
        }
    }

    private sealed class Actor
    {
        private Glider _x;
        private Glider _y;
        private Glider _opacity;
        private Point _still;

        public Actor(int page, (double X, double Y, double Opacity) at)
        {
            Page = page;
            _x.Jump(at.X);
            _y.Jump(at.Y);
            _opacity.Jump(at.Opacity);
        }

        public int Page { get; }

        public void Go(StageMove move, double now)
        {
            _still = move.Still;
            _x.Go(move.To.X, move.Scale, now);
            _y.Go(move.To.Y, move.Scale, now);
            _opacity.Go(move.To.Opacity, move.Fade, now);
        }

        public bool IsMoving(double now) => _x.IsMoving(now) || _y.IsMoving(now) || _opacity.IsMoving(now);

        public void Draw(SKCanvas canvas, SKImage? image, Rect area, double now)
        {
            var opacity = Math.Clamp(_opacity.At(now).Value, 0, 1);
            if (image == null || opacity < 0.002)
            {
                return;
            }

            var (x, y) = (_x.At(now).Value, _y.At(now).Value);
            var place = new Rect(_still.X * (1 - x), _still.Y * (1 - y), area.Width * x, area.Height * y);
            using var paint = new SKPaint();

            // Đứng đúng chỗ, đúng cỡ thì chép nguyên từng điểm ảnh, để lúc trang thật thay vào không ai thấy.
            paint.FilterQuality = Math.Abs(x - 1) < 1e-4 && Math.Abs(y - 1) < 1e-4 ? SKFilterQuality.None : x < 0.4 ? SKFilterQuality.Medium : SKFilterQuality.Low;
            paint.IsAntialias = true;
            paint.Color = SKColors.White.WithAlpha((byte)Math.Round(opacity * 255));

            // Ảnh chỉ có phần trang vừa khung cửa sổ, nên khi thu nhỏ thì nội dung bị cắt ngang ở mép dưới: làm mép đó tan dần, càng gần cỡ thật càng rõ lại.
            var cut = Math.Clamp((1 - y) * 8, 0, 1);
            if (cut < 0.01)
            {
                canvas.DrawImage(image, place.ToSk(), paint);
                return;
            }

            var scale = SKMatrix.CreateScaleTranslation((float)(place.Width / image.Width), (float)(place.Height / image.Height), (float)place.X, (float)place.Y);
            using var picture = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, scale);
            using var fall = SKShader.CreateLinearGradient(new SKPoint(0, (float)(place.Bottom - (place.Height * 0.14))), new SKPoint(0, (float)place.Bottom), [SKColors.White, SKColors.White.WithAlpha((byte)Math.Round((1 - cut) * 255))], SKShaderTileMode.Clamp);
            using var both = SKShader.CreateCompose(picture, fall, SKBlendMode.DstIn);
            paint.Shader = both;
            canvas.DrawRect(place.ToSk(), paint);
        }
    }

    /// <summary>Một trong ba lớp của sân khấu.</summary>
    internal sealed class Layer : Control
    {
        private readonly Scene _scene;
        private readonly int _layer;
        private CompositionCustomVisual? _visual;

        public Layer(object scene, int layer)
        {
            (_scene, _layer) = ((Scene)scene, layer);
            IsHitTestVisible = false;
        }

        public void Send(object message) => _visual?.SendHandlerMessage(message);

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (ElementComposition.GetElementVisual(this) is { } own)
            {
                _visual = own.Compositor.CreateCustomVisual(new Handler(_scene, _layer));
                _visual.Size = new Vector(Bounds.Width, Bounds.Height);
                ElementComposition.SetElementChildVisual(this, _visual);
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            Send(new ClearMessage());
            ElementComposition.SetElementChildVisual(this, null);
            _visual = null;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == BoundsProperty && _visual != null)
            {
                _visual.Size = new Vector(Bounds.Width, Bounds.Height);
            }
        }
    }

    private sealed class Handler(Scene scene, int layer) : CompositionCustomVisualHandler
    {
        public override void OnMessage(object message)
        {
            switch (message)
            {
                case ArmMessage arm:
                    scene.Arm(arm);
                    break;
                case StageMove[] moves:
                    scene.Go(moves, CompositionNow.TotalSeconds);
                    RegisterForNextAnimationFrameUpdate();
                    break;
                case ClearMessage:
                    scene.Clear();
                    break;
            }

            // Lớp trên phủ cả sân khấu nên vẽ lại nó là vẽ lại cả ba lớp và các trang.
            Invalidate();
        }

        public override void OnAnimationFrameUpdate()
        {
            Invalidate();
            if (scene.IsMoving(CompositionNow.TotalSeconds))
            {
                RegisterForNextAnimationFrameUpdate();
            }
        }

        /// <summary>Không bận thì không chiếm chỗ: trang bên dưới tự vẽ lại phần của nó mà không kéo theo sân khấu.</summary>
        public override Rect GetRenderBounds() => new(0, 0, EffectiveSize.X, EffectiveSize.Y);

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (scene.IsBusy && context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is { } feature)
            {
                using var lease = feature.Lease();
                scene.Render(layer, lease, new Rect(0, 0, EffectiveSize.X, EffectiveSize.Y), CompositionNow.TotalSeconds);
            }
        }
    }
}
