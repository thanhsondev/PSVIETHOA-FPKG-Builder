using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Số liệu tức thời của một gói đang được phục vụ. Mọi trường đọc an toàn từ luồng khác.</summary>
/// <param name="Covered">Số byte khác nhau đã gửi ít nhất một lần (máy có thể xin lại một đoạn).</param>
public sealed record StreamStats(long Covered, long Total, long Requests, DateTime LastActivityUtc, int Connections)
{
    public bool IsComplete => Total > 0 && Covered >= Total;
}

/// <summary>
/// HTTP server nhỏ để PS5 tự tải gói từ máy tính (HTTP/1.1, keep-alive, Range, HEAD). Mỗi gói có một đường dẫn chứa mã ngẫu nhiên và chỉ trả lời đúng địa chỉ
/// của PS5 đang cài. Tệp gói chỉ được mở để đọc.
/// </summary>
public sealed class PkgStreamServer : IAsyncDisposable
{
    /// <summary>Cổng đầu tiên được thử; bận thì thử các cổng kế tiếp.</summary>
    public const int FirstPort = 9147;

    private const int MaxConnections = 32;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, StreamSession> _sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _released = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private Socket? _listener;
    private Task _workers = Task.CompletedTask;

    public int Port { get; private set; }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            if (_listener != null)
            {
                return;
            }

            for (var port = FirstPort; port < FirstPort + 100; port++)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(IPAddress.Any, port));
                    socket.Listen(MaxConnections);
                }
                catch (SocketException)
                {
                    socket.Dispose();
                    continue;
                }

                _listener = socket;
                Port = port;
                // Mỗi vòng phục vụ tối đa một kết nối. Không tạo vô hạn tác vụ khi có nhiều máy kết nối chậm.
                _workers = Task.WhenAll(Enumerable.Range(0, MaxConnections).Select(_ => WorkerAsync(socket, _stop.Token)));
                return;
            }

            throw new IOException(Loc.F("Install.NoPort", FirstPort));
        }
    }

    /// <summary>Địa chỉ của máy tính này mà <paramref name="consoleHost"/> nhìn thấy (theo bảng định tuyến), null khi không tìm được.</summary>
    public static IPAddress? LocalAddressFor(string consoleHost) => Route(consoleHost)?.Local;

    private static (IPAddress Local, IPAddress Peer)? Route(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // UDP connect chỉ chọn tuyến, không gửi gì lên mạng.
            socket.Connect(host, HelperPayload.ControlPort);
            return (((IPEndPoint)socket.LocalEndPoint!).Address, ((IPEndPoint)socket.RemoteEndPoint!).Address);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Bắt đầu phục vụ một gói cho một PS5.</summary>
    public ServedPackage Serve(InstallPackage package, string consoleHost)
    {
        var route = Route(consoleHost) ?? throw new IOException(Loc.F("Install.NoRoute", consoleHost));
        if (!PkgProbe.ValidContentId(package.ContentId))
        {
            throw new InvalidDataException(Loc.T("Install.InvalidContentId"));
        }
        Start();
        var token = Guid.NewGuid().ToString("N");
        var url = FormattableString.Invariant($"http://{route.Local}:{Port}/{token}/");
        var session = new StreamSession(package, route.Peer, url, () => Release(token));
        lock (_gate)
        {
            if (!_stop.IsCancellationRequested)
            {
                _sessions.Add(token, session);
                return new ServedPackage { Session = session };
            }
        }

        session.Dispose();
        throw new ObjectDisposedException(nameof(PkgStreamServer));
    }

    private void Release(string token)
    {
        lock (_gate)
        {
            if (_sessions.Remove(token))
            {
                _released.Add(token);
            }
        }
    }

    private async Task WorkerAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var socket = await listener.AcceptAsync(ct).ConfigureAwait(false);
                socket.NoDelay = true;
                var address = ((IPEndPoint)socket.RemoteEndPoint!).Address;
                using var stream = new NetworkStream(socket);
                using var http = new PkgHttp(stream);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                do
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    PkgHttp.Request? request;
                    try
                    {
                        request = await http.ReadAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        await http.ReplyAsync(new(400, 0, 0), 0, false, timeout.Token).ConfigureAwait(false);
                        break;
                    }

                    if (request == null)
                    {
                        break;
                    }

                    var path = request.Path.Split('/', 3);
                    var token = path is ["", _, _] ? path[1] : "";
                    StreamSession? session;
                    int missing;
                    lock (_gate)
                    {
                        _sessions.TryGetValue(token, out session);
                        missing = _released.Contains(token) ? 410 : 404;
                    }

                    if (session == null || !session.Allows(address))
                    {
                        await http.ReplyAsync(new(session == null ? missing : 403, 0, 0), 0, request.KeepAlive, timeout.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await session.RespondAsync(path[2], request, http, stream, timeout).ConfigureAwait(false);
                    }

                    if (!request.KeepAlive)
                    {
                        break;
                    }
                } while (!ct.IsCancellationRequested);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // REACH đóng ngay; libhttp cũng có thể ngắt rồi xin lại cùng đoạn ở kết nối khác.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        StreamSession[] sessions;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }
            _stop.Cancel();
            _listener?.Dispose();
            sessions = _sessions.Values.ToArray();
        }

        foreach (var session in sessions)
        {
            session.Dispose();
        }
        await _workers.ConfigureAwait(false);
        _stop.Dispose();
    }
}

