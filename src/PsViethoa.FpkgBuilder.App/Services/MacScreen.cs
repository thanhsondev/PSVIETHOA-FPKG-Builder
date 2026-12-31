using System.Runtime.InteropServices;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// macOS: Avalonia gắn nhịp vẽ vào các màn hình đang bật ngay lúc khởi tạo, và văng ("not able to start the RenderTimer", mã -6661) khi không có màn hình nào:
/// app được mở từ xa hoặc tự mở lại sau khi cập nhật trong lúc màn hình đang tắt. Lúc đó cũng không ai nhìn thấy app, nên đợi màn hình sáng rồi mới khởi tạo.
/// </summary>
internal static class MacScreen
{
    private const string CoreVideo = "/System/Library/Frameworks/CoreVideo.framework/CoreVideo";

    public static void WaitUntilOn()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            while (!IsOn())
            {
                Thread.Sleep(500);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Một macOS sau này bỏ hàm này: để Avalonia tự lo.
        }
    }

    /// <summary>Đúng lệnh mà Avalonia sẽ gọi: tạo được nhịp vẽ thì khởi tạo được.</summary>
    private static bool IsOn()
    {
        if (CVDisplayLinkCreateWithActiveCGDisplays(out var link) != 0 || link == IntPtr.Zero)
        {
            return false;
        }

        CVDisplayLinkRelease(link);
        return true;
    }

    [DllImport(CoreVideo)]
    private static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr link);

    [DllImport(CoreVideo)]
    private static extern void CVDisplayLinkRelease(IntPtr link);
}
