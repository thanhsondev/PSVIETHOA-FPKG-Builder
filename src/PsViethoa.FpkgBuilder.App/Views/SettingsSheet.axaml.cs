using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Cài đặt: DataContext là MainViewModel, mọi lựa chọn áp dụng và lưu ngay.</summary>
public sealed partial class SettingsSheet : SheetBody
{
    public SettingsSheet()
    {
        InitializeComponent();
        LanguageButton.Click += (_, _) => LanguageMenu.Show(LanguageButton, DataContext as MainViewModel);
    }
}
