using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Bảng nổi của ô máy trên thanh bên: các PS5 đã lưu, menu của từng máy và ô thêm máy.</summary>
public sealed partial class ConsoleListView : UserControl
{
    public ConsoleListView() => AvaloniaXamlLoader.Load(this);
}
