using Avalonia.Threading;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// DispatcherTimer có sẵn hàm gọi thì Avalonia cho chạy NGAY từ lúc tạo. Các trang tạo đồng hồ khi mở ứng dụng mà chỉ cần tới khi có việc, nên phải lấy qua đây: tạo xong còn đứng yên,
/// ai cần mới Start.
/// </summary>
public static class Timers
{
    public static DispatcherTimer Idle(int milliseconds, Action tick)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => tick();
        return timer;
    }
}
