using System.Buffers;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Tầng giao tiếp luồng nhị phân và lệnh nhiều dòng trên cổng điều khiển (9145) cho <see cref="ConsoleFiles"/>:
/// EXISTING, JOB_PATHS, PUT, PUT_BATCH, GET, GET_BATCH, tối ưu bộ đệm TCP 4 MiB và dịch lỗi thân thiện.
/// </summary>
internal static class ConsoleFilesProtocol
{
    public const int SocketBufferBytes = 4 * 1024 * 1024;
    public const int StreamChunkBytes = 512 * 1024;

    /// <summary>Mở kết nối TCP tới cổng điều khiển với TCP_NODELAY, KeepAlive và bộ đệm lớn (khi truyền dữ liệu).</summary>
    public static async Task<(Socket Socket, NetworkStream Stream)> ConnectAsync(
        HelperClient client,
        bool bulkTransfer,
        CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            if (bulkTransfer)
            {
                TrySetSocketBuffer(socket, SocketOptionName.SendBuffer, SocketBufferBytes);
                TrySetSocketBuffer(socket, SocketOptionName.ReceiveBuffer, SocketBufferBytes);
            }

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(client.ConnectTimeout);
            await socket.ConnectAsync(client.Host, client.Port, connectCts.Token).ConfigureAwait(false);

            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 20);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            }
            catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
            {
            }

            return (socket, new TransferStream(socket, client.Host, TimeSpan.FromSeconds(30)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new IOException(Loc.F("Ps5.Error.NoAnswer", client.Host));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // KeepAlive không phát hiện helper còn kết nối nhưng đã ngừng đọc/ghi. Tính hạn riêng cho từng lượt, kể cả khi truyền tệp lớn.
    internal sealed class TransferStream(Socket socket, string host, TimeSpan idle) : NetworkStream(socket, ownsSocket: true)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(idle);
            try
            {
                return await base.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException(Loc.F("Ps5.Error.NoAnswer", host));
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(idle);
            try
            {
                await base.WriteAsync(buffer, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException(Loc.F("Ps5.Error.NoAnswer", host));
            }
        }
    }

    /// <summary>Gửi một lệnh đầu dòng kèm nhiều dòng dữ liệu đã mã hoá phần trăm (dùng cho EXISTING, JOB_PATHS), rồi đọc câu trả lời chuẩn.</summary>
    public static async Task<HelperReply> SendMultiLineAsync(
        HelperClient client,
        string[] headerFields,
        IEnumerable<string> lines,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);

        var (_, stream) = await ConnectAsync(client, bulkTransfer: false, limit.Token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var sb = new StringBuilder(4096);
            sb.Append(string.Join('\t', headerFields.Select(HelperReply.Encode))).Append('\n');
            foreach (var item in lines)
            {
                sb.Append(HelperReply.Encode(item)).Append('\n');
                if (sb.Length >= 65536)
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), limit.Token).ConfigureAwait(false);
                    sb.Clear();
                }
            }

            if (sb.Length > 0)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), limit.Token).ConfigureAwait(false);
            }

            await stream.FlushAsync(limit.Token).ConfigureAwait(false);

            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, limit.Token).ConfigureAwait(false);
            if (buffer.Length == 0 || buffer.GetBuffer()[buffer.Length - 1] != '\n')
            {
                throw new IOException(Loc.T("Ps5.Error.Cut"));
            }

            return HelperReply.Parse(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
    }

    /// <summary>Dịch mã lỗi từ helper thành câu tiếng Việt / tiếng Anh dễ hiểu cho người dùng.</summary>
    public static string LocalizeError(string code, string detail, long? missingBytes = null)
    {
        if (code == "no_space" && missingBytes is > 0)
        {
            return Loc.F("Files.Error.NoSpaceMissing", FormatByteSize(missingBytes.Value));
        }

        var key = "Ps5.Error." + code;
        var text = Loc.T(key);
        if (text != key)
        {
            return text.Contains("{0}", StringComparison.Ordinal) ? Loc.F(key, detail) : text;
        }

        return Loc.F("Ps5.Error.Other", code, detail);
    }

    /// <summary>Chuyển <see cref="HelperException"/> thành ngoại lệ có thông báo đã dịch đầy đủ (kể cả số byte thiếu).</summary>
    public static Exception ToUserException(string code, string detail, long? missingBytes = null)
    {
        if (code == "no_space" && missingBytes is > 0)
        {
            return new IOException(Loc.F("Files.Error.NoSpaceMissing", FormatByteSize(missingBytes.Value)));
        }

        return new HelperException(code, detail);
    }

    /// <summary>Định dạng dung lượng dễ đọc (B, KB, MB, GB).</summary>
    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        double v = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unit = 0;
        while (v >= 1024.0 && unit < units.Length - 1)
        {
            v /= 1024.0;
            unit++;
        }

        return v.ToString(v >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>Chuyển <see cref="ConflictChoice"/> sang từ khoá giao thức.</summary>
    public static string ConflictWire(ConflictChoice choice) => choice switch
    {
        ConflictChoice.Skip => "skip",
        ConflictChoice.KeepBoth => "keep",
        _ => "replace",
    };

    /// <summary>Kiểm tra lỗi mạng tạm thời có thể thử lại trong cửa sổ 60 giây hay không.</summary>
    public static bool IsTransientNetworkError(Exception ex) =>
        ex is IOException or SocketException
        && ex is not FileNotFoundException
        && ex is not DirectoryNotFoundException
        && ex is not DriveNotFoundException
        && ex is not PathTooLongException;

    /// <summary>Chuẩn hoá và kiểm tra đường dẫn trên PS5 (bắt đầu bằng '/', không chứa thành phần '..').</summary>
    public static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains('\0'))
        {
            throw new ArgumentException(Loc.F("Files.Error.InvalidPath", path ?? string.Empty), nameof(path));
        }

        var parts = new List<string>();
        foreach (var seg in path.Split('/'))
        {
            if (seg.Length == 0 || seg == ".")
            {
                continue;
            }

            if (seg == "..")
            {
                throw new ArgumentException(Loc.F("Files.Error.InvalidPath", path), nameof(path));
            }

            parts.Add(seg);
        }

        return parts.Count == 0 ? "/" : "/" + string.Join('/', parts);
    }

    /// <summary>Ghép thư mục cha và tên mục trên PS5.</summary>
    public static string CombineRemote(string folder, string name)
    {
        var norm = NormalizeRemotePath(folder);
        return norm == "/" ? "/" + name : norm + "/" + name;
    }

    /// <summary>Trả về thư mục cha của một đường dẫn PS5.</summary>
    public static string RemoteParent(string path)
    {
        var norm = NormalizeRemotePath(path);
        var idx = norm.LastIndexOf('/');
        return idx <= 0 ? "/" : norm[..idx];
    }

    /// <summary>Phân tích một bản ghi ENTRY / STAT từ helper thành <see cref="ConsoleEntry"/>.</summary>
    public static ConsoleEntry ParseEntry(HelperReply row, string? parentFolder)
    {
        var name = row.Text("name");
        var path = row.Has("path") ? row.Text("path") : CombineRemote(parentFolder ?? "/", name);
        var kind = row.Text("type") switch
        {
            "dir" => EntryKind.Folder,
            "file" => EntryKind.File,
            "link" => EntryKind.Link,
            _ => EntryKind.Other,
        };
        var size = row.Number("size");
        var mtime = row.Number("mtime");
        DateTime? modified = mtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(mtime).UtcDateTime : null;
        var mode = (int)(row.Number("mode") & 0xFFF);
        string? linkTarget = kind == EntryKind.Link ? row.Text("target") : null;
        var linksToFolder = kind == EntryKind.Link && row.Number("link_dir") != 0;
        return new ConsoleEntry(name, path, kind, size, modified, mode, linkTarget, linksToFolder);
    }

    /// <summary>Phân tích một dòng trả lời đơn (OK/ERR/F/E) thành cặp trạng thái + các khoá.</summary>
    public static (string Tag, Dictionary<string, string> Fields) ParseSingleLine(string line)
    {
        var trimmed = line.TrimEnd('\r', '\n');
        var parts = trimmed.Split('\t');
        var tag = parts.Length > 0 ? parts[0] : string.Empty;
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < parts.Length; i++)
        {
            var at = parts[i].IndexOf('=');
            if (at > 0)
            {
                dict[parts[i][..at]] = Uri.UnescapeDataString(parts[i][(at + 1)..]);
            }
        }

        return (tag, dict);
    }

    private static void TrySetSocketBuffer(Socket socket, SocketOptionName opt, int targetBytes)
    {
        int[] candidates = [targetBytes, 2 * 1024 * 1024, 1024 * 1024, 512 * 1024];
        foreach (var size in candidates)
        {
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, opt, size);
                return;
            }
            catch (SocketException)
            {
            }
        }
    }

    /// <summary>
    /// Bộ đọc hỗn hợp dòng văn bản + luồng byte thô trên một <see cref="Stream"/> mà không làm mất các byte đã đọc sẵn phía sau ký tự xuống dòng.
    /// </summary>
    public sealed class BufferedStreamReader : IDisposable
    {
        private readonly Stream _stream;
        private readonly byte[] _buf;
        private int _pos;
        private int _len;

        public BufferedStreamReader(Stream stream, int bufferSize = 256 * 1024)
        {
            _stream = stream;
            _buf = ArrayPool<byte>.Shared.Rent(bufferSize);
        }

        public async Task<HelperReply> ReadUploadSummaryAsync(CancellationToken ct)
        {
            var head = await ReadLineAsync(ct).ConfigureAwait(false);
            var reply = HelperReply.Parse(head);
            foreach (var field in new[] { "files", "bytes", "skipped", "failed" })
            {
                if (!long.TryParse(reply.Text(field), CultureInfo.InvariantCulture, out var value) || value < 0)
                {
                    throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                }
            }

            var failed = reply.Number("failed");
            if (failed == 0)
            {
                return reply;
            }

            var lines = new StringBuilder(head);
            try
            {
                for (long i = 0; i < failed; i++)
                {
                    var line = await ReadLineAsync(ct).ConfigureAwait(false);
                    if (!line.StartsWith("FAIL\t", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                    }

                    lines.Append('\n').Append(line);
                }
            }
            catch (IOException ex)
            {
                // Đã nhận tổng kết: không gửi lại cả lô nếu đứt mạng khi đọc chi tiết lỗi.
                throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"), ex);
            }

            return HelperReply.Parse(lines.ToString());
        }

        public async Task<string> ReadLineAsync(CancellationToken ct)
        {
            using var line = new MemoryStream(256);
            while (true)
            {
                if (_pos == _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
                    if (_len == 0)
                    {
                        throw new IOException(Loc.T("Ps5.Error.Cut"));
                    }
                }

                var span = _buf.AsSpan(_pos, _len - _pos);
                var nl = span.IndexOf((byte)'\n');
                if (nl >= 0)
                {
                    var take = nl;
                    if (take > 0 && span[take - 1] == (byte)'\r')
                    {
                        take--;
                    }

                    line.Write(span[..take]);
                    _pos += nl + 1;
                    return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                }

                line.Write(span);
                _pos = _len;
                if (line.Length > 1024 * 1024)
                {
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                }
            }
        }

        public async Task CopyExactToAsync(Stream destination, long byteCount, Action<long>? onBytes, CancellationToken ct)
        {
            if (byteCount < 0)
            {
                throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
            }

            var left = byteCount;
            while (left > 0)
            {
                if (_pos < _len)
                {
                    var take = (int)Math.Min(_len - _pos, left);
                    await destination.WriteAsync(_buf.AsMemory(_pos, take), ct).ConfigureAwait(false);
                    _pos += take;
                    left -= take;
                    onBytes?.Invoke(take);
                    continue;
                }

                var want = (int)Math.Min(_buf.Length, left);
                var read = await _stream.ReadAsync(_buf.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException(Loc.T("Files.Error.TransferIncomplete"));
                }

                await destination.WriteAsync(_buf.AsMemory(0, read), ct).ConfigureAwait(false);
                left -= read;
                onBytes?.Invoke(read);
            }
        }

        public async Task<byte[]> ReadExactBytesAsync(int byteCount, CancellationToken ct)
        {
            if (byteCount <= 0)
            {
                return [];
            }

            var result = new byte[byteCount];
            var done = 0;
            while (done < byteCount)
            {
                if (_pos < _len)
                {
                    var take = Math.Min(_len - _pos, byteCount - done);
                    Buffer.BlockCopy(_buf, _pos, result, done, take);
                    _pos += take;
                    done += take;
                    continue;
                }

                var read = await _stream.ReadAsync(result.AsMemory(done, byteCount - done), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException(Loc.T("Files.Error.TransferIncomplete"));
                }

                done += read;
            }

            return result;
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buf);
    }
}
