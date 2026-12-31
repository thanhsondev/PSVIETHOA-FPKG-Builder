using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Các bước và nhật ký của việc đang chạy hoặc vừa xong.</summary>
public sealed partial class JobPanelView : UserControl
{
    public JobPanelView() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible && this.FindAncestorOfType<ScrollViewer>() is { } scroll)
        {
            // Bấm chạy khi trang đang cuộn xuống: các bước hiện ra từ đầu trang.
            scroll.Offset = scroll.Offset.WithY(0);
        }
    }
}
