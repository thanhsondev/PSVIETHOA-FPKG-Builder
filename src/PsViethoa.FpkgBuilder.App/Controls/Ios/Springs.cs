using System.Diagnostics;
using Avalonia.Animation.Easings;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Đường đi của một chuyển động tính theo giây thật: từ 0 tới 1, bắt đầu với một vận tốc cho trước. Bất biến nên dùng chung được giữa luồng giao diện và luồng dựng hình.
/// </summary>
public abstract record Curve
{
    /// <summary>Sau chừng này thì coi như đã đứng yên.</summary>
    public abstract double Seconds { get; }

    /// <summary>Chỗ đứng và vận tốc (đơn vị quãng đường / giây) tại giây <paramref name="t"/>.</summary>
    public abstract (double Value, double Velocity) At(double t, double velocity);

    /// <summary>Dạng Avalonia nhận: hàm của tiến độ 0..1 trong <see cref="Seconds"/>.</summary>
    public abstract Easing ToEasing(double velocity);
}

/// <summary>
/// Lò xo theo cách nói của Apple. Đây là chỗ DUY NHẤT đổi hai số đó thành thứ Avalonia nhận.
/// <para>
/// Response (giây) = chu kỳ dao động nếu không có cản; Damping = tỉ số cản (1 = tới nơi nhanh nhất mà không vượt quá, nhỏ hơn 1 = vượt quá rồi lắng lại).
/// Với khối lượng 1: ω = 2π / Response, độ cứng k = ω², hệ số cản c = 2 · Damping · ω.
/// </para>
/// <para>
/// SpringEasing của Avalonia giải phương trình đó với t = TIẾN ĐỘ 0..1 chứ không phải giây, và không biết Duration của animation. Nên phải đổi đơn vị thời gian: với
/// T = Duration thì ω′ = ω·T, tức là Stiffness = (ω·T)², Damping = 2 · tỉ số cản · ω·T, InitialVelocity = vận tốc·T (vận tốc tính theo quãng đường còn lại mỗi giây).
/// T chọn vừa đủ để phần còn thiếu nhỏ hơn 0,1%, nên khung cuối không giật.
/// </para>
/// <para>
/// Đối chiếu bản mẫu: `--soft` dài D giây ≈ Response 0,8·D, Damping 1; `--spring` dài D giây (vượt quá 16%) ≈ Response 0,47·D, Damping 0,5.
/// </para>
/// </summary>
public sealed record Spring(double Response, double Damping = 1) : Curve
{
    private double Omega => 2 * Math.PI / Response;

    public override double Seconds => Damping >= 1 ? 9.3 / Omega : 6.95 / (Damping * Omega);

    public override (double Value, double Velocity) At(double t, double velocity)
    {
        if (t <= 0)
        {
            return (0, velocity);
        }

        // Quãng còn thiếu y = 1 - x: y(0) = 1, y'(0) = -velocity.
        var w = Omega;
        if (Damping >= 1)
        {
            var b = w - velocity;
            var decay = Math.Exp(-w * t);
            return (1 - ((1 + (b * t)) * decay), ((w * (1 + (b * t))) - b) * decay);
        }

        var wd = w * Math.Sqrt(1 - (Damping * Damping));
        var c = ((Damping * w) - velocity) / wd;
        var fall = Math.Exp(-Damping * w * t);
        var (sin, cos) = Math.SinCos(wd * t);
        var rest = (cos + (c * sin)) * fall;
        return (1 - rest, (Damping * w * rest) - (((c * wd * cos) - (wd * sin)) * fall));
    }

    public override Easing ToEasing(double velocity)
    {
        var w = Omega * Seconds;
        return new SpringEasing(1, w * w, 2 * Math.Min(Damping, 1) * w, velocity * Seconds);
    }
}

/// <summary>
/// Đường cong Bezier có thời lượng cố định, đúng như cubic-bezier() của CSS. Dùng khi bản mẫu ghi rõ đường cong; chuyển động bị cắt ngang thì nối tiếp từ chỗ đang đứng.
/// Tự tính chứ không dùng SplineEasing: đó là AvaloniaObject nên chỉ luồng giao diện mới tạo được, mà đường cong thì cả luồng dựng hình cũng cần.
/// </summary>
public sealed record Bezier(double X1, double Y1, double X2, double Y2, double Duration) : Curve
{
    public override double Seconds => Duration;

