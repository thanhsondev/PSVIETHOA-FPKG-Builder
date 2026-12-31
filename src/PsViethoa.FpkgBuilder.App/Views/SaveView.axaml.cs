using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Thẻ Resign của trang Save: cả trang nhận tệp / thư mục kéo thả, Delete bỏ mục chọn, Enter hoặc nhấp đúp mở vị trí.</summary>
public sealed partial class SaveView : UserControl
{
    public SaveView()
    {
        AvaloniaXamlLoader.Load(this);
        DropFiles.Attach(this, _ => ViewModel is { IsBusy: false }, paths => ViewModel?.AddPaths(paths));
    }

    private SaveViewModel? ViewModel => DataContext as SaveViewModel;

    private void QueueList_DoubleTapped(object? sender, TappedEventArgs e) => ViewModel?.OpenLocationCommand.Execute(null);

    private void QueueList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel == null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Delete or Key.Back when ViewModel.RemoveSelectedCommand.CanExecute(null):
                ViewModel.RemoveSelectedCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter:
                ViewModel.OpenLocationCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }
}
