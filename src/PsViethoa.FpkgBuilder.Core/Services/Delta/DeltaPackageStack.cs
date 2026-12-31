using Microsoft.Win32.SafeHandles;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// Trạng thái của game trên máy: gói gốc cộng các bản cập nhật đã cài, đọc như một gói đầy đủ duy nhất. Không ghi gì ra đĩa: mỗi khối 64 KiB được đọc thẳng từ
/// tệp đang giữ nó. An toàn khi nhiều luồng cùng đọc.
/// </summary>
public sealed class DeltaPackageStack : IDisposable
{
    private const int Block = DeltaPackageImage.Block;

    private readonly List<SafeFileHandle> _files = [];
    private readonly bool _owns;

    /// <summary>Theo khối của gói đầy đủ: tệp giữ nó và vị trí trong tệp đó; null = gói gốc đọc thẳng.</summary>
    private (int File, long Offset)[]? _blocks;

    /// <summary>Vị trí CNT rồi SI trong tệp cập nhật cuối.</summary>
    private long _tail;

    private DeltaPackageStack(bool owns) => _owns = owns;

    /// <summary>Gói gốc, rồi các bản cập nhật theo đúng thứ tự cài.</summary>
    public IReadOnlyList<string> Paths { get; private set; } = [];

    public string BasePath => Paths[0];

    public long Length { get; private set; }

