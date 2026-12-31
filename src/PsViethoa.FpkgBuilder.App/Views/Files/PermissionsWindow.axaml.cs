using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Đặt quyền cho một hoặc nhiều mục trên PS5; bắt đầu từ quyền của mục đầu tiên.</summary>
public sealed partial class PermissionsWindow : DialogCard
{
    private ModeChoice? _result;

    public PermissionsWindow() => InitializeComponent();

    public static async Task<ModeChoice?> ShowAsync(Window owner, IReadOnlyList<FileItem> items)
    {
        var window = new PermissionsWindow { Title = Loc.T("Files.Permissions") };
        window.Subject.Text = items.Count == 1 ? items[0].Name : Loc.Count("Files.Count", items.Count);
        window.Grid.DataContext = new ModeEditor(items[0].Remote?.Mode ?? 0);
        window.Recursive.IsVisible = items.Any(item => item.IsFolder);
        await DialogLayer.ShowAsync(owner, window);
        return window._result;
    }

    private void Apply_Click(object? sender, RoutedEventArgs e)
    {
        _result = new ModeChoice(((ModeEditor)Grid.DataContext!).Mode, Recursive.IsChecked == true);
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
