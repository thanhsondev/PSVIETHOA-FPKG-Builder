using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Hướng dẫn, phím tắt, người làm và dòng nhãn hiệu.</summary>
public sealed partial class HelpSheet : SheetBody
{
    public HelpSheet() => InitializeComponent();

    private async void OpenAuthor_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is { } top)
            {
                await top.Launcher.LaunchUriAsync(new Uri(AppInfo.AuthorUrl));
            }
        }
        catch (Exception)
        {
            // Không mở được trình duyệt thì thôi.
        }
    }
}
