using Avalonia.Controls;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Danh sách mọi việc: đang chạy (dừng được) và vừa xong (xem mục lỗi). Mở từ nút Hoạt động ở thanh vùng hoặc từ dải ở đáy.</summary>
public sealed partial class ActivityList : UserControl
{
    public ActivityList() => InitializeComponent();

    public static Control Show(Control anchor, PlacementMode placement, object? context)
    {
        var list = new ActivityList { DataContext = context };
        new Flyout { Content = list, Placement = placement }.ShowAt(anchor);
        return list;
    }
}
