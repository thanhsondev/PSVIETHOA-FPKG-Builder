using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Một hộp trong <see cref="CaseFan"/>.</summary>
public sealed record FanCover(IImage? Cover, bool IsPs4 = false, string? Title = null);

/// <summary>
/// Ba hộp game xoè như quạt ở trang Cài game trống: xoè thêm một chút khi rê chuột vào, xoè rộng khi đang kéo tệp trên cửa sổ (<see cref="IsOpen"/>). Phần tử của <see cref="Covers"/> là <see cref="FanCover"/> hoặc
/// ảnh; thứ tự: trái, phải, giữa. Thiếu thì hộp trống.
/// </summary>
public class CaseFan : Panel
{
    public static readonly StyledProperty<IEnumerable?> CoversProperty = AvaloniaProperty.Register<CaseFan, IEnumerable?>(nameof(Covers));
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<CaseFan, bool>(nameof(IsOpen));

    /// <summary>Tư thế nghỉ của bản mẫu: góc và quãng dời, dời trước rồi mới xoay quanh điểm nằm dưới hộp (50% 120%).</summary>
    private static readonly (double Angle, double X, double Y)[] Rest = [(-13, -30, 0), (13, 30, 0), (0, 0, -8)];
    private static readonly (double Angle, double X, double Y)[] Hovered = [(-19, -46, 0), (19, 46, 0), (0, 0, -20)];
    private static readonly (double Angle, double X, double Y)[] Wide = [(-27, -66, 0), (27, 66, 0), (0, 0, -30)];

    private const double CaseWidth = 150;

    public CaseFan()
    {
        Background = Brushes.Transparent;
        for (var i = 0; i < 3; i++)
        {
            var (angle, x, y) = Rest[i];
            Children.Add(new GameCase
            {
                Tone = i,
                Width = CaseWidth,
                IsHitTestVisible = false,
                RenderTransformOrigin = new RelativePoint(0.5, 1.2, RelativeUnit.Relative),
                RenderTransform = new MatrixTransform(Matrix.CreateTranslation(x, y) * Matrix.CreateRotation(angle * Math.PI / 180)),
            });
        }
    }

    public IEnumerable? Covers { get => GetValue(CoversProperty); set => SetValue(CoversProperty, value); }

    /// <summary>Mở rộng: đang kéo tệp trên cửa sổ.</summary>
    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CoversProperty)
        {
            var covers = Covers?.Cast<object?>().Take(3).ToArray() ?? [];
            for (var i = 0; i < Children.Count; i++)
            {
                var item = i < covers.Length ? covers[i] : null;
                var target = (GameCase)Children[i];
                target.Cover = (item as FanCover)?.Cover ?? item as IImage;
                target.IsPs4 = item is FanCover { IsPs4: true };
                target.Title = (item as FanCover)?.Title;
                target.Tone = string.IsNullOrEmpty(target.Title) ? i : -1;
            }
        }
        else if (change.Property == IsOpenProperty || change.Property == IsPointerOverProperty)
        {
            Spread();
        }
    }

    /// <summary>
    /// Tư thế nghỉ nằm trong RenderTransform; phần xoè thêm chạy trên luồng dựng hình, tính so với tư thế nghỉ. Muốn R(θ+δ)·(p + t + Δt) thì sau R(θ)·(p + t) phải dời thêm R(θ)·Δt rồi xoay thêm δ.
    /// </summary>
    private void Spread()
    {
        if (!MotionSettings.Moves && !IsOpen)
        {
            for (var i = 0; i < Children.Count; i++)
            {
                Choreo.Of(Children[i]).Move(0, 0, null).Rotate(0, default, null);
            }

            return;
        }

        var pose = IsOpen ? Wide : IsPointerOver ? Hovered : Rest;
        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            var (rest, to) = (Rest[i], pose[i]);
            var extra = new Point(to.X - rest.X, to.Y - rest.Y) * Matrix.CreateRotation(rest.Angle * Math.PI / 180);
            var curve = MotionSettings.Moves ? Curves.Fan : null;
            Choreo.Of(child).Move(extra.X, extra.Y, curve).Rotate(to.Angle - rest.Angle, new Point(child.Bounds.Width / 2, child.Bounds.Height * 1.2), curve);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(Size.Infinity);
        }

        return new Size(360, 214);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            child.Arrange(new Rect(new Point((finalSize.Width - size.Width) / 2, finalSize.Height - size.Height), size));
        }

        return finalSize;
    }
}
