using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Dấu nhận dạng giữ từ lúc thêm gói vào hàng đợi cho tới lần đọc cuối cùng.</summary>
internal sealed record PkgLinkIdentity(long Size, string? ETag, DateTime? ModifiedUtc)
{
    internal CaughtLink? BrowserLink { get; init; }
}

/// <summary>Mỗi lần dò hoặc cài có kết nối, cookie và URL đã giải quyết riêng. Không chuyển URL nguồn cho PS5.</summary>
internal sealed class PkgLinkHttp : IDisposable
{
    internal TimeSpan Stall { get; init; } = TimeSpan.FromSeconds(20);
    internal bool AnyFile { get; init; }
    internal int MaxFailures { get; init; } = 3;

    /// <summary>Máy chủ chặn vì quá nhiều yêu cầu thì đợi nó (vài phút) thay vì báo lỗi. Cài gói thì luôn đợi.</summary>
    internal bool WaitsForHost { get; init; }
    private readonly Uri _origin;
    private readonly CaughtLink? _browserLink;
    private readonly ConcurrentDictionary<string, CookieContainer>? _cookiesByOrigin;
    private readonly AuthenticationHeaderValue? _basic;
    private readonly HttpClient _client;
    private readonly bool _installing;
    private readonly SemaphoreSlim _resolving = new(1, 1);
    private Uri? _resolved;
    private readonly Lock _gate = new();
    private int _limit = PlainConnections, _most = MostConnections, _active;
    private long _lastData = long.MinValue / 2;
    private bool _wasRefused;
    private volatile bool _retrying;

    /// <summary>Nhiều kết nối nhất tới một máy chủ. Bắt đầu từ <see cref="PlainConnections"/>, máy chủ nhận bao nhiêu thì cho thêm bấy nhiêu; mở bao nhiêu là vừa thì <see cref="PkgLinkCache"/> quyết định.</summary>
    internal const int MostConnections = 32;

    private const int PlainConnections = 8;

    private readonly int? _connections;

    /// <summary>Số luồng người dùng đặt (<see cref="LinkDownloads.Connections"/>), đổi được giữa chừng; 0 = tự chọn theo máy chủ.</summary>
    internal int Connections => Math.Clamp(_connections ?? LinkDownloads.Connections, 0, LinkDownloads.Most);

    /// <summary>Số kết nối được mở lúc này. Người dùng đặt số luồng thì thêm đúng một kết nối nữa, cho lúc yêu cầu cũ sắp hết và yêu cầu kế tiếp đang khởi động.</summary>
    private int Allowed => Connections is > 0 and var wanted ? Math.Min(_wasRefused ? _limit : _most, wanted + 1) : _limit;

    /// <summary>Người dùng đặt số luồng thì mỗi yêu cầu dài hơn nhiều, nên hạn mức cũng chặt hơn: kho tệp thấy ít yêu cầu nhất có thể.</summary>
    private double BurstNow => Connections > 0 ? Burst / 2 : Burst;

    private double PerSecondNow => Connections > 0 ? 0.5 : PerSecond;

    /// <summary>Số kết nối đoạn gấp được mở quá mức thường.</summary>
    private const int Spare = 4;

    /// <summary>
    /// Hạn mức số yêu cầu. Kho tệp đếm yêu cầu chứ không đếm byte: xin từng đoạn ngắn làm máy chủ chặn cả địa chỉ mạng của người dùng (Cloudflare lỗi 1015, gặp thật ngày
    /// 2026-12-31). Muốn nhanh thì mỗi yêu cầu phải dài, không phải nhiều yêu cầu.
    /// </summary>
    private const double Burst = 24, PerSecond = 1.2, KeptForUrgent = 4;

    /// <summary>Máy chủ nào đã từng chặn thì các gói sau của nó đi chậm ngay từ đầu, tới khi đóng ứng dụng. Phần trăm của hạn mức thường.</summary>
    private static readonly ConcurrentDictionary<string, double> Paces = new(StringComparer.OrdinalIgnoreCase);
    private double _pace = 1;
    private double _tokens = Burst;
    private long _tokensAt = Environment.TickCount64;

    /// <summary>Máy chủ đang chặn: trước lúc này không gửi yêu cầu mới nào. Kết nối đang chạy vẫn chạy tiếp.</summary>
    private long _heldUntil;
    private int _holds;

    // Cho nhật ký.
    private int _requests, _refusals, _peak;
    private long _received;

