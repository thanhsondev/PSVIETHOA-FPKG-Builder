using System.Buffers.Binary;
using LibProsperoPkg.PFS.Compression;
using LibProsperoPkg.PKG;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>Một đoạn liền khối của gói mà PlayGo gán cho cùng một tập chunk (vị trí tính từ đầu tệp gói, kể cả khối FIH).</summary>
public readonly record struct DeltaPlayGoExtent(long Offset, long Size, string Chunks);

/// <summary>
/// Gói FIH dạng rõ (PLAINTEXT_NOAUTH) mở chỉ để đọc: header FIH, ảnh PFS trong, bảng bố cục NAPS, CNT và vùng SI. Đọc được gói của Publishing
/// Tools lẫn của engine .NET vì chỉ dựa vào <c>naps_pkg_layout.dat</c> (không mã hoá), không cần <c>naps_meta_18.dat</c>.
/// </summary>
public sealed class DeltaPackageImage : IDisposable
{
    public const int Block = 0x10000;

    private readonly DeltaPackageStack _stack;

    private DeltaPackageImage(DeltaPackageStack stack)
    {
        _stack = stack;
        var path = stack.BasePath;
        Fih = Read(0, Block);
        if (Fih[0] != 0x7F || !Fih.AsSpan(1, 3).SequenceEqual("FIH"u8))
        {
            throw new InvalidDataException("Not a finalized (FIH) package: " + path);
        }

        PfsOffset = Long(0x10);
        PfsSize = Long(0x18);
        SuperblockOffset = Long(0x20);
        CntOffset = Long(0x58);
        InnerBlocks = (int)BinaryPrimitives.ReadUInt32LittleEndian(Fih.AsSpan(0x90));
        // Gói gốc có thể do engine khác tạo nên để thư viện tìm bảng bố cục; sau một bản cập nhật thì FIH luôn chỉ đúng chỗ.
        Naps = stack.Paths.Count == 1
            ? ProsperoPackageArchive.ReadPlaintextNapsLayout(path)
            : ProsperoNapsLayout.Parse(Read((InnerBlocks + 1L) * Block, checked((int)Long(0xA8))));
        Spans = ProsperoNapsImage.BuildPlan(Naps).Spans;
        var header = Read(CntOffset, 0x5A0);
        var cntSize = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(0x4B8));
        Cnt = Read(CntOffset, checked((int)cntSize));
        Entries = DeltaCnt.ParseEntries(Cnt);
        SupplementOffset = CntOffset + cntSize;
        PlayGo = ReadPlayGoExtents(Entries.First(entry => entry.Id == DeltaCnt.PlayGoChunkDat).Data);
        if (PfsOffset != Block || PfsSize % Block != 0 || CntOffset != Block + PfsSize || Naps.Counts.NumOuterBlocks != InnerBlocks)
        {
            throw new InvalidDataException("Unexpected package geometry: " + path);
        }
    }

    /// <summary>Đường dẫn của gói gốc.</summary>
    public string Path => _stack.BasePath;

    public DeltaPackageStack Stack => _stack;

    public long Length => _stack.Length;

    public byte[] Fih { get; }

    public long PfsOffset { get; }

    public long PfsSize { get; }

    public long SuperblockOffset { get; }

    public long CntOffset { get; }

    public long SupplementOffset { get; }

    /// <summary>Số khối 64 KiB của pfs_image.dat (ảnh PFS trong đã nén).</summary>
    public int InnerBlocks { get; }

    public NapsLayoutDocument Naps { get; }

    public IReadOnlyList<ProsperoNapsSpan> Spans { get; }

    public byte[] Cnt { get; }

    public IReadOnlyList<DeltaCntEntry> Entries { get; }

    public IReadOnlyList<DeltaPlayGoExtent> PlayGo { get; }

    /// <summary>SHA3-256 của khối superblock ngoài: thứ mà bản cập nhật dùng để chỉ đúng gói gốc.</summary>
    public byte[] Digest => Fih.AsSpan(0x30, 32).ToArray();

    /// <summary>contentVersion dạng gói BCD như FIH ghi (01.007.000 → 0x01007000).</summary>
    public uint PackedVersion => BinaryPrimitives.ReadUInt32LittleEndian(Fih.AsSpan(0x9C));

    /// <summary>Số khối 64 KiB từ đầu tệp tới trước CNT (khối FIH + PFS ngoài).</summary>
    public int ImageBlocks => checked((int)(CntOffset / Block));

    public static DeltaPackageImage Open(string path, IReadOnlyCollection<string>? updates = null)
    {
        var stack = DeltaPackageStack.Open(path, updates);
        try
        {
            return new DeltaPackageImage(stack);
        }
        catch
        {
            stack.Dispose();
            throw;
        }
    }

    public byte[] Entry(uint id) => Entries.First(entry => entry.Id == id).Data;

    /// <summary>Tập chunk PlayGo của một khối ảnh trong ("0", "3,7"…).</summary>
    public string ChunksOfInnerBlock(int block)
    {
        var offset = PfsOffset + (long)block * Block;
        foreach (var extent in PlayGo)
        {
            if (offset >= extent.Offset && offset < extent.Offset + extent.Size)
            {
                return extent.Chunks;
            }
        }

        return "0";
    }

    /// <summary>Luồng mới (độc lập, an toàn cho từng luồng xử lý) trên pfs_image.dat.</summary>
    public Stream OpenInner() => new DeltaWindowStream(new BufferedStream(_stack.OpenStream(), 1 << 20), PfsOffset, (long)InnerBlocks * Block);

    public byte[] Read(long offset, int size) => _stack.Read(offset, size);

    public void Dispose() => _stack.Dispose();

    private long Long(int offset) => checked((long)BinaryPrimitives.ReadUInt64LittleEndian(Fih.AsSpan(offset)));

    private static List<DeltaPlayGoExtent> ReadPlayGoExtents(byte[] data)
    {
        var sections = DeltaPlayGo.ReadSections(data);
        var count = sections[3].Length / 16;
        var chunks = Enumerable.Range(0, count).Select(_ => new SortedSet<int>()).ToArray();
        for (var chunk = 0; chunk < sections[0].Length / 32; chunk++)
        {
            var references = BinaryPrimitives.ReadUInt16LittleEndian(sections[0].AsSpan(chunk * 32 + 4));
            var start = (int)BinaryPrimitives.ReadUInt32LittleEndian(sections[0].AsSpan(chunk * 32 + 24));
            for (var index = 0; index < references; index++)
            {
                chunks[BinaryPrimitives.ReadUInt32LittleEndian(sections[1].AsSpan(start + index * 4))].Add(chunk);
            }
        }

        return Enumerable.Range(0, count).Select(index => new DeltaPlayGoExtent(
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sections[3].AsSpan(index * 16)),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sections[3].AsSpan(index * 16 + 8)),
            string.Join(',', chunks[index]))).ToList();
    }
}

/// <summary>Cửa sổ chỉ đọc trên một luồng khác (sở hữu luồng đó).</summary>
internal sealed class DeltaWindowStream(Stream inner, long start, long length) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var size = (int)Math.Min(buffer.Length, Math.Max(0, length - _position));
        if (size == 0)
        {
            return 0;
        }

        if (inner.Position != start + _position)
        {
            inner.Position = start + _position;
        }

        var read = inner.Read(buffer[..size]);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => _position = offset + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? _position : length);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
