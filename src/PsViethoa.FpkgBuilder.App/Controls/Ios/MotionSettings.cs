using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Win32;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Giảm chuyển động và giảm trong suốt: cài đặt của hệ điều hành hoặc công tắc riêng của ứng dụng. macOS hỏi NSWorkspace, Windows hỏi SystemParametersInfo và registry,
/// GNOME hỏi gsettings; nơi khác thì coi như không có cài đặt. Đọc lại khi cửa sổ được đưa lên trước, vì muốn đổi cài đặt thì người dùng phải rời ứng dụng.
/// </summary>
public static class MotionSettings
{
    private static bool _userReduceMotion;
    private static bool _userReduceTransparency;
    private static bool _systemReduceMotion;
    private static bool _systemReduceTransparency;
    private static bool _suppressed = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"));
    private static long _readAt = long.MinValue;

    static MotionSettings()
    {
        Refresh();
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            window.Activated += OnActivated;
            window.Closed += (_, _) => window.Activated -= OnActivated;
        });
    }

    /// <summary>Công tắc riêng của ứng dụng.</summary>
    public static bool UserReduceMotion
    {
        get => _userReduceMotion;
        set => Set(ref _userReduceMotion, value);
    }

    /// <summary>Công tắc riêng của ứng dụng.</summary>
    public static bool UserReduceTransparency
    {
        get => _userReduceTransparency;
        set => Set(ref _userReduceTransparency, value);
    }

    /// <summary>Đang chụp màn hình tự động: mọi thứ tới đích ngay, kể cả mờ dần.</summary>
    public static bool Suppressed
    {
        get => _suppressed;
        set => Set(ref _suppressed, value);
    }

    /// <summary>Chỉ còn mờ dần, không gì di chuyển.</summary>
    public static bool ReduceMotion => _userReduceMotion || _systemReduceMotion;

    /// <summary>Kính thành nền đặc.</summary>
    public static bool ReduceTransparency => _userReduceTransparency || _systemReduceTransparency;

    /// <summary>Được phép dời, phóng, trượt.</summary>
    public static bool Moves => !_suppressed && !ReduceMotion;

    /// <summary>Báo trên luồng giao diện khi một trong các giá trị đổi.</summary>
    public static event EventHandler? Changed;

    private static void Set(ref bool field, bool value)
    {
        if (field != value)
        {
            field = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static void OnActivated(object? sender, EventArgs e) => Refresh();

    /// <summary>Đọc lại cài đặt của hệ điều hành. Trên macOS và Windows chỉ là vài lời gọi hàm; trên Linux phải chạy gsettings nên làm ở nền.</summary>
    public static void Refresh()
    {
        if (_readAt != long.MinValue && Environment.TickCount64 - _readAt < 1000)
        {
            return;
        }

        _readAt = Environment.TickCount64;
        if (OperatingSystem.IsLinux())
        {
            _ = Task.Run(() =>
            {
                var read = Read();
                Dispatcher.UIThread.Post(() => Apply(read));
            });
        }
        else
        {
            Apply(Read());
        }
    }

    private static void Apply((bool Motion, bool Transparency) read)
    {
        if (read != (_systemReduceMotion, _systemReduceTransparency))
        {
            (_systemReduceMotion, _systemReduceTransparency) = read;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static (bool Motion, bool Transparency) Read()
    {
        try
        {
            return OperatingSystem.IsMacOS() ? ReadMac() : OperatingSystem.IsWindows() ? ReadWindows() : OperatingSystem.IsLinux() ? (ReadGnome(), false) : default;
        }
        catch (Exception ex)
        {
            DebugLog.Write("MotionSettings: " + ex.Message);
            return default;
        }
    }

    private static (bool Motion, bool Transparency) ReadMac()
    {
        // NSWorkspace nằm trong AppKit, đã được Avalonia nạp. Chưa nạp (test, dòng lệnh) thì lớp không có và coi như không giảm gì.
        var type = GetClass("NSWorkspace");
        var workspace = type == 0 ? 0 : MessagePointer(type, RegisterSelector("sharedWorkspace"));
        return workspace == 0
            ? default
            : (MessageByte(workspace, RegisterSelector("accessibilityDisplayShouldReduceMotion")) != 0, MessageByte(workspace, RegisterSelector("accessibilityDisplayShouldReduceTransparency")) != 0);
    }

    [SupportedOSPlatform("windows")]
    private static (bool Motion, bool Transparency) ReadWindows()
    {
        const uint getClientAreaAnimation = 0x1042;
        var motion = SystemParametersInfo(getClientAreaAnimation, 0, out var enabled, 0) && enabled == 0;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return (motion, key?.GetValue("EnableTransparency") is 0);
    }

    private static bool ReadGnome()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("gsettings", "get org.gnome.desktop.interface enable-animations") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            return process != null && process.WaitForExit(1500) && process.StandardOutput.ReadToEnd().Trim() == "false";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Không có gsettings: không phải GNOME.
            return false;
        }
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
    private static extern nint GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern nint RegisterSelector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nint MessagePointer(nint target, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern byte MessageByte(nint target, nint selector);
}
