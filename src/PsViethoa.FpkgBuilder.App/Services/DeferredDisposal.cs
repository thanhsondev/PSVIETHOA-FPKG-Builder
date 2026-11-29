using Avalonia.Threading;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Giải phóng ảnh đang hiển thị sau vài giây thay vì ngay lập tức. Avalonia vẽ trên luồng render riêng từ lần commit trước: một
/// ImageBrush trong frame đó vẫn trỏ tới Bitmap, và Bitmap đã Dispose làm luồng render ném ObjectDisposedException — lỗi không bắt
/// được, tiến trình chết (macOS: sập khi chọn gói ở Giải nén / ngay sau khi tạo gói xong, issue #20, #27).
/// </summary>
public static class DeferredDisposal
{
    private const int DelayMs = 2000;

    private static readonly List<(IDisposable Item, long Due)> Pending = [];
    private static DispatcherTimer? _timer;

    public static void Dispose(IDisposable? item)
    {
        if (item == null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Dispose(item));
            return;
        }

        Pending.Add((item, Environment.TickCount64 + DelayMs));
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Flush());
        _timer.Start();
    }

    private static void Flush()
    {
        var now = Environment.TickCount64;
        for (var i = Pending.Count - 1; i >= 0; i--)
        {
            if (Pending[i].Due > now)
            {
                continue;
            }

            var item = Pending[i].Item;
            Pending.RemoveAt(i);
            try
            {
                item.Dispose();
            }
            catch (Exception ex)
            {
                DebugLog.Write("DeferredDisposal: " + ex.Message);
            }
        }

        if (Pending.Count == 0)
        {
            _timer?.Stop();
        }
    }
}