    /// <summary>Phần đường đã đi khi thời gian đã trôi <paramref name="progress"/> (0..1).</summary>
    public double Ease(double progress)
    {
        if (progress <= 0 || progress >= 1)
        {
            return Math.Clamp(progress, 0, 1);
        }

        // Tìm tham số u có hoành độ bằng progress: vài bước Newton, không ổn thì chia đôi.
        double X(double u) => ((((1 - (3 * X2) + (3 * X1)) * u) + ((3 * X2) - (6 * X1))) * u + (3 * X1)) * u;
        double Slope(double u) => (3 * (1 - (3 * X2) + (3 * X1)) * u * u) + (2 * ((3 * X2) - (6 * X1)) * u) + (3 * X1);
        var (low, high, at) = (0d, 1d, progress);
        for (var i = 0; i < 24; i++)
        {
            var miss = X(at) - progress;
            if (Math.Abs(miss) < 1e-7)
            {
                break;
            }

            (low, high) = miss > 0 ? (low, at) : (at, high);
            var slope = Slope(at);
            var next = Math.Abs(slope) > 1e-6 ? at - (miss / slope) : low - 1;
            at = next > low && next < high ? next : (low + high) / 2;
        }

        return ((((1 - (3 * Y2) + (3 * Y1)) * at) + ((3 * Y2) - (6 * Y1))) * at + (3 * Y1)) * at;
    }

    public override (double Value, double Velocity) At(double t, double velocity)
    {
        if (t >= Duration)
        {
            return (1, 0);
        }

        const double step = 0.002;
        var p = Math.Max(0, t / Duration);
        var next = Math.Min(1, p + step);
        var here = Ease(p);
        return (here, next > p ? (Ease(next) - here) / ((next - p) * Duration) : 0);
    }

    public override Easing ToEasing(double velocity) => new SplineEasing(X1, Y1, X2, Y2);
}

/// <summary>Trôi đều (mặt số và thanh tiến độ giữa hai lần báo).</summary>
public sealed record Linear(double Duration) : Curve
{
    public override double Seconds => Duration;

    public override (double Value, double Velocity) At(double t, double velocity) => t >= Duration ? (1, 0) : (Math.Max(0, t / Duration), 1 / Duration);

    public override Easing ToEasing(double velocity) => new LinearEasing();
}

/// <summary>Phần đầu của một đường đi khác: tới đích khi đường kia mới đi được <paramref name="Part"/>. Trang lớn ra từ biểu tượng hiện rõ sớm hơn nhiều so với lúc nó lớn xong.</summary>
public sealed record Head(Curve Inner, double Part) : Curve
{
    public override double Seconds => Inner.Seconds;

    public override (double Value, double Velocity) At(double t, double velocity)
    {
        var (value, speed) = Inner.At(t, 0);
        return value >= Part ? (1, 0) : (value / Part, speed / Part);
    }

    public override Easing ToEasing(double velocity) => new Cut(Inner.ToEasing(0), Part);

    private sealed class Cut(Easing inner, double part) : Easing
    {
        public override double Ease(double progress) => Math.Min(1, inner.Ease(progress) / part);
    }
}

/// <summary>Các đường đi của giao diện mới, lấy từ bản mẫu.</summary>
public static class Curves
{
    /// <summary>Ô nền của thanh chọn (bản mẫu: 0,46 s --soft).</summary>
    public static readonly Curve Glide = new Spring(0.37);

    /// <summary>Trang tới, hàng tới (0,42 s --soft).</summary>
    public static readonly Curve Settle = new Spring(0.335);

    /// <summary>Trang lớn ra từ biểu tượng.</summary>
    public static readonly Curve Open = new Bezier(0.32, 0.72, 0, 1, 0.52);

    /// <summary>Trang lớn ra từ biểu tượng hiện rõ dần (đủ rõ khi đã lớn được 35% quãng đường).</summary>
    public static readonly Curve OpenFade = new Head(Open, 0.35);

    /// <summary>Trang thu về, tấm trượt.</summary>
    public static readonly Curve Close = new Bezier(0.32, 0.72, 0, 1, 0.4);

    /// <summary>Trang đang đóng mờ đi.</summary>
    public static readonly Curve Leave = new Bezier(0.25, 0.1, 0.25, 1, 0.2);

    /// <summary>Ô màu của biểu tượng tan ra khi trang lớn lên (0,3 s ease-out).</summary>
    public static readonly Curve Dissolve = new Bezier(0, 0, 0.58, 1, 0.3);

