using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

public enum BrowserPackageChoice
{
    Install,
    Keep,
    Download,
}

/// <summary>Hộp hỏi gói vừa đến từ tiện ích. Hộp không tự cài khi người dùng chưa chọn.</summary>
public sealed partial class BrowserPackageDialog : DialogCard
{
    private BrowserPackageChoice _choice = BrowserPackageChoice.Keep;

    public BrowserPackageDialog()
    {
        InitializeComponent();
    }

    public override double CardWidth => 580;

    public static async Task<BrowserPackageChoice> ShowAsync(Window owner, InstallItem item)
    {
        var card = new BrowserPackageDialog { Title = Loc.T("BrowserBridge.Title"), DataContext = item };
        // Đang hỏi mà biết ra không phải gói, hoặc không đọc được link: tự đóng, trang Cài game nói lý do.
        PropertyChangedEventHandler changed = (_, e) =>
        {
            if (e.PropertyName == nameof(InstallItem.State) && item.State == InstallState.Unreadable)
            {
                Dispatcher.UIThread.Post(() => card.Choose(BrowserPackageChoice.Download));
            }
        };
        item.PropertyChanged += changed;
        try
        {
            await DialogLayer.ShowAsync(owner, card);
        }
        finally
        {
            item.PropertyChanged -= changed;
        }

        return card._choice;
    }

    public override void Cancel() => Choose(BrowserPackageChoice.Keep);

    /// <summary>Hộp này bật lên khi người dùng đang ở trình duyệt, có thể đang gõ dở: phím Enter hay Space lỡ rơi vào đây chỉ được làm việc vô hại.</summary>
    public override void FocusFirst() => KeepButton.Focus();

    private void Choose(BrowserPackageChoice choice)
    {
        _choice = choice;
        Close();
    }

    private void Install_Click(object? sender, RoutedEventArgs e) => Choose(BrowserPackageChoice.Install);

    private void Keep_Click(object? sender, RoutedEventArgs e) => Choose(BrowserPackageChoice.Keep);

    private void Download_Click(object? sender, RoutedEventArgs e) => Choose(BrowserPackageChoice.Download);
}
