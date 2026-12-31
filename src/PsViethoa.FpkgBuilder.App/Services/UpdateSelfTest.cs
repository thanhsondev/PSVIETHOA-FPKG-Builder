using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;
using SkiaSharp;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// --update-self-test: bản đang chạy gọi bản vừa tải để biết nó có khởi động được trên CHÍNH máy này không, trước khi thay bản cũ. Bản thân
/// việc chạy tới được đây đã chứng minh tệp chạy, chữ ký và runtime .NET dùng được; phần dưới nạp những thư viện native mà cửa sổ chính cần
/// ngay lúc mở (thiếu một cái là văng). Không khởi tạo Avalonia, không mở cửa sổ, không đọc hay ghi cài đặt.
/// </summary>
internal static class UpdateSelfTest
{
    /// <summary>In đúng một dòng là số phiên bản và trả về 0; lỗi thì ghi ra stderr và trả về 1 (giao ước ở <see cref="AppUpdater.SelfTestArgument"/>).</summary>
    public static int Run()
    {
        try
        {
            CheckCompression();
            CheckGraphics();
            CheckWindowing();
            CheckEngine();
            Console.Out.WriteLine(AppInfo.Version);
            Console.Out.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            // Lỗi thật thường nằm trong cùng (DllNotFoundException bên trong TypeInitializationException).
            Console.Error.WriteLine(ex.GetBaseException().Message);
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    /// <summary>zlib và Brotli của runtime: bản 3.4.0 cho Apple Silicon liên kết với brotli của Homebrew nên văng ở máy không có Homebrew (#40).</summary>
    private static void CheckCompression()
    {
        var data = new byte[4096];
        Random.Shared.NextBytes(data.AsSpan(0, 1024));
        RoundTrip(data, stream => new ZLibStream(stream, CompressionLevel.Fastest, leaveOpen: true), stream => new ZLibStream(stream, CompressionMode.Decompress));
        RoundTrip(data, stream => new BrotliStream(stream, CompressionLevel.Fastest, leaveOpen: true), stream => new BrotliStream(stream, CompressionMode.Decompress));
    }

    private static void RoundTrip(byte[] data, Func<Stream, Stream> compress, Func<Stream, Stream> decompress)
    {
        using var packed = new MemoryStream();
        using (var stream = compress(packed))
        {
            stream.Write(data);
        }

        packed.Position = 0;
        using var unpacked = new MemoryStream();
        using (var stream = decompress(packed))
        {
            stream.CopyTo(unpacked);
        }

        Require(unpacked.ToArray().AsSpan().SequenceEqual(data), "compression round trip");
    }

    /// <summary>Skia vẽ được và HarfBuzz (dàn chữ) nạp được.</summary>
    private static void CheckGraphics()
    {
        using var bitmap = new SKBitmap(16, 16);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Red);
            canvas.Flush();
        }

        Require(bitmap.GetPixel(8, 8) == SKColors.Red, "SkiaSharp drawing");
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf8("PSVIETHOA");
        Require(buffer.Length > 0, "HarfBuzzSharp");
    }

    /// <summary>Lớp cửa sổ native của Avalonia: libAvaloniaNative trên macOS, ANGLE trên Windows. Linux dùng thẳng X11 của máy.</summary>
    private static void CheckWindowing()
    {
        if (OperatingSystem.IsMacOS())
        {
            NativeLibrary.Load("libAvaloniaNative", typeof(AvaloniaNativePlatformOptions).Assembly, null);

            // MacCryptoGuard (gọi đầu Main) không nạp được thì ứng dụng sập ở lần đọc gói đầu tiên (#20, #27).
            Require(MacCryptoGuard.LoadedPath != null, "libcrypto guard");
        }
        else if (OperatingSystem.IsWindows())
        {
            NativeLibrary.Load("av_libglesv2", typeof(Win32PlatformOptions).Assembly, null);
        }
    }

    /// <summary>Phần cửa sổ chính dùng ngay trong hàm khởi tạo: engine tạo gói và bảng chuỗi.</summary>
    private static void CheckEngine()
    {
        Require(BuildEngine.LibraryVersion.Length > 0, "LibProsperoPkg");
        Require(Loc.T("Update.Title") != "Update.Title", "localization");
        Require(Assembly.GetExecutingAssembly().GetTypes().Length > 0, "app types");
    }

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Self-test failed: " + what);
        }
    }
}
