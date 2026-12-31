using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Vì sao ELF loader của PS5 không nhận payload.</summary>
public enum LoaderProblem
{
    /// <summary>Không có gì nghe ở cổng này: chưa jailbreak, hoặc loader chỉ nhận payload từ chính PS5.</summary>
    Closed,

    /// <summary>Nhận kết nối nhưng không đọc gì: loader đang đứng, payload nào cũng không vào được tới khi chạy lại nó.</summary>
    Stuck,

    /// <summary>Kết nối đứt giữa chừng.</summary>
    Broken,
}

public sealed class LoaderException(LoaderProblem problem, string message, Exception? inner = null) : IOException(message, inner)
{
    public LoaderProblem Problem { get; } = problem;
}

/// <summary>
/// Gửi một payload tới loader của PS5: mở kết nối, ghi trọn tệp, đóng chiều gửi; loader chạy tệp khi đã nhận đủ. Không bao giờ mở cổng 9021 mà không gửi gì:
/// loader phục vụ mỗi lúc một kết nối và có bản đứng hẳn vì một kết nối trống.
/// </summary>
public static class ElfLoader
{
    /// <summary>Payload lớn nhất chấp nhận gửi.</summary>
    public const int MaxBytes = 128 << 20;

    /// <summary>
    /// Phần đuôi giữ lại khi có việc phải làm trước lúc payload chạy: bảng section nằm ở cuối tệp, thiếu nó thì loader chưa chạy được gì.
    /// </summary>
    private const int Tail = 4 << 10;

    /// <summary>
    /// Bộ đệm gửi nhỏ: loader đứng thì chỉ nhận thêm được đúng chừng này cộng bộ đệm nhận của PS5 (64 KB), nên biết ngay là nó không đọc. Lớn hơn cũng không nhanh
    /// hơn, vì PS5 chỉ mở cửa sổ nhận 64 KB.
    /// </summary>
    private const int SendBuffer = 64 << 10;

    /// <summary>Loader không nhận thêm byte nào trong chừng này thì coi là đứng.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Loader đóng cổng vài giây sau mỗi lượt nạp, và khi vừa được thay: bị từ chối thì thử lại chừng này rồi mới kết luận là nó không nghe.</summary>
    private static readonly TimeSpan Reopening = TimeSpan.FromSeconds(8);

    public static bool IsElf(ReadOnlySpan<byte> payload) => payload.Length > 64 && payload[..4].SequenceEqual("\u007fELF"u8);

    /// <param name="beforeLast">
    /// Chạy khi loader đã đọc gần hết tệp nhưng chưa thể chạy nó, vd dừng helper cũ. Ném lỗi thì huỷ lượt gửi và PS5 không chạy gì. Xong việc này thì lượt gửi không
    /// dừng theo <paramref name="ct"/> nữa.
    /// </param>
    public static async Task SendAsync(string host, int port, ReadOnlyMemory<byte> payload, IProgress<double>? progress = null, CancellationToken ct = default, Func<Task>? beforeLast = null, TimeSpan? patience = null)
    {
        if (port == HelperPayload.LoaderPort && !IsElf(payload.Span))
        {
            throw new InvalidDataException(Loc.T("Ps5.Error.NotElf"));
        }

        if (payload.Length is 0 or > MaxBytes)
        {
            throw new InvalidDataException(Loc.T("Ps5.Error.PayloadSize"));
        }

        using var socket = await ConnectAsync(host, port, patience < Reopening ? patience.Value : Reopening, ct).ConfigureAwait(false);
        try
        {
            var first = beforeLast == null || payload.Length <= Tail ? payload.Length : payload.Length - Tail;
            await PushAsync(0, first, ct).ConfigureAwait(false);
            if (beforeLast != null)
            {
                await beforeLast().ConfigureAwait(false);
                await PushAsync(first, payload.Length, CancellationToken.None).ConfigureAwait(false);
            }

            socket.Shutdown(SocketShutdown.Send);
            // Cho loader kịp đọc hết trước khi đóng hẳn.
            await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Gửi dở thì huỷ hẳn (RST): đóng bình thường sẽ khiến loader chạy nửa tệp.
            try
            {
                socket.LingerState = new LingerOption(true, 0);
            }
            catch (Exception reset) when (reset is SocketException or ObjectDisposedException)
            {
                // Kết nối đã đóng, giữ lại lỗi gửi ban đầu.
            }

            throw;
        }

        async Task PushAsync(int from, int to, CancellationToken stop)
        {
            for (var sent = from; sent < to;)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(stop);
                stall.CancelAfter(patience ?? Patience);
                int count;
                try
                {
                    count = await socket.SendAsync(payload.Slice(sent, Math.Min(SendBuffer, to - sent)), SocketFlags.None, stall.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!stop.IsCancellationRequested)
                {
                    throw new LoaderException(LoaderProblem.Stuck, Loc.F("Ps5.Error.LoaderStalled", port), ex);
                }
                catch (SocketException ex)
                {
                    throw new LoaderException(LoaderProblem.Broken, Loc.F("Ps5.Error.LoaderBroken", port), ex);
                }

                sent += count;
                progress?.Report(sent * 100.0 / payload.Length);
            }
        }
    }

    private static async Task<Socket> ConnectAsync(string host, int port, TimeSpan wait, CancellationToken ct)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendBufferSize = SendBuffer };
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await socket.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
                return socket;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                ct.ThrowIfCancellationRequested();
                if (ex is not (SocketException or OperationCanceledException))
                {
                    throw;
                }
                if (DateTime.UtcNow >= until || ex is OperationCanceledException)
                {
                    throw new LoaderException(LoaderProblem.Closed, Loc.F("Ps5.Error.NoLoader", host, port), ex);
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }
}
