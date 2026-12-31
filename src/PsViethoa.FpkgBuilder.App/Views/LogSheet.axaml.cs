using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tấm nhật ký: lượt gần nhất mở sẵn, các lượt cũ hơn ở danh sách bên trái.</summary>
public sealed partial class LogSheet : SheetBody
{
    public LogSheet()
    {
        InitializeComponent();
        Runs.SelectionChanged += async (_, _) =>
        {
            if (Runs.SelectedItem is SavedLog log)
            {
                var entries = await Task.Run(() =>
                {
                    try
                    {
                        return LogHistory.Read(log);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return (IReadOnlyList<LogEntry>)[new LogEntry(LogLevel.Error, ex.Message)];
                    }
                });
                // Bấm nhanh qua nhiều lần chạy: tệp đọc xong muộn không được đè lên lần đang chọn.
                if (ReferenceEquals(Runs.SelectedItem, log))
                {
                    Reader.Entries = entries;
                }
            }
        };
        AttachedToVisualTree += (_, _) => Runs.SelectedIndex = 0;
    }
}
