using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Phóng, dời, xoay và mờ một control ngay trên luồng dựng hình, không đụng tới bố cục hay các thuộc tính của control.
/// <para>
/// Avalonia tự ghi Offset, Size, Opacity và TransformMatrix của lớp hình mỗi khi control đổi, nhưng không bao giờ ghi Scale, CenterPoint, RotationAngle và AnchorPoint. Nên phóng dùng Scale
/// quanh CenterPoint, dời dùng AnchorPoint (lớp hình bị kéo lùi AnchorPoint × Size), xoay dùng RotationAngle. Opacity ở đây nhân với độ mờ 1 của control; control dùng cách
/// này thì đừng đặt Opacity khác 1.
/// </para>
/// <para>
/// Luồng giao diện không đọc được giá trị đang hiện trên luồng dựng hình, nên mỗi giá trị có một <see cref="Glider"/> tính cùng công thức: chuyển động mới nối tiếp đúng chỗ, đúng vận tốc.
/// </para>
/// </summary>
internal sealed class Choreo
{
    private static readonly ConditionalWeakTable<Visual, Choreo> All = [];

    private readonly Visual _target;
    private CompositionVisual? _visual;
    private Glider _scaleX = new(1);
    private Glider _scaleY = new(1);
    private Glider _x = new(0);
    private Glider _y = new(0);
    private Glider _angle = new(0);
    private Glider _opacity = new(1);

    private Choreo(Visual target) => _target = target;

    public static Choreo Of(Visual target) => All.GetValue(target, t => new Choreo(t));

    /// <summary>Lớp hình mất khi control rời cây hình; gắn lại thì là lớp mới, mọi giá trị về mặc định.</summary>
    private CompositionVisual? Visual
    {
        get
        {
            var current = ElementComposition.GetElementVisual(_target);
            if (!ReferenceEquals(current, _visual))
            {
                _visual = current;
                _scaleX.Jump(1);
                _scaleY.Jump(1);
                _x.Jump(0);
                _y.Jump(0);
                _angle.Jump(0);
                _opacity.Jump(1);
            }

            return current;
        }
    }

    public bool IsMoving
    {
        get
        {
            var now = Glider.Now;
            return Visual != null && (_scaleX.IsMoving(now) || _scaleY.IsMoving(now) || _x.IsMoving(now) || _y.IsMoving(now) || _angle.IsMoving(now) || _opacity.IsMoving(now));
        }
    }

    public double CurrentOpacity => Visual == null ? 1 : _opacity.At(Glider.Now).Value;

    public double CurrentScale => Visual == null ? 1 : _scaleX.At(Glider.Now).Value;

    /// <summary>Phóng quanh <paramref name="center"/> (toạ độ trong control, px). <paramref name="curve"/> null = tới ngay.</summary>
    public Choreo Scale(double x, double y, Point center, Curve? curve, double delay = 0)
    {
        if (Visual is { } visual)
        {
            visual.CenterPoint = new Vector3D(center.X, center.Y, 0);
            var now = Glider.Now;
            Go(ref _scaleX, x, curve, now, delay);
            Go(ref _scaleY, y, curve, now, delay);
            if (Longest(_scaleX, _scaleY, now, curve) is not { } moving)
            {
                Set(visual, nameof(visual.Scale), new Vector3D(x, y, 1));
                return this;
            }

            var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
            Prepare(animation, curve!, delay);
            animation.InsertKeyFrame(0, new Vector3D(_scaleX.From, _scaleY.From, 1));
            animation.InsertKeyFrame(1, new Vector3D(x, y, 1), curve!.ToEasing(moving));
            visual.StartAnimation(nameof(visual.Scale), animation);
        }

        return this;
    }