    /// <summary>
    /// Mở gói gốc cùng các bản cập nhật. Thứ tự truyền vào không quan trọng: mỗi bản ghi rõ nó đứng trên trạng thái nào.
    /// </summary>
    /// <exception cref="DeltaStackException">Có bản không nối được vào chuỗi.</exception>
    public static DeltaPackageStack Open(string basePath, IReadOnlyCollection<string>? updates = null)
    {
        var stack = new DeltaPackageStack(true) { Paths = [Path.GetFullPath(basePath)] };
        try
        {
            stack._files.Add(File.OpenHandle(stack.BasePath, FileMode.Open, FileAccess.Read, FileShare.Read));
            stack.Length = RandomAccess.GetLength(stack._files[0]);
            var waiting = (updates ?? []).Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).ToList();
            while (waiting.Count > 0)
            {
                var state = stack.Read(0x30, 32);
                var next = waiting.FindIndex(path =>
                {
                    using var view = DeltaUpdateView.Open(path);
                    return view.TargetDigest.AsSpan().SequenceEqual(state);
                });
                if (next < 0)
                {
                    throw new DeltaStackException(waiting[0]);
                }

                stack.Add(File.OpenHandle(waiting[next], FileMode.Open, FileAccess.Read, FileShare.Read));
                stack.Paths = [.. stack.Paths, waiting[next]];
                waiting.RemoveAt(next);
            }

            return stack;
        }
        catch
        {
            stack.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Chỉ tệp cập nhật, không có gói gốc: header, CNT, bảng tệp và dữ liệu mới đọc được; đọc tới dữ liệu của gói gốc thì ném
    /// <see cref="DeltaBaseMissingException"/>.
    /// </summary>
    public static DeltaPackageStack OpenAlone(string updatePath)
    {
        var stack = new DeltaPackageStack(true) { Paths = [Path.GetFullPath(updatePath)] };
        try
        {
            stack._files.Add(File.OpenHandle(updatePath, FileMode.Open, FileAccess.Read, FileShare.Read));
            using var view = DeltaUpdateView.Open(stack._files[0], ownsHandle: false);
            stack._blocks = view.Table.Select(value => value >= DeltaRelocation.FromUpdate ? (0, (long)(value & ~DeltaRelocation.FromUpdate) * Block) : (-1, 0L)).ToArray();
            stack._tail = view.TailOffset;
            stack.Length = view.FullLength;
            return stack;
        }
        catch
        {
            stack.Dispose();
            throw;
        }
    }

    /// <summary>Trạng thái sau khi cài thêm một bản cập nhật; tệp của bản đó và của trạng thái này vẫn thuộc về người gọi.</summary>
    internal DeltaPackageStack With(SafeFileHandle update)
    {
        var result = new DeltaPackageStack(false) { Paths = Paths, Length = Length, _blocks = _blocks, _tail = _tail };
        result._files.AddRange(_files);
        result.Add(update);
        return result;
    }

    public byte[] Read(long offset, int size)
    {
        var data = new byte[size];
        Read(offset, data);
        return data;
    }

    public void Read(long offset, Span<byte> data)
    {
        while (data.Length > 0)
        {
            var (file, position, count) = Locate(offset, data.Length);
            if (file < 0)
            {
                throw new DeltaBaseMissingException();
            }

            var read = RandomAccess.Read(_files[file], data[..count], position);
            if (read == 0)
            {
                throw new InvalidDataException("The base package or an update is shorter than its tables say.");
            }

            data = data[read..];
            offset += read;
        }
    }

    /// <summary>Ghi cả gói đầy đủ ra một tệp.</summary>
    /// <param name="retry">Hỏi có ghi lại khi lỗi đĩa không (đĩa đầy).</param>
    internal void CopyTo(SafeFileHandle output, int threads, Func<IOException, bool>? retry, Action<double>? progress, CancellationToken cancellationToken)
    {
        const int Part = 64 * Block;
        RandomAccess.SetLength(output, Length);
        var parts = (Length + Part - 1) / Part;
        var done = 0L;
        var workers = Math.Min(4, threads > 0 ? threads : Environment.ProcessorCount);
        Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken }, () => new byte[Part], (part, _, buffer) =>
        {
            var data = buffer.AsMemory(0, (int)Math.Min(Part, Length - part * Part));
            Read(part * Part, data.Span);
            while (true)
            {
                try
                {
                    RandomAccess.Write(output, data.Span, part * Part);
                    break;
                }
                catch (IOException ex) when (retry?.Invoke(ex) == true)
                {
                }
            }

            progress?.Invoke(Interlocked.Increment(ref done) * 100.0 / parts);
            return buffer;
        }, _ => { });
    }

    /// <summary>Luồng mới, dùng riêng cho một luồng xử lý.</summary>
    public Stream OpenStream() => new View(this);

    public void Dispose()
    {
        if (_owns)
        {
            _files.ForEach(file => file.Dispose());
        }
    }

    private void Add(SafeFileHandle update)
    {
        var file = _files.Count;
        _files.Add(update);
        using var view = DeltaUpdateView.Open(update, ownsHandle: false);
        var before = _blocks?.Length ?? Length / Block;
        var blocks = new (int, long)[view.Table.Length];
        for (var index = 0; index < blocks.Length; index++)
        {
            var value = view.Table[index];
            var source = value & ~DeltaRelocation.FromUpdate;
            blocks[index] = value >= DeltaRelocation.FromUpdate
                ? (value >> 28 == 1 && (source + 1L) * Block <= view.TailOffset ? (file, (long)source * Block) : throw Broken())
                : source >= before ? throw Broken() : _blocks == null ? (0, (long)source * Block) : _blocks[source];
        }

        _blocks = blocks;
        _tail = view.TailOffset;
        Length = view.FullLength;

        static InvalidDataException Broken() => new("The relocation table of the update points outside its packages.");
    }

    /// <summary>Tệp, vị trí và số byte liền nhau đọc được từ đó.</summary>
    private (int File, long Offset, int Count) Locate(long offset, int size)
    {
        if (_blocks == null)
        {
            return (0, offset, size);
        }

        var index = offset / Block;
        if (index >= _blocks.Length)
        {
            return (_files.Count - 1, _tail + offset - (long)_blocks.Length * Block, size);
        }

        var inside = offset % Block;
        var (file, start) = _blocks[index];
        var count = Block - inside;
        while (count < size && index + 1 < _blocks.Length && _blocks[index + 1].File == file && _blocks[index + 1].Offset == _blocks[index].Offset + Block)
        {
            index++;
            count += Block;
        }

        return (file, start + inside, (int)Math.Min(size, count));
    }

    private sealed class View(DeltaPackageStack source) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => source.Length;

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var size = (int)Math.Min(buffer.Length, Math.Max(0, source.Length - Position));
            source.Read(Position, buffer[..size]);
            Position += size;
            return size;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = offset + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? Position : source.Length);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Dữ liệu nằm trong gói gốc mà chỉ có tệp cập nhật được mở.</summary>
public sealed class DeltaBaseMissingException() : IOException(Localization.Loc.T("Extract.UpdateNeedsBase"));

/// <summary>Một bản cập nhật không nối được vào gói gốc và các bản còn lại: nó được tạo cho trạng thái khác của game.</summary>
public sealed class DeltaStackException(string updatePath) : IOException("The update was made for another state of the game: " + updatePath)
{
    public string UpdatePath { get; } = updatePath;
}
