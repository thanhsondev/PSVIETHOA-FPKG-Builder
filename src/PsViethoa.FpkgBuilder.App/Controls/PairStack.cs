using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Các hàng ngắn đứng hai cột trong một thẻ, theo đúng thứ tự: hai hàng liền nhau cùng vừa nửa bề rộng thì đứng cạnh nhau, không thì hàng trước chiếm cả dòng. Đo chữ thật nên ngôn ngữ dài
/// tự về một cột.
/// </summary>
public sealed class PairStack : Panel
{
    private const double Inset = 20;

    private static readonly StyledProperty<IBrush?> LineProperty = AvaloniaProperty.Register<PairStack, IBrush?>("Line");

    private readonly LineLayer _lines;
    private readonly List<(Control Child, Rect Place)> _places = [];

    public PairStack()
    {
        Bind(LineProperty, Resources.GetResourceObservable("IosLine"));
        _lines = new LineLayer(this);
        VisualChildren.Add(_lines);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LineProperty)
        {
            _lines?.InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _places.Clear();
        var width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        var half = Math.Floor(width / 2);
        var rows = Children.Where(child => child.IsVisible).ToList();
        var narrow = rows.Select(row => Natural(row) <= half).ToList();
        double top = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            // Một dãy lẻ dòng hẹp thì dòng đầu đứng riêng, để hai công tắc đi với nhau thay vì cái cuối lẻ loi.
            var run = narrow.Skip(i).TakeWhile(fits => fits).Count();
            if (run > 0 && run % 2 == 0)
            {
                var (left, right) = (rows[i], rows[i + 1]);
                left.Measure(new Size(half, double.PositiveInfinity));
                right.Measure(new Size(width - half, double.PositiveInfinity));
                var height = Math.Max(left.DesiredSize.Height, right.DesiredSize.Height);
                _places.Add((left, new Rect(0, top, half, height)));
                _places.Add((right, new Rect(half, top, width - half, height)));
                top += height;
                i++;
            }
            else
            {
                rows[i].Measure(new Size(width, double.PositiveInfinity));
                _places.Add((rows[i], new Rect(0, top, width, rows[i].DesiredSize.Height)));
                top += rows[i].DesiredSize.Height;
            }
        }

        return new Size(width, top);

        static double Natural(Control row)
        {
            row.Measure(Size.Infinity);
            return row.DesiredSize.Width;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (child, place) in _places)
        {
            child.Arrange(place);
        }

        _lines.Measure(finalSize);
        _lines.Arrange(new Rect(finalSize));
        _lines.InvalidateVisual();
        return finalSize;
    }

    private sealed class LineLayer : Control
    {
        private readonly PairStack _owner;

        public LineLayer(PairStack owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            if (_owner.GetValue(LineProperty) is not { } line)
            {
                return;
            }

            foreach (var (_, place) in _owner._places)
            {
                if (place.Top > 0)
                {
                    var from = place.X > 0 ? place.X : Inset;
                    context.FillRectangle(line, new Rect(from, place.Top, place.Right - from, 0.5));
                }

                if (place.X > 0)
                {
                    context.FillRectangle(line, new Rect(place.X, place.Top + 12, 0.5, place.Height - 24));
                }
            }
        }
    }
}
