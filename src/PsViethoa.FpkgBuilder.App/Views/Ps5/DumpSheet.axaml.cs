using Avalonia;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tấm Dump. Trong lúc nó mở, danh sách ổ tự đọc lại: cắm hay rút ổ USB là thấy ngay. Đóng tấm không dừng lượt đang chạy.</summary>
public sealed partial class DumpSheet : SheetBody
{
    private CancellationTokenSource? _watching;

    public DumpSheet() => InitializeComponent();

    private DumpViewModel? Dump => DataContext as DumpViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _watching = new CancellationTokenSource();
        _ = Dump?.WatchDrivesAsync(_watching.Token);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _watching?.Cancel();
    }

    private void Pack_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        Dump?.PackResultCommand.Execute(null);
    }

    private void Show_Click(object? sender, RoutedEventArgs e)
    {
        if (Dump is { ResultIsOnConsole: true })
        {
            // Trang Tệp mở ra ở dưới tấm này.
            Close();
        }

        Dump?.ShowResultCommand.Execute(null);
    }
}
