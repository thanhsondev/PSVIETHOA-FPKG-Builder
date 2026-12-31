using Microsoft.Win32.SafeHandles;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Một đoạn byte nằm trong một tệp thành phần của kho lưu trữ (dùng để đọc gói không nén tại chỗ theo offset).</summary>
internal sealed record ArchiveSlice(string FilePath, long Offset, long Length, long FileSize, DateTime ModifiedUtc);

/// <summary>Nguồn dữ liệu cho <see cref="InstallPackage"/> đến từ kho lưu trữ (đọc tại chỗ theo slice hoặc từ tệp tạm có dọn sau khi cài).</summary>
internal sealed class ArchivePackageSource
{
    private Action? _tempCleanup;

    public ArchivePackageSource(string archivePath, string entryPath, IReadOnlyList<ArchiveSlice>? slices, string? tempFilePath, Action? tempCleanup)
    {
        ArchivePath = archivePath;
        EntryPath = entryPath;
        Slices = slices;
        TempFilePath = tempFilePath;
        _tempCleanup = tempCleanup;
    }

    public string ArchivePath { get; }

    public string EntryPath { get; }

    /// <summary>Null khi gói được giải nén ra tệp tạm; khác null khi đọc trực tiếp theo offset từ tệp kho.</summary>
    public IReadOnlyList<ArchiveSlice>? Slices { get; }

    public string? TempFilePath { get; }

    public bool IsTemporary => TempFilePath is not null;

    public void CleanupTemp() => Interlocked.Exchange(ref _tempCleanup, null)?.Invoke();
}

/// <summary>
/// Luồng chỉ đọc hỗ trợ seek ghép nối tuần tự nhiều tệp chia mảnh (.zip.001, .7z.001, .tar.zst.001…) thành một luồng duy nhất.
/// Mở từng tệp chỉ để đọc với FileShare.ReadWrite | FileShare.Delete nên không bao giờ khoá nguồn.
/// </summary>
internal sealed class ConcatenatedFileStream : Stream
{
    private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
    private readonly string[] _paths;
    private readonly long[] _starts;
    private readonly long[] _lengths;
    private readonly SafeFileHandle?[] _handles;
    private readonly long _totalLength;
    private long _position;
    private bool _disposed;

    public ConcatenatedFileStream(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            throw new ArgumentException("Volume list is empty.", nameof(paths));
        }

        _paths = [.. paths];
        _starts = new long[_paths.Length];
        _lengths = new long[_paths.Length];
        _handles = new SafeFileHandle?[_paths.Length];

        long cursor = 0;
        for (var i = 0; i < _paths.Length; i++)
        {
            var info = new FileInfo(_paths[i]);
            _starts[i] = cursor;
            _lengths[i] = info.Length;
            cursor += info.Length;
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

    /// <summary>Ánh xạ một dải byte logic [offset, offset + length) sang các <see cref="ArchiveSlice"/> tương ứng trên từng tệp thành phần.</summary>
    public List<ArchiveSlice> MapRangeToSlices(long offset, long length)
    {
        if (offset < 0 || length < 0 || offset + length > _totalLength)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        var result = new List<ArchiveSlice>();
        var remaining = length;
        var pos = offset;
        var idx = FindPart(pos);
        while (remaining > 0 && idx < _paths.Length)
        {
            var partOffset = pos - _starts[idx];
            var avail = _lengths[idx] - partOffset;
            if (avail > 0)
            {
                var take = Math.Min(remaining, avail);
                var info = new FileInfo(_paths[idx]);
                result.Add(new ArchiveSlice(_paths[idx], partOffset, take, info.Length, info.LastWriteTimeUtc));
                pos += take;
                remaining -= take;
            }

            idx++;
        }

        return result;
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
            var handle = GetHandle(idx);
            var n = RandomAccess.Read(handle, buffer.Slice(totalRead, want), localOffset);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
            _position += n;
        }

        return totalRead;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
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
            var handle = GetHandle(idx);
            var n = await RandomAccess.ReadAsync(handle, buffer.Slice(totalRead, want), localOffset, cancellationToken).ConfigureAwait(false);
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

    private SafeFileHandle GetHandle(int index) =>
        _handles[index] ??= File.OpenHandle(_paths[index], FileMode.Open, FileAccess.Read, Sharing, FileOptions.RandomAccess);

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
                for (var i = 0; i < _handles.Length; i++)
                {
                    _handles[i]?.Dispose();
                    _handles[i] = null;
                }
            }
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// Luồng chỉ đọc hỗ trợ seek truy cập ngẫu nhiên trực tiếp vào các đoạn byte (slice) của một mục lưu không nén bên trong tệp kho lưu trữ.
/// Không bao giờ ghi tệp tạm ra đĩa.
/// </summary>
internal sealed class ArchiveSliceStream : Stream
{
    private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
    private readonly IReadOnlyList<ArchiveSlice> _slices;
    private readonly long[] _starts;
    private readonly SafeFileHandle?[] _handles;
    private readonly long _totalLength;
    private long _position;
    private bool _disposed;

    public ArchiveSliceStream(IReadOnlyList<ArchiveSlice> slices)
    {
        _slices = slices;
        _starts = new long[slices.Count];
        _handles = new SafeFileHandle?[slices.Count];
        long cursor = 0;
        for (var i = 0; i < slices.Count; i++)
        {
            _starts[i] = cursor;
            cursor += slices[i].Length;
        }

        _totalLength = cursor;
    }

    public ArchiveSliceStream Clone() => new(_slices);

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
            var idx = FindSlice(_position);
            var slice = _slices[idx];
            var innerOffset = _position - _starts[idx];
            var avail = slice.Length - innerOffset;
            if (avail <= 0)
            {
                break;
            }

            var want = (int)Math.Min(buffer.Length - totalRead, avail);
            var handle = GetHandle(idx);
            var n = RandomAccess.Read(handle, buffer.Slice(totalRead, want), slice.Offset + innerOffset);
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

    private SafeFileHandle GetHandle(int index) =>
        _handles[index] ??= File.OpenHandle(_slices[index].FilePath, FileMode.Open, FileAccess.Read, Sharing, FileOptions.RandomAccess);

    private int FindSlice(long position)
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
                for (var i = 0; i < _handles.Length; i++)
                {
                    _handles[i]?.Dispose();
                    _handles[i] = null;
                }
            }
        }

        base.Dispose(disposing);
    }
}
