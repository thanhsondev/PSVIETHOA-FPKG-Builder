using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Thẻ "Máy tính này" dưới kết quả của các trang đóng gói: tải CPU, nhiệt độ, các ổ. Lựa chọn hiện gì nằm trong Cài đặt nên thẻ tự tìm view model của cửa sổ.</summary>
public sealed partial class ComputerCard : UserControl
{
    public ComputerCard() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (this.FindAncestorOfType<PackView>()?.DataContext is MainViewModel vm)
        {
            Content = vm;
            this[!IsVisibleProperty] = new Avalonia.Data.Binding(nameof(MainViewModel.ShowSystemHost)) { Source = vm };
        }
    }
}