/// <summary>Một gói đang được phục vụ. Dispose = ngừng phục vụ; PS5 xin tiếp sẽ nhận 410 và xoá phần đã tải, nên chỉ dispose khi đã xong hoặc người dùng dừng hẳn.</summary>
public sealed class ServedPackage : IDisposable
{
    internal StreamSession? Session { get; init; }

    public string Url => Session?.Url ?? string.Empty;

    /// <summary>Đường dẫn ảnh bìa, null khi gói không có ảnh.</summary>
    public string? IconUrl => Session?.IconUrl;

    public StreamStats Stats => Session?.Stats ?? new(0, 0, 0, DateTime.MinValue, 0);

    /// <summary>Lỗi đọc tệp gói (bị đổi, bị rút ổ); null khi chưa có.</summary>
    public string? Failure => Session?.CheckSource();

    internal bool SourcePaused => Session?.SourcePaused == true;

    /// <summary>Máy chủ của liên kết đang chặn vì quá nhiều yêu cầu: còn chừng này nữa mới hỏi lại. 0 khi không.</summary>
    internal TimeSpan SourceHeldFor => Session?.SourceHeldFor ?? TimeSpan.Zero;

    /// <summary>Đường tải từ liên kết đã chạy thế nào, cho nhật ký; null khi gói không ở liên kết.</summary>
    internal string? LinkReport => Session?.LinkReport;

    internal void ReleaseWhenIdle(TimeSpan quietPeriod) => _ = Session?.ReleaseWhenIdleAsync(quietPeriod);

    public void Dispose() => Session?.Dispose();
}

/// <summary>Trạng thái của một URL. Dùng chung handle tệp giữa các kết nối, mỗi lần đọc chỉ định offset riêng.</summary>
internal sealed class StreamSession : IDisposable
{
    private const int BufferSize = 1 << 20;
    private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
    private const FileOptions Options = FileOptions.Asynchronous | FileOptions.RandomAccess;
    private readonly InstallPackage _package;
    private readonly IPAddress _peer;
    private readonly Action _release;
    private readonly SafeFileHandle? _file;
    private readonly PkgLinkCache? _link;
    private readonly IReadOnlyList<ArchiveSlice>? _slices;
    private readonly SafeFileHandle[]? _sliceHandles;
    private readonly long[]? _sliceStarts;
    private readonly SafeFileHandle? _crc;
    private readonly long _crcSize;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(long Start, long End)> _ranges = [];
    private long _covered, _requests;
    private int _connections;
    private DateTime _lastActivity = DateTime.UtcNow;
    private string? _failure;

