using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls.Ios;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Màn hình chính của máy PS5: game đang chạy, nhiệt độ, quạt, các ổ, biểu tượng mở các trang và game mới cài.</summary>
public sealed partial class ConsoleView : UserControl
{
    public ConsoleView() => InitializeComponent();

    /// <summary>Chỗ vừa bấm để mở trang: cửa sổ cho trang lớn ra từ đó và thu về đó.</summary>
    public Visual? OpenedFrom { get; set; }

    private void Open(AppPage page, Visual from)
    {
        OpenedFrom = from;
        (DataContext as ConsoleViewModel)?.OpenPage?.Invoke(page);
    }

    private void App_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is AppIcon { Tag: AppPage page } icon)
        {
            Open(page, icon.Tile);
        }
    }

    private void Volume_Click(object? sender, RoutedEventArgs e) => Open(AppPage.Storage, (Visual)sender!);

    /// <summary>Mở danh sách máy, đúng như viên kính ở góc trên.</summary>
    private void Machine_Click(object? sender, RoutedEventArgs e) => TopLevel.GetTopLevel(this)?.GetVisualDescendants().OfType<ConsoleSwitch>().FirstOrDefault()?.ShowConsoles();

    private void Install_Click(object? sender, RoutedEventArgs e) => (DataContext as ConsoleViewModel)?.OpenPage?.Invoke(AppPage.Install);

    private void Cheats_Click(object? sender, RoutedEventArgs e) => Open(AppPage.Cheats, IconOf(AppPage.Cheats));

    private void Shelf_Click(object? sender, RoutedEventArgs e) => Open(AppPage.Games, IconOf(AppPage.Games));

    private Visual IconOf(AppPage page) => Apps.Children.OfType<AppIcon>().First(icon => icon.Tag is AppPage tag && tag == page).Tile;
}
