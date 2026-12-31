using Avalonia;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>Một thông số của nguồn: nhãn nhỏ, giá trị nổi ("Phiên bản", "06.006.000").</summary>
public sealed record SourceFact(string Label, string Value)
{
    /// <summary>Content ID: 36 ký tự, thẻ hẹp thì chữ nhỏ lại để nó vẫn nằm trên một dòng.</summary>
    public bool IsLong => Value.Length > 24;

    /// <summary>Các thông số có giá trị, nhãn theo ngôn ngữ đang chọn; không có cái nào thì null để dải không hiện.</summary>
    public static IReadOnlyList<SourceFact>? List(params (string Key, string? Value)[] facts)
    {
        var known = facts.Where(fact => !string.IsNullOrWhiteSpace(fact.Value) && fact.Value != "—").Select(fact => new SourceFact(Loc.T(fact.Key), fact.Value!)).ToList();
        return known.Count == 0 ? null : known;
    }
}

/// <summary>
/// Xếp các ô thông số thành hàng rồi giãn cho mỗi hàng kín bề ngang. Không đủ chỗ thì ô dài (Content ID) đứng riêng một hàng, các ô ngắn chia nhau hàng dưới.
/// </summary>
public sealed class FactPanel : Panel
{
    /// <summary>Hẹp hơn thế này thì Content ID ở cỡ chữ thường không còn vừa một dòng.</summary>
    private const double TightWidth = 430;

    public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<FactPanel, double>(nameof(Spacing), 8);

    static FactPanel() => AffectsMeasure<FactPanel>(SpacingProperty);

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>Bề ngang mỗi ô muốn có khi chữ nằm trên một dòng, không quá bề ngang của dải.</summary>
    private readonly Dictionary<Control, double> _wanted = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        _wanted.Clear();
        double height = 0, width = 0;
        foreach (var child in Children)
        {
            child.Classes.Set("tight", availableSize.Width < TightWidth);
            child.Measure(Size.Infinity);
            _wanted[child] = Math.Min(child.DesiredSize.Width, availableSize.Width);
            // Vẫn dài hơn cả dải thì chữ xuống dòng: đo lại để biết ô cao bao nhiêu.
            child.Measure(new Size(_wanted[child], double.PositiveInfinity));
        }

        foreach (var row in Rows(availableSize.Width))
        {
            width = Math.Max(width, row.Sum(child => _wanted[child]) + Spacing * (row.Count - 1));
            height += (height > 0 ? Spacing : 0) + row.Max(child => child.DesiredSize.Height);
        }

        return new Size(double.IsInfinity(availableSize.Width) ? width : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (var row in Rows(finalSize.Width))
        {
            var height = row.Max(child => child.DesiredSize.Height);
            var extra = Math.Max(0, finalSize.Width - row.Sum(child => _wanted[child]) - Spacing * (row.Count - 1)) / row.Count;
            double x = 0;
            foreach (var child in row)
            {
                var width = Math.Min(_wanted[child] + extra, finalSize.Width - x);
                child.Arrange(new Rect(x, y, Math.Max(0, width), height));
                x += width + Spacing;
            }

            y += height + Spacing;
        }

        return finalSize;
    }

    private List<List<Control>> Rows(double width)
    {
        var rows = new List<List<Control>>();
        double used = 0;
        foreach (var child in Children.Where(child => child.IsVisible && _wanted.ContainsKey(child)))
        {
            if (rows.Count == 0 || used + Spacing + _wanted[child] > width + 0.5)
            {
                rows.Add([]);
                used = -Spacing;
            }

            used += Spacing + _wanted[child];
            rows[^1].Add(child);
        }

        // Ô cuối rớt xuống một mình thì kéo thêm một ô của hàng trên xuống cùng nó.
        if (rows is [.., { Count: > 2 } above, { Count: 1 } last] && _wanted[above[^1]] + Spacing + _wanted[last[0]] <= width)
        {
            last.Insert(0, above[^1]);
            above.RemoveAt(above.Count - 1);
        }

        return rows;
    }
}
