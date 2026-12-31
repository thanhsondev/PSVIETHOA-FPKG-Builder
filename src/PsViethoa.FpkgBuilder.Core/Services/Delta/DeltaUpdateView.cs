using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.Win32.SafeHandles;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>Đọc một gói "chỉ update" (magic LIH): bảng ghép và vị trí các phần.</summary>
public sealed class DeltaUpdateView : IDisposable
{
    private const int Block = DeltaPackageImage.Block;

    private readonly SafeFileHandle _handle;
    private readonly bool _owns;

    private DeltaUpdateView(SafeFileHandle handle, bool ownsHandle)
    {
        _handle = handle;
        _owns = ownsHandle;
        var header = Read(0, 0x60);
        if (!IsUpdate(header))
        {
            throw new InvalidDataException("Not a PS5 update package.");
        }

        TailOffset = Long(header, 0x30);
        ContainerLength = Long(header, 0x38);
        var supplementOffset = Long(header, 0x40);
        var supplementLength = Long(header, 0x48);
        var length = RandomAccess.GetLength(handle);
        if (TailOffset < 2 * Block || ContainerLength <= 0 || supplementLength <= 0 || supplementOffset != TailOffset + ContainerLength || supplementOffset + supplementLength != length || Long(header, 0x18) != length)
        {
            throw new InvalidDataException("The update package is incomplete.");
        }

        TailLength = ContainerLength + supplementLength;
        Container = Read(TailOffset, checked((int)ContainerLength));
        using var archive = new ZipArchive(new MemoryStream(Read(supplementOffset, checked((int)supplementLength))), ZipArchiveMode.Read);
        Table = DeltaRelocation.ReadTable(Member("common/update-relocinfo.dat"));
        TargetTable = Member("common/target-relocinfo.dat");
        OriginTable = Member("common/origin-relocinfo.dat");
        TargetDigest = TargetTable.Length >= 0x180 ? TargetTable.AsSpan(0x160, 32).ToArray() : throw new InvalidDataException("The update package does not name the state it was made for.");

        byte[] Member(string name)
        {
            using var stream = (archive.GetEntry(name) ?? throw new InvalidDataException($"The update package has no {name}.")).Open();
            using var data = new MemoryStream();
            stream.CopyTo(data);
            return data.ToArray();
        }
    }

    /// <summary>Tệp <c>common/target-relocinfo.dat</c>: các khối so với trạng thái ngay trước.</summary>
    public byte[] TargetTable { get; }

    /// <summary>Tệp <c>common/origin-relocinfo.dat</c>: các khối so với gói gốc đầu tiên.</summary>
    public byte[] OriginTable { get; }

    /// <summary>Một số cho mỗi khối 64 KiB của gói đầy đủ; xem <see cref="DeltaRelocation"/>.</summary>
    public uint[] Table { get; }

    /// <summary>Nơi CNT (rồi SI) bắt đầu.</summary>
    public long TailOffset { get; }

    public long TailLength { get; }

    /// <summary>CNT của bản mới, đủ mọi mục (param.json, icon0…).</summary>
    public byte[] Container { get; }

    /// <summary>SHA3-256 của superblock ngoài của trạng thái mà bản cập nhật đứng trên.</summary>
    public byte[] TargetDigest { get; }

    public long ContainerLength { get; }

    /// <summary>Độ dài của gói đầy đủ ghép từ gói trước và tệp này.</summary>
    public long FullLength => (long)Table.Length * Block + TailLength;

    public static bool IsUpdate(ReadOnlySpan<byte> header) => header.Length >= 4 && header[0] == 0x7F && header[1..4].SequenceEqual("LIH"u8);

    public static bool IsUpdateFile(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        return stream.ReadAtLeast(header, 4, false) == 4 && IsUpdate(header);
    }

    public static DeltaUpdateView Open(string path) => Open(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read), true);

    internal static DeltaUpdateView Open(SafeFileHandle handle, bool ownsHandle)
    {
        try
        {
            return new DeltaUpdateView(handle, ownsHandle);
        }
        catch
        {
            if (ownsHandle)
            {
                handle.Dispose();
            }

            throw;
        }
    }

    public void Dispose()
    {
        if (_owns)
        {
            _handle.Dispose();
        }
    }

    internal byte[] Read(long offset, int size)
    {
        var data = new byte[size];
        for (var done = 0; done < size;)
        {
            var read = RandomAccess.Read(_handle, data.AsSpan(done), offset + done);
            done += read > 0 ? read : throw new InvalidDataException("The update package is incomplete.");
        }

        return data;
    }

    /// <summary>Vùng SI (kho ZIP) của bản mới.</summary>
    internal byte[] ReadSupplement() => Read(TailOffset + ContainerLength, checked((int)(TailLength - ContainerLength)));

    private static long Long(byte[] data, int offset) => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset));
}
