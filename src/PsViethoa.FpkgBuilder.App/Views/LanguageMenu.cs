using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Menu chọn ngôn ngữ, mở từ nút cờ trên thanh kính và từ Cài đặt: cờ, tên của chính ngôn ngữ đó, dấu kiểm ở ngôn ngữ đang dùng.</summary>
internal static class LanguageMenu
{
    public static MenuFlyout? Show(Control from, MainViewModel? vm)
    {
        if (vm == null)
        {
            return null;
        }

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, VerticalOffset = 8 };
        LanguageChoice? before = null;
        foreach (var choice in vm.Languages)
        {
            if (before is { IsMain: true } && !choice.IsMain)
            {
                menu.Items.Add(new Separator());
            }

            menu.Items.Add(new MenuItem
            {
                Header = choice.Name,
                Icon = new Image { Source = choice.Flag, Width = 20, Height = 20 },
                ToggleType = MenuItemToggleType.None,
                Command = vm.PickLanguageCommand,
                CommandParameter = choice,
                Classes = { choice.IsCurrent ? "current" : "other" },
            });
            before = choice;
        }

        menu.ShowAt(from);
        return menu;
    }
}
