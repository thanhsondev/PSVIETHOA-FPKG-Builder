using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang ZSTD PS5 (beta): kéo thả thư mục game vào bất kỳ đâu.</summary>
public sealed partial class ZstdView : UserControl
{
    public ZstdView()
    {
        AvaloniaXamlLoader.Load(this);
        DropFiles.Attach(this, paths => ViewModel is { IsBusy: false }, paths => ViewModel?.DropPath(paths.FirstOrDefault(Directory.Exists) ?? paths[0]));
    }

    private ZstdViewModel? ViewModel => DataContext as ZstdViewModel;
}
