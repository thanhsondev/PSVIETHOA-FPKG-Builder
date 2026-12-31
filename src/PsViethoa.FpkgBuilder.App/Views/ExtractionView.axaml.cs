using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Trang Giải nén PKG: nhận tệp .pkg kéo thả, mở tấm chọn tệp và tấm thông tin gói.
/// </summary>
public partial class ExtractionView : UserControl
{
    public ExtractionView()
    {
        InitializeComponent();
        DropFiles.Attach(this, paths => ViewModel is { IsBusy: false }, paths => _ = ViewModel?.AcceptAsync(PackageOf(paths) ?? paths[0]));
        DataContextChanged += (_, _) =>
        {
            if (ViewModel is { } vm)
            {
                vm.ShowFilesSheet = () => _ = SheetBody.ShowAsync(this, new PackageSheet { DataContext = vm });
                vm.ShowInfoSheet = () => _ = SheetBody.ShowAsync(this, new PackageInfoSheet { DataContext = vm });
            }
        };
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
    }

    private static string? PackageOf(IReadOnlyList<string> paths) => paths.FirstOrDefault(path => Path.GetExtension(path).ToLowerInvariant() is ".pkg" or ".fpkg" && File.Exists(path));

    private ExtractionViewModel? ViewModel => DataContext as ExtractionViewModel;

    /// <summary>Esc huỷ lượt trích xuất đang chạy (KeyBinding Esc của cửa sổ chính chỉ huỷ việc tạo gói).</summary>
    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ViewModel is { CanCancel: true } viewModel)
        {
            viewModel.CancelWorkCommand.Execute(null);
            e.Handled = true;
        }
    }
}
