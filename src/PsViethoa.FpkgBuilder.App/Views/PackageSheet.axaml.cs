using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tấm chọn tệp trong gói: làm nổi hàng đang có tiêu điểm để xem trước, Enter trong ô lọc áp dụng bộ lọc ngay.</summary>
public sealed partial class PackageSheet : SheetBody
{
    public PackageSheet()
    {
        InitializeComponent();
        FileList.AddHandler(GotFocusEvent, OnFileListGotFocus, RoutingStrategies.Bubble);
        FileList.AddHandler(PointerPressedEvent, OnFileListPointerPressed, RoutingStrategies.Tunnel);
        FilterBox.AddHandler(KeyDownEvent, OnFilterKeyDown, RoutingStrategies.Tunnel);
    }

    private ExtractionViewModel? ViewModel => DataContext as ExtractionViewModel;

    private void OnFileListGotFocus(object? sender, GotFocusEventArgs e) => HighlightFrom(e.Source);

    private void OnFileListPointerPressed(object? sender, PointerPressedEventArgs e) => HighlightFrom(e.Source);

    private void HighlightFrom(object? source)
    {
        if (source is Visual visual && ViewModel != null)
        {
            var row = visual as ListBoxItem ?? visual.FindAncestorOfType<ListBoxItem>();
            if (row?.DataContext is PackageEntryItem item)
            {
                ViewModel.Highlight(item);
            }
        }
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel != null)
        {
            ViewModel.ApplyFilterNow();
            e.Handled = true;
        }
    }
}
