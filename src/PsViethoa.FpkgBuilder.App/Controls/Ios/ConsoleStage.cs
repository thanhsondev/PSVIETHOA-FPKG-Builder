using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Chuyện đang xảy ra với PS5 trên màn hình kết nối: quyết định màu đèn, quầng sáng và chuyển động.</summary>
public enum StageMood
{
    /// <summary>Chưa biết máy nào: ba đời máy đứng cạnh nhau, vòng sóng lan ra.</summary>
    Searching,

    /// <summary>Máy không trả lời: tắt đèn, xám.</summary>
    Offline,

    /// <summary>Đang nghỉ: đèn cam như máy thật.</summary>
    Resting,

    /// <summary>Máy bật, helper chưa chạy: đèn trắng.</summary>
    Waiting,

    /// <summary>Đang gửi hoặc chờ helper: đèn xanh thở, vòng sóng lan ra.</summary>
    Connecting,

    Failed,

    /// <summary>Xong: đèn xanh, một vệt sáng quét qua thân máy.</summary>
    Ready,
}

public enum ConsoleModel
{
    Unknown,
    Original,
    Slim,
    Pro,
}

/// <summary>
/// Cảnh PS5 của màn hình kết nối, vẽ từ ảnh máy thật đã tách nền (Assets/Ps5): mỗi đời máy có ảnh thân lúc tắt đèn, một mặt nạ đèn và một mặt nạ quầng sáng, nên đèn đổi màu và thở được mà không cần ảnh khác. Mọi thứ
/// chạy trên luồng dựng hình; chỉ có gì đang tìm hoặc đang gửi thì mới có gì chuyển động.
/// </summary>
public sealed class ConsoleStage : LiveControl
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<StageMood> MoodProperty = AvaloniaProperty.Register<ConsoleStage, StageMood>(nameof(Mood));

    public static readonly StyledProperty<ConsoleModel> ModelProperty = AvaloniaProperty.Register<ConsoleStage, ConsoleModel>(nameof(Model));

    /// <summary>Màu của thẻ: chân cảnh tan vào màu này.</summary>
    public static readonly StyledProperty<IBrush?> GroundProperty = AvaloniaProperty.Register<ConsoleStage, IBrush?>(nameof(Ground));

    public static readonly StyledProperty<IBrush?> TintProperty = AvaloniaProperty.Register<ConsoleStage, IBrush?>(nameof(Tint));

    /// <summary>Góc trên của thẻ chứa cảnh này.</summary>
    public static readonly StyledProperty<double> CornerProperty = AvaloniaProperty.Register<ConsoleStage, double>(nameof(Corner), 30);

    /// <summary>Cảnh đang được nhìn thấy; không thì đồng hồ đứng yên để không tốn gì.</summary>
    public static readonly StyledProperty<bool> IsLiveProperty = AvaloniaProperty.Register<ConsoleStage, bool>(nameof(IsLive), true);

    // Các giá trị trôi. Ba kênh đầu theo thứ tự của Pictures.
    private const int Line = 3, Lit = 4, Red = 5, Green = 6, Blue = 7, GlowRed = 8, GlowGreen = 9, GlowBlue = 10, Glow = 11, Dim = 12, Rings = 13, Pulse = 14, Clock = 15, Sweep = 16, LookX = 17, LookY = 18, Channels = 19;

    /// <summary>Đồng hồ của vòng sóng và nhịp thở chạy tối đa chừng này giây mỗi lần đặt.</summary>
    private const double Hour = 3600;

    /// <summary>Lúc chụp ảnh tĩnh, đồng hồ đứng ở đây để vòng sóng hiện ra giữa chừng.</summary>
    private const double StillClock = 1.05;

    private static readonly Curve Step = new Spring(0.66);
    private static readonly Curve Tone = new Bezier(0.25, 0.1, 0.25, 1, 0.6);
    private static readonly Curve Leave = new Bezier(0.25, 0.1, 0.25, 1, 0.42);
    private static readonly Curve Shine = new Bezier(0.45, 0.05, 0.3, 1, 1.15);
    private static readonly Curve Follow = new Spring(0.5);

    private double _clock = StillClock;
    private double _clockSince = double.NaN;
    private bool _placed;

    static ConsoleStage() => ClipToBoundsProperty.OverrideDefaultValue<ConsoleStage>(true);

    public ConsoleStage()
        : base(Channels)
    {
        Go(null);
    }

    public StageMood Mood { get => GetValue(MoodProperty); set => SetValue(MoodProperty, value); }

    public ConsoleModel Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

    public IBrush? Ground { get => GetValue(GroundProperty); set => SetValue(GroundProperty, value); }

    public IBrush? Tint { get => GetValue(TintProperty); set => SetValue(TintProperty, value); }

    public double Corner { get => GetValue(CornerProperty); set => SetValue(CornerProperty, value); }

    public bool IsLive { get => GetValue(IsLiveProperty); set => SetValue(IsLiveProperty, value); }

    /// <summary>Chuột ở đâu trên thẻ, -0,5..0,5 mỗi chiều: các máy dịch nhẹ theo, máy đứng trước dịch nhiều hơn.</summary>
    public void Look(double x, double y)
    {
        Retarget(LookX, x * 9, Follow);
        Retarget(LookY, y * 4, Follow);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _placed = true;
        Go(null);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _placed = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MoodProperty || change.Property == ModelProperty)
        {
            Go(_placed && IsEffectivelyVisible ? change.Property : null);
        }
        else if (change.Property == IsLiveProperty)
        {
            Go(null);
        }
        else if (change.Property == GroundProperty || change.Property == TintProperty || change.Property == CornerProperty)
        {
            Repaint();
        }
    }

    /// <summary>Đưa cảnh tới trạng thái hiện tại; <paramref name="because"/> null = đặt ngay, không chuyển động.</summary>
    private void Go(AvaloniaProperty? because)
    {
        var moves = because != null;
        Curve? With(Curve curve) => moves ? curve : null;
        var hero = Mood == StageMood.Searching ? -1 : Model switch { ConsoleModel.Original => 0, ConsoleModel.Slim => 1, _ => 2 };
        for (var i = 0; i < 3; i++)
        {
            Retarget(i, i == hero ? 1 : 0, With(Step));
        }

        Retarget(Line, hero < 0 ? 1 : 0, With(hero < 0 ? Step : Leave));
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var (led, lit, glow, power) = Mood switch
        {
            StageMood.Connecting => (Color.FromRgb(63, 99, 255), 1.0, Color.FromRgb(61, 103, 255), 0.34),
            StageMood.Ready => (Color.FromRgb(63, 99, 255), 1.0, Color.FromRgb(61, 103, 255), 0.46),
            StageMood.Resting => (Color.FromRgb(255, 154, 26), 1.0, Color.FromRgb(255, 154, 26), 0.26),
            StageMood.Failed => (Color.FromRgb(255, 154, 26), 0.7, Color.FromRgb(255, 120, 60), 0.16),
            StageMood.Offline => (Color.FromRgb(234, 240, 255), 0.0, Color.FromRgb(120, 130, 150), 0.1),
            _ => (Color.FromRgb(234, 240, 255), 0.8, Color.FromRgb(120, 140, 190), dark ? 0.16 : 0.2),
        };
        foreach (var (channel, value) in (ReadOnlySpan<(int, double)>)[(Red, led.R), (Green, led.G), (Blue, led.B), (Lit, lit * 255), (GlowRed, glow.R), (GlowGreen, glow.G), (GlowBlue, glow.B), (Glow, power * 255), (Dim, Mood == StageMood.Offline ? 1 : 0)])
        {
            Retarget(channel, value, With(Tone));
        }

        var searching = Mood is StageMood.Searching or StageMood.Connecting;
        Retarget(Rings, searching ? 1 : 0, With(Tone));
        Retarget(Pulse, Mood == StageMood.Connecting && MotionSettings.Moves ? 1 : 0, With(Tone));
        Run(searching, moves);
        if (Mood == StageMood.Ready && because == MoodProperty)
        {
            Retarget(Sweep, 0, null);
            Retarget(Sweep, 1, Shine);
        }
        else if (Mood != StageMood.Ready)
        {
            Retarget(Sweep, 1, null);
        }
    }

    /// <summary>Ảnh đứng yên của một đời máy, đèn xanh, không nền và không vòng sóng: dùng cho thẻ máy ở trang Tổng quan. Chưa rõ đời máy thì cả ba đứng cạnh nhau, nhỏ.</summary>
    internal static void DrawStill(SKCanvas canvas, Size size, ConsoleModel model, bool dark)
    {
        Span<double> values = stackalloc double[Channels];
        values.Clear();
        var hero = model switch { ConsoleModel.Original => 0, ConsoleModel.Slim => 1, ConsoleModel.Pro => 2, _ => -1 };
        if (hero >= 0)
        {
            values[hero] = 1;
        }

        values[Line] = hero < 0 ? 1 : 0;
        (values[Red], values[Green], values[Blue], values[Lit]) = (63, 99, 255, hero < 0 ? 90 : 255);
        (values[GlowRed], values[GlowGreen], values[GlowBlue], values[Glow]) = (61, 103, 255, (dark ? 0.4 : 0.3) * 255);
        new Painter(Pictures.All, default, default, default, default, dark, 0).Still(canvas, size, values, hero);
    }

    /// <summary>Đồng hồ chỉ chạy khi có vòng sóng; dừng lại thì còn trôi thêm một giây cho vòng sóng kịp tan.</summary>
    private void Run(bool run, bool ease)
    {
        if (!double.IsNaN(_clockSince))
        {
            _clock += Glider.Now - _clockSince;
        }

        var goes = run && _placed && IsLive && MotionSettings.Moves;
        if (goes)
        {
            Retarget(Clock, _clock, null);
            Retarget(Clock, _clock + Hour, new Linear(Hour));
            _clockSince = Glider.Now;
        }
        else
        {
            var rest = ease && !double.IsNaN(_clockSince) ? 1 : 0;
            _clock += rest;
            Retarget(Clock, _clock, rest > 0 ? new Linear(rest) : null);
            _clockSince = double.NaN;
        }
    }

    private protected override LivePainter CreatePainter()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        return new Painter(Pictures.All, Ground.ToSk(), Tint.ToSk(), dark ? new SKColor(0x26, 0x27, 0x2F) : new SKColor(0xD5, 0xDB, 0xE9), dark ? new SKColor(0x1E, 0x1F, 0x25) : new SKColor(0xE9, 0xED, 0xF5), dark, (float)Corner);
    }

    private sealed record Painter(Pictures[] Art, SKColor Card, SKColor Tint, SKColor Top, SKColor Middle, bool Dark, float Corner) : LivePainter
    {
        // Chỗ đứng lúc ba máy xếp hàng: lệch ngang, lệch dọc (px ở cảnh cao 256), cỡ, độ sâu.
        private static readonly (float X, float Y, float Size, float Depth)[] Places = [(-106, -9, 0.95f, 0.7f), (106, -9, 0.9f, 0.7f), (0, 0, 1, 1.3f)];

        private static readonly Bezier Wave = new(0.2, 0.6, 0.4, 1, 1);

        public override void Paint(SKCanvas canvas, Size size, ReadOnlySpan<double> values)
        {
            var (w, h) = ((float)size.Width, (float)size.Height);
            var unit = h / 256;
            canvas.Save();
            using (var frame = new SKRoundRect())
            {
                var corner = new SKPoint(Corner, Corner);
                frame.SetRectRadii(new SKRect(0, 0, w, h + 1), [corner, corner, default, default]);
                canvas.ClipRoundRect(frame, antialias: true);
            }

            using var paint = new SKPaint();
            paint.IsAntialias = true;
            Backdrop(canvas, paint, w, h, values);
            Waves(canvas, paint, w, h, unit, values);

            // Máy đang bước lên thì đứng trên hai máy kia.
            var front = values[0] > 0.02 ? 0 : values[1] > 0.02 ? 1 : 2;
            for (var i = 0; i < 3; i++)
            {
                if (i != front)
                {
                    Figure(canvas, paint, i, w, h, unit, values);
                }
            }

            Figure(canvas, paint, front, w, h, unit, values);

            var fall = h * (float)Lerp(0.38, 0.15, values[Line]);
            using (var fade = SKShader.CreateLinearGradient(new SKPoint(0, h - fall), new SKPoint(0, h), [Card.WithAlpha(0), Card, Card], [0, 0.94f, 1], SKShaderTileMode.Clamp))
            {
                paint.Shader = fade;
                canvas.DrawRect(new SKRect(0, h - fall, w, h + 1), paint);
                paint.Shader = null;
            }

            canvas.Restore();
        }

        public void Still(SKCanvas canvas, Size size, ReadOnlySpan<double> values, int hero)
        {
            var (w, h) = ((float)size.Width, (float)size.Height);
            using var paint = new SKPaint();
            paint.IsAntialias = true;
            var glow = Mixed(values, GlowRed, values[Glow] / 255);
            using (var light = SKShader.CreateRadialGradient(new SKPoint(w / 2, h * 0.55f), w / 2, [glow, glow.WithAlpha((byte)(glow.Alpha * 0.4)), glow.WithAlpha(0)], [0, 0.5f, 1], SKShaderTileMode.Clamp))
            {
                paint.Shader = light;
                canvas.DrawRect(new SKRect(0, 0, w, h), paint);
                paint.Shader = null;
            }

            var unit = h / 256;
            for (var i = 0; i < 3; i++)
            {
                if (hero < 0 ? i < 2 : i == hero)
                {
                    Figure(canvas, paint, i, w, h, unit, values);
                }
            }

            if (hero < 0)
            {
                Figure(canvas, paint, 2, w, h, unit, values);
            }
        }

        private void Backdrop(SKCanvas canvas, SKPaint paint, float w, float h, ReadOnlySpan<double> values)
        {
            using (var ground = SKShader.CreateLinearGradient(default, new SKPoint(0, h), [Top, Middle, Card], [0, 0.52f, 1], SKShaderTileMode.Clamp))
            {
                paint.Shader = ground;
                canvas.DrawRect(new SKRect(0, 0, w, h + 1), paint);
            }

            var glow = Mixed(values, GlowRed, values[Glow] / 255);
            var round = SKMatrix.CreateScale(1, h * 0.74f / (w * 0.52f), w / 2, h * 0.58f);
            using (var light = SKShader.CreateRadialGradient(new SKPoint(w / 2, h * 0.58f), w * 0.52f, [glow, glow.WithAlpha(0)], null, SKShaderTileMode.Clamp, round))
            {
                paint.Shader = light;
                canvas.DrawRect(new SKRect(0, 0, w, h + 1), paint);
                paint.Shader = null;
            }
        }

        private void Waves(SKCanvas canvas, SKPaint paint, float w, float h, float unit, ReadOnlySpan<double> values)
        {
            if (values[Rings] <= 0.004)
            {
                return;
            }

            paint.Style = SKPaintStyle.Stroke;
            for (var i = 0; i < 3; i++)
            {
                var part = ((values[Clock] / 2.7) + (i / 3.0)) % 1;
                var opacity = part < 0.18 ? part / 0.18 * 0.75 : 0.75 * (1 - Wave.Ease((part - 0.18) / 0.82));
                var scale = (float)(0.6 + (1.7 * Wave.Ease(part)));
                paint.StrokeWidth = 1.5f * scale * unit;
                paint.Color = Tint.WithAlpha((byte)(255 * 0.62 * opacity * values[Rings]));
                canvas.DrawCircle(w / 2, h * 0.56f, 85 * unit * scale, paint);
            }

            paint.Style = SKPaintStyle.Fill;
        }

        private void Figure(SKCanvas canvas, SKPaint paint, int index, float w, float h, float unit, ReadOnlySpan<double> values)
        {
            var hero = values[index];
            var seen = Math.Clamp(Math.Max(hero, values[Line]), 0, 1);
            if (seen <= 0.004)
            {
                return;
            }

            var art = Art[index];
            var place = Places[index];
            var depth = (float)Lerp(place.Depth, 1.6, hero);
            var tall = 0.82f * h;
            var height = tall * (float)Lerp(place.Size, 1.52, hero);
            var width = height * art.Body.Width / art.Body.Height;
            var x = (w / 2) + (place.X * unit * (1 - (float)hero)) + ((float)values[LookX] * depth * unit);
            var bottom = h - (20 * unit) + ((float)Lerp(place.Y * unit, 0.46 * tall, hero)) + ((float)values[LookY] * depth * unit);
            var body = new SKRect(x - (width / 2), bottom - height, x + (width / 2), bottom);

            // Bóng dưới chân đế.
            var foot = new SKPoint(x + (0.02f * width), bottom - (0.01f * height));
            var flat = SKMatrix.CreateScale(1, 0.045f * height / (0.58f * width), foot.X, foot.Y);
            using (var shade = SKShader.CreateRadialGradient(foot, 0.58f * width, [new SKColor(12, 16, 40, (byte)(107 * seen)), new SKColor(12, 16, 40, 0)], null, SKShaderTileMode.Clamp, flat))
            {
                paint.Shader = shade;
                canvas.DrawRect(new SKRect(body.Left - width, foot.Y - (0.05f * height), body.Right + width, foot.Y + (0.05f * height)), paint);
                paint.Shader = null;
            }

            paint.FilterQuality = SKFilterQuality.Medium;
            var dim = values[Dim];
            using (var tone = dim > 0.004 ? SKColorFilter.CreateColorMatrix(Faded((float)(0.7 * dim), (float)Lerp(1, Dark ? 0.5 : 0.86, dim))) : null)
            {
                paint.ColorFilter = tone;
                paint.Color = SKColors.White.WithAlpha((byte)Math.Round(255 * seen * Lerp(1, Dark ? 0.9 : 0.72, dim)));
                canvas.DrawImage(art.Body, body, paint);
                paint.ColorFilter = null;
            }

            var breath = 1 - (values[Pulse] * 0.82 * (0.5 + (0.5 * Math.Cos(Math.PI * values[Clock] / 1.15))));
            var lit = Math.Clamp(values[Lit] / 255, 0, 1) * seen * breath;
            if (lit > 0.004)
            {
                using var color = SKColorFilter.CreateBlendMode(Mixed(values, Red, 1), SKBlendMode.SrcIn);
                paint.ColorFilter = color;
                var reach = height * Pictures.Reach;
                paint.BlendMode = Dark ? SKBlendMode.Screen : SKBlendMode.SrcOver;
                paint.Color = SKColors.White.WithAlpha((byte)Math.Round(255 * lit * (Dark ? 0.85 : 0.5)));
                canvas.DrawImage(art.Glow, new SKRect(body.Left - reach, body.Top - reach, body.Right + reach, body.Bottom + reach), paint);
                paint.BlendMode = SKBlendMode.SrcOver;
                paint.Color = SKColors.White.WithAlpha((byte)Math.Round(255 * lit));
                canvas.DrawImage(art.Light, body, paint);
                paint.ColorFilter = null;
            }

            var sweep = values[Sweep];
            if (sweep is > 0 and < 1 && hero > 0.5)
            {
                // Vệt sáng chỉ nằm trên thân máy: vẽ dải sáng vào một lớp rồi cắt theo hình máy.
                canvas.SaveLayer(body, null);
                var centre = body.Left + (width * (float)Lerp(-0.5, 1.6, sweep));
                var half = width * 0.21f;
                using (var band = SKShader.CreateLinearGradient(new SKPoint(centre - half, body.Top), new SKPoint(centre + half, body.Top + (half * 0.54f)), [SKColors.White.WithAlpha(0), SKColors.White.WithAlpha(242), SKColors.White.WithAlpha(0)], [0, 0.5f, 1], SKShaderTileMode.Clamp))
                {
                    paint.Shader = band;
                    paint.Color = SKColors.White;
                    canvas.DrawRect(body, paint);
                    paint.Shader = null;
                }

                paint.BlendMode = SKBlendMode.DstIn;
                canvas.DrawImage(art.Body, body, paint);
                paint.BlendMode = SKBlendMode.SrcOver;
                canvas.Restore();
            }

            paint.Color = SKColors.White;
        }

        private static double Lerp(double from, double to, double part) => from + ((to - from) * part);

        private static SKColor Mixed(ReadOnlySpan<double> values, int first, double opacity)
        {
            static byte Clip(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);
            return new SKColor(Clip(values[first]), Clip(values[first + 1]), Clip(values[first + 2]), Clip(opacity * 255));
        }

        /// <summary>grayscale() rồi brightness() của CSS.</summary>
        private static float[] Faded(float grey, float light)
        {
            const float r = 0.2126f, g = 0.7152f, b = 0.0722f;
            var keep = 1 - grey;
            return
            [
                light * ((grey * r) + keep), light * grey * g, light * grey * b, 0, 0,
                light * grey * r, light * ((grey * g) + keep), light * grey * b, 0, 0,
                light * grey * r, light * grey * g, light * ((grey * b) + keep), 0, 0,
                0, 0, 0, 1, 0,
            ];
        }
    }

    /// <summary>Ảnh của một đời máy, đọc một lần cho cả ứng dụng.</summary>
    private sealed record Pictures(SKImage Body, SKImage Light, SKImage Glow)
    {
        /// <summary>Quầng sáng toả ra ngoài thân chừng này lần chiều cao (lề 96 px của ảnh cao 760 px).</summary>
        public const float Reach = 96f / 760;

        private static readonly Lazy<Pictures[]> Loaded = new(() => [Of("fat"), Of("slim"), Of("pro")]);

        public static Pictures[] All => Loaded.Value;

        private static Pictures Of(string name) => new(Read($"ps5-{name}"), Read($"ps5-{name}-light"), Read($"ps5-{name}-glow"));

        private static SKImage Read(string file)
        {
            using var stream = AssetLoader.Open(new Uri($"avares://PsViethoa.FpkgBuilder.App/Assets/Ps5/{file}.webp"));
            using var bitmap = SKBitmap.Decode(stream) ?? throw new InvalidOperationException(file);
            bitmap.SetImmutable();
            return SKImage.FromBitmap(bitmap);
        }
    }
}
