using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Cửa sổ Thuộc tính của một mục. Trả về quyền mới khi người dùng đổi và bấm Áp dụng.</summary>
public sealed partial class PropertiesWindow : DialogCard
{
    private ModeChoice? _result;

    public PropertiesWindow() => InitializeComponent();

    public static async Task<ModeChoice?> ShowAsync(Window owner, PropertiesViewModel item)
    {
        var window = new PropertiesWindow { Title = Loc.T("Files.Properties"), DataContext = item };
        await DialogLayer.ShowAsync(owner, window);
        item.Close();
        return window._result;
    }

    public override double CardWidth => 580;

    private void Apply_Click(object? sender, RoutedEventArgs e)
    {
        _result = (DataContext as PropertiesViewModel)?.Changed;
        Close();
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
