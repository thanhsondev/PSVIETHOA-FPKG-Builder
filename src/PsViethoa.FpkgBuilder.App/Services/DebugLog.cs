using System.Text;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Nhật ký của chính ứng dụng (app.log cạnh settings.json): ghi khi người dùng bật "Ghi nhật ký chi tiết", hoặc ra stderr khi đặt PSVIETHOA_DEBUG=1. Tệp quá 2 MB thì
/// bắt đầu lại, bản cũ giữ một lần. Không ai được ghi địa chỉ link hay header vào đây.
/// </summary>
public static class DebugLog
{
    private const long MaxFile = 2 * 1024 * 1024;

    /// <summary>In ra stderr (phát triển).</summary>
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("PSVIETHOA_DEBUG") == "1";

    private static readonly Lock Gate = new();

    /// <summary>Ghi ra tệp; công tắc trong Cài đặt.</summary>
    public static bool ToFile { get; set; }

    public static string FilePath => Path.Combine(SettingsService.Directory, "app.log");

    public static void Write(string message)
    {
        if (!Enabled && !ToFile)
        {
            return;
        }

        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        if (Enabled)
        {
            Console.Error.WriteLine(line);
        }

        if (!ToFile)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxFile)
                {
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                }

                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Không ghi được nhật ký thì thôi, không làm hỏng việc đang chạy.
        }
    }
}
