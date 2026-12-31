using System.Buffers.Binary;
using LibProsperoPkg.PFS.Compression;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>Cách chọn dữ liệu lấy lại từ gói trước.</summary>
/// <param name="MinSectorUse">Giữ một khối 64 KiB của gói trước khi bản mới còn dùng ít nhất chừng này byte trong đó. 1 = như Publishing Tools: còn dùng byte nào
/// là giữ, nên bản cập nhật không bao giờ lớn hơn bản của nó.</param>
/// <param name="ReuseIncompressible">Lấy lại cả tệp không nén được (lưu thẳng từ đầu khối 64 KiB). Publishing Tools luôn ghi mới chúng; tắt để ra đúng cách
/// chọn của Sony.</param>
/// <param name="SearchNewFiles">Tìm khối cũ đã dời chỗ cả trong tệp mà gói trước không có tên đó (tệp vừa đổi tên vừa đổi nội dung). Publishing Tools chỉ tìm
/// trong tệp có sẵn tên.</param>
/// <param name="MoveLastBlocks">Khối cuối của một tệp cũ dùng được ở bất kỳ chỗ nào. Publishing Tools chỉ dùng nó ở đúng chỗ cũ trong tệp cùng tên, hoặc ở cuối
/// một tệp.</param>
public sealed record DeltaOptions(int MinSectorUse = 1, bool ReuseIncompressible = true, bool SearchNewFiles = true, bool MoveLastBlocks = true)
{
    /// <summary>Cách chọn của Publishing Tools 2.79, để so từng byte với nó hoặc để không làm gì nó chưa từng làm.</summary>
    public static DeltaOptions LikePublishingTools { get; } = new(ReuseIncompressible: false, SearchNewFiles: false, MoveLastBlocks: false);
}

/// <summary>Nội dung có sẵn trong gói trước: SHA3-256 của từng khối chưa nén → các khối nén mang nội dung đó.</summary>
internal sealed class DeltaContentIndex
{
    private const int Samples = 48;

    private readonly Dictionary<(ulong, ulong, ulong, ulong, int), List<int>> _spans = [];
    private readonly Dictionary<string, int> _lastOfFile = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (string Path, long Offset)> _placeOfLast = [];
    private bool _moveLastBlocks;
    private int[] _lengths = [];
    private byte[]?[] _digests = [];

    /// <summary>Các khối nén của gói trước lấy lại được.</summary>
    public IReadOnlyList<int> Usable { get; private set; } = [];

    /// <summary>SHA3-256 nội dung của một khối nén; null = không lấy lại được.</summary>
    public byte[]? Digest(int span) => _digests[span];

    /// <summary>Khối cũ này dùng được ở chỗ này của tệp mới không (<see cref="DeltaOptions.MoveLastBlocks"/>).</summary>
    public bool MayStandAt(int span, string path, long offset, long fileLength) =>
        _moveLastBlocks || offset + _lengths[span] == fileLength || !_placeOfLast.TryGetValue(span, out var place) || (place.Offset == offset && place.Path == path);

    /// <summary>Khối nén có thể là đoạn cuối của một tệp: khối ngay sau <paramref name="last"/>, và khối cuối của tệp cũ cùng tên.</summary>
    public IEnumerable<int> Tails(string? path, int last)
    {
        if (last >= 0 && last + 1 < _digests.Length && _digests[last + 1] != null)
        {
            yield return last + 1;
        }

        if (path != null && _lastOfFile.TryGetValue(path, out var tail) && tail != last + 1 && _digests[tail] != null)
        {
            yield return tail;
        }
    }

    public static DeltaContentIndex Create(DeltaReference reference, DeltaOptions options, int workers, CancellationToken cancellationToken)
    {
        var image = reference.Image;
        var dataEnd = (long)image.Naps.FileOffsets[^3].UncompressedOffsetStart;
        // Bảng NAPS của bản mới không mang mẫu "shuffle", nên khối dùng nó không lấy lại được (chỉ có ở gói PFS v3 tự chọn).
        var usable = Enumerable.Range(0, image.Spans.Count).Where(index =>
        {
            var span = image.Spans[index];
            return span.UncompressedOffset < dataEnd && span is { KdePredictor: 0, ShuffleIndex: 0 }
                && (options.ReuseIncompressible || span.CompressedLength != span.UncompressedLength || span.StoredOffset % InnerModel.Sector != 0);
        }).ToList();
        var digests = StoredDigests(reference);
        if (digests != null && !Trustworthy(image, usable, digests, workers, cancellationToken))
        {
            digests = null;
        }

        digests ??= Decode(image, usable, workers, cancellationToken);
        var result = new DeltaContentIndex
        {
            Usable = usable,
            _digests = new byte[]?[image.Spans.Count],
            _moveLastBlocks = options.MoveLastBlocks,
            _lengths = image.Spans.Select(span => span.UncompressedLength).ToArray(),
        };
        foreach (var index in usable)
        {
            result._digests[index] = digests[index];
        }

        result.ReadLastBlocks(reference);
        foreach (var index in usable)
        {
            var key = Key(digests[index]!, image.Spans[index].UncompressedLength);
            (result._spans.TryGetValue(key, out var list) ? list : result._spans[key] = []).Add(index);
        }

        return result;
    }

