using System.Buffers;
using System.Buffers.Binary;
using LibProsperoPkg.PFS.Compression;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// Chỗ cắt khối của bản mới. Bình thường mỗi tệp được cắt đều 256 KiB; khi có dữ liệu chèn vào hay bớt đi, mọi thứ phía sau dời chỗ và không khối nào còn trùng.
/// Ở đây khối của trạng thái trước được tìm lại ở bất kỳ vị trí nào (tổng trượt trên 64 KiB đầu, rồi SHA3-256 của cả khối), và chỉ phần ở giữa phải ghi mới.
/// Luật đo trên Publishing Tools 2.79: khối dùng lại dài ít nhất 128 KiB, khoảng trống trước nó cũng vậy; chỉ cuối tệp mới được ngắn hơn.
/// </summary>
internal sealed class DeltaCutter
{
    private const int Unit = InnerModel.Unit;
    private const int Half = InnerModel.Half;
    private const int Head = InnerModel.Sector;
    private const int Segment = 8 << 20;
    private const int FilterShift = 40;

    /// <summary>Dữ liệu lặp (toàn một giá trị, mẫu ngắn) cho cùng một tổng ở hàng nghìn vị trí: thử chừng này lần không trúng thì thôi trong đoạn đó.</summary>
    private const int FailuresPerSum = 64;

    private readonly IReadOnlyList<ProsperoNapsSpan> _spans;
    private readonly DeltaContentIndex _index;
    private readonly HashSet<string> _paths;
    private readonly bool _searchNewFiles;
    private readonly int _workers;
    private readonly CancellationToken _cancellation;
    private readonly Dictionary<ulong, List<int>> _bySum = [];
    private readonly ulong[] _filter = new ulong[1 << (64 - FilterShift - 6)];

    public DeltaCutter(DeltaReference reference, DeltaContentIndex index, DeltaOptions options, int workers, CancellationToken cancellationToken)
    {
        _spans = reference.Image.Spans;
        _index = index;
        _workers = Math.Max(1, workers);
        _cancellation = cancellationToken;
        _searchNewFiles = options.SearchNewFiles;
        _paths = FilePaths(reference);
        var sums = StoredSums(reference);
        if (sums == null)
        {
            return;
        }

        foreach (var span in index.Usable)
        {
            if (_spans[span].UncompressedLength >= Half)
            {
                (_bySum.TryGetValue(sums[span], out var list) ? list : _bySum[sums[span]] = []).Add(span);
                var bit = Slot(sums[span]);
                _filter[bit >> 6] |= 1UL << (int)(bit & 63);
            }
        }
    }

    /// <summary>Mọi khối của bản mới, theo thứ tự ghi, có vị trí và cỡ. <paramref name="grid"/> là các khối cắt đều của cùng các tệp.</summary>
    public List<KnownBlock> Cut(IReadOnlyList<InnerFile> files, KnownBlock[] grid)
    {
        var starts = new int[files.Count + 1];
        for (var file = 0; file < files.Count; file++)
        {
            starts[file + 1] = starts[file] + checked((int)((files[file].Length + Unit - 1) / Unit));
        }

        var result = new List<KnownBlock>[files.Count];
        var search = new List<int>();
        for (var file = 0; file < files.Count; file++)
        {
            var blocks = new List<KnownBlock>(starts[file + 1] - starts[file]);
            var known = true;
            for (var block = starts[file]; block < starts[file + 1]; block++)
            {
                var offset = (long)(block - starts[file]) * Unit;
                var size = (int)Math.Min(Unit, files[file].Length - offset);
                blocks.Add(grid[block] with { Offset = offset, Size = size });
                known &= _index.Find(grid[block].PlainSha3, size).Any(span => _index.MayStandAt(span, files[file].Path, offset, files[file].Length));
            }

            result[file] = blocks;
            if (!known && !files[file].Executable && files[file].Length >= Half && _bySum.Count > 0 && (_searchNewFiles || _paths.Contains(files[file].Path)))
            {
                search.Add(file);
            }
        }

        // Tệp lớn tự chia việc cho mọi luồng nên đi lần lượt; phần còn lại chạy song song.
        foreach (var file in search.Where(file => files[file].Length > 4L * Segment))
        {
            result[file] = CutFile(files[file], result[file], _workers);
        }

        Parallel.ForEach(search.Where(file => files[file].Length <= 4L * Segment), new ParallelOptions { MaxDegreeOfParallelism = _workers, CancellationToken = _cancellation }, file => result[file] = CutFile(files[file], result[file], 1));
        return result.SelectMany(blocks => blocks).ToList();
    }

    private List<KnownBlock> CutFile(InnerFile file, List<KnownBlock> grid, int workers)
    {
        using var data = new Reader(file);
        var result = new List<KnownBlock>(grid.Count + 8);
        long position = 0;
        var last = -1;
        while (position < file.Length)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (Next(data, grid, position, last, workers) is { Count: > 0 } run)
            {
                foreach (var (block, span) in run)
                {
                    result.Add(block);
                    position += block.Size;
                    last = span;
                }

                continue;
            }

            var found = Search(data, position + Half, last, workers);
            var end = found?.Block.Offset ?? file.Length;
            for (; position < end; position = result[^1].Offset + result[^1].Size)
            {
                var left = end - position;
                var size = left <= Unit ? (int)left : found == null || left - Unit >= Half ? Unit : Half;
                result.Add(Whole(grid, position, size) ?? Read(data, position, size));
            }

            if (found is { } match)
            {
                result.Add(match.Block);
                position = end + match.Block.Size;
                last = match.Span;
            }
        }

