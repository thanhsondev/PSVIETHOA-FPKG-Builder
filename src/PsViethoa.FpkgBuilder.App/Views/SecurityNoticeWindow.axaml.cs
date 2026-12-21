using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Thông báo về cảnh báo virus trên bản macOS: hiện mỗi lần mở app; chỉ nút "Không hiển thị lại" mới tắt hẳn.</summary>
public sealed partial class SecurityNoticeWindow : Window
{
    public SecurityNoticeWindow()
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<Button>("OkButton")!.Click += (_, _) => Close();
        this.FindControl<Button>("DetailsButton")!.Click += async (_, _) =>
        {
            try
            {
                await Launcher.LaunchUriAsync(new Uri(Core.Localization.Loc.T("Notice.Url")));
            }
            catch (Exception)
            {
                // Không mở được trình duyệt: bỏ qua, nội dung chính đã có trong cửa sổ.
            }
        };
        this.FindControl<Button>("NeverButton")!.Click += (_, _) =>
        {
            (DataContext as MainViewModel)?.DismissSecurityNotice();
            Close();
        };
    }
}
