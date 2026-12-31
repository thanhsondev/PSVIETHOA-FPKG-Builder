using Avalonia;
using Avalonia.Media;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Hình chữ nhật bo góc liên tục như biểu tượng iPhone: mỗi góc là một phần tư đường |x|⁴ + |y|⁴ = 1, đúng bằng <c>corner-shape: squircle</c> của CSS với cùng bán kính. Độ cong tăng dần từ cạnh thẳng nên không
/// thấy chỗ nối như góc tròn thường.
/// </summary>
public static class Squircle
{
    private const int Steps = 8;
    private static readonly (Point Control, Point End)[] Corner = BuildCorner();

    public static Geometry Create(Size size, double radius)
    {
        var shape = new StreamGeometry();
        using var pen = shape.Open();
        Trace(new Rect(size), radius, p => pen.BeginFigure(p, true), p => pen.LineTo(p), (c, p) => pen.QuadraticBezierTo(c, p));
        pen.EndFigure(true);
        return shape;
    }

    internal static SKPath CreatePath(Rect rect, double radius)
    {
        var path = new SKPath();
        Trace(rect, radius, p => path.MoveTo((float)p.X, (float)p.Y), p => path.LineTo((float)p.X, (float)p.Y), (c, p) => path.QuadTo((float)c.X, (float)c.Y, (float)p.X, (float)p.Y));
        path.Close();
        return path;
    }

    /// <summary>Đi một vòng theo chiều kim đồng hồ, bắt đầu ở đầu cạnh trên.</summary>
    private static void Trace(Rect rect, double radius, Action<Point> move, Action<Point> line, Action<Point, Point> curve)
    {
        var r = Math.Clamp(radius, 0, Math.Min(rect.Width, rect.Height) / 2);
        move(new Point(rect.X + r, rect.Y));
        for (var side = 0; side < 4; side++)
        {
            // Tâm góc và hai trục của nó, xoay 90° mỗi lần.
            var center = side switch
            {
                0 => new Point(rect.Right - r, rect.Y + r),
                1 => new Point(rect.Right - r, rect.Bottom - r),
                2 => new Point(rect.X + r, rect.Bottom - r),
                _ => new Point(rect.X + r, rect.Y + r),
            };
            Point At(Point p) => side switch
            {
                0 => new Point(center.X + (p.X * r), center.Y - (p.Y * r)),
                1 => new Point(center.X + (p.Y * r), center.Y + (p.X * r)),
                2 => new Point(center.X - (p.X * r), center.Y + (p.Y * r)),
                _ => new Point(center.X - (p.Y * r), center.Y - (p.X * r)),
            };
            line(At(new Point(0, 1)));
            foreach (var (control, end) in Corner)
            {
                curve(At(control), At(end));
            }
        }
    }

    /// <summary>Một góc từ (0, 1) tới (1, 0): vài đoạn bậc hai, điểm điều khiển là giao của hai tiếp tuyến nên nối trơn.</summary>
    private static (Point Control, Point End)[] BuildCorner()
    {
        const double power = 4;
        static Point On(double angle) => new(Math.Pow(Math.Max(0, Math.Sin(angle)), 2 / power), Math.Pow(Math.Max(0, Math.Cos(angle)), 2 / power));

        // Tiếp tuyến tại (x, y): x³·X + y³·Y = 1.
        static Point Cross(Point a, Point b)
        {
            var (a1, b1) = (Math.Pow(a.X, power - 1), Math.Pow(a.Y, power - 1));
            var (a2, b2) = (Math.Pow(b.X, power - 1), Math.Pow(b.Y, power - 1));
            var det = (a1 * b2) - (a2 * b1);
            return new Point((b2 - b1) / det, (a1 - a2) / det);
        }

        var corner = new (Point, Point)[Steps];
        var previous = On(0);
        for (var i = 1; i <= Steps; i++)
        {
            var next = i == Steps ? new Point(1, 0) : On(i * Math.PI / 2 / Steps);
            corner[i - 1] = (Cross(previous, next), next);
            previous = next;
        }

        return corner;
    }
}
