using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Payload: thả một tệp .elf / .bin vào là gửi.</summary>
public sealed partial class PayloadsView : UserControl
{
    public PayloadsView()
    {
        AvaloniaXamlLoader.Load(this);
        DropFiles.Attach(this, PayloadsViewModel.Accepts, paths => _ = (DataContext as PayloadsViewModel)?.SendDroppedAsync(paths));
    }
}
