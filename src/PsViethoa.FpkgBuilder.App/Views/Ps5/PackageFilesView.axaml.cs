using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tệp bên trong gói của một game trên PS5: Space hoặc nháy đúp để tích, Enter trong ô lọc thì lọc ngay, Esc dừng việc đang chạy.</summary>
public sealed partial class PackageFilesView : UserControl
{
    private readonly ListBox _fileList;

    public PackageFilesView()
    {
        AvaloniaXamlLoader.Load(this);
        _fileList = this.FindControl<ListBox>("FileList")!;
        _fileList.AddHandler(KeyDownEvent, OnFileListKeyDown, RoutingStrategies.Tunnel);
        _fileList.DoubleTapped += OnFileListDoubleTapped;
        this.FindControl<TextBox>("FileFilterBox")!.AddHandler(KeyDownEvent, OnFilterKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
    }

    private RemotePkgViewModel? ViewModel => DataContext as RemotePkgViewModel;

    private List<RemoteFileRow> SelectedRows() => _fileList.SelectedItems?.OfType<RemoteFileRow>().ToList() ?? new List<RemoteFileRow>();

    private void OnFileListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && ViewModel is { } vm)
        {
            vm.ToggleChecked(SelectedRows());
            e.Handled = true;
        }
    }

    private void OnFileListDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Nháy đúp lên chính ô tích thì ô tích đã tự đảo hai lần — không đảo thêm.
        if (e.Source is Visual visual && visual.FindAncestorOfType<CheckBox>(includeSelf: true) != null)
        {
            return;
        }

        if (ViewModel is { } vm && _fileList.SelectedItem is RemoteFileRow row)
        {
            vm.ToggleChecked([row]);
        }
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel is { } vm)
        {
            vm.ApplyFileFilter();
            e.Handled = true;
        }
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ViewModel is { IsBusy: true } vm)
        {
            vm.CancelCommand.Execute(null);
            e.Handled = true;
        }
    }
}
