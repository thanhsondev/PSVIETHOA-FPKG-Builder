using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tấm chi tiết của một game đã cài trên PS5.</summary>
public sealed partial class GameSheet : SheetBody
{
    public GameSheet() => InitializeComponent();

    private void Files_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        (DataContext as GamesViewModel)?.SeeFilesCommand.Execute(null);
    }
}