    /// <param name="isLimit">Máy chủ nói thẳng là quá nhiều yêu cầu (429), không phải trục trặc nhất thời (503).</param>
    private sealed class Busy(TimeSpan delay, bool isLimit) : IOException
    {
        internal TimeSpan Delay { get; } = delay;

        internal bool IsLimit { get; } = isLimit;
    }

    internal PkgLinkHttp(string link, InstallPackage? package = null, HttpMessageHandler? handler = null, CaughtLink? browserLink = null, int? connections = null)
    {
        _connections = connections;
        _browserLink = browserLink ?? package?.Identity?.BrowserLink;
        if (_browserLink != null)
        {
            link = _browserLink.Url;
            _cookiesByOrigin = new();
        }
        if (!PkgProbe.IsLink(link))
        {
            throw new InvalidDataException(Loc.T("Install.LinkInvalid"));
        }

        _origin = new Uri(link.Trim());
        if (_origin.UserInfo.Length > 0)
        {
            var credentials = Uri.UnescapeDataString(_origin.UserInfo);
            if (!credentials.Contains(':') || credentials.Any(char.IsControl))
            {
                throw new InvalidDataException(Loc.T("Install.LinkInvalid"));
            }
            _basic = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
            _origin = new UriBuilder(_origin) { UserName = "", Password = "" }.Uri;
        }
        _installing = package != null;
        _pace = Paces.GetValueOrDefault(_origin.Authority, 1);
        _tokens = BurstNow * _pace;
        Identity = package?.Identity;
        if (package != null && Identity == null)
        {
            Identity = new(package.Size, null, null);
        }
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            // Dư vài chỗ cho hai đầu gói và lượt PS5 đang chờ, không phải xếp hàng sau các đoạn đọc đón.
            MaxConnectionsPerServer = MostConnections + Spare + 2,
            MaxResponseDrainSize = 0,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            UseCookies = _browserLink == null,
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("PackageDownloader/1.0");
    }

    internal PkgLinkIdentity? Identity { get; private set; }
    internal string FileName { get; private set; } = "";
    internal string Host => _origin.Authority;
    internal int Parallelism => Allowed;

    /// <summary>Số kết nối đoạn gấp được mở quá mức; 0 khi máy chủ từng từ chối.</summary>
    internal int Extra => _wasRefused ? 0 : Connections > 0 ? 1 : _limit < PlainConnections ? 0 : Spare;
    internal bool Retrying => _retrying;

    internal static void ForgetPaces() => Paces.Clear();

    internal string Report => $"{Interlocked.Read(ref _received) / 1000000} MB, {_requests} requests, {_refusals} refused, up to {_peak} connections";

    /// <summary>Máy chủ của liên kết đang chặn, còn chừng này nữa mới hỏi lại; 0 khi không.</summary>
    internal TimeSpan HeldFor => TimeSpan.FromMilliseconds(Math.Max(0, Volatile.Read(ref _heldUntil) - Environment.TickCount64));

    internal sealed record OpenedNonRange(Stream Body, long Size, DateTime? ModifiedUtc, string FileName, byte[] InitialBytes, HttpResponseMessage Response) : IDisposable
    {
        public void Dispose()
        {
            Body.Dispose();
            Response.Dispose();
        }
    }

    /// <summary>Một yêu cầu đang xếp hàng. <see cref="Need"/>: PS5 còn lấy bao nhiêu byte nữa mới cần tới nó, tính lại mỗi khi có chỗ.</summary>
    private sealed class Waiter(Func<long>? need)
    {
        internal readonly TaskCompletionSource Go = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal long Need => need?.Invoke() ?? 0;
    }

    /// <summary>Gần hơn chừng này thì là đoạn gấp: được mở quá mức vài kết nối và dùng phần hạn mức để dành.</summary>
    internal const long Near = 96L << 20;

    private readonly List<Waiter> _waiters = [];

