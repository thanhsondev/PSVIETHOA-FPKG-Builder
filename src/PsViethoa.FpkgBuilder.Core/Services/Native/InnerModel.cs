namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>Một tệp của ảnh PFS trong, theo thứ tự ghi.</summary>
/// <param name="Path">Đường dẫn trong gói, không có "/" đầu.</param>
/// <param name="Source">Tệp nguồn; null = nội dung nằm trong <paramref name="Data"/>.</param>
/// <param name="Executable">Module SELF (nhận theo nội dung như Publishing Tools): lưu nguyên, đứng trên sector 64 KiB riêng.</param>
public sealed record InnerFile(string Path, string? Source, byte[]? Data, long Length, int Chunk, bool Executable)
{
    /// <summary>Số thứ tự (AFID) của tệp; tệp rỗng nằm sau mọi tệp có dữ liệu.</summary>
    public uint Afid { get; set; }

    public long LogicalOffset { get; set; }

    /// <summary>Khối đầu tiên trong <see cref="InnerModel.Blocks"/>.</summary>
    public int FirstBlock { get; set; }
}

/// <summary>
/// Một khối tối đa 256 KiB của ảnh trong. <paramref name="Even"/> / <paramref name="Odd"/> là kiểu của hai nửa 128 KiB như bảng NAPS ghi: 0 không
/// có, 1 lưu nguyên hoặc chỉ mã hoá entropy, 4–7 Kraken.
/// </summary>
public sealed record InnerBlock(
    uint Afid,
    string Path,
    int Chunk,
    long LogicalOffset,
    int PlainSize,
    int StoredSize,
    int FirstPartSize,
    byte Even,
    byte Odd,
    bool Executable,
    byte[] PlainSha3,
    ulong InputChecksum,
    ulong RollingHash)
{
    public bool Raw => StoredSize == PlainSize;
}

/// <summary>Hình dạng nén khác của một khối (khối lấy lại từ gói gốc mang cỡ của gói gốc).</summary>
public sealed record BlockShape(int StoredSize, int FirstPartSize, byte Even, byte Odd, byte ShuffleIndex);

/// <summary>Mọi thứ của ảnh trong trừ vị trí vật lý.</summary>
public sealed class InnerModel
{
    public const int Sector = 0x10000;
    public const int Unit = 0x40000;
    public const int Half = 0x20000;

    /// <summary>Số "chunk" mà các bảng dùng cho phần đệm và metadata.</summary>
    public const int MetadataChunk = 1001;

    /// <summary>Các tệp có dữ liệu, theo AFID.</summary>
    public required IReadOnlyList<InnerFile> Files { get; init; }

    public required IReadOnlyList<InnerBlock> Blocks { get; init; }

    /// <summary>Vị trí logic của từng AFID, kể cả chỗ bỏ trống.</summary>
    public required IReadOnlyList<long> SlotOffsets { get; init; }

    /// <summary>Các AFID bỏ trống (mỗi chỗ chiếm 256 KiB logic).</summary>
    public required IReadOnlySet<int> Holes { get; init; }

    public required byte[] Metadata { get; init; }

    /// <summary>Metadata đã nén, các khối nối liền nhau.</summary>
    public required byte[] StoredMetadata { get; init; }

    public required IReadOnlyList<InnerBlock> MetadataBlocks { get; init; }

    public required long DataEnd { get; init; }

    public required long MetaBase { get; init; }

    /// <summary>Mức 0 (không nén): Publishing Tools lưu nguyên cả phần đệm toàn số 0.</summary>
    public required bool Uncompressed { get; init; }

    public required int EmptyFiles { get; init; }

    /// <summary>Số tệp ngoài sce_sys, kể cả tệp rỗng.</summary>
    public required int AppFiles { get; init; }

    public long LogicalSize => MetaBase + Metadata.Length;

    /// <summary>Số khối 256 KiB lấp khoảng trống giữa dữ liệu và metadata.</summary>
    public int PaddingBlocks => (int)((MetaBase - DataEnd + Unit - 1) / Unit);

    /// <summary>Hình dạng lưu trữ của một khối đệm.</summary>
    public (int Stored, int First, byte Even, byte Odd) PaddingShape(int index)
    {
        var size = PaddingSize(index);
        var odd = size > Half ? (byte)1 : (byte)0;
        return Uncompressed ? (size, Math.Min(size, Half), (byte)1, odd) : (8 + 8 * odd, 8, (byte)1, odd);
    }

    public int PaddingSize(int index) => (int)Math.Min(Unit, MetaBase - DataEnd - (long)index * Unit);

    public static long AlignSector(long value) => (value + Sector - 1) & ~(long)(Sector - 1);
}

/// <summary>Nội dung một khối đã biết trước lượt ghi (bản cập nhật quét nguồn trước để tìm khối gói gốc đã có).</summary>
/// <param name="Reuse">Khác null: gói gốc giữ khối này với hình dạng đó, không đọc cũng không nén lại.</param>
public sealed record KnownBlock(byte[] PlainSha3, ulong InputChecksum, ulong RollingHash, BlockShape? Reuse = null, long Offset = 0, int Size = 0);

