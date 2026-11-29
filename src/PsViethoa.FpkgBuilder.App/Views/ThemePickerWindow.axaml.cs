using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Chọn giao diện lần đầu mở app: chọn thẻ là áp ngay; đóng cửa sổ (nút Bắt đầu hoặc nút X) đều lưu lựa chọn đang chọn.</summary>
public sealed partial class ThemePickerWindow : Window
{
    public ThemePickerWindow()
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<Button>("StartButton")!.Click += (_, _) => Close();
        Closed += (_, _) => (DataContext as MainViewModel)?.ConfirmThemeChoice();
    }
}