    /// <summary>Xếp hàng xin một kết nối. Đoạn PS5 cần sớm nhất đi trước, bất kể xếp hàng lúc nào: các lần thử lại và các đoạn còn lại sau khi bị máy chủ chặn cũng vậy.</summary>
    private async ValueTask EnterAsync(Func<long>? need, CancellationToken ct)
    {
        var waiter = new Waiter(need);
        lock (_gate)
        {
            _waiters.Add(waiter);
            Grant();
        }

        try
        {
            while (!waiter.Go.Task.IsCompleted)
            {
                // Hạn mức tự đầy lên và lệnh chặn tự hết theo thời gian, không có ai đánh thức.
                await Task.WhenAny(waiter.Go.Task, Task.Delay(200, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    Grant();
                }
            }
        }
        catch
        {
            lock (_gate)
            {
                if (!_waiters.Remove(waiter))
                {
                    // Vừa được cấp đúng lúc bị huỷ.
                    _active--;
                    Grant();
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Giữ ngay một kết nối và một lượt trong hạn mức cho một yêu cầu sắp gửi; false khi chưa được. Đoạn đọc đón chỉ được tạo ra lúc này, để độ dài của nó theo đúng tình hình
    /// lúc gửi chứ không phải lúc xếp hàng.
    /// </summary>
    internal bool TryReserve(long need)
    {
        lock (_gate)
        {
            var near = need < Near;
            if (_waiters.Count > 0 || _active >= (near ? Allowed + Extra : Allowed) || !Spend(near ? 1 : KeptForUrgent))
            {
                return false;
            }

            _active++;
            return true;
        }
    }

    /// <summary>Trả lại chỗ đã giữ mà không dùng.</summary>
    internal void Unreserve()
    {
        lock (_gate)
        {
            _active--;
            _tokens++;
            Grant();
        }
    }

    /// <summary>Hạn mức còn lại đang ít: mỗi yêu cầu nên dài thêm.</summary>
    internal bool IsShort
    {
        get
        {
            lock (_gate)
            {
                return _tokens < BurstNow / 3 || _pace < 1;
            }
        }
    }

    // Chạy trong _gate.
    private void Grant()
    {
        while (_waiters.Count > 0)
        {
            Waiter? next = null;
            var least = long.MaxValue;
            foreach (var waiter in _waiters)
            {
                if (waiter.Need is var need && (next == null || need < least))
                {
                    (next, least) = (waiter, need);
                }
            }

            var near = least < Near;
            if (_active >= (near ? Allowed + Extra : Allowed) || !Spend(near ? 1 : KeptForUrgent))
            {
                return;
            }

            _active++;
            _waiters.Remove(next!);
            next!.Go.TrySetResult();
        }
    }

    private bool Spend(double least)
    {
        var now = Environment.TickCount64;
        if (now < _heldUntil)
        {
            return false;
        }

        _tokens = Math.Min(Math.Max(KeptForUrgent + 1, BurstNow * _pace), _tokens + (now - _tokensAt) / 1000.0 * PerSecondNow * _pace);
        _tokensAt = now;
        if (_tokens < least)
        {
            return false;
        }

        _tokens--;
        return true;
    }

    /// <param name="success">null: kết nối đứt sau khi đã nhận được dữ liệu. Máy chủ không từ chối gì nên số kết nối giữ nguyên.</param>
    private void Leave(bool? success)
    {
        lock (_gate)
        {
            _active--;
            _retrying = success == false;
            if (success == false)
            {
                _limit = Math.Max(1, _limit / 2);
                _wasRefused = true;
            }

            Grant();
        }
    }

    private static void InterlockedMax(ref int place, int value)
    {
        for (var old = Volatile.Read(ref place); value > old && Interlocked.CompareExchange(ref place, value, old) != old; old = Volatile.Read(ref place))
        {
        }
    }

    private const string RefusedMark = "psvh.refused";

    /// <summary>Máy chủ từ chối yêu cầu này. Khi các kết nối khác vẫn tải được thì chỉ là nó không cho mở nhiều đến thế, không phải liên kết đã hỏng.</summary>
    private static InvalidDataException Refused(InvalidDataException error)
    {
        error.Data[RefusedMark] = true;
        return error;
    }

    /// <summary>Máy chủ vừa từ chối một kết nối thừa: từ giờ không mở nhiều như thế nữa. false khi không còn kết nối nào khác đang tải, tức là từ chối thật.</summary>
    private bool IsCrowded()
    {
        lock (_gate)
        {
            if (_active < 2 || Environment.TickCount64 - Volatile.Read(ref _lastData) > 15000)
            {
                return false;
            }

            _refusals++;
            _most = Math.Max(1, Math.Min(_most, _active - 1));
            _limit = Math.Min(_limit, _most);
            _wasRefused = true;
            // Các kết nối đang chạy cứ chạy; đừng gõ cửa liên tục trong lúc máy chủ đang không vui.
            _heldUntil = Math.Max(_heldUntil, Environment.TickCount64 + 4000);
            return true;
        }
    }

    /// <summary>Máy chủ vừa nhận một yêu cầu: cho mở thêm một kết nối nữa, tới mức nó từng chịu được.</summary>
    private void Accept()
    {
        lock (_gate)
        {
            _holds = 0;
            if (_limit < _most)
            {
                _limit++;
                Grant();
            }
        }
    }

    /// <summary>
    /// Không còn kết nối nào chạy mà máy chủ vẫn từ chối: ngừng hỏi hẳn cho tới giờ nó hẹn (hoặc lâu dần). Trục trặc thoáng qua thì hết ngay ở lần sau; nó chặn địa chỉ mạng này
    /// vì quá nhiều yêu cầu thì từ đó đi chậm lại.
    /// </summary>
    private void Hold(Busy busy)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (now < _heldUntil)
            {
                return;
            }

            _refusals++;
            _heldUntil = now + (long)(Math.Clamp(Math.Max(busy.Delay.TotalSeconds, 1 << Math.Min(8, 2 * _holds)), 1, 900) * 1000);
            _wasRefused = true;
            _limit = Math.Max(1, _limit / 2);
            if (++_holds > 2 || busy.IsLimit)
            {
                (_limit, _most, _tokens, _pace) = (1, Math.Max(2, _most / 2), 1, Math.Max(0.1, _pace / 2));
                Paces[Host] = _pace;
            }
        }
    }

    internal Task ReadAsync(long start, Memory<byte> buffer, CancellationToken ct) =>
        ReadAsync(start, [buffer.Length], (_, _) => ValueTask.FromResult(buffer), null, null, ct);

    /// <summary>
    /// Đọc một đoạn liền mạch bằng một yêu cầu, đổ lần lượt vào các bộ đệm. Đứt giữa chừng thì nối lại đúng byte còn thiếu.
    /// </summary>
    /// <param name="lengths">Cỡ từng bộ đệm.</param>
    /// <param name="rent">Bộ đệm thứ mấy. Chỉ hỏi khi dữ liệu của nó sắp về, và có thể phải đợi có chỗ: lúc đó kết nối chỉ đứng yên.</param>
    /// <param name="reserved">Đã giữ chỗ bằng <see cref="TryReserve"/>.</param>
    /// <param name="sent">Sắp gửi một yêu cầu (kể cả lần nối lại); nhận về cách bỏ nó giữa chừng để nối lại ngay từ đúng byte đang dở.</param>
    /// <param name="need">PS5 còn lấy bao nhiêu byte nữa mới cần tới đoạn này; null = cần ngay.</param>
    /// <param name="filled">Một bộ đệm vừa đầy; trả về false để dừng tại đó (phần sau đã có kết nối khác lo).</param>
    /// <param name="received">Vừa nhận thêm chừng này byte; trả về false để bỏ kết nối này và nối lại từ đúng chỗ đó.</param>
    internal async Task ReadAsync(long start, IReadOnlyList<int> lengths, Func<int, CancellationToken, ValueTask<Memory<byte>>> rent, Func<int, ValueTask<bool>>? filled, Func<long>? need, CancellationToken ct,
        Func<int, bool>? received = null, bool reserved = false, Action<Action>? sent = null)
    {
        var total = lengths.Sum(length => (long)length);
        var part = Memory<byte>.Empty;
        long done = 0;
        int index = 0, at = 0, failures = 0;
        while (done < total)
        {
            if (reserved)
            {
                reserved = false;
            }
            else
            {
                await EnterAsync(need, ct).ConfigureAwait(false);
            }

            bool? success = false;
            var before = done;
            var delay = TimeSpan.Zero;
            var dropped = false;
            try
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Interlocked.Increment(ref _requests);
                InterlockedMax(ref _peak, Volatile.Read(ref _active));
                sent?.Invoke(() =>
                {
                    dropped = true;
                    try
                    {
                        // Người gọi đang giữ khoá của mình: không chạy tiếp phần sau ngay trên luồng của họ.
                        _ = stall.CancelAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Yêu cầu này vừa xong.
                    }
                });
                using var reply = await OpenAsync(start + done, start + total - 1, Patience(failures), stall).ConfigureAwait(false);
                var end = done + Validate(reply, start + done, total - done);
                Accept();
                var body = await reply.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                while (done < end)
                {
                    if (part.IsEmpty)
                    {
                        stall.CancelAfter(Timeout.InfiniteTimeSpan);
                        part = await rent(index, stall.Token).ConfigureAwait(false);
                    }

                    stall.CancelAfter(Stall);
                    var room = part[at..];
                    var count = await body.ReadAsync(room.Length > end - done ? room[..(int)(end - done)] : room, stall.Token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new EndOfStreamException();
                    }

                    done += count;
                    at += count;
                    Interlocked.Add(ref _received, count);
                    Volatile.Write(ref _lastData, Environment.TickCount64);
                    if (at == part.Length)
                    {
                        stall.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (index == 0 && start == 0 && (AnyFile ? LooksLikeHtmlDocument(part.Span) : LooksLikePage(part.Span)))
                        {
                            throw new InvalidDataException(Loc.T("Install.LinkPage"));
                        }

                        at = 0;
                        part = Memory<byte>.Empty;
                        if (filled != null && !await filled(index++).ConfigureAwait(false))
                        {
                            success = true;
                            return;
                        }
                    }

                    if (received?.Invoke(count) == false)
                    {
                        throw new EndOfStreamException();
                    }
                }
                success = true;
                failures = 0;
            }
            catch (Exception ex) when ((ex is Busy || ex is InvalidDataException && ex.Data.Contains(RefusedMark)) && IsCrowded())
            {
                // IsCrowded đã hạ mức xuống đúng số kết nối máy chủ đang chịu; đoạn này đợi tới lượt.
                success = null;
            }
            catch (Busy busy) when (_installing || WaitsForHost && _holds < 4)
            {
                success = null;
                Hold(busy);
            }
            catch (Exception ex) when (dropped && !ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Chính bên này bỏ nó, không phải máy chủ từ chối.
                success = null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                // Có máy chủ cắt mọi kết nối sau một lượng dữ liệu: đó không phải là hỏng liên tiếp.
                success = done > before ? null : false;
                failures = done - before >= 1 << 20 ? 1 : failures + 1;
                if (!_installing && failures >= MaxFailures)
                {
                    throw new IOException(Loc.T(ex is Busy ? "Install.LinkBusy" : "Install.LinkNetwork"));
                }

                // Không trả lỗi cho PS5 khi mất mạng. Giữ nguyên phần đã đọc, nối lại đúng byte còn thiếu.
                delay = TimeSpan.FromMilliseconds(250 << Math.Min(6, failures - 1));
                if (ex is Busy busy && busy.Delay > delay)
                {
                    delay = TimeSpan.FromSeconds(Math.Min(3, busy.Delay.TotalSeconds));
                }
            }
            finally
            {
                Leave(success);
            }

            if (success != true)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Đọc tối đa <paramref name="buffer"/> byte cho tệp bất kỳ (kể cả tệp nhỏ hơn kích thước bộ đệm hoặc máy chủ chỉ trả 200 OK).
    /// Khi máy chủ không hỗ trợ Range và trả về 200 OK có Content-Length (không phải HTML), trả về <see cref="OpenedNonRange"/> để đẩy thẳng luồng.
    /// </summary>
    internal async Task<(int BytesRead, OpenedNonRange? NonRange)> ReadAnyFileChunkAsync(long start, Memory<byte> buffer, CancellationToken ct)
    {
        if (Identity is { } known && start >= known.Size)
        {
            return (0, null);
        }

        var targetLen = Identity is { } id0 ? (int)Math.Min(buffer.Length, id0.Size - start) : buffer.Length;
        var done = 0;
        var failures = 0;

        while (done < targetLen)
        {
            ct.ThrowIfCancellationRequested();
            await EnterAsync(null, ct).ConfigureAwait(false);
            var success = false;
            var delay = TimeSpan.Zero;
            try
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var reply = await OpenAsync(start + done, start + targetLen - 1, Patience(failures), stall).ConfigureAwait(false);
                if (reply.StatusCode == HttpStatusCode.OK && start == 0 && done == 0)
                {
                    var opened = await ValidateNonRangeAsync(reply, stall).ConfigureAwait(false);
                    success = true;
                    return (0, opened);
                }

                using (reply)
                {
                    var length = Validate(reply, start + done, targetLen - done);
                    if (Identity is { } idNow)
                    {
                        targetLen = (int)Math.Min(targetLen, idNow.Size - start);
                    }

                    var body = await reply.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                    var end = (int)Math.Min(done + length, targetLen);
                    while (done < end)
                    {
                        stall.CancelAfter(Stall);
                        var count = await body.ReadAsync(buffer[done..end], stall.Token).ConfigureAwait(false);
                        if (count == 0)
                        {
                            throw new EndOfStreamException();
                        }

                        done += count;
                    }

                    success = true;
                    failures = 0;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                failures++;
                if (!_installing && failures >= MaxFailures)
                {
                    throw new IOException(Loc.T(ex is Busy ? "Install.LinkBusy" : "Install.LinkNetwork"), ex);
                }

                delay = TimeSpan.FromMilliseconds(250 << Math.Min(6, failures - 1));
                if (ex is Busy busy && busy.Delay > delay)
                {
                    delay = TimeSpan.FromSeconds(Math.Min(30, busy.Delay.TotalSeconds));
                }
            }
            finally
            {
                Leave(success);
            }

            if (!success)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        if (start == 0 && LooksLikeHtmlDocument(buffer.Span[..done]))
        {
            throw new InvalidDataException(Loc.T("Install.LinkPage"));
        }

        return (done, null);
    }

    /// <summary>
    /// Đợi trả lời bao lâu. Lúc dò liên kết chỉ có một yêu cầu, gặp đúng kết nối câm thì người dùng phải ngồi đợi nó: lần đầu thử lại sớm hơn.
    /// </summary>
    private TimeSpan Patience(int failures) => !_installing && failures == 0 && Stall > TimeSpan.FromSeconds(8) ? TimeSpan.FromSeconds(8) : Stall;

    // Chỉ một luồng làm mới liên kết khi nhiều kết nối cùng gặp URL đã hết hạn.
    private async Task<HttpResponseMessage> OpenAsync(long start, long last, TimeSpan patience, CancellationTokenSource stall)
    {
        while (true)
        {
            var cached = Volatile.Read(ref _resolved);
            if (cached != null)
            {
                var reply = await SendAsync(cached, start, last, patience, stall, true).ConfigureAwait(false);
                if (reply != null)
                {
                    return reply;
                }
                Interlocked.CompareExchange(ref _resolved, null, cached);
            }

            stall.CancelAfter(Timeout.InfiniteTimeSpan);
            await _resolving.WaitAsync(stall.Token).ConfigureAwait(false);
            try
            {
                if (_resolved == null)
                {
                    var reply = (await SendAsync(PkgLinkResolver.Resolve(_origin), start, last, patience, stall, false).ConfigureAwait(false))!;
                    Volatile.Write(ref _resolved, reply.RequestMessage!.RequestUri);
                    return reply;
                }
            }
            finally
            {
                _resolving.Release();
            }
        }
    }

    // Trả null khi cần thay URL tạm đã lưu. Khi đọc lại từ liên kết gốc, lỗi luôn được báo trực tiếp.
    private async Task<HttpResponseMessage?> SendAsync(Uri address, long start, long last, TimeSpan patience, CancellationTokenSource stall, bool canRenew)
    {
        var refreshed = false;
        for (var hop = 0; hop < 12; hop++)
        {
            if (address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0
                || (_origin.Scheme == "https" && address.Scheme != "https"))
            {
                throw new InvalidDataException(Loc.T("Install.LinkInvalid"));
            }
            if (address != _origin && PkgLinkResolver.IsLogin(address))
            {
                throw new InvalidDataException(Loc.T("Install.LinkLogin"));
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Range = new RangeHeaderValue(start, last);
            _browserLink?.ApplyHeaders(request);
            // Cookie do máy chủ cấp giữa các lần chuyển hướng cũng phải ở đúng nguồn, kể cả cổng.
            var jar = _cookiesByOrigin?.GetOrAdd(address.GetLeftPart(UriPartial.Authority), static _ => new());
            if (jar?.GetCookieHeader(address) is { Length: > 0 } cookies)
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookies);
            }
            if (_basic != null && address.Scheme == _origin.Scheme && address.Authority == _origin.Authority)
            {
                request.Headers.Authorization = _basic;
            }
            stall.CancelAfter(patience);
            HttpResponseMessage reply;
            try
            {
                reply = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                // Máy chủ đóng ngay khi vừa nối xong: .NET hỏi địa chỉ đầu bên kia thì hệ thống báo lỗi, và lỗi đó lọt ra nguyên xi. Với bên này nó chỉ là một lần đứt mạng.
                throw new IOException(ex.Message, ex);
            }

            if (jar != null && reply.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    try { jar.SetCookies(address, value); }
                    catch (CookieException) { }
                }
            }
            reply.RequestMessage ??= request;
            var status = (int)reply.StatusCode;
            var html = reply.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml";
            if (status == 206 && !html)
            {
                return reply;
            }
            if (AnyFile && status == 200 && !html && start == 0 && reply.Content.Headers.ContentLength is >= 0)
            {
                return reply;
            }

            using (reply)
            {
                if (html && status is 403 or 429 or 503)
                {
                    var page = await ReadPageAsync(reply, true, stall).ConfigureAwait(false);
                    try
                    {
                        PkgLinkResolver.CheckRestriction(page, denied: true);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw Refused(ex);
                    }
                }
                if (canRenew && status is 403 or 410)
                {
                    return null;
                }
                if (status is 403 or 410 && hop > 0 && !refreshed)
                {
                    // Ngay lần truy cập đầu tiên, máy chủ trung gian cũng có thể trả URL ký đã hết hạn.
                    address = PkgLinkResolver.Resolve(_origin);
                    refreshed = true;
                    continue;
                }
                if (status is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location
                    && Uri.TryCreate(address, location, out var next))
                {
                    address = PkgLinkResolver.Resolve(next);
                    continue;
                }
                if (status == 200 || (status == 206 && html))
                {
                    var page = await ReadPageAsync(reply, html, stall).ConfigureAwait(false);
                    try
                    {
                        address = PkgLinkResolver.FromPage(address, page);
                    }
                    catch (InvalidDataException ex)
                    {
                        // Có nơi trả trang "quá nhiều kết nối" với mã 200.
                        throw Refused(ex);
                    }

                    continue;
                }
                if (status is 429 or 503)
                {
                    var after = reply.Headers.RetryAfter;
                    throw new Busy(after?.Delta ?? after?.Date - DateTimeOffset.UtcNow ?? TimeSpan.Zero, status == 429);
                }
                if (status is 408 or 500 or 502 or 504)
                {
                    throw new IOException();
                }
                throw Refused(new InvalidDataException(status switch
                {
                    401 or 407 => Loc.T("Install.LinkLogin"),
                    402 => Loc.T("Install.LinkPayment"),
                    403 => Loc.T("Install.LinkDenied"),
                    404 or 410 => Loc.T("Install.LinkExpired"),
                    416 when Identity != null => Loc.T("Install.LinkChanged"),
                    416 => Loc.T("Install.LinkNoRange"),
                    _ => Loc.F("Install.LinkStatus", status),
                }));
            }
        }
        throw new InvalidDataException(Loc.T("Install.LinkRedirect"));
    }

    private static bool LooksLikePage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
        {
            bytes = bytes[3..];
        }
        return bytes.TrimStart(" \t\r\n"u8).StartsWith("<"u8);
    }

    internal static bool LooksLikeHtmlDocument(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
        {
            bytes = bytes[3..];
        }

        var trimmed = bytes.TrimStart(" \t\r\n"u8);
        if (trimmed.Length < 5 || trimmed[0] != (byte)'<')
        {
            return false;
        }

        var probeLen = Math.Min(trimmed.Length, 512);
        var head = Encoding.ASCII.GetString(trimmed[..probeLen]).ToLowerInvariant();
        return head.StartsWith("<!doctype html", StringComparison.Ordinal)
            || head.StartsWith("<html", StringComparison.Ordinal)
            || head.StartsWith("<head", StringComparison.Ordinal)
            || head.StartsWith("<body", StringComparison.Ordinal)
            || head.StartsWith("<title", StringComparison.Ordinal)
            || head.StartsWith("<meta", StringComparison.Ordinal)
            || head.StartsWith("<script", StringComparison.Ordinal)
            || (head.StartsWith("<!--", StringComparison.Ordinal) && (head.Contains("<html", StringComparison.Ordinal) || head.Contains("<!doctype html", StringComparison.Ordinal)));
    }

    private async Task<OpenedNonRange> ValidateNonRangeAsync(HttpResponseMessage reply, CancellationTokenSource stall)
    {
        try
        {
            var headers = reply.Content.Headers;
            if (headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(Loc.T("Install.LinkNoRange"));
            }

            var size = headers.ContentLength ?? throw new InvalidDataException(Loc.T("Install.LinkNoRange"));
            var body = await reply.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var peekCap = (int)Math.Min(size, 4096);
            var initial = new byte[peekCap];
            var got = 0;
            while (got < peekCap)
            {
                stall.CancelAfter(Stall);
                var n = await body.ReadAsync(initial.AsMemory(got, peekCap - got), stall.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                got += n;
            }

            if (got < peekCap)
            {
                Array.Resize(ref initial, got);
            }

            if (LooksLikeHtmlDocument(initial))
            {
                throw new InvalidDataException(Loc.T("Install.LinkPage"));
            }

            var name = ExtractFileName(reply, anyFile: true);
            FileName = name;
            Identity = new PkgLinkIdentity(size, reply.Headers.ETag?.ToString(), headers.LastModified?.UtcDateTime);
            return new OpenedNonRange(body, size, headers.LastModified?.UtcDateTime, name, initial, reply);
        }
        catch
        {
            reply.Dispose();
            throw;
        }
    }

    private async Task<string> ReadPageAsync(HttpResponseMessage reply, bool html, CancellationTokenSource stall)
    {
        var body = await reply.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        var data = new byte[256 << 10];
        var length = 0;
        while (length < data.Length)
        {
            stall.CancelAfter(Stall);
            var read = await body.ReadAsync(data.AsMemory(length, length == 0 ? 4096 : data.Length - length), stall.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            length += read;
            if (!html && !LooksLikePage(data.AsSpan(0, length)))
            {
                // Máy chủ bỏ qua Range. Dừng ngay, không đọc hết phản hồi 200.
                throw new InvalidDataException(Loc.T("Install.LinkNoRange"));
            }
        }
        return Encoding.UTF8.GetString(data, 0, length);
    }

    private long Validate(HttpResponseMessage reply, long offset, long length)
    {
        var headers = reply.Content.Headers;
        var range = headers.ContentRange;
        if (range?.Length is not > 0 || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.From != offset || range.To is not { } last
            || last < offset || last - offset >= length || last >= range.Length
            || headers.ContentLength is { } count && count != last - offset + 1
            || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(Loc.T("Install.LinkNoRange"));
        }

        var id = new PkgLinkIdentity(range.Length.Value, reply.Headers.ETag?.ToString(), headers.LastModified?.UtcDateTime);
        if (Identity is { } expected && (expected.Size != id.Size
            || expected.ETag != null && expected.ETag != id.ETag
            || expected.ModifiedUtc != null && expected.ModifiedUtc != id.ModifiedUtc))
        {
            throw new InvalidDataException(Loc.T("Install.LinkChanged"));
        }
        if (!AnyFile && id.Size < 4096)
        {
            throw new InvalidDataException(Loc.T("Install.Truncated"));
        }
        if (Identity == null)
        {
            Identity = id;
            FileName = ExtractFileName(reply, AnyFile);
        }
        return last - offset + 1;
    }

    private string ExtractFileName(HttpResponseMessage reply, bool anyFile)
    {
        var disposition = reply.Content.Headers.ContentDisposition;
        var name = disposition?.FileNameStar ?? disposition?.FileName;
        var fromPath = string.IsNullOrWhiteSpace(name);
        if (fromPath)
        {
            var finalSeg = LastPathSegment(reply.RequestMessage?.RequestUri);
            var originSeg = LastPathSegment(_origin);
            if (anyFile)
            {
                name = ChooseBestUrlFileName(finalSeg, originSeg, _browserLink?.FileName);
            }
            else
            {
                name = IsPackageName(finalSeg) ? finalSeg : originSeg;
            }
        }

        name = (name ?? string.Empty).Trim().Trim('"').Replace('\\', '/').Split('/').Last();
        if (anyFile)
        {
            return name;
        }

        if (name.Length is > 0 and <= 255 && !name.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c))
            && (!fromPath || IsPackageName(name)))
        {
            return name;
        }

        return string.Empty;
    }

    private static string LastPathSegment(Uri? uri)
    {
        if (uri is null)
        {
            return string.Empty;
        }

        for (var i = uri.Segments.Length - 1; i >= 0; i--)
        {
            var seg = Uri.UnescapeDataString(uri.Segments[i]).Trim('/');
            if (seg.Length > 0)
            {
                return seg;
            }
        }

        return string.Empty;
    }

    private static string ChooseBestUrlFileName(string finalSeg, string originSeg, string? browserFileName)
    {
        if (!string.IsNullOrWhiteSpace(browserFileName))
        {
            return browserFileName;
        }

        var finalGeneric = IsGenericEndpointName(finalSeg);
        if (!string.IsNullOrWhiteSpace(finalSeg) && (!finalGeneric || string.IsNullOrWhiteSpace(originSeg)))
        {
            return finalSeg;
        }

        if (!string.IsNullOrWhiteSpace(originSeg) && !IsGenericEndpointName(originSeg))
        {
            return originSeg;
        }

        return !string.IsNullOrWhiteSpace(finalSeg) ? finalSeg : originSeg;
    }

    private static bool IsGenericEndpointName(string seg) =>
        seg.Equals("download", StringComparison.OrdinalIgnoreCase)
        || seg.Equals("uc", StringComparison.OrdinalIgnoreCase)
        || seg.Equals("view", StringComparison.OrdinalIgnoreCase)
        || seg.Equals("file", StringComparison.OrdinalIgnoreCase)
        || seg.Equals("get", StringComparison.OrdinalIgnoreCase);

    private static bool IsPackageName(string name) => name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fpkg", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => _client.Dispose();
}
