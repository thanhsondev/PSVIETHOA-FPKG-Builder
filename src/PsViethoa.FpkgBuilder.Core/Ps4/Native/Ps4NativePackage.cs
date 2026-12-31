using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LibOrbisPkg.Util;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Đọc một gói giả bằng passcode: header, bảng mục, PFS ngoài và bảng nén, cho kiểm tra gói và so với base. Đọc song song được: mỗi luồng truyền
/// <see cref="Ps4Xts"/> của mình. Tệp chỉ mở để đọc.
/// </summary>
internal sealed class Ps4NativePackage : IDisposable
{
    public const int BlockSize = Ps4InnerImage.BlockSize;

    internal readonly record struct MetaEntry(uint Id, uint Flags1, long Offset, long Size);

    public Ps4NativePackage(string path, string passcode)
    {
        Handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Length = RandomAccess.GetLength(Handle);
            Header = ReadRaw(0, 0x2000);
            if (!Header.AsSpan(0, 4).SequenceEqual((ReadOnlySpan<byte>)[0x7F, 0x43, 0x4E, 0x54]))
            {
                throw Damaged("magic");
            }

            var count = (int)U32(0x10);
            var table = ReadRaw(U32(0x18), checked(count * 32));
            Entries = Enumerable.Range(0, count).Select(i => new MetaEntry(Read32(table, 32 * i), Read32(table, 32 * i + 8), Read32(table, 32 * i + 16), Read32(table, 32 * i + 20))).ToArray();
            PfsOffset = U64(0x410);
            PfsSize = U64(0x418);
            if (PfsSize == 0)
            {
                Keys = null!;
                BlockOffsets = [];
                Super = Inodes = [];
                return;
            }

            if (PfsOffset + PfsSize > Length || PfsSize % BlockSize != 0)
            {
                throw Damaged("pfs");
            }

            Super = ReadRaw(PfsOffset, BlockSize);
            var ekpfs = Crypto.ComputeKeys(Encoding.ASCII.GetString(Header, 0x40, 36), passcode, 1);
            Keys = new Ps4OuterKeys(ekpfs, Super[0x370..0x380], (U64(0x408) & 0x2000000000000000) != 0);
            using var cipher = new Ps4Xts(Keys);
            Inodes = ReadBlock(1, cipher);
            var inode = Inodes.AsSpan(3 * 0x2C8);
            DataLength = BinaryPrimitives.ReadInt64LittleEndian(inode[8..]);
            PlainLength = BinaryPrimitives.ReadInt64LittleEndian(inode[16..]);
            DataBlock = BinaryPrimitives.ReadInt32LittleEndian(inode[(0x64 + 32)..]);
            if (BinaryPrimitives.ReadInt32LittleEndian(Super.AsSpan(8)) != 20130315 || DataBlock < 5 || DataLength <= 0 || DataBlock * BlockSize + DataLength > PfsSize || PlainLength % BlockSize != 0)
            {
                throw Damaged("pfs_image.dat");
            }

            var head = new byte[0x400];
            ReadImage(0, head, cipher);
            var blocks = PlainLength / BlockSize;
            var tableAt = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(24));
            if (!head.AsSpan(0, 4).SequenceEqual("PFSC"u8) || tableAt < 0x30 || tableAt + 8 * (blocks + 1) > DataLength)
            {
                throw Damaged("PFSC");
            }

            var offsets = new byte[checked(8 * (blocks + 1))];
            ReadImage(tableAt, offsets, cipher);
            BlockOffsets = new long[blocks + 1];
            for (var i = 0; i <= blocks; i++)
            {
                BlockOffsets[i] = BinaryPrimitives.ReadInt64LittleEndian(offsets.AsSpan(8 * i));
                if (BlockOffsets[i] > DataLength || (i > 0 && BlockOffsets[i] - BlockOffsets[i - 1] is < 0 or > BlockSize))
                {
                    throw Damaged("PFSC");
                }
            }
        }
        catch
        {
            Handle.Dispose();
            throw;
        }
    }

    public SafeFileHandle Handle { get; }

    public long Length { get; }

    public byte[] Header { get; }

    public MetaEntry[] Entries { get; }

    public long PfsOffset { get; }

    public long PfsSize { get; }

    public Ps4OuterKeys Keys { get; }

    public byte[] Super { get; }

    /// <summary>Khối inode của PFS ngoài.</summary>
    public byte[] Inodes { get; }

    /// <summary>Khối đầu của pfs_image.dat trong PFS ngoài.</summary>
    public long DataBlock { get; }

    /// <summary>Dung lượng pfs_image.dat đã nén, và của ảnh khi giải nén.</summary>
    public long DataLength { get; }

    public long PlainLength { get; }

    /// <summary>Vị trí từng khối nén trong pfs_image.dat.</summary>
    public long[] BlockOffsets { get; }

    public uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(at));

    public long U64(int at) => BinaryPrimitives.ReadInt64BigEndian(Header.AsSpan(at));

    private static uint Read32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));

    public static InvalidDataException Damaged(string part) => new(Loc.F("Ps4.Native.PackageDamaged", part));

    public byte[] ReadRaw(long offset, int length)
    {
        var data = new byte[length];
        ReadRaw(offset, data);
        return data;
    }

    public void ReadRaw(long offset, Span<byte> target)
    {
        while (target.Length > 0)
        {
            var read = RandomAccess.Read(Handle, target, offset);
            if (read <= 0)
            {
                throw Damaged("length");
            }

            offset += read;
            target = target[read..];
        }
    }

    /// <summary>Một khối PFS ngoài đã giải mã.</summary>
    public byte[] ReadBlock(long number, Ps4Xts cipher)
    {
        var data = ReadRaw(PfsOffset + number * BlockSize, BlockSize);
        cipher.DecryptBlock(data, (ulong)number * 16);
        return data;
    }

    /// <summary>Đọc pfs_image.dat (còn nén) tại một vị trí bất kỳ.</summary>
    public void ReadImage(long offset, Span<byte> target, Ps4Xts cipher)
    {
        var first = offset / BlockSize;
        var last = (offset + target.Length + BlockSize - 1) / BlockSize;
        var data = ReadRaw(PfsOffset + (DataBlock + first) * BlockSize, checked((int)((last - first) * BlockSize)));
        for (var i = 0; i < last - first; i++)
        {
            cipher.DecryptBlock(data.AsSpan(i * BlockSize, BlockSize), (ulong)(DataBlock + first + i) * 16);
        }

        data.AsSpan((int)(offset - first * BlockSize), target.Length).CopyTo(target);
    }

    public void Dispose() => Handle.Dispose();
}