    public IReadOnlyList<int> Find(byte[] plainSha3, int plainSize) => _spans.TryGetValue(Key(plainSha3, plainSize), out var list) ? list : [];

    /// <summary>Khối cuối của từng tệp, từ hai bảng "file" và "fstr" của naps_meta_18.</summary>
    private void ReadLastBlocks(DeltaReference reference)
    {
        if (reference.Meta18 is not { } meta || meta["file"] is not { } files || meta["fstr"] is not { } names || meta["i2ob"] is not { } blocks ||
            DeltaMeta18.SpanOfRows(reference.Image.Naps, reference.Image.Spans, blocks.Length / 40) is not { } rows)
        {
            return;
        }

        var paths = System.Text.Encoding.UTF8.GetString(names).Split('\0');
        for (var file = 0; file < Math.Min(files.Length / 24, paths.Length); file++)
        {
            var first = BinaryPrimitives.ReadUInt32LittleEndian(files.AsSpan(file * 24 + 8));
            var count = BinaryPrimitives.ReadUInt32LittleEndian(files.AsSpan(file * 24 + 12));
            if (count > 0 && first + count <= rows.Length && rows[first + count - 1] is >= 0 and var span)
            {
                _lastOfFile[paths[file]] = span;
                _placeOfLast[span] = (paths[file], BinaryPrimitives.ReadInt64LittleEndian(files.AsSpan(file * 24)) - reference.Image.Spans[span].UncompressedLength);
            }
        }
    }

    private static (ulong, ulong, ulong, ulong, int) Key(byte[] digest, int size)
    {
        var (a, b, c, d) = SequentialPlacer.Key(digest);
        return (a, b, c, d, size);
    }

    /// <summary>Digest nội dung ghi sẵn trong naps_meta_18 của gói; null khi bảng đó thiếu hoặc không khớp bố cục.</summary>
    private static byte[]?[]? StoredDigests(DeltaReference reference)
    {
        var image = reference.Image;
        if (reference.Meta18?["ihsh"] is not { } hashes || reference.Meta18["i2ob"] is not { } blocks || hashes.Length / 48 != blocks.Length / 40)
        {
            return null;
        }

        if (DeltaMeta18.SpanOfRows(image.Naps, image.Spans, blocks.Length / 40) is not { } rows)
        {
            return null;
        }

        var result = new byte[]?[image.Spans.Count];
        for (var row = 0; row < rows.Length; row++)
        {
            if (rows[row] is >= 0 and var index)
            {
                if (BinaryPrimitives.ReadInt32LittleEndian(blocks.AsSpan(row * 40 + 12)) != image.Spans[index].UncompressedLength)
                {
                    return null;
                }

                result[index] = hashes.AsSpan(row * 48 + 8, 32).ToArray();
            }
        }

        return result;
    }

    /// <summary>Giải nén thử vài chục khối rải đều: bảng digest sai một chỗ là cả bản cập nhật hỏng nên không tin suông.</summary>
    private static bool Trustworthy(DeltaPackageImage image, List<int> usable, byte[]?[] digests, int workers, CancellationToken cancellationToken)
    {
        var step = Math.Max(1, usable.Count / Samples);
        var picked = usable.Where((_, position) => position % step == 0).ToList();
        var actual = Decode(image, picked, workers, cancellationToken);
        return picked.TrueForAll(index => actual[index].AsSpan().SequenceEqual(digests[index]));
    }

    private static byte[]?[] Decode(DeltaPackageImage image, List<int> indexes, int workers, CancellationToken cancellationToken)
    {
        var result = new byte[]?[image.Spans.Count];
        Parallel.ForEach(indexes, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken }, image.OpenInner, (index, _, stream) =>
        {
            var span = image.Spans[index];
            result[index] = NapsTables.Sha3(NapsConstantBlocks.Decompress(stream, image.Naps, span));
            return stream;
        }, stream => stream.Dispose());
        return result;
    }
}

/// <summary>Một khối nội dung của bản mới trước khi biết có phải nén nó không.</summary>
internal readonly record struct DeltaPiece(int Chunk, bool Executable, int Size, byte[] PlainSha3, string Path, long Offset, long FileLength);