/// <summary>
/// Chỗ của từng khối trong pfs_image.dat. Ba trường cuối chỉ dùng cho bản cập nhật: hình dạng nén khác của từng khối, số khối lưu trữ của từng
/// sector 64 KiB, và các lớp dữ liệu.
/// </summary>
public sealed record PhysicalPlan(
    long[] BlockOffsets,
    long BlockInfoOffset,
    long MetadataOffset,
    long ImageLength,
    BlockShape?[]? Shapes = null,
    uint[]? StorageBlocks = null,
    UpdateLayers? Layers = null)
{
    public int SectorCount => checked((int)(ImageLength / InnerModel.Sector));
}

/// <summary>Bản cập nhật: dữ liệu của ảnh nằm ở nhiều lớp (gói gốc, các lần cập nhật trước, lần này).</summary>
/// <param name="Layer">Số của lớp này; gói đầy đủ là 1.</param>
/// <param name="StorageTotal">Tổng số khối lưu trữ của mọi lớp.</param>
/// <param name="Locate">Vị trí trong ảnh → lớp giữ nó và vị trí trong dữ liệu của lớp đó.</param>
/// <param name="ClassOf">Hàng của bảng khối → giá trị "ibcl" lấy từ gói gốc; null = như gói đầy đủ.</param>
public sealed record UpdateLayers(int Layer, uint StorageTotal, Func<long, (int Layer, long Source)> Locate, Func<int, byte?> ClassOf);

/// <summary>Đoạn liền khối của ảnh thuộc một chunk PlayGo (vị trí tính từ đầu pfs_image.dat).</summary>
public readonly record struct ChunkExtent(int Chunk, long Offset, long Size);

/// <summary>Chỗ của một khối.</summary>
/// <param name="Image">Vị trí trong pfs_image.dat.</param>
/// <param name="File">Vị trí trong phần dữ liệu đang ghi; khác <paramref name="Image"/> khi chỉ ghi phần mới của bản cập nhật.</param>
/// <param name="Storage">Số khối lưu trữ của sector 64 KiB chứa đầu khối.</param>
/// <param name="Stored">false = nội dung đã có sẵn, không ghi gì.</param>
public readonly record struct BlockPlace(long Image, long File, uint Storage, bool Stored);

/// <summary>Xếp chỗ từng khối theo thứ tự ghi; bản cập nhật có cách xếp riêng. <see cref="BlockPlace.File"/> không bao giờ lùi.</summary>
public interface IBlockPlacer
{
    BlockPlace Place(InnerBlock block, int index);

    IReadOnlyList<ChunkExtent> Extents { get; }
}

/// <summary>
/// Luật xếp chỗ của Publishing Tools cho gói đầy đủ: theo thứ tự tệp, mỗi chunk PlayGo bắt đầu trên sector 64 KiB mới, một dãy module liền nhau
/// chiếm trọn sector của nó, khối trùng nội dung trong cùng chunk chỉ lưu một lần. Dùng được từng khối một nên gói được ghi thẳng, không qua tệp tạm.
/// </summary>
public sealed class SequentialPlacer : IBlockPlacer
{
    private readonly Dictionary<(ulong, ulong, ulong, ulong), long> _seen = [];
    private readonly List<ChunkExtent> _extents = [];
    private int _chunk = -1;
    private long _chunkStart;
    private bool _executable;

    /// <summary>Vị trí ghi kế tiếp.</summary>
    public long Position { get; private set; }

    public IReadOnlyList<ChunkExtent> Extents => _extents;

    public BlockPlace Place(InnerBlock block, int index)
    {
        if (block.Chunk != _chunk)
        {
            CloseChunk();
            _chunk = block.Chunk;
            _chunkStart = Position;
            _executable = false;
            _seen.Clear();
        }

        if (block.Executable != _executable)
        {
            Position = InnerModel.AlignSector(Position);
            _executable = block.Executable;
        }

        var key = Key(block.PlainSha3);
        if (!block.Executable && _seen.TryGetValue(key, out var existing))
        {
            return At(existing, false);
        }

        var offset = Position;
        Position += block.StoredSize;
        if (!block.Executable)
        {
            _seen.Add(key, offset);
        }

        return At(offset, true);

        static BlockPlace At(long offset, bool stored) => new(offset, offset, (uint)(offset / InnerModel.Sector), stored);
    }

    /// <summary>Hết dữ liệu: chỗ của bảng đệm và metadata.</summary>
    public (long BlockInfo, long Metadata, long Length) Finish(InnerModel model)
    {
        CloseChunk();
        var blockInfo = Position;
        var metadata = InnerModel.AlignSector(blockInfo + NapsTables.PaddingBytes(model).Length);
        return (blockInfo, metadata, InnerModel.AlignSector(metadata + model.StoredMetadata.Length));
    }

    private void CloseChunk()
    {
        Position = InnerModel.AlignSector(Position);
        if (_chunk >= 0 && Position > _chunkStart)
        {
            _extents.Add(new ChunkExtent(_chunk, _chunkStart, Position - _chunkStart));
        }
    }

    internal static (ulong, ulong, ulong, ulong) Key(byte[] digest) =>
        (BitConverter.ToUInt64(digest, 0), BitConverter.ToUInt64(digest, 8), BitConverter.ToUInt64(digest, 16), BitConverter.ToUInt64(digest, 24));
}
