using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Thanh đầu cửa sổ do ứng dụng tự vẽ. macOS giữ ba nút của hệ thống, dời xuống giữa thanh kính; Windows có ba nút của riêng ứng dụng ở mép phải; Linux giữ nguyên
/// thanh tiêu đề của hệ thống. Kéo chỗ trống để dời cửa sổ, nháy đúp để phóng to / thu lại.
/// </summary>
public partial class MainWindow
{
    private void SetupTitleBar()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 76;
            ExtendClientAreaChromeHints = OperatingSystem.IsMacOS() ? ExtendClientAreaChromeHints.PreferSystemChrome : ExtendClientAreaChromeHints.NoChrome;
        }

        Caption.IsVisible = OperatingSystem.IsWindows();
        Bar.PointerPressed += (_, e) =>
        {
            // Chỉ chỗ trống của thanh mới kéo được; nút và viên chọn tự nhận chuột.
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source || source.FindAncestorOfType<Button>(includeSelf: true) != null
                || source.FindAncestorOfType<Controls.Ios.PillBar>(includeSelf: true) != null)
            {
                return;
            }

            e.Handled = true;
            if (e.ClickCount == 2)
            {
                WindowState = WindowState is WindowState.Maximized or WindowState.FullScreen ? WindowState.Normal : WindowState.Maximized;
            }
            else
            {
                BeginMoveDrag(e);
            }
        };

        if (OperatingSystem.IsMacOS())
        {
            Brand.Margin = new Thickness(70, 0, 0, 0);
            void Place() => Dispatcher.UIThread.Post(() => MacTitleBar.PlaceButtons(this, 22, 31), DispatcherPriority.Background);
            Opened += (_, _) => Place();
            SizeChanged += (_, _) => Place();
            Activated += (_, _) => Place();
            PropertyChanged += (_, e) =>
            {
                if (e.Property == WindowStateProperty)
                {
                    // Toàn màn hình thì macOS giấu ba nút: logo về sát mép.
                    Brand.Margin = new Thickness(WindowState == WindowState.FullScreen ? 0 : 70, 0, 0, 0);
                    Place();
                }
            };
        }
    }
}

/// <summary>Dời ba nút đóng / thu nhỏ / phóng to của macOS xuống giữa thanh đầu cửa sổ, qua Objective-C runtime. Không dời được thì chúng ở chỗ mặc định.</summary>
internal static partial class MacTitleBar
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public double X, Y, Width, Height;
    }

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint value);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial void SendRect(nint target, nint selector, Rect value);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial Rect GetRect(nint target, nint selector);

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend_stret")]
    private static partial void GetRectIntel(out Rect value, nint target, nint selector);

    private static Rect Frame(nint view)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            return GetRect(view, Selector("frame"));
        }

        GetRectIntel(out var frame, view, Selector("frame"));
        return frame;
    }

    /// <param name="left">Mép trái của nút đầu tiên.</param>
    /// <param name="top">Mép trên của ba nút, tính từ mép trên cửa sổ.</param>
    public static void PlaceButtons(Window window, double left, double top)
    {
        if (!OperatingSystem.IsMacOS() || window.WindowState == WindowState.FullScreen || window.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle { NSWindow: not 0 } handle)
        {
            return;
        }

        try
        {
            var button = Selector("standardWindowButton:");
            var close = Send(handle.NSWindow, button, 0);
            var super = Selector("superview");
            if (close == 0 || Send(close, super) is not (not 0 and var bar) || Send(bar, super) is not (not 0 and var container))
            {
                return;
            }

            // Khung chứa ba nút bám mép trên cửa sổ và chỉ cao bằng thanh tiêu đề: kéo cao ra để nút nằm thấp hơn mà vẫn bấm được.
            var windowHeight = Frame(handle.NSWindow).Height;
            var height = Frame(close).Height;
            var barHeight = top * 2 + height;
            SendRect(container, Selector("setFrame:"), Frame(container) with { Y = windowHeight - barHeight, Height = barHeight });
            for (var i = 0; i < 3; i++)
            {
                var view = Send(handle.NSWindow, button, i);
                if (view != 0)
                {
                    SendRect(view, Selector("setFrame:"), Frame(view) with { X = left + i * 20, Y = (barHeight - height) / 2 });
                }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("TitleBar: " + ex.Message);
        }
    }
}
