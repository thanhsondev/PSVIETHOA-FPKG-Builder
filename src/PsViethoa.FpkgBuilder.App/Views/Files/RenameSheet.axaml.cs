using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tấm đổi tên nhiều mục. Trả về kế hoạch đã xem trước, null khi thôi.</summary>
public sealed partial class RenameSheet : SheetBody
{
    private RenamePlan? _plan;

    public RenameSheet() => InitializeComponent();

    public static async Task<RenamePlan?> ShowAsync(Window owner, RenameViewModel rename)
    {
        var sheet = new RenameSheet { DataContext = rename };
        await ShowAsync(owner, sheet);
        return sheet._plan;
    }

    private void Apply_Click(object? sender, RoutedEventArgs e)
    {
        _plan = (DataContext as RenameViewModel)?.Plan;
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
