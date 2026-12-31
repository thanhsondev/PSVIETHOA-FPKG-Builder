using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Avalonia.Media.Imaging;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>
/// Ảnh nhỏ nằm trên PS5 (ảnh save, ảnh bìa game): tải lần lượt qua MỘT kết nối FTP nền, thu nhỏ rồi giữ trên đĩa theo đường dẫn và ngày sửa. Hàng nào hiện ra mới
/// xin ảnh, nên danh sách dài vẫn cuộn mượt. Không tải được thì thôi, hàng giữ hình thay thế.
/// </summary>
public static class RemoteImages
{
    private sealed record Request(ConsoleLink Link, string Path, string CacheFile, int Width, Func<bool>? Wanted, TaskCompletionSource<Bitmap?> Result);

    private static readonly Channel<Request> Queue = Channel.CreateUnbounded<Request>(new UnboundedChannelOptions { SingleReader = true });
    private static readonly string CacheFolder = Path.Combine(SettingsService.Directory, "ps5images");
    private static int _started;

    /// <summary>Ảnh đã thu nhỏ về bề rộng <paramref name="width"/>, null khi máy không có hoặc không tải được.</summary>
    /// <param name="wanted">Hỏi ngay trước khi tải: ảnh đã trôi khỏi màn hình thì bỏ qua, nhường lượt cho ảnh đang thấy.</param>
    public static async Task<Bitmap?> GetAsync(ConsoleLink link, string path, DateTime? modifiedUtc, int width, Func<bool>? wanted = null)
    {
        if (path.Length == 0)
        {
            return null;
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{path}|{modifiedUtc?.Ticks}|{width}"))))[..32];
        var file = Path.Combine(CacheFolder, key + ".png");
        if (await Task.Run(() => ReadCache(file)) is { } cached)
        {
            return cached;
        }

        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = Task.Run(WorkAsync);
        }

        var result = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Writer.TryWrite(new Request(link, path, file, width, wanted, result));
        return await result.Task;
    }

    private static Bitmap? ReadCache(string file)
    {
        try
        {
            return File.Exists(file) ? new Bitmap(file) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task WorkAsync()
    {
        TrimCache();
        Ps5Ftp? ftp = null;
        ConsoleLink? connected = null;
        // Máy vừa không cho nối thì nghỉ hỏi nó một lúc; máy khác không bị vạ lây.
        ConsoleLink? refused = null;
        var refusedUntil = DateTime.MinValue;
        while (true)
        {
            // Hết việc một lúc thì trả lại kết nối cho PS5.
            using var idle = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Request request;
            try
            {
                request = await Queue.Reader.ReadAsync(ftp == null ? CancellationToken.None : idle.Token);
            }
            catch (OperationCanceledException)
            {
                ftp?.Dispose();
                ftp = null;
                continue;
            }

            bool wanted;
            try
            {
                wanted = request.Wanted?.Invoke() != false;
            }
            catch (Exception ex)
            {
                // Một nơi hỏi ảnh hỏng thì chỉ ảnh đó trống, các ảnh sau vẫn tải tiếp.
                DebugLog.Write("RemoteImages wanted: " + ex.Message);
                wanted = false;
            }

            if (!wanted)
            {
                request.Result.TrySetResult(null);
                continue;
            }

            Bitmap? bitmap = null;
            try
            {
                if (ftp == null || connected != request.Link)
                {
                    ftp?.Dispose();
                    ftp = null;
                    if (request.Link != refused || DateTime.UtcNow >= refusedUntil)
                    {
                        var info = request.Link.Ftp;
                        var fresh = new Ps5Ftp();
                        await fresh.ConnectAsync(info.Host, info.Port, info.User, info.Pass);
                        (ftp, connected) = (fresh, request.Link);
                    }
                }

                if (ftp != null)
                {
                    var png = await ftp.ReadAllBytesAsync(request.Path);
                    bitmap = Shrink(png, request.Width);
                    if (bitmap != null)
                    {
                        Directory.CreateDirectory(CacheFolder);
                        bitmap.Save(request.CacheFile);
                    }
                }
            }
            catch (FtpException)
            {
                // Ảnh không còn trên máy: các ảnh khác vẫn tải tiếp bằng kết nối này.
            }
            catch (Exception ex)
            {
                DebugLog.Write("RemoteImages: " + ex.Message);
                if (ftp == null)
                {
                    refused = request.Link;
                    refusedUntil = DateTime.UtcNow.AddSeconds(15);
                }

                ftp?.Dispose();
                ftp = null;
            }

            request.Result.TrySetResult(bitmap);
        }
    }

    private static Bitmap? Shrink(byte[] png, int width)
    {
        try
        {
            using var stream = new MemoryStream(png);
            return Bitmap.DecodeToWidth(stream, width);
        }
        catch (Exception)
        {
            // Tệp hỏng hoặc không phải ảnh.
            return null;
        }
    }

    /// <summary>Bỏ ảnh lâu không dùng (60 ngày).</summary>
    private static void TrimCache()
    {
        try
        {
            foreach (var file in new DirectoryInfo(CacheFolder) is { Exists: true } folder ? folder.GetFiles("*.png") : [])
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromDays(60))
                {
                    file.Delete();
                }
            }
        }
        catch (Exception)
        {
        }
    }
}