    /// <summary>Menu: hiện (0,16 s), nở (0,26 s) và mờ đi.</summary>
    public static readonly Curve MenuIn = new Bezier(0.25, 0.1, 0.25, 1, 0.16);

    public static readonly Curve MenuGrow = new Bezier(0.22, 1, 0.36, 1, 0.26);

    public static readonly Curve MenuOut = new Bezier(0.25, 0.1, 0.25, 1, 0.12);

    /// <summary>Lún khi nhấn (0,16 s cubic-bezier(.22,1,.36,1)).</summary>
    public static readonly Curve Press = new Bezier(0.22, 1, 0.36, 1, 0.16);

    /// <summary>Nảy lại của biểu tượng ứng dụng (0,35 s --spring).</summary>
    public static readonly Curve Pop = new Spring(0.165, 0.5);

    /// <summary>Quạt hộp game (0,7 s --spring).</summary>
    public static readonly Curve Fan = new Spring(0.33, 0.5);

    /// <summary>Thanh đang chạy trồi lên (0,6 s --spring).</summary>
    public static readonly Curve Rise = new Spring(0.28, 0.5);

    /// <summary>Hộp game khi rê chuột (0,45 s --spring).</summary>
    public static readonly Curve Hover = new Spring(0.21, 0.5);

    /// <summary>Núm công tắc (0,34 s cubic-bezier(.22,1,.36,1)).</summary>
    public static readonly Curve Knob = new Bezier(0.22, 1, 0.36, 1, 0.34);

    /// <summary>Mép cuộn đổi chiều cao (0,4 s cubic-bezier(.22,1,.36,1)).</summary>
    public static readonly Curve Edge = new Bezier(0.22, 1, 0.36, 1, 0.4);

    /// <summary>Mờ dần khi đã giảm chuyển động.</summary>
    public static readonly Curve Fade = new Bezier(0.25, 0.1, 0.25, 1, 0.12);
}

/// <summary>
/// Một giá trị đang đi: biết mình ở đâu và nhanh bao nhiêu ở bất cứ lúc nào, nên đổi đích giữa chừng thì nối tiếp đúng chỗ, đúng vận tốc. Không giữ đồng hồ riêng.
/// </summary>
public struct Glider(double value)
{
    private double _from = value;
    private double _to = value;
    private double _velocity;
    private double _start;
    private Curve? _curve;

    public readonly double Target => _to;

    public static double Now => Stopwatch.GetElapsedTime(0).TotalSeconds;

    /// <summary>Đứng yên tại <paramref name="value"/>.</summary>
    public void Jump(double value) => (_from, _to, _velocity, _curve) = (value, value, 0, null);

    /// <summary>Đi tới <paramref name="to"/>, bắt đầu từ chỗ và vận tốc hiện tại.</summary>
    public void Go(double to, Curve curve, double now, double delay = 0)
    {
        var (value, velocity) = At(now);
        var distance = to - value;
        if (Math.Abs(distance) < 1e-6 && Math.Abs(velocity) < 1e-3)
        {
            Jump(to);
            return;
        }

        // Quãng đường gần bằng không mà còn vận tốc: giữ một quãng rất nhỏ để tỉ lệ vận tốc không thành vô cực.
        if (Math.Abs(distance) < 1e-4)
        {
            value = to - 1e-4;
            distance = 1e-4;
        }

        _from = value;
        _to = to;
        _velocity = velocity / distance;
        _start = now + delay;
        _curve = curve;
    }

    public readonly bool IsMoving(double now) => _curve is { } curve && now - _start < curve.Seconds;

    /// <summary>Chỗ đứng và vận tốc (đơn vị / giây).</summary>
    public readonly (double Value, double Velocity) At(double now)
    {
        if (_curve is not { } curve)
        {
            return (_to, 0);
        }

        var t = now - _start;
        if (t >= curve.Seconds)
        {
            return (_to, 0);
        }

        if (t < 0)
        {
            return (_from, 0);
        }

        var (value, velocity) = curve.At(t, _velocity);
        return (_from + ((_to - _from) * value), (_to - _from) * velocity);
    }

    /// <summary>Vận tốc lúc bắt đầu, tính theo quãng đường còn lại: đưa cho <see cref="Curve.ToEasing"/>.</summary>
    public readonly double StartVelocity => _velocity;

    public readonly double From => _from;
}
