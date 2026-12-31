using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Nhật ký của một việc không có trang nhật ký riêng (chép tệp, cài gói): mở từ thanh thu nhỏ hoặc danh sách việc.</summary>
public sealed class ActivityLogSheet : SheetBody
{
    public ActivityLogSheet(ActivityJob job)
    {
        Title = job.Title;
        Width = 820;
        Height = 620;
        IsFixed = true;
        Content = new LogBox { Entries = job.Log, Title = Loc.T("Common.Log") };
    }
}