    /// <summary>Dời so với chỗ bố cục, px.</summary>
    public Choreo Move(double x, double y, Curve? curve, double delay = 0)
    {
        if (Visual is { } visual && _target.Bounds is { Width: > 0, Height: > 0 } bounds)
        {
            var now = Glider.Now;
            Go(ref _x, x, curve, now, delay);
            Go(ref _y, y, curve, now, delay);
            Vector Anchor(double dx, double dy) => new(-dx / bounds.Width, -dy / bounds.Height);
            if (Longest(_x, _y, now, curve) is not { } moving)
            {
                Set(visual, nameof(visual.AnchorPoint), Anchor(x, y));
                return this;
            }

            var animation = visual.Compositor.CreateVectorKeyFrameAnimation();
            Prepare(animation, curve!, delay);
            animation.InsertKeyFrame(0, Anchor(_x.From, _y.From));
            animation.InsertKeyFrame(1, Anchor(x, y), curve!.ToEasing(moving));
            visual.StartAnimation(nameof(visual.AnchorPoint), animation);
        }

        return this;
    }

    /// <summary>Xoay quanh CenterPoint, tính bằng độ.</summary>
    public Choreo Rotate(double degrees, Point center, Curve? curve, double delay = 0)
    {
        if (Visual is { } visual)
        {
            visual.CenterPoint = new Vector3D(center.X, center.Y, 0);
            Scalar(visual, nameof(visual.RotationAngle), ref _angle, degrees * Math.PI / 180, curve, delay);
        }

        return this;
    }

    public Choreo Fade(double opacity, Curve? curve, double delay = 0)
    {
        if (Visual is { } visual)
        {
            Scalar(visual, nameof(visual.Opacity), ref _opacity, opacity, curve, delay);
        }

        return this;
    }

    private static void Scalar(CompositionVisual visual, string property, ref Glider glider, double to, Curve? curve, double delay)
    {
        var now = Glider.Now;
        Go(ref glider, to, curve, now, delay);
        var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        if (curve == null || !glider.IsMoving(now))
        {
            animation.InsertKeyFrame(0, (float)to);
            animation.InsertKeyFrame(1, (float)to);
        }
        else
        {
            Prepare(animation, curve, delay);
            animation.InsertKeyFrame(0, (float)glider.From);
            animation.InsertKeyFrame(1, (float)to, curve.ToEasing(glider.StartVelocity));
        }

        visual.StartAnimation(property, animation);
    }

    private static void Go(ref Glider glider, double to, Curve? curve, double now, double delay)
    {
        if (curve == null)
        {
            glider.Jump(to);
        }
        else
        {
            glider.Go(to, curve, now, delay);
        }
    }

    /// <summary>Vận tốc đầu dùng chung cho hai trục (một animation chỉ có một đường đi): lấy của trục đang đi xa hơn. Null = cả hai đã ở đích.</summary>
    private static double? Longest(Glider a, Glider b, double now, Curve? curve)
    {
        if (curve == null || (!a.IsMoving(now) && !b.IsMoving(now)))
        {
            return null;
        }

        return Math.Abs(a.Target - a.From) >= Math.Abs(b.Target - b.From) ? a.StartVelocity : b.StartVelocity;
    }

    private static void Prepare(KeyFrameAnimation animation, Curve curve, double delay)
    {
        animation.Duration = TimeSpan.FromSeconds(Math.Max(0.001, curve.Seconds));
        if (delay > 0)
        {
            animation.DelayTime = TimeSpan.FromSeconds(delay);
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
    }

    /// <summary>
    /// Đặt ngay. Gán thẳng thuộc tính không đủ: nếu phía giao diện vẫn đang giữ giá trị cũ bằng giá trị mới thì Avalonia bỏ qua và animation đang chạy cứ chạy tiếp. Một animation
    /// dài 1 ms luôn thay được nó.
    /// </summary>
    private static void Set(CompositionVisual visual, string property, Vector3D value)
    {
        var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.InsertKeyFrame(0, value);
        animation.InsertKeyFrame(1, value);
        visual.StartAnimation(property, animation);
    }

    private static void Set(CompositionVisual visual, string property, Vector value)
    {
        var animation = visual.Compositor.CreateVectorKeyFrameAnimation();
        animation.InsertKeyFrame(0, value);
        animation.InsertKeyFrame(1, value);
        visual.StartAnimation(property, animation);
    }

    /// <summary>Xong khi khung hình có các thay đổi vừa đặt đã hiện lên.</summary>
    public async Task ShownAsync()
    {
        if (Visual is { } visual)
        {
            await visual.Compositor.RequestCompositionBatchCommitAsync().Rendered.ConfigureAwait(true);
        }
    }
}
