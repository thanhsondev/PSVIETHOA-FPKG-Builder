using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Luồng chỉ đọc hỗ trợ seek đọc trực tiếp một tệp đang nằm trên PS5 qua lệnh GET có offset.
/// Giữ các khối tiêu đề / mục lục trung tâm (Central Directory, header 7z/RAR) trong bộ nhớ đệm LRU và dùng luồng đọc trước nền (read-ahead) cho truy cập tuần tự, không bao giờ tải cả kho về ổ đĩa máy tính.
/// </summary>
internal sealed class RemoteConsoleFileStream : Stream
{
    private const int CacheBlockSize = 256 * 1024;       // 256 KiB mỗi khối tiêu đề / truy cập ngẫu nhiên
    private const int MaxCachedBlocks = 128;              // tối đa 32 MiB giữ Central Directory / header trong RAM
    private const int ReadAheadChunkSize = 512 * 1024;    // 512 KiB mỗi mảnh đọc trước
    private const int ReadAheadQueueCapacity = 8;         // tối đa 4 MiB đọc trước song song trong RAM
    private const int MaxForwardDrainBytes = 512 * 1024;  // nhảy tiến nhỏ (<= 512 KiB) thì bỏ qua trên kết nối đang mở, không mở TCP mới
    private static readonly TimeSpan NetworkRetryWindow = TimeSpan.FromSeconds(60);

    private readonly ConsoleFiles _files;
    private readonly string _remotePath;
    private readonly long _length;
    private readonly long _mtimeUnix;
    private readonly CancellationToken _ct;
    private readonly CancellationTokenRegistration _cancelReg;

    // Bộ đệm LRU theo khối 256 KiB cho các lần đọc tiêu đề, đuôi tệp (EOCD) và Central Directory.
    private readonly Dictionary<long, LinkedListNode<CacheBlock>> _cacheMap = new();
    private readonly LinkedList<CacheBlock> _cacheLru = new();

    private ReadAheadSession? _session;
    private long _position;
    private long _bytesDownloaded;
    private int _rangeRequests;
    private bool _disposed;

    private RemoteConsoleFileStream(ConsoleFiles files, string remotePath, long length, long mtimeUnix, CancellationToken ct)
    {
        _files = files;
        _remotePath = remotePath;
        _length = length;
        _mtimeUnix = mtimeUnix;
        _ct = ct;
        _cancelReg = ct.Register(static state => ((RemoteConsoleFileStream)state!).AbortActiveSession(), this);
    }

    /// <summary>Tổng số byte thực sự đã kéo qua mạng từ PS5 (dùng để đo hiệu năng và kiểm chứng không tải cả kho).</summary>
    public long BytesDownloaded => Interlocked.Read(ref _bytesDownloaded);

    /// <summary>Số lần mở yêu cầu GET tới PS5.</summary>
    public int RangeRequests => Volatile.Read(ref _rangeRequests);

    private void RecordRangeRequest() => Interlocked.Increment(ref _rangeRequests);

    private void RecordBytesDownloaded(long count) => Interlocked.Add(ref _bytesDownloaded, count);

    public string RemotePath => _remotePath;

    public long ModifiedUnix => _mtimeUnix;

    public static async Task<RemoteConsoleFileStream> OpenAsync(ConsoleFiles files, string remotePath, CancellationToken ct)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(remotePath);
        var entry = await files.StatAsync(norm, ct).ConfigureAwait(false);
        if (entry is null)
        {
            throw new HelperException("missing", norm);
        }

        if (entry.Kind != EntryKind.File)
        {
            throw new HelperException(entry.Kind == EntryKind.Folder ? "is_dir" : "not_file", norm);
        }

