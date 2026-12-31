using Avalonia.Media;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using PsViethoa.FpkgBuilder.Core.Browser;

namespace PsViethoa.FpkgBuilder.App;

internal static class Program
{
    // Điểm vào: không chạm vào bất kỳ API Avalonia nào trước khi AppMain chạy,
    // vì mọi thứ chưa được khởi tạo và có thể làm hỏng ứng dụng.
    [STAThread]
    public static int Main(string[] args)
    {
        // macOS: chặn libcrypto hệ thống trước khi engine dò OpenSSL — nếu không app sập khi đọc / kiểm tra gói (#20, #27).
        Core.Services.MacCryptoGuard.Install();

        // Tự cập nhật: bản cũ gọi bản mới với hai đối số này. Phải xử lý trước Avalonia vì không được mở cửa sổ nào.
        switch (args)
        {
            case [Core.Services.AppUpdater.SelfTestArgument]:
                return Services.UpdateSelfTest.Run();
            case [Core.Services.AppUpdater.ApplyArgument, var plan]:
                return Core.Services.AppUpdater.Apply(plan);
        }

        try
        {
            BrowserBridge.Initialize(Services.SettingsService.Directory, AppInfo.Version);
            using var bridge = BrowserBridge.Current;
            using var activation = new BrowserActivation(bridge, args);
            if (activation.Forwarded)
            {
                return 0;
            }
            Services.MacScreen.WaitUntilOn();
            Controls.Ios.SystemFont.Start();
            // Không giữ địa chỉ đã ký trong danh sách đối số của Avalonia.
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(
                args.Any(a => a.StartsWith("psviethoa:", StringComparison.OrdinalIgnoreCase)) ? [] : args);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .AfterSetup(builder =>
            {
                if (OperatingSystem.IsMacOS() && builder.Instance?.TryGetFeature<IActivatableLifetime>() is { } lifetime)
                {
                    lifetime.Activated += (_, e) =>
                    {
                        if (e is ProtocolActivatedEventArgs protocol)
                        {
                            BrowserBridge.Current.HandleAddress(protocol.Uri.OriginalString);
                        }
                    };
                }
            })
            .WithInterFont()
            .With(new FontManagerOptions { FontFallbacks = ArabicFonts() })
            .LogToTrace();

    /// <summary>
    /// Phông cho chữ Ả Rập, theo thứ tự ưa dùng của từng hệ. Để hệ tự tìm thì trên macOS chữ đậm rơi vào phông "LastResort": mỗi chữ thành một ô sọc.
    /// Bốn mã U+200C-200F là dấu nối và dấu hướng đọc, không nhìn thấy; phông San Francisco không có chúng nên cũng phải lấy từ đây.
    /// </summary>
    private static FontFallback[] ArabicFonts()
    {
        string[] names = OperatingSystem.IsMacOS() ? [".SF Arabic", "Geeza Pro"] : OperatingSystem.IsWindows() ? ["Segoe UI", "Tahoma"] : ["Noto Sans Arabic", "Noto Kufi Arabic", "Noto Naskh Arabic", "DejaVu Sans"];
        var letters = UnicodeRange.Parse("U+0600-06FF, U+0750-077F, U+08A0-08FF, U+FB50-FDFF, U+FE70-FEFC, U+200C-200F");
        return names.Select(name => new FontFallback { FontFamily = new FontFamily(name), UnicodeRange = letters }).ToArray();
    }
}

/// <summary>Ghi lỗi nghiêm trọng ra tệp trong thư mục dữ liệu ứng dụng.</summary>
internal static class CrashLog
{
    /// <summary>Cạnh settings.json, kể cả khi PSVIETHOA_FPKG_SETTINGS trỏ sang thư mục khác: lần chạy thử không ghi vào nhật ký thật của người dùng.</summary>
    public static string Path => System.IO.Path.Combine(Services.SettingsService.Directory, "error.log");

    public static void Write(Exception exception)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            System.IO.File.AppendAllText(
                Path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // Ghi nhật ký lỗi không được phép gây thêm lỗi.
        }
    }
}
