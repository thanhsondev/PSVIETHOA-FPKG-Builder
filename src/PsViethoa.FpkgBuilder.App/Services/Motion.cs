using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Styling;
using PsViethoa.FpkgBuilder.App.Controls.Ios;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Chuyển động của ứng dụng: ngắn, chỉ ở chỗ vừa có gì xảy ra, lúc nào cũng ngắt được và không bao giờ chặn chuột. Hệ điều hành xin bớt chuyển động, hay người
/// dùng tắt "Hiệu ứng chuyển động", thì chỉ còn mờ dần, không còn gì di chuyển. Chụp màn hình tự động thì đứng yên hẳn. Việc bắt đầu từ bàn phím không có
/// chuyển động. Đứng yên thì không có gì chạy.
/// </summary>
public static class Motion
{
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan Base = TimeSpan.FromMilliseconds(180);
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(260);

    public static readonly Easing EaseOut = new SplineEasing(0.23, 1, 0.32, 1);
    public static readonly Easing EaseInOut = new SplineEasing(0.77, 0, 0.175, 1);
    public static readonly Easing EaseDrawer = new SplineEasing(0.32, 0.72, 0, 1);

    /// <summary>Lò xo không nảy, gần đúng.</summary>
    public static readonly Easing EaseSoft = new SplineEasing(0.22, 1, 0.36, 1);

    /// <summary>Đang chụp màn hình tự động: ảnh không bắt được khung hình dở dang.</summary>
    public static bool Suppressed
    {
        get => MotionSettings.Suppressed;
        set => MotionSettings.Suppressed = value;
    }

    /// <summary>Được phép di chuyển, phóng, trượt.</summary>
    public static bool Moves => MotionSettings.Moves;

    /// <summary>Được phép mờ dần.</summary>
    public static bool Fades => !MotionSettings.Suppressed;

    /// <summary>Công tắc "Chuyển động" trong Cài đặt.</summary>
    public static void SetUserReduced(bool reduced) => MotionSettings.UserReduceMotion = reduced;

    // ───────── Dùng chung ─────────

    /// <summary>Trang vừa đổi: chỉ mờ → rõ, không nhúc nhích.</summary>
    public static void FadeIn(Visual target, TimeSpan? duration = null)
    {
        target.Opacity = 1;
        if (Fades)
        {
            Run(target, duration ?? Fast, EaseOut, TimeSpan.Zero, (Visual.OpacityProperty, 0d, 1d));
        }
    }

    /// <summary>Hàng vừa thả vào danh sách: rõ dần và trồi lên 8 px. Năm hàng đầu cách nhau 40 ms, các hàng sau đi cùng hàng thứ năm.</summary>
    public static void Land(Visual target, int index)
    {
        if (!Fades)
        {
            return;
        }

        var delay = TimeSpan.FromMilliseconds(40 * Math.Clamp(index, 0, 4));
        if (Moves)
        {
            EnsureTranslate(target);
            Run(target, Base, EaseOut, delay, (Visual.OpacityProperty, 0d, 1d), (TranslateTransform.YProperty, 8d, 0d));
        }
        else
        {
            Run(target, Base, EaseOut, delay, (Visual.OpacityProperty, 0d, 1d));
        }
    }

    /// <summary>Đổi trang trong một vùng: nội dung trượt vào từ phía ô nền của thanh chọn vừa trượt tới.</summary>
    public static void Slide(Visual target, double from)
    {
        if (Moves)
        {
            EnsureTranslate(target);
            Run(target, TimeSpan.FromMilliseconds(380), EaseSoft, TimeSpan.Zero, (Visual.OpacityProperty, 0d, 1d), (TranslateTransform.XProperty, from, 0d));
        }
        else
        {
            FadeIn(target);
        }
    }

    /// <summary>Trượt lên từ mép dưới (dải hoạt động).</summary>
    public static void SlideUp(Visual target, double distance)
    {
        if (Moves)
        {
            EnsureTranslate(target);
            Run(target, Slow, EaseDrawer, TimeSpan.Zero, (TranslateTransform.YProperty, distance, 0d));
        }
        else
        {
            FadeIn(target);
        }
    }

    /// <summary>Mờ dần rồi mới gỡ khỏi màn hình. Không có chuyển động thì trả về ngay.</summary>
    public static async Task FadeOutAsync(Visual target, TimeSpan duration)
    {
        if (!Fades)
        {
            return;
        }

        try
        {
            await new Animation
            {
                Duration = duration,
                Easing = EaseOut,
                FillMode = FillMode.Forward,
                Children = { new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, target.Opacity) } }, new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 0d) } } },
            }.RunAsync(target);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Motion: " + ex.Message);
        }
    }

    private static void Run(Visual target, TimeSpan duration, Easing easing, TimeSpan delay, params (AvaloniaProperty Property, double From, double To)[] values)
    {
        // Animation của TranslateTransform.Y phải chạy trên chính control: TransformAnimator của Avalonia tự tìm transform trong RenderTransform. Chạy trên đối
        // tượng TranslateTransform sẽ ném InvalidCastException trong một Task không ai đọc, về sau hiện thành "Lỗi bất ngờ".
        var first = new KeyFrame { Cue = new Cue(0) };
        var last = new KeyFrame { Cue = new Cue(1) };
        foreach (var (property, from, to) in values)
        {
            first.Setters.Add(new Setter(property, from));
            last.Setters.Add(new Setter(property, to));
        }

        Observe(new Animation { Duration = duration, Delay = delay, Easing = easing, FillMode = FillMode.Backward, Children = { first, last } }.RunAsync(target));
    }

    /// <summary>Chuyển động chỉ để trang trí: lỗi của nó được ghi chẩn đoán rồi bỏ qua, không bao giờ thành lỗi của ứng dụng.</summary>
    private static void Observe(Task task) => task.ContinueWith(
        t => DebugLog.Write("Motion: " + t.Exception?.GetBaseException().Message),
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private static void EnsureTranslate(Visual target)
    {
        if (target.RenderTransform is not TranslateTransform)
        {
            target.RenderTransform = new TranslateTransform();
        }
    }
}
