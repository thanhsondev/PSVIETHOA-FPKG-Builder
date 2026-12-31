using Avalonia;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Chọn một thư mục trên PS5 (Chép tới…, Chuyển tới…): bấm vào thư mục là mở, nút chính chọn thư mục đang mở.</summary>
public sealed partial class FolderPickSheet : SheetBody
{
    public static readonly IValueConverter Fade = new FuncValueConverter<bool, double>(isFolder => isFolder ? 1 : 0.4);

    private string? _result;

    public FolderPickSheet()
    {
        InitializeComponent();
        List.AddHandler(TappedEvent, (_, e) => Open((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FileItem));
        List.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && List.SelectedItem is FileItem { IsFolder: true } item)
            {
                e.Handled = true;
                Open(item);
            }
        };
        DriveList.AddHandler(Button.ClickEvent, (_, e) => Pane?.GoCommand.Execute((e.Source as Button)?.Tag as string));
    }

    private FilePane? Pane => DataContext as FilePane;

    public static async Task<string?> ShowAsync(Window owner, string title, string ok, FilePane pane, string start, IReadOnlyList<FilePlace> drives)
    {
        var window = new FolderPickSheet { Title = title, DataContext = pane };
        window.OkButton.Content = ok;
        window.DriveList.ItemsSource = drives;
        _ = pane.GoAsync(start);
        await ShowAsync(owner, window);
        return window._result;
    }

    private void Open(FileItem? item)
    {
        if (item is { IsFolder: true })
        {
            Pane?.GoCommand.Execute(item.Path);
        }
    }

    private async void NewFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (Pane is { } pane && await InputDialog.ShowAsync((Window)TopLevel.GetTopLevel(this)!, Loc.T("Files.NewFolder"), string.Empty, string.Empty, Loc.T("Files.Create")) is { } name)
        {
            try
            {
                await pane.Source.CreateFolderAsync(pane.Path, name);
                await pane.GoAsync(FilePaths.Combine(pane.Path, name));
            }
            catch (Exception ex)
            {
                pane.Error = ex.Message;
            }
        }
    }

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        _result = Pane?.Path;
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