    internal StreamSession(InstallPackage package, IPAddress peer, string url, Action release)
    {
        _package = package;
        _peer = peer;
        _release = release;
        Url = url + package.ContentId + ".pkg";
        IconUrl = package.Icon is { Length: > 0 } ? url + "icon0.png" : null;
        if (package.Link != null)
        {
            _link = new PkgLinkCache(package);
            return;
        }
        if (package.ArchiveSource?.Slices is { Count: > 0 } slices)
        {
            _slices = slices;
            _sliceHandles = new SafeFileHandle[slices.Count];
            _sliceStarts = new long[slices.Count];
            try
            {
                long cursor = 0;
                for (var i = 0; i < slices.Count; i++)
                {
                    _sliceStarts[i] = cursor;
                    cursor += slices[i].Length;
                    _sliceHandles[i] = File.OpenHandle(slices[i].FilePath, FileMode.Open, FileAccess.Read, Sharing, Options);
                }

                if (CheckSource() is { } sliceErr)
                {
                    throw new IOException(sliceErr);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                foreach (var h in _sliceHandles)
                {
                    h?.Dispose();
                }

                throw new IOException(Loc.F("Install.SourceChanged", package.ArchivePath ?? package.Path), ex);
            }

            return;
        }
        try
        {
            _file = File.OpenHandle(package.Path, FileMode.Open, FileAccess.Read, Sharing, Options);
            if (CheckSource() is { } error)
            {
                throw new IOException(error);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _file?.Dispose();
            throw new IOException(Loc.F("Install.SourceChanged", package.Path), ex);
        }

        var sidecar = Path.ChangeExtension(package.Path, ".crc");
        if (sidecar.Equals(package.Path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            _crc = File.OpenHandle(sidecar, FileMode.Open, FileAccess.Read, Sharing, Options);
            _crcSize = RandomAccess.GetLength(_crc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _crc?.Dispose();
            _crc = null;
        }
    }

    public string Url { get; }

    public string? IconUrl { get; }

    public StreamStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new(_covered, _package.Size, _requests, _lastActivity, _connections);
            }
        }
    }

    private string? Failure => Volatile.Read(ref _failure);

    internal bool Allows(IPAddress address) => IPAddress.IsLoopback(address) || _peer.Equals(address);

    internal bool SourcePaused => _link?.Paused == true;

    internal TimeSpan SourceHeldFor => _link?.HeldFor ?? TimeSpan.Zero;

    internal string? LinkReport => _link?.Report;

    internal string? CheckSource()
    {
        if (_link != null)
        {
            return _link.Failure;
        }
        if (Failure != null || _stop.IsCancellationRequested)
        {
            return Failure;
        }
        if (_slices != null)
        {
            try
            {
                foreach (var slice in _slices)
                {
                    var sinfo = new FileInfo(slice.FilePath);
                    if (!sinfo.Exists || sinfo.Length != slice.FileSize || sinfo.LastWriteTimeUtc != slice.ModifiedUtc)
                    {
                        Fail();
                        return Failure;
                    }
                }

                return Failure;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail();
                return Failure;
            }
        }
        try
        {
            var info = new FileInfo(_package.Path);
            if (info.Exists && info.Length == _package.Size && info.LastWriteTimeUtc == _package.ModifiedUtc)
            {
                return Failure;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        Fail();
        return Failure;
    }

    private void Fail() => Interlocked.CompareExchange(ref _failure, Loc.F("Install.SourceChanged", _package.Path), null);

    internal async ValueTask RespondAsync(string name, PkgHttp.Request request, PkgHttp http, NetworkStream output, CancellationTokenSource timeout)
    {
        var icon = name == "icon0.png" && IconUrl != null;
        var crc = name == _package.ContentId + ".crc" && _crc != null;
        if (!icon && !crc && name != _package.ContentId + ".pkg")
        {
            await http.ReplyAsync(new(404, 0, 0), 0, request.KeepAlive, timeout.Token).ConfigureAwait(false);
            return;
        }

        CancellationToken stopped;
        lock (_gate)
        {
            stopped = _stop.IsCancellationRequested ? new CancellationToken(true) : _stop.Token;
            if (!stopped.IsCancellationRequested)
            {
                _lastActivity = DateTime.UtcNow;
                _requests++;
                _connections++;
            }
        }

        if (stopped.IsCancellationRequested)
        {
            await http.ReplyAsync(new(410, 0, 0), 0, request.KeepAlive, timeout.Token).ConfigureAwait(false);
            return;
        }

        using var abort = stopped.Register(timeout.Cancel);
        try
        {
            if (CheckSource() != null)
            {
                await http.ReplyAsync(new(500, 0, 0), 0, request.KeepAlive, timeout.Token).ConfigureAwait(false);
                return;
            }

            var size = icon ? _package.Icon!.Length : crc ? _crcSize : _package.Size;
            var slice = PkgHttp.Slice.For(request.Range, size);
            await http.ReplyAsync(slice, size, request.KeepAlive, timeout.Token, icon).ConfigureAwait(false);
            if (request.Head || slice.End == 0)
            {
                return;
            }

            if (icon)
            {
                await output.WriteAsync(_package.Icon.AsMemory((int)slice.Start, (int)(slice.End - slice.Start)), timeout.Token).ConfigureAwait(false);
                return;
            }

            if (_link != null)
            {
                await _link.CopyAsync(slice, output, timeout, Cover).ConfigureAwait(false);
                return;
            }

            if (_slices != null && !crc)
            {
                await CopySliceRangeAsync(slice, output, timeout).ConfigureAwait(false);
                return;
            }

            await CopyRangeAsync(crc ? _crc! : _file!, slice, output, timeout).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _connections--;
                _lastActivity = DateTime.UtcNow;
            }
        }
    }

    private async ValueTask CopyRangeAsync(SafeFileHandle file, PkgHttp.Slice slice, Stream output, CancellationTokenSource timeout)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var lastCheck = Environment.TickCount64;
            for (var offset = slice.Start; offset < slice.End;)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                int count;
                try
                {
                    var length = (int)Math.Min(BufferSize, slice.End - offset);
                    count = await RandomAccess.ReadAsync(file, buffer.AsMemory(0, length), offset, timeout.Token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new EndOfStreamException();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (file == _file)
                    {
                        Fail();
                    }
                    throw new IOException(Failure, ex);
                }

                if (Environment.TickCount64 - lastCheck >= 1000 || offset + count == slice.End)
                {
                    CheckSource();
                    lastCheck = Environment.TickCount64;
                }
                if (Failure != null)
                {
                    throw new IOException(Failure);
                }

                await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                if (file == _file)
                {
                    Cover(offset, offset + count);
                }
                offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask CopySliceRangeAsync(PkgHttp.Slice slice, Stream output, CancellationTokenSource timeout)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var lastCheck = Environment.TickCount64;
            for (var offset = slice.Start; offset < slice.End;)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var idx = FindSliceIndex(offset);
                var part = _slices![idx];
                var innerOffset = offset - _sliceStarts![idx];
                var availInPart = part.Length - innerOffset;
                var length = (int)Math.Min(Math.Min(BufferSize, slice.End - offset), availInPart);
                int count;
                try
                {
                    count = await RandomAccess.ReadAsync(_sliceHandles![idx], buffer.AsMemory(0, length), part.Offset + innerOffset, timeout.Token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new EndOfStreamException();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Fail();
                    throw new IOException(Failure, ex);
                }

                if (Environment.TickCount64 - lastCheck >= 1000 || offset + count == slice.End)
                {
                    CheckSource();
                    lastCheck = Environment.TickCount64;
                }
                if (Failure != null)
                {
                    throw new IOException(Failure);
                }

                await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                Cover(offset, offset + count);
                offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private int FindSliceIndex(long position)
    {
        var starts = _sliceStarts!;
        var lo = 0;
        var hi = starts.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (starts[mid] <= position)
            {
                if (mid == starts.Length - 1 || starts[mid + 1] > position)
                {
                    return mid;
                }

                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return 0;
    }

    // Các khoảng rời nhau, đã sắp thứ tự. PS5 đọc lại đầu, cuối và metadata nhiều lần ở các kết nối khác nhau.
    private void Cover(long start, long end)
    {
        lock (_gate)
        {
            _lastActivity = DateTime.UtcNow;
            var index = 0;
            while (index < _ranges.Count && _ranges[index].End < start)
            {
                index++;
            }

            while (index < _ranges.Count && _ranges[index].Start <= end)
            {
                var range = _ranges[index];
                start = Math.Min(start, range.Start);
                end = Math.Max(end, range.End);
                _covered -= range.End - range.Start;
                _ranges.RemoveAt(index);
            }

            _ranges.Insert(index, (start, end));
            _covered += end - start;
        }
    }

    // Kiểm tra và thu hồi trong cùng khoá với lúc nhận yêu cầu để không cắt ngang một lượt vừa bắt đầu.
    internal async Task ReleaseWhenIdleAsync(TimeSpan quietPeriod)
    {
        try
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_stop.IsCancellationRequested)
                    {
                        return;
                    }
                    var left = quietPeriod - (DateTime.UtcNow - _lastActivity);
                    if (left <= TimeSpan.Zero && _connections == 0)
                    {
                        Dispose();
                        return;
                    }
                    wait = Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.FromSeconds(1), _stop.Token);
                }
                await wait.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }
            _stop.Cancel();
        }

        _release();
        _link?.Dispose();
        _file?.Dispose();
        if (_sliceHandles != null)
        {
            foreach (var h in _sliceHandles)
            {
                h?.Dispose();
            }
        }
        _crc?.Dispose();
        _package.ArchiveSource?.CleanupTemp();
        _stop.Dispose();
    }
}
