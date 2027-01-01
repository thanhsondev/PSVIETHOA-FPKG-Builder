using System.Diagnostics;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Cửa sổ đã đóng thì tiến trình cũng phải hết. Kẹt lại (một trình điều khiển, một kết nối không chịu nhả) thì không ai thấy nó nữa, nhưng nó vẫn giữ tệp của ứng dụng và lần cập nhật sau báo
/// "còn một cửa sổ khác đang mở" mà người dùng không tìm ra cửa sổ nào.
/// </summary>
internal static class ExitGuard
{
    /// <summary>Lâu hơn mọi việc dọn dẹp sau khi đóng cửa sổ (nhiều nhất năm giây, MainViewModel.DropUnfinishedUpdate).</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>Gọi ngay trước khi cửa sổ chính đóng hẳn. Tiến trình thoát bình thường thì luồng này mất theo, không làm gì.</summary>
    public static void Arm() => Start(Patience, () =>
    {
        CrashLog.Write(new TimeoutException("The app was still running " + Patience.TotalSeconds + " seconds after its window had closed, so it was ended."));

        // Exit còn chạy phần dọn dẹp của .NET; kẹt cả ở đó thì cắt hẳn.
        Start(TimeSpan.FromSeconds(5), () =>
        {
            using var self = Process.GetCurrentProcess();
            self.Kill();
        });
        Environment.Exit(0);
    });

    private static void Start(TimeSpan delay, Action action) => new Thread(() =>
    {
        Thread.Sleep(delay);
        action();
    })
    {
        IsBackground = true,
        Name = "exit-guard",
    }.Start();
}
