using Avalonia;
using Avalonia.Controls;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Hai thẻ nguồn đứng cạnh nhau với một dấu ở giữa (gói gốc → bản mới, base + update). Chỉ có một thẻ thì nó chiếm cả hàng; khung hẹp thì thẻ sau xuống dưới thẻ trước để chữ không bị bóp.
/// </summary>
public sealed class TwoUp : Panel
{
    /// <summary>Hẹp hơn mức này thì xếp chồng.</summary>
    private const double StackBelow = 620;

    private const double Gap = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is not [var first, var second, var mark])
        {
            return base.MeasureOverride(availableSize);
        }

        var width = double.IsInfinity(availableSize.Width) ? StackBelow : availableSize.Width;
        mark.Measure(Size.Infinity);
        var card = first.IsVisible && width >= StackBelow ? (width - Gap) / 2 : width;
        first.Measure(new Size(card, double.PositiveInfinity));
        second.Measure(new Size(card, double.PositiveInfinity));
        return new Size(width, card < width ? Math.Max(first.DesiredSize.Height, second.DesiredSize.Height) : first.DesiredSize.Height + second.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [var first, var second, var mark])
        {
            return base.ArrangeOverride(finalSize);
        }

        if (!first.IsVisible || finalSize.Width < StackBelow)
        {
            var top = first.IsVisible ? first.DesiredSize.Height : 0;
            first.Arrange(new Rect(0, 0, finalSize.Width, top));
            second.Arrange(new Rect(0, top, finalSize.Width, second.DesiredSize.Height));
            mark.Arrange(new Rect(-10000, 0, mark.DesiredSize.Width, mark.DesiredSize.Height));
            return finalSize;
        }

        var card = (finalSize.Width - Gap) / 2;
        first.Arrange(new Rect(0, 0, card, finalSize.Height));
        second.Arrange(new Rect(card + Gap, 0, card, finalSize.Height));
        mark.Arrange(new Rect((finalSize.Width - mark.DesiredSize.Width) / 2, (finalSize.Height - mark.DesiredSize.Height) / 2, mark.DesiredSize.Width, mark.DesiredSize.Height));
        return finalSize;
    }
}