        return result;
    }

    /// <summary>Các khối cũ đứng liền nhau bắt đầu đúng ở <paramref name="position"/>: khối của lưới đều, khối kế tiếp trong gói cũ, hoặc khối có cùng tổng.</summary>
    private List<(KnownBlock Block, int Span)> Next(Reader data, List<KnownBlock> grid, long position, int last, int workers)
    {
        var length = data.Length;
        if (position % Unit == 0 && grid[(int)(position / Unit)] is var whole && _index.Find(whole.PlainSha3, whole.Size) is { Count: > 0 } same && (whole.Size >= Half || position + whole.Size == length))
        {
            var allowed = same.Where(span => _index.MayStandAt(span, data.Path, position, length)).ToList();
            if (allowed.Count > 0)
            {
                return [(whole, allowed.Contains(last + 1) ? last + 1 : allowed[0])];
            }
        }

        // Sau một khối đã dời chỗ thì thường mọi khối sau nó cũng dời như vậy: kiểm tra cả loạt cùng lúc.
        if (last >= 0)
        {
            var batch = new List<(long Offset, int Span)>();
            var at = position;
            for (var span = last + 1; span < _spans.Count && batch.Count < (workers > 1 ? 4 * workers : 8) && Fits(data, span, at); at += _spans[span].UncompressedLength, span++)
            {
                batch.Add((at, span));
            }

            var blocks = new KnownBlock?[batch.Count];
            if (batch.Count > 1 && workers > 1)
            {
                blocks[0] = Verify(data, batch[0].Offset, batch[0].Span);
                if (blocks[0] != null)
                {
                    Parallel.For(1, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = _cancellation }, index => blocks[index] = Verify(data, batch[index].Offset, batch[index].Span));
                }
            }
            else
            {
                for (var index = 0; index < batch.Count && (blocks[index] = Verify(data, batch[index].Offset, batch[index].Span)) != null; index++)
                {
                }
            }

            var run = batch.Zip(blocks).TakeWhile(item => item.Second != null).Select(item => (item.Second!, item.First.Span)).ToList();
            if (run.Count > 0)
            {
                return run;
            }
        }

        if (length - position < Half)
        {
            return [];
        }

        ulong sum;
        if (position % Unit == 0)
        {
            sum = grid[(int)(position / Unit)].RollingHash;
        }
        else
        {
            using var head = data.Rent(position, Head);
            sum = BlockSums.Compute(head.Span).Rolling;
        }

        foreach (var span in _bySum.GetValueOrDefault(sum) ?? [])
        {
            if (Fits(data, span, position) && Verify(data, position, span) is { } block)
            {
                return [(block, span)];
            }
        }

        return [];
    }

    /// <summary>Khối cũ đầu tiên bắt đầu từ <paramref name="from"/> trở đi; null khi từ đó tới hết tệp không còn khối nào.</summary>
    private (KnownBlock Block, int Span)? Search(Reader data, long from, int last, int workers)
    {
        (KnownBlock, int)? found = null;
        var wave = 1;
        for (var start = from; start + Half <= data.Length && found == null; start += (long)wave * Segment, wave = Math.Min(workers, wave * 2))
        {
            _cancellation.ThrowIfCancellationRequested();
            var hits = new (KnownBlock, int)?[wave];
            var lowest = wave;
            Parallel.For(0, wave, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = _cancellation }, index =>
            {
                if (Volatile.Read(ref lowest) > index && (hits[index] = SearchSegment(data, start + (long)index * Segment)) != null)
                {
                    InterlockedMin(ref lowest, index);
                }
            });
            found = hits.FirstOrDefault(hit => hit != null);
        }

        // Đoạn cuối tệp ngắn hơn 128 KiB: chỉ có thể là đoạn cuối của khối vừa tiếp nối, hoặc cả đoạn cuối cũ ở đúng chỗ của nó.
        if (found == null)
        {
            foreach (var span in _index.Tails(_paths.Contains(data.Path) ? data.Path : null, last))
            {
                var at = data.Length - _spans[span].UncompressedLength;
                if (at >= from && _spans[span].UncompressedLength < Half && Verify(data, at, span) is { } block)
                {
                    return (block, span);
                }
            }
        }

        return found;

        static void InterlockedMin(ref int target, int value)
        {
            for (var current = Volatile.Read(ref target); value < current;)
            {
                var seen = Interlocked.CompareExchange(ref target, value, current);
                if (seen == current)
                {
                    return;
                }

                current = seen;
            }
        }
    }

    private unsafe (KnownBlock, int)? SearchSegment(Reader data, long start)
    {
        var positions = (int)Math.Min(Segment, data.Length - Half - start + 1);
        if (positions <= 0)
        {
            return null;
        }

        using var buffer = data.Rent(start, (int)Math.Min(positions - 1L + Unit, data.Length - start));
        var failures = new Dictionary<ulong, int>();
        fixed (byte* bytes = buffer.Span)
        fixed (ulong* filter = _filter)
        {
            ulong sum = 0, weighted = 0;
            for (var index = 0; index < Head; index++)
            {
                sum += bytes[index];
                weighted += sum;
            }

            for (var at = 0; ;)
            {
                var rolling = sum ^ weighted << 25;
                var bit = Slot(rolling);
                if ((filter[bit >> 6] >> (int)(bit & 63) & 1) != 0 && _bySum.TryGetValue(rolling, out var spans) && failures.GetValueOrDefault(rolling) < FailuresPerSum)
                {
                    foreach (var span in spans)
                    {
                        if (Fits(data, span, start + at) && Compare(buffer.Span.Slice(at, _spans[span].UncompressedLength), start + at, span) is { } block)
                        {
                            return (block, span);
                        }
                    }

                    failures[rolling] = failures.GetValueOrDefault(rolling) + 1;
                    _cancellation.ThrowIfCancellationRequested();
                }

                if (++at >= positions)
                {
                    return null;
                }

                ulong leaving = bytes[at - 1];
                sum += bytes[at - 1 + Head] - leaving;
                weighted += sum - leaving * Head;
            }
        }
    }

    private bool Fits(Reader data, int span, long position)
    {
        var end = position + _spans[span].UncompressedLength;
        return end <= data.Length && (_spans[span].UncompressedLength >= Half || end == data.Length) && _index.Digest(span) != null && _index.MayStandAt(span, data.Path, position, data.Length);
    }

    private KnownBlock? Verify(Reader data, long position, int span)
    {
        using var buffer = data.Rent(position, _spans[span].UncompressedLength);
        return Compare(buffer.Span, position, span);
    }

    private KnownBlock? Compare(ReadOnlySpan<byte> plain, long position, int span)
    {
        var digest = NapsTables.Sha3(plain);
        if (!digest.AsSpan().SequenceEqual(_index.Digest(span)))
        {
            return null;
        }

        var (checksum, rolling) = BlockSums.Compute(plain);
        return new KnownBlock(digest, checksum, rolling, null, position, plain.Length);
    }

    private static KnownBlock? Whole(List<KnownBlock> grid, long position, int size) =>
        position % Unit == 0 && grid[(int)(position / Unit)] is var block && block.Size == size ? block : null;

    private static KnownBlock Read(Reader data, long position, int size)
    {
        using var buffer = data.Rent(position, size);
        var (checksum, rolling) = BlockSums.Compute(buffer.Span);
        return new KnownBlock(NapsTables.Sha3(buffer.Span), checksum, rolling, null, position, size);
    }

    private static ulong Slot(ulong sum) => sum * 0x9E37_79B9_7F4A_7C15 >> FilterShift;

    /// <summary>Bảng "rhsh" của naps_meta_18: tổng trượt trên 64 KiB đầu của từng khối. Null khi gói không có nó.</summary>
    private static ulong[]? StoredSums(DeltaReference reference)
    {
        if (reference.Meta18?["rhsh"] is not { } table || DeltaMeta18.SpanOfRows(reference.Image.Naps, reference.Image.Spans, table.Length / 8) is not { } rows)
        {
            return null;
        }

        var result = new ulong[reference.Image.Spans.Count];
        for (var row = 0; row < rows.Length; row++)
        {
            if (rows[row] >= 0)
            {
                result[rows[row]] = BinaryPrimitives.ReadUInt64LittleEndian(table.AsSpan(row * 8));
            }
        }

        return result;
    }

    internal static HashSet<string> FilePaths(DeltaReference reference) =>
        reference.Meta18?["fstr"] is { } names ? System.Text.Encoding.UTF8.GetString(names).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal) : [];

    /// <summary>Đọc từng đoạn của một tệp nguồn; nhiều luồng dùng chung được.</summary>
    private sealed class Reader(InnerFile file) : IDisposable
    {
        private readonly SafeFileHandle? _handle = file.Data == null ? File.OpenHandle(file.Source!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null;

        public long Length => file.Length;

        public string Path => file.Path;

        public Lease Rent(long offset, int size)
        {
            var array = ArrayPool<byte>.Shared.Rent(size);
            if (_handle == null)
            {
                file.Data.AsSpan((int)offset, size).CopyTo(array);
            }
            else
            {
                for (var done = 0; done < size;)
                {
                    var count = RandomAccess.Read(_handle, array.AsSpan(done, size - done), offset + done);
                    done += count > 0 ? count : throw new EndOfStreamException(file.Source);
                }
            }

            return new Lease(array, size);
        }

        public void Dispose() => _handle?.Dispose();
    }

    private readonly struct Lease(byte[] array, int size) : IDisposable
    {
        public ReadOnlySpan<byte> Span => array.AsSpan(0, size);

        public void Dispose() => ArrayPool<byte>.Shared.Return(array);
    }
}