/// <summary>Với mỗi khối nội dung của bản mới: lấy lại khối nén nào của gói trước, hay phải ghi mới.</summary>
internal sealed class DeltaSelection
{
    private const int Sector = InnerModel.Sector;

    /// <summary>Số khối nén trong gói trước, hoặc -1.</summary>
    public required int[] Spans { get; init; }

    /// <summary>Theo chunk PlayGo: các khối 64 KiB của gói trước được giữ, theo thứ tự cũ.</summary>
    public required IReadOnlyDictionary<int, int[]> Kept { get; init; }

    public static DeltaSelection Create(DeltaReference reference, DeltaPiece[] blocks, DeltaContentIndex index, DeltaOptions options)
    {
        var spans = reference.Image.Spans;
        var chunksOf = new HashSet<int>?[reference.Image.InnerBlocks];
        var owner = new int[reference.Image.InnerBlocks];
        Array.Fill(owner, -1);
        var chosen = new int[blocks.Length];
        var previous = -2;
        for (var block = 0; block < blocks.Length; block++)
        {
            chosen[block] = -1;
            var best = 0;
            foreach (var candidate in index.Find(blocks[block].PlainSha3, blocks[block].Size))
            {
                // Khối cũ chỉ được lấy lại trong cùng chunk PlayGo, và mỗi khối 64 KiB chỉ thuộc một chunk của bản mới.
                if (!Fits(spans[candidate], blocks[block].Chunk) || !index.MayStandAt(candidate, blocks[block].Path, blocks[block].Offset, blocks[block].FileLength))
                {
                    continue;
                }

                var score = 1 + (candidate == previous + 1 ? 2 : 0) + (owner[spans[candidate].StoredOffset / Sector] >= 0 ? 1 : 0);
                if (score > best)
                {
                    (chosen[block], best) = (candidate, score);
                }
            }

            if (chosen[block] >= 0)
            {
                previous = chosen[block];
                foreach (var sector in Sectors(spans[previous]))
                {
                    owner[sector] = blocks[block].Chunk;
                }
            }
        }

        DropWeakSectors(spans, chosen, owner, options.MinSectorUse);
        var kept = Enumerable.Range(0, owner.Length).Where(sector => owner[sector] >= 0).GroupBy(sector => owner[sector]).ToDictionary(group => group.Key, group => group.ToArray());
        return new DeltaSelection { Spans = chosen, Kept = kept };

        bool Fits(ProsperoNapsSpan span, int chunk)
        {
            foreach (var sector in Sectors(span))
            {
                if (owner[sector] >= 0 && owner[sector] != chunk || !(chunksOf[sector] ??= reference.Image.ChunksOfInnerBlock(sector).Split(',').Select(int.Parse).ToHashSet()).Contains(chunk))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Bỏ các khối 64 KiB cũ còn quá ít dữ liệu dùng tới; bỏ một khối làm mọi khối nén chạm nó thành dữ liệu mới nên lặp tới khi ổn định. Chunk chỉ còn đúng
    /// một khối (tệp giữ chỗ) thì giữ: ghi mới cũng tốn nguyên một khối.
    /// </summary>
    private static void DropWeakSectors(IReadOnlyList<ProsperoNapsSpan> spans, int[] chosen, int[] owner, int minimum)
    {
        while (true)
        {
            var use = new long[owner.Length];
            foreach (var (start, length) in chosen.Where(span => span >= 0).Distinct().Select(span => (spans[span].StoredOffset, spans[span].CompressedLength)).Distinct())
            {
                for (var sector = start / Sector; sector * Sector < start + length; sector++)
                {
                    use[sector] += Math.Min(start + length, (sector + 1) * Sector) - Math.Max(start, sector * Sector);
                }
            }

            var counts = Enumerable.Range(0, owner.Length).Where(sector => use[sector] > 0).GroupBy(sector => owner[sector]).ToDictionary(group => group.Key, group => group.Count());
            var weak = Enumerable.Range(0, owner.Length).Where(sector => use[sector] > 0 && use[sector] < minimum && counts[owner[sector]] > 1).ToHashSet();
            var dropped = false;
            for (var block = 0; block < chosen.Length; block++)
            {
                if (chosen[block] >= 0 && Sectors(spans[chosen[block]]).Any(weak.Contains))
                {
                    chosen[block] = -1;
                    dropped = true;
                }
            }

            if (!dropped)
            {
                for (var sector = 0; sector < owner.Length; sector++)
                {
                    owner[sector] = use[sector] > 0 ? owner[sector] : -1;
                }

                return;
            }
        }
    }

    private static IEnumerable<int> Sectors(ProsperoNapsSpan span)
    {
        var last = (int)((span.StoredOffset + span.CompressedLength - 1) / Sector);
        for (var sector = (int)(span.StoredOffset / Sector); sector <= last; sector++)
        {
            yield return sector;
        }
    }
}