        var mtimeUnix = entry.ModifiedUtc.HasValue
            ? Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(entry.ModifiedUtc.Value, DateTimeKind.Utc)).ToUnixTimeSeconds())
            : 0L;
        return new RemoteConsoleFileStream(files, norm, Math.Max(0, entry.Size), mtimeUnix, ct);
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _position = value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (next < 0)
        {
            throw new IOException("Seek before beginning of stream.");
        }

        _position = next;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ct.ThrowIfCancellationRequested();
        if (buffer.Length == 0 || _position >= _length)
        {
            return 0;
        }

        var maxReadable = (int)Math.Min(buffer.Length, _length - _position);
        var target = buffer[..maxReadable];

        // 1. Ưu tiên phục vụ ngay từ bộ đệm tiêu đề/mục lục nếu khối đang nằm trong RAM (không làm gián đoạn luồng đọc tuần tự).
        if (TryReadFromCache(_position, target, out var cachedRead))
        {
            _position += cachedRead;
            return cachedRead;
        }

        // 2. Nếu có phiên đọc tuần tự đang mở tại đúng vị trí (hoặc nhảy tiến một đoạn ngắn <= 512 KiB), tiếp tục đọc từ luồng đọc trước.
        if (_session is { } active && _position >= active.Position && _position - active.Position <= MaxForwardDrainBytes)
        {
            var gap = _position - active.Position;
            if (gap > 0)
            {
                active.Drain(gap, _ct);
            }

            var n = active.Read(target, _ct);
            _position += n;
            return n;
        }

        // 3. Nếu đang đọc vùng tiêu đề đầu/đuôi hoặc yêu cầu nhỏ ngẫu nhiên (đọc EOCD, Central Directory, header 7z/RAR),
        // kéo một khối 256 KiB có căn biên và lưu vào bộ đệm LRU.
        if (ShouldUseBlockCache(_position, target.Length))
        {
            var blockIndex = _position / CacheBlockSize;
            var block = FetchAndCacheBlock(blockIndex);
            var blockOffset = (int)(_position - block.Start);
            var take = Math.Min(target.Length, block.Data.Length - blockOffset);
            block.Data.AsSpan(blockOffset, take).CopyTo(target);
            _position += take;
            return take;
        }

        // 4. Truy cập tuần tự / đọc thân tệp nén: mở phiên đọc trước nền (read-ahead) bằng một kết nối GET duy nhất.
        StartSessionAt(_position);
        var read = _session!.Read(target, _ct);
        _position += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, cancellationToken);
        return await Task.Run(() =>
        {
            linked.Token.ThrowIfCancellationRequested();
            return Read(buffer.Span);
        }, linked.Token).ConfigureAwait(false);
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private bool ShouldUseBlockCache(long pos, int requestedBytes)
    {
        // Tệp nhỏ (<= 1 MiB) gom luôn vào bộ đệm khối để đọc tiêu đề và giải nén chỉ mất 1–4 lượt GET nhỏ gọn.
        if (_length <= 4L * CacheBlockSize)
        {
            return true;
        }

        // Khi chưa bắt đầu luồng tuần tự, đọc phần đuôi (EOCD / ZIP64 / Central Directory / 7z EndHeader)
        // hoặc đọc đoạn đầu nhỏ (< 64 KiB) thì nạp theo khối để giữ nguyên trong RAM cho mọi lần seek lại.
        if (_session is null)
        {
            if (pos >= _length - (4L * 1024 * 1024))
            {
                return true;
            }

            if (pos == 0 && requestedBytes <= 64 * 1024)
            {
                return true;
            }
        }
        else if (pos >= _length - (2L * 1024 * 1024) && requestedBytes <= 64 * 1024)
        {
            // Giữ lại phiên tuần tự hiện tại khi chỉ nhảy ra đuôi đọc lại siêu dữ liệu.
            return true;
        }

        return false;
    }

    private bool TryReadFromCache(long pos, Span<byte> destination, out int bytesRead)
    {
        var blockIndex = pos / CacheBlockSize;
        if (_cacheMap.TryGetValue(blockIndex, out var node))
        {
            // Đưa khối lên đầu danh sách LRU.
            if (node != _cacheLru.First)
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
            }

            var block = node.Value;
            var offsetInBlock = (int)(pos - block.Start);
            var avail = block.Data.Length - offsetInBlock;
            if (avail > 0)
            {
                bytesRead = Math.Min(destination.Length, avail);
                block.Data.AsSpan(offsetInBlock, bytesRead).CopyTo(destination);
                return true;
            }
        }

        bytesRead = 0;
        return false;
    }

    private CacheBlock FetchAndCacheBlock(long blockIndex)
    {
        var start = blockIndex * CacheBlockSize;
        var len = (int)Math.Min(CacheBlockSize, _length - start);
        var data = FetchRangeWithRetryAsync(start, len, _ct).GetAwaiter().GetResult();

        var block = new CacheBlock(blockIndex, start, data);
        var node = new LinkedListNode<CacheBlock>(block);
        _cacheLru.AddFirst(node);
        _cacheMap[blockIndex] = node;

        while (_cacheMap.Count > MaxCachedBlocks && _cacheLru.Last is { } oldest)
        {
            _cacheLru.RemoveLast();
            _cacheMap.Remove(oldest.Value.Index);
        }

        return block;
    }

    private async Task<byte[]> FetchRangeWithRetryAsync(long start, int len, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Interlocked.Increment(ref _rangeRequests);
                var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(_files.Link.Client, bulkTransfer: false, ct).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    var req = string.Join('\t', new[]
                    {
                        "GET",
                        _remotePath,
                        start.ToString(CultureInfo.InvariantCulture),
                        len.ToString(CultureInfo.InvariantCulture),
                    }.Select(HelperReply.Encode)) + "\n";

                    await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);

                    using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, Math.Min(Math.Max(len, 16 * 1024), 256 * 1024));
                    var header = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(header);
                    if (tag == "ERR")
                    {
                        throw ConsoleFilesProtocol.ToUserException(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty));
                    }

                    if (tag != "OK")
                    {
                        throw new IOException(Loc.T("Ps5.Error.Cut"));
                    }

                    if (!long.TryParse(fields.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteSize)
                        || !long.TryParse(fields.GetValueOrDefault("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteMtime)
                        || !long.TryParse(fields.GetValueOrDefault("send"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sendLenLong)
                        || sendLenLong > int.MaxValue)
                    {
                        throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                    }

                    var sendLen = (int)sendLenLong;
                    if (remoteSize != _length || (_mtimeUnix > 0 && remoteMtime > 0 && remoteMtime != _mtimeUnix))
                    {
                        throw new IOException(Loc.T("Files.Error.RemoteChanged"));
                    }

                    if (sendLen < 0 || sendLen > len || start < 0 || start > _length || sendLen > _length - start)
                    {
                        throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                    }

                    var bytes = await reader.ReadExactBytesAsync(sendLen, ct).ConfigureAwait(false);
                    Interlocked.Add(ref _bytesDownloaded, bytes.Length);
                    return bytes;
                }
            }
            catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
            {
                if (clock.Elapsed >= NetworkRetryWindow)
                {
                    throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                }

                await DelayRetryAsync(++attempt, clock, ct).ConfigureAwait(false);
            }
        }
    }

    private void StartSessionAt(long startOffset)
    {
        _session?.Dispose();
        _session = new ReadAheadSession(this, startOffset);
    }

    private void AbortActiveSession()
    {
        try
        {
            _session?.Abort();
        }
        catch
        {
        }
    }

    private static Task DelayRetryAsync(int attempt, Stopwatch clock, CancellationToken ct)
    {
        var delayMs = Math.Min(5000, 400 * (1 << Math.Min(attempt - 1, 4)));
        var remainingMs = (int)Math.Max(50, (NetworkRetryWindow - clock.Elapsed).TotalMilliseconds);
        return Task.Delay(Math.Min(delayMs, remainingMs), ct);
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _cancelReg.Dispose();
                _session?.Dispose();
                _session = null;
                _cacheMap.Clear();
                _cacheLru.Clear();
            }
        }

        base.Dispose(disposing);
    }

    private sealed record CacheBlock(long Index, long Start, byte[] Data);

    /// <summary>
    /// Phiên đọc trước tuần tự trên một kết nối GET duy nhất: luồng nền liên tục kéo trước tối đa 4 MiB vào hàng đợi có giới hạn,
    /// giúp quá trình giải nén và tải ngược lên PS5 chạy song song hết băng thông (full-duplex).
    /// </summary>
    private sealed class ReadAheadSession : IDisposable
    {
        private readonly RemoteConsoleFileStream _owner;
        private readonly CancellationTokenSource _cts;
        private readonly Channel<(byte[] Buffer, int Length)> _channel;
        private readonly Task _pumpTask;
        private long _position;
        private byte[]? _currentBuf;
        private int _currentPos;
        private int _currentLen;
        private Socket? _activeSocket;
        private Exception? _pumpError;
        private bool _disposed;

        public ReadAheadSession(RemoteConsoleFileStream owner, long startOffset)
        {
            _owner = owner;
            _position = startOffset;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(owner._ct);
            _channel = Channel.CreateBounded<(byte[] Buffer, int Length)>(new BoundedChannelOptions(ReadAheadQueueCapacity)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _pumpTask = Task.Run(() => PumpLoopAsync(startOffset, _cts.Token));
        }

        public long Position => _position;

        public void Drain(long count, CancellationToken ct)
        {
            var left = count;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (!EnsureChunk(ct))
                {
                    return;
                }

                var take = (int)Math.Min(_currentLen - _currentPos, left);
                _currentPos += take;
                _position += take;
                left -= take;
                ReleaseIfConsumed();
            }
        }

        public int Read(Span<byte> destination, CancellationToken ct)
        {
            var total = 0;
            while (total < destination.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (!EnsureChunk(ct))
                {
                    break;
                }

                var take = Math.Min(_currentLen - _currentPos, destination.Length - total);
                _currentBuf.AsSpan(_currentPos, take).CopyTo(destination.Slice(total, take));
                _currentPos += take;
                _position += take;
                total += take;
                ReleaseIfConsumed();
            }

            return total;
        }

        public void Abort()
        {
            try
            {
                _cts.Cancel();
                Volatile.Read(ref _activeSocket)?.Dispose();
            }
            catch
            {
            }
        }

        private bool EnsureChunk(CancellationToken ct)
        {
            if (_currentBuf is not null && _currentPos < _currentLen)
            {
                return true;
            }

            ReleaseIfConsumed();

            if (_channel.Reader.TryRead(out var next))
            {
                _currentBuf = next.Buffer;
                _currentPos = 0;
                _currentLen = next.Length;
                return true;
            }

            var hasMore = _channel.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult();
            if (hasMore && _channel.Reader.TryRead(out next))
            {
                _currentBuf = next.Buffer;
                _currentPos = 0;
                _currentLen = next.Length;
                return true;
            }

            if (_pumpError is not null)
            {
                throw _pumpError;
            }

            return false;
        }

        private void ReleaseIfConsumed()
        {
            if (_currentBuf is not null && _currentPos >= _currentLen)
            {
                ArrayPool<byte>.Shared.Return(_currentBuf);
                _currentBuf = null;
                _currentPos = 0;
                _currentLen = 0;
            }
        }

        private async Task PumpLoopAsync(long startOffset, CancellationToken ct)
        {
            var cursor = startOffset;
            var clock = Stopwatch.StartNew();
            var attempt = 0;

            try
            {
                while (cursor < _owner._length)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        _owner.RecordRangeRequest();
                        var (socket, stream) = await ConsoleFilesProtocol.ConnectAsync(_owner._files.Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                        Volatile.Write(ref _activeSocket, socket);
                        try
                        {
                            await using (stream.ConfigureAwait(false))
                            {
                                var req = string.Join('\t', new[]
                                {
                                    "GET",
                                    _owner._remotePath,
                                    cursor.ToString(CultureInfo.InvariantCulture),
                                }.Select(HelperReply.Encode)) + "\n";

                                await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                                await stream.FlushAsync(ct).ConfigureAwait(false);

                                using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, ConsoleFilesProtocol.StreamChunkBytes);
                                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                                var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(line);
                                if (tag == "ERR")
                                {
                                    throw ConsoleFilesProtocol.ToUserException(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty));
                                }

                                if (tag != "OK")
                                {
                                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                                }

                                if (!long.TryParse(fields.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteSize)
                                    || !long.TryParse(fields.GetValueOrDefault("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteMtime)
                                    || !long.TryParse(fields.GetValueOrDefault("send"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sendLen))
                                {
                                    throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                                }

                                if (remoteSize != _owner._length || (_owner._mtimeUnix > 0 && remoteMtime > 0 && remoteMtime != _owner._mtimeUnix))
                                {
                                    throw new IOException(Loc.T("Files.Error.RemoteChanged"));
                                }

                                var remaining = _owner._length - cursor;
                                if (sendLen <= 0 || sendLen > remaining)
                                {
                                    throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                                }

                                var left = sendLen;
                                while (left > 0)
                                {
                                    var want = (int)Math.Min(ReadAheadChunkSize, left);
                                    var chunk = ArrayPool<byte>.Shared.Rent(want);
                                    var filled = 0;
                                    try
                                    {
                                        using var ms = new MemoryStream(chunk, 0, want, writable: true);
                                        await reader.CopyExactToAsync(
                                            ms,
                                            want,
                                            delta =>
                                            {
                                                filled += (int)delta;
                                                clock.Restart();
                                                attempt = 0;
                                            },
                                            ct).ConfigureAwait(false);

                                        left -= filled;
                                        cursor += filled;
                                        _owner.RecordBytesDownloaded(filled);
                                        await _channel.Writer.WriteAsync((chunk, filled), ct).ConfigureAwait(false);
                                        chunk = null!; // quyền sở hữu mảng đã chuyển cho bên đọc
                                    }
                                    finally
                                    {
                                        if (chunk is not null)
                                        {
                                            ArrayPool<byte>.Shared.Return(chunk);
                                        }
                                    }
                                }
                            }
                        }
                        finally
                        {
                            Volatile.Write(ref _activeSocket, null);
                        }
                    }
                    catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
                    {
                        if (clock.Elapsed >= NetworkRetryWindow)
                        {
                            throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                        }

                        await DelayRetryAsync(++attempt, clock, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _pumpError = ex;
            }
            finally
            {
                _channel.Writer.TryComplete();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Abort();
            try
            {
                _pumpTask.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            if (_currentBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(_currentBuf);
                _currentBuf = null;
            }

            while (_channel.Reader.TryRead(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }

            _cts.Dispose();
        }
    }
}

/// <summary>Luồng chỉ đọc hỗ trợ seek ghép nối tuần tự nhiều luồng con (dùng cho kho chia phần .zip.001, .7z.001… nằm trên PS5).</summary>
internal sealed class ConcatenatedReadStream : Stream
{
    private readonly IReadOnlyList<Stream> _streams;
    private readonly long[] _starts;
    private readonly long[] _lengths;
    private readonly long _totalLength;
    private long _position;
    private bool _disposed;

    public ConcatenatedReadStream(IReadOnlyList<Stream> streams)
    {
        if (streams.Count == 0)
        {
            throw new ArgumentException("Stream list is empty.", nameof(streams));
        }

        _streams = streams;
        _starts = new long[streams.Count];
        _lengths = new long[streams.Count];
        long cursor = 0;
        for (var i = 0; i < streams.Count; i++)
        {
            _starts[i] = cursor;
            _lengths[i] = streams[i].Length;
            cursor += _lengths[i];
        }

        _totalLength = cursor;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _totalLength;

    public override long Position
    {
        get => _position;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0 || _position >= _totalLength)
        {
            return 0;
        }

        var totalRead = 0;
        while (totalRead < buffer.Length && _position < _totalLength)
        {
            var idx = FindPart(_position);
            var localOffset = _position - _starts[idx];
            var avail = _lengths[idx] - localOffset;
            if (avail <= 0)
            {
                break;
            }

            var want = (int)Math.Min(buffer.Length - totalRead, avail);
            var part = _streams[idx];
            if (part.Position != localOffset)
            {
                part.Seek(localOffset, SeekOrigin.Begin);
            }

            var n = part.Read(buffer.Slice(totalRead, want));
            if (n == 0)
            {
                break;
            }

            totalRead += n;
            _position += n;
        }

        return totalRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _totalLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (next < 0)
        {
            throw new IOException("Seek before beginning of stream.");
        }

        _position = next;
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int FindPart(long position)
    {
        var lo = 0;
        var hi = _starts.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_starts[mid] <= position)
            {
                if (mid == _starts.Length - 1 || _starts[mid + 1] > position)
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

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                foreach (var s in _streams)
                {
                    s.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }
}
