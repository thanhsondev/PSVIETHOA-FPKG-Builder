using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Phiên bản cạnh logo còn nói được bao nhiêu khi cửa sổ hẹp dần.</summary>
public enum VersionDetail
{
    /// <summary>Chỉ còn logo; có bản mới thì thêm một chấm.</summary>
    Logo,

    /// <summary>Chỉ bản đang dùng; có bản mới thì thêm một chấm.</summary>
    Used,

    /// <summary>Như <see cref="Used"/>, nhưng dòng có bản mới thì ghi bản mới.</summary>
    News,

    /// <summary>Đủ ba cột.</summary>
    All,
}

/// <summary>Logo và hai dòng phiên bản (ứng dụng, helper) ở góc trái thanh trên; bấm để mở tấm Phiên bản.</summary>
public partial class VersionMark : UserControl
{
    public VersionMark() => InitializeComponent();

    /// <summary>MainWindow chọn theo chỗ trống (FitBar).</summary>
    public void Show(VersionDetail detail)
    {
        var news = (DataContext as MainViewModel)?.HasVersionNews == true;
        Rows.IsVisible = detail != VersionDetail.Logo;
        Rows.Classes.Set("short", detail != VersionDetail.All);
        Rows.Classes.Set("tell", detail == VersionDetail.News);
        Dot.IsVisible = news && detail < VersionDetail.News;
    }
}
