using System.Buffers;
using System.Globalization;
using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Chỉ đọc GET/HEAD không có thân. Giữ lại cả phần yêu cầu kế tiếp nhận được trong cùng lần đọc.</summary>
internal sealed class PkgHttp(Stream stream) : IDisposable
{
    private const int MaxHeader = 16 << 10;
    private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(MaxHeader);
    private int _length;

    internal sealed record Request(string Path, bool Head, bool KeepAlive, string? Range);

    public async ValueTask<Request?> ReadAsync(CancellationToken ct)
    {
        var start = 0;
        while (true)
        {
            var end = _buffer.AsSpan(start, _length - start).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                end += start;
                var header = Encoding.ASCII.GetString(_buffer, 0, end);
                _length -= end + 4;
                _buffer.AsSpan(end + 4, _length).CopyTo(_buffer);
                return Parse(header);
            }

            if (_length >= MaxHeader)
            {
                throw new InvalidDataException();
            }

            start = Math.Max(0, _length - 3);
            var read = await stream.ReadAsync(_buffer.AsMemory(_length, MaxHeader - _length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }
            _length += read;
        }
    }

    private static Request Parse(string header)
    {
        var lines = header.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first is not ["GET" or "HEAD", _, "HTTP/1.0" or "HTTP/1.1"])
        {
            throw new InvalidDataException();
        }

        string? range = null;
        var keepAlive = first[2] == "HTTP/1.1";
        foreach (var line in lines.AsSpan(1))
        {
            var at = line.IndexOf(':');
            if (at <= 0)
            {
                throw new InvalidDataException();
            }
            var value = line[(at + 1)..].Trim();
            switch (line[..at].Trim().ToLowerInvariant())
            {
                case "connection":
                    keepAlive = !value.Contains("close", StringComparison.OrdinalIgnoreCase)
                        && (keepAlive || value.Contains("keep-alive", StringComparison.OrdinalIgnoreCase));
                    break;
                case "range":
                    range = range == null ? value : ",";
                    break;
                case "transfer-encoding":
                case "content-length" when value != "0":
                    throw new InvalidDataException();
            }
        }
        return new Request(first[1].Split('?', 2)[0], first[0] == "HEAD", keepAlive, range);
    }

    /// <summary>Khoảng [Start, End) trong tệp. Nhiều khoảng cùng lúc thì bỏ qua Range, trả nguyên tệp.</summary>
    internal readonly record struct Slice(int Status, long Start, long End)
    {
        public static Slice For(string? range, long size)
        {
            if (range == null || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || range.Contains(','))
            {
                return new(200, 0, size);
            }

            var invalid = new Slice(416, 0, 0);
            var spec = range.AsSpan(6).Trim();
            var dash = spec.IndexOf('-');
            if (dash < 0 || size == 0)
            {
                return invalid;
            }

            var right = spec[(dash + 1)..];
            if (dash == 0)
            {
                var suffix = Number(right);
                return suffix <= 0 ? invalid : new(206, Math.Max(0, size - suffix), size);
            }

            var from = Number(spec[..dash]);
            var last = right.IsEmpty ? size - 1 : Math.Min(Number(right), size - 1);
            return from < 0 || last < from ? invalid : new(206, from, last + 1);
        }

        private static long Number(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty || text.ContainsAnyExceptInRange('0', '9'))
            {
                return -1;
            }
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : long.MaxValue;
        }
    }

    public ValueTask ReplyAsync(Slice slice, long total, bool keepAlive, CancellationToken ct, bool icon = false)
    {
        var status = slice.Status switch
        {
            200 => "200 OK",
            206 => "206 Partial Content",
            403 => "403 Forbidden",
            404 => "404 Not Found",
            410 => "410 Gone",
            416 => "416 Range Not Satisfiable",
            500 => "500 Internal Server Error",
            _ => "400 Bad Request",
        };
        var contentRange = slice.Status switch
        {
            206 => FormattableString.Invariant($"Content-Range: bytes {slice.Start}-{slice.End - 1}/{total}\r\n"),
            416 => FormattableString.Invariant($"Content-Range: bytes */{total}\r\n"),
            _ => "",
        };
        var header = $"HTTP/1.1 {status}\r\nDate: {DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)}\r\n"
            + "Last-Modified: Wed, 01 Jan 2020 00:00:00 GMT\r\nAccept-Ranges: bytes\r\n"
            + $"Content-Type: {(icon ? "image/png" : "application/octet-stream")}\r\n"
            + contentRange + $"Content-Length: {(slice.End - slice.Start).ToString(CultureInfo.InvariantCulture)}\r\n"
            + $"Connection: {(keepAlive ? "keep-alive" : "close")}\r\n\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
}
