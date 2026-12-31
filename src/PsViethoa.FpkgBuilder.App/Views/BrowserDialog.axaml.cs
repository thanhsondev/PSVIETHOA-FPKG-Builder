using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Các bước cài tiện ích cho từng trình duyệt, trạng thái nối và những trình duyệt đã ghép.</summary>
public sealed partial class BrowserDialog : DialogCard
{
    public BrowserDialog() => InitializeComponent();

    public override double CardWidth => 520;

    public static Task ShowAsync(Window owner, BrowserViewModel browser) => DialogLayer.ShowAsync(owner, new BrowserDialog { Title = Loc.T("BrowserPage.Title"), DataContext = browser });

    public override void FocusFirst() => CloseButton.Focus();

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
