using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Rút gọn đường dẫn ở giữa ("/Users/…/game-pkg"). Kiểu PathSegmentEllipsis của Avalonia 11.3 ném ArgumentOutOfRangeException với vài đường dẫn có đoạn dùng phông thay thế, ngay lúc vẽ, làm mất
/// cả khung hình. Gặp trường hợp đó thì cắt ở cuối như chữ thường.
/// </summary>
public sealed class PathTrimming : TextTrimming
{
    public static PathTrimming Instance { get; } = new();

    public override TextCollapsingProperties CreateCollapsingProperties(TextCollapsingCreateInfo info) =>
        new Collapsing(PathSegmentEllipsis.CreateCollapsingProperties(info), CharacterEllipsis.CreateCollapsingProperties(info));

    public override string ToString() => nameof(PathTrimming);

    private sealed class Collapsing(TextCollapsingProperties path, TextCollapsingProperties plain) : TextCollapsingProperties
    {
        public override double Width => path.Width;

        public override TextRun Symbol => path.Symbol;

        public override FlowDirection FlowDirection => path.FlowDirection;

        public override TextRun[]? Collapse(TextLine textLine)
        {
            try
            {
                return path.Collapse(textLine);
            }
            catch (ArgumentOutOfRangeException)
            {
                return plain.Collapse(textLine);
            }
        }
    }
}
