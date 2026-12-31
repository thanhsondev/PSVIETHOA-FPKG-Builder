using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Một game hay một gói vẽ như hộp đĩa thật, theo bản mẫu: cao bằng 1,25 bề rộng, dải trên mang dấu PlayStation và chữ PS5 (dải trắng) hoặc PS4 (dải xanh), bên dưới là ảnh bìa, một vệt bóng mờ từ góc trên bên trái. Đang cài hoặc đang
/// tạo thì hộp đầy dần từ dưới lên theo tiến độ thật; giữa hai lần báo mức đầy trôi đều nên không giật. Vừa xong thì một vệt sáng quét qua đúng một lần. Đứng yên thì không vẽ lại.
/// </summary>
public sealed class GameCase : Control
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<IImage?> CoverProperty = AvaloniaProperty.Register<GameCase, IImage?>(nameof(Cover));

    public static readonly StyledProperty<bool> IsPs4Property = AvaloniaProperty.Register<GameCase, bool>(nameof(IsPs4));

    /// <summary>0..100 khi đang chạy hoặc đang chờ tới lượt; NaN = hộp bình thường.</summary>
    public static readonly StyledProperty<double> FillProperty = AvaloniaProperty.Register<GameCase, double>(nameof(Fill), double.NaN);

    /// <summary>Hộp trống ở trang chưa có gói: chỉ có nét viền, chỗ để thả PKG vào.</summary>
    public static readonly StyledProperty<bool> IsOutlineProperty = AvaloniaProperty.Register<GameCase, bool>(nameof(IsOutline));

    public static readonly StyledProperty<IBrush?> BandBrushProperty = AvaloniaProperty.Register<GameCase, IBrush?>(nameof(BandBrush));

    public static readonly StyledProperty<IBrush?> OnBandBrushProperty = AvaloniaProperty.Register<GameCase, IBrush?>(nameof(OnBandBrush));

    public static readonly StyledProperty<IBrush?> EmptyBrushProperty = AvaloniaProperty.Register<GameCase, IBrush?>(nameof(EmptyBrush));

    public static readonly StyledProperty<IBrush?> LineBrushProperty = AvaloniaProperty.Register<GameCase, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> HighlightBrushProperty = AvaloniaProperty.Register<GameCase, IBrush?>(nameof(HighlightBrush));

    public static readonly StyledProperty<Geometry?> MarkProperty = AvaloniaProperty.Register<GameCase, Geometry?>(nameof(Mark));

    public static readonly StyledProperty<Geometry?> WordProperty = AvaloniaProperty.Register<GameCase, Geometry?>(nameof(Word));

    /// <summary>Mức đầy đang vẽ: trôi đều tới <see cref="Fill"/>.</summary>
    private static readonly StyledProperty<double> LevelProperty = AvaloniaProperty.Register<GameCase, double>("Level", double.NaN);

    /// <summary>Vệt sáng khi vừa xong, 0 → 1; 1 = không vẽ.</summary>
    private static readonly StyledProperty<double> SweepProperty = AvaloniaProperty.Register<GameCase, double>("Sweep", 1);

    /// <summary>Đổi thành true khi gói vừa xong: chạy vệt sáng một lần.</summary>
    public static readonly StyledProperty<bool> IsCompleteProperty = AvaloniaProperty.Register<GameCase, bool>(nameof(IsComplete));

    public static readonly StyledProperty<Geometry?> PlaceholderProperty = AvaloniaProperty.Register<GameCase, Geometry?>(nameof(Placeholder));

    /// <summary>Tên game: in lên hộp khi gói không có ảnh bìa, và chọn màu cho hộp đó.</summary>
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<GameCase, string?>(nameof(Title));

    /// <summary>Màu của hộp không có ảnh bìa: 0.. = chọn thẳng một màu, -1 = theo tên (không có tên thì màu trung tính).</summary>
    public static readonly StyledProperty<int> ToneProperty = AvaloniaProperty.Register<GameCase, int>(nameof(Tone), -1);

    /// <summary>Ảnh bìa tải xong sau khi hộp đã hiện: rõ dần 0 → 1 chứ không bật ra.</summary>
    private static readonly StyledProperty<double> RevealProperty = AvaloniaProperty.Register<GameCase, double>("Reveal", 1);

    static GameCase()
    {
        AffectsRender<GameCase>(TitleProperty, ToneProperty, RevealProperty, CoverProperty, IsPs4Property, FillProperty, IsOutlineProperty, BandBrushProperty, OnBandBrushProperty, EmptyBrushProperty, LineBrushProperty,
            HighlightBrushProperty, PlaceholderProperty, MarkProperty, WordProperty, LevelProperty, SweepProperty);
        AffectsMeasure<GameCase>(WidthProperty);
    }

    public GameCase() => RenderOptions.SetBitmapInterpolationMode(this, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);

    public IImage? Cover
    {
        get => GetValue(CoverProperty);
        set => SetValue(CoverProperty, value);
    }

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public int Tone { get => GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    public bool IsPs4
    {
        get => GetValue(IsPs4Property);
        set => SetValue(IsPs4Property, value);
    }

    public double Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public bool IsOutline
    {
        get => GetValue(IsOutlineProperty);
        set => SetValue(IsOutlineProperty, value);
    }

    public IBrush? BandBrush
    {
        get => GetValue(BandBrushProperty);
        set => SetValue(BandBrushProperty, value);
    }

    public IBrush? OnBandBrush
    {
        get => GetValue(OnBandBrushProperty);
        set => SetValue(OnBandBrushProperty, value);
    }

    public IBrush? EmptyBrush
    {
        get => GetValue(EmptyBrushProperty);
        set => SetValue(EmptyBrushProperty, value);
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? HighlightBrush
    {
        get => GetValue(HighlightBrushProperty);
        set => SetValue(HighlightBrushProperty, value);
    }

    /// <summary>Hình trong hộp khi gói không có ảnh bìa.</summary>
    public Geometry? Placeholder
    {
        get => GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public Geometry? Mark
    {
        get => GetValue(MarkProperty);
        set => SetValue(MarkProperty, value);
    }

    public Geometry? Word
    {
        get => GetValue(WordProperty);
        set => SetValue(WordProperty, value);
    }

    public bool IsComplete
    {
        get => GetValue(IsCompleteProperty);
        set => SetValue(IsCompleteProperty, value);
    }

    private static readonly TimeSpan SweepTime = TimeSpan.FromMilliseconds(420);
    private long _reportedAt;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FillProperty)
        {
            GlideTo(change.GetNewValue<double>());
        }
        else if (change.Property == CoverProperty)
        {
            Transitions = null;
            var late = change.OldValue == null && change.NewValue != null && _shownAt != 0 && Environment.TickCount64 - _shownAt > 60 && !MotionSettings.Suppressed && IsEffectivelyVisible;
            SetCurrentValue(RevealProperty, late ? 0 : 1);
            if (late)
            {
                Transitions = [new DoubleTransition { Property = RevealProperty, Duration = TimeSpan.FromMilliseconds(260), Easing = new SineEaseOut() }];
                SetCurrentValue(RevealProperty, 1);
            }
        }
        else if (change.Property == IsCompleteProperty && change.GetNewValue<bool>() && IsEffectivelyVisible && (_wasFilling || _shownAt != 0))
        {
            // Hộp đang hiện mà việc vừa xong; mở trang ra thấy việc đã xong từ trước thì không.
            _wasFilling = false;
            Shine(SweepTime);
        }
    }

    /// <summary>Một vệt sáng quét qua hộp, đúng một lần.</summary>
    internal void Shine(TimeSpan time)
    {
        if (MotionSettings.Moves)
        {
            Transitions = null;
            SetCurrentValue(SweepProperty, 0);
            Transitions = [new DoubleTransition { Property = SweepProperty, Duration = time, Easing = new SplineEasing(0.3, 0.1, 0.3, 1) }];
            SetCurrentValue(SweepProperty, 1);
        }
    }

    private bool _wasFilling;
    private long _shownAt;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _shownAt = 0;
    }

    /// <summary>Trôi tới mức mới trong đúng khoảng thời gian giữa hai lần báo; lùi lại, mới bắt đầu hoặc vừa đổi gói thì nhảy thẳng.</summary>
    private void GlideTo(double fill)
    {
        var now = Environment.TickCount64;
        var gap = Math.Clamp(now - _reportedAt, 60, 1200);
        _reportedAt = now;
        var level = GetValue(LevelProperty);
        _wasFilling |= !double.IsNaN(fill) && fill > 0;
        Transitions = !double.IsNaN(fill) && !double.IsNaN(level) && fill > level && fill - level < 40 && MotionSettings.Moves
            ? [new DoubleTransition { Property = LevelProperty, Duration = TimeSpan.FromMilliseconds(gap), Easing = new LinearEasing() }]
            : null;
        SetCurrentValue(LevelProperty, fill);
    }

    /// <summary>Tỉ lệ của bản mẫu: hộp rộng 0,8 lần cao, dải trên 13% chiều cao, góc bo 7,5% bề rộng.</summary>
    private const double Tall = 1.25, Band = 0.13, Corner = 0.075;

    private static readonly IBrush Gloss = new LinearGradientBrush
    {
        // linear-gradient(112deg): đi từ góc trên bên trái, tắt ở 34% đường chéo.
        StartPoint = new RelativePoint(0.02, 0.19, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0.98, 0.81, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.FromArgb(56, 255, 255, 255), 0), new GradientStop(Color.FromArgb(13, 255, 255, 255), 0.22), new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.34) },
    }.ToImmutable();

    private static readonly BoxShadows Drop = BoxShadows.Parse("0 0 0 0.5 #24000000, 0 1 2 0 #24000000, 0 10 22 -8 #4D000000");

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsNaN(Width) ? Math.Min(availableSize.Width, 208) : Width;
        return new Size(width, width * Tall);
    }

    public override void Render(DrawingContext context)
    {
        if (_shownAt == 0)
        {
            _shownAt = Environment.TickCount64;
        }

        var size = Bounds.Size;
        var band = size.Height * Band;
        var radius = size.Width * Corner;
        var body = new Rect(size);
        var art = new Rect(0, band, size.Width, size.Height - band);

        if (IsOutline)
        {
            context.DrawRectangle(null, new Pen(LineBrush, 1.5, new DashStyle([4, 4], 0)), body.Deflate(0.75), radius, radius);
            context.DrawLine(new Pen(LineBrush, 1.5), new Point(size.Width * 0.06, band), new Point(size.Width * 0.94, band));
            DrawLogo(context, band, LineBrush);
            return;
        }

        var level = GetValue(LevelProperty);
        var filling = !double.IsNaN(level);
        var top = filling ? art.Bottom - (art.Height * Math.Clamp(level, 0, 100) / 100) : art.Top;
        ShadowDraw.Draw(context, body, radius, Drop, false);
        using (context.PushClip(new RoundedRect(body, radius)))
        {
            context.FillRectangle(EmptyBrush ?? Brushes.Gray, body);
            if (filling)
            {
                using (context.PushOpacity(0.2))
                {
                    DrawCover(context, art);
                }

                using (context.PushClip(new Rect(art.Left, top, art.Width, art.Bottom - top)))
                {
                    DrawCover(context, art);
                }

                if (level is > 0 and < 100)
                {
                    context.FillRectangle(HighlightBrush ?? Brushes.Gold, new Rect(art.Left, top - 1, art.Width, Math.Max(2, size.Width / 80)));
                }
            }
            else
            {
                DrawCover(context, art);
            }

            context.FillRectangle(BandBrush ?? Brushes.White, new Rect(0, 0, size.Width, band));
            DrawLogo(context, band, OnBandBrush);

            if (GetValue(SweepProperty) is < 1 and var sweep)
            {
                // Vệt sáng chéo đi từ trái qua phải, mờ dần về cuối.
                var x = (sweep * (size.Width + size.Height)) - size.Height;
                var width = size.Width * 0.32;
                var shine = new StreamGeometry();
                using (var pen = shine.Open())
                {
                    pen.BeginFigure(new Point(x + size.Height, 0), true);
                    pen.LineTo(new Point(x + size.Height + width, 0));
                    pen.LineTo(new Point(x + width, size.Height));
                    pen.LineTo(new Point(x, size.Height));
                    pen.EndFigure(true);
                }

                context.DrawGeometry(new SolidColorBrush(Colors.White, 0.5 * (1 - (sweep * sweep))), null, shine);
            }
        }

        context.DrawRectangle(Gloss, new Pen(new SolidColorBrush(Colors.White, 0.25), 0.5), body.Deflate(0.25), radius, radius);
    }

    /// <summary>Dấu PlayStation rồi chữ PS5 / PS4 (nét gốc cao 100 đơn vị): lề 6%, dấu cao 9,5%, cách 4,2%, chữ cao 6% bề rộng hộp.</summary>
    private void DrawLogo(DrawingContext context, double band, IBrush? brush)
    {
        if (Mark is not { } mark || Word is not { } word)
        {
            return;
        }

        var width = Bounds.Width;
        var markHeight = width * 0.095;
        var wordHeight = width * 0.06;
        var left = width * 0.06;
        Draw(mark, left, (band - markHeight) / 2, markHeight);
        Draw(word, left + (mark.Bounds.Width * markHeight / 100) + (width * 0.042), (band - wordHeight) / 2, wordHeight);

        void Draw(Geometry shape, double x, double y, double height)
        {
            using (context.PushTransform(Matrix.CreateScale(height / 100, height / 100) * Matrix.CreateTranslation(x, y)))
            {
                context.DrawGeometry(brush, null, shape);
            }
        }
    }

    private void DrawCover(DrawingContext context, Rect art)
    {
        var reveal = GetValue(RevealProperty);
        if (Cover == null || reveal < 1)
        {
            DrawBlank(context, art);
        }

        if (Cover is { Size: { Width: > 0, Height: > 0 } source } image)
        {
            // Cắt vừa khung, giữ tỉ lệ (ảnh icon0 của game là hình vuông nhưng vài gói có ảnh ngang).
            var scale = Math.Max(art.Width / source.Width, art.Height / source.Height);
            var crop = new Size(art.Width / scale, art.Height / scale);
            using (reveal < 1 ? context.PushOpacity(reveal) : default)
            {
                context.DrawImage(image, new Rect(new Point((source.Width - crop.Width) / 2, (source.Height - crop.Height) / 2), crop), art);
            }
        }
    }

    /// <summary>
    /// Không có ảnh bìa: hộp vẫn trông như một hộp game thật. Nền chuyển màu (mỗi tên một màu, lần nào cũng vậy), dấu PlayStation in chìm, tên game in ở góc dưới như bìa thật. Không biết cả tên thì nền trung tính.
    /// </summary>
    private void DrawBlank(DrawingContext context, Rect art)
    {
        var title = Title?.Trim() ?? string.Empty;
        var tone = Tone >= 0 ? Tone : -1;
        var colored = tone >= 0 || title.Length > 0;
        if (colored)
        {
            context.FillRectangle(tone >= 0 ? Tones[tone % Tones.Length] : ToneOf(title), art);
        }

        var named = colored && title.Length > 0 && art.Width >= 70;
        if (Placeholder is { } shape)
        {
            var bounds = shape.Bounds;
            var fit = art.Width * (named ? 0.5 : 0.46) / Math.Max(1, Math.Max(bounds.Width, bounds.Height));
            var centre = new Point(art.Center.X, art.Top + (art.Height * (named ? 0.37 : 0.5)));
            using (context.PushTransform(Matrix.CreateTranslation(-bounds.Center.X, -bounds.Center.Y) * Matrix.CreateScale(fit, fit) * Matrix.CreateTranslation(centre.X, centre.Y)))
            using (context.PushOpacity(colored ? 0.2 : 0.55))
            {
                context.DrawGeometry(colored ? Brushes.White : LineBrush, null, shape);
            }
        }

        if (named)
        {
            var size = art.Width * 0.1;
            var text = new FormattedText(title, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(Avalonia.Controls.Documents.TextElement.GetFontFamily(this), FontStyle.Normal, FontWeight.Bold), size, Brushes.White)
            {
                MaxTextWidth = art.Width * 0.86,
                MaxLineCount = 3,
                LineHeight = size * 1.08,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            context.DrawText(text, new Point(art.Left + (art.Width * 0.07), art.Bottom - (art.Width * 0.07) - text.Height));
        }
    }

    /// <summary>Màu nền dành cho một cái tên, cùng cách chọn với hộp không có ảnh bìa.</summary>
    internal static IBrush ToneOf(string? title) => Tones[(title ?? string.Empty).Trim().Aggregate(17, (sum, letter) => ((sum * 31) + letter) & 0xFFFFFF) % Tones.Length];

    private static readonly IBrush[] Tones = [Shade("#6E67EE", "#29226F"), Shade("#4FAE6B", "#174A34"), Shade("#2F9FB0", "#123F57"), Shade("#D9638C", "#531C52"), Shade("#DE9545", "#6E331B"), Shade("#4C97DE", "#183567")];

    private static IBrush Shade(string from, string to) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0.1, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0.75, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
    }.ToImmutable();
}
