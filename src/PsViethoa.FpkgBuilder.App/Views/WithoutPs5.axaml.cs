using Avalonia.Controls;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Dòng dưới màn hình kết nối: resign save đã giải mã và máy chủ FTP khác không cần helper.</summary>
public sealed partial class WithoutPs5 : UserControl
{
    public WithoutPs5()
    {
        InitializeComponent();
        // Nằm trong trang của máy PS5 nên DataContext thừa hưởng là của trang đó; hai nút này thuộc khung chính.
        AttachedToVisualTree += (_, _) => DataContext = (TopLevel.GetTopLevel(this) as Window)?.DataContext;
    }
}
