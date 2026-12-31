using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Tệp chạy của PS4: nhận ELF / SELF, đọc phiên bản SDK (khối phiên bản cuối tệp) và gói ELF trần thành SELF giả như Publishing Tools làm khi đóng
/// gói. Không có chữ ký thật nào ở đây: phần chữ ký của SELF giả toàn byte 0.
/// </summary>
internal static class Ps4SelfFile
{
    public const uint SelfMagic = 0x1D3D154F;
    private const uint ElfMagic = 0x464C457F;
    private const uint TypeLoad = 1;
    private const uint TypeDynamicData = 0x61000000;
    private const uint TypeRelro = 0x61000010;
    private const uint TypeComment = 0x6FFFFF00;
    private const uint TypeVersion = 0x6FFFFF01;
    private const int BlockSize = 0x4000;

    public enum Kind
    {
        Other,
        Elf,
        Self,
    }

    private readonly record struct Segment(uint Type, long Offset, long FileSize, int Index);

    /// <summary>Loại tệp theo 64 byte đầu.</summary>
    public static Kind Identify(ReadOnlySpan<byte> head)
    {
        if (head.Length < 4)
        {
            return Kind.Other;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(head);
        if (magic == SelfMagic)
        {
            return Kind.Self;
        }

        return magic == ElfMagic ? Kind.Elf : Kind.Other;
    }

    /// <summary>Chỉ ELF của PS4 gói được thành SELF giả; ELF của máy khác (PS2, Linux…) khiến Publishing Tools dừng.</summary>
    public static bool CanConvert(ReadOnlySpan<byte> elf)
    {
        try
        {
            if (elf.Length < 0x40 || elf[4] != 2 || elf[5] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(elf[18..]) != 62 ||
                BinaryPrimitives.ReadUInt16LittleEndian(elf[16..]) is not (0xFE00 or 0xFE10 or 0xFE18) || BinaryPrimitives.ReadUInt16LittleEndian(elf[54..]) != 0x38)
            {
                return false;
            }

            var segments = Segments(elf);
            foreach (var segment in segments)
            {
                if (segment.Offset < 0 || segment.FileSize < 0 || segment.Offset > elf.Length - segment.FileSize)
                {
                    return false;
                }
            }

            return segments.Any(s => s.Type == TypeLoad);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    private static List<Segment> Segments(ReadOnlySpan<byte> elf)
    {
        var table = checked((int)BinaryPrimitives.ReadInt64LittleEndian(elf[32..]));
        var size = BinaryPrimitives.ReadUInt16LittleEndian(elf[54..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(elf[56..]);
        var segments = new List<Segment>(count);
        for (var i = 0; i < count; i++)
        {
            var row = elf[(table + i * size)..];
            segments.Add(new Segment(BinaryPrimitives.ReadUInt32LittleEndian(row), BinaryPrimitives.ReadInt64LittleEndian(row[8..]),
                BinaryPrimitives.ReadInt64LittleEndian(row[32..]), i));
        }

        return segments;
    }

    /// <summary>Phiên bản SDK cao nhất ghi trong tệp (0xMMmmrrrr), 0 nếu tệp không mang phiên bản.</summary>
    public static uint SdkVersion(ReadOnlySpan<byte> data)
    {
        try
        {
            var kind = Identify(data);
            if (kind == Kind.Other || data.Length < 0x40)
            {
                return 0;
            }

            var elf = data;
            if (kind == Kind.Self)
            {
                elf = data[(0x20 + 0x20 * BinaryPrimitives.ReadUInt16LittleEndian(data[0x18..]))..];
            }

            var version = Segments(elf).FirstOrDefault(s => s.Type == TypeVersion);
            if (version.FileSize <= 0)
            {
                return 0;
            }

            // SELF: khối phiên bản nằm ngay sau phần có kích thước ghi trong header; ELF: theo vị trí của segment.
            var start = kind == Kind.Self ? BinaryPrimitives.ReadInt64LittleEndian(data[0x10..]) : version.Offset;
            var blob = data.Slice(checked((int)start), checked((int)Math.Min(version.FileSize, data.Length - start)));
            uint highest = 0;
            while (blob.Length > 0)
            {
                int length = blob[0];
                if (length < 5 || blob.Length < 1 + length)
                {
                    break;
                }

                highest = Math.Max(highest, BinaryPrimitives.ReadUInt32BigEndian(blob[(1 + length - 4)..]));
                blob = blob[(1 + length)..];
            }

            return highest;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException)
        {
            return 0;
        }
    }

    /// <summary>
    /// ELF → SELF giả: mỗi segment nạp vào bộ nhớ thành hai mục (bảng băm trống rồi dữ liệu), sau đó là header mở rộng, khối phiên bản ở cuối.
    /// </summary>
    public static byte[] MakeFakeSelf(byte[] elf)
    {
        var all = Segments(elf);
        var kept = all.Where(s => s.Type is TypeLoad or TypeRelro or TypeDynamicData or TypeComment && s.FileSize > 0).ToArray();
        var programs = all.Count;
        var entries = kept.Length * 2;
        var elfAt = 0x20 + 0x20 * entries;
        var extendedAt = (elfAt + 0x40 + 0x38 * programs + 15) & ~15;
        var headerSize = extendedAt + 0x40 + 0x30;
        var metadataSize = entries * 0x50 + 0x50 + 0x100;
        long position = headerSize + metadataSize;
        var layout = new List<(Segment Segment, long HashAt, long HashSize, long DataAt)>();
        foreach (var segment in kept)
        {
            var hashSize = (segment.FileSize + BlockSize - 1) / BlockSize * 0x20;
            var hashAt = position;
            position = (position + hashSize + 15) & ~15L;
            layout.Add((segment, hashAt, hashSize, position));
            position = (position + segment.FileSize + 15) & ~15L;
        }

        var version = all.FirstOrDefault(s => s.Type == TypeVersion);
        var versionSize = version.Type == TypeVersion && version.Offset + version.FileSize <= elf.Length ? version.FileSize : 0;
        var output = new byte[checked((int)(position + versionSize))];
        BinaryPrimitives.WriteUInt32LittleEndian(output, SelfMagic);
        new byte[] { 0x00, 0x01, 0x01, 0x12, 0x01, 0x01, 0x00, 0x00 }.CopyTo(output, 4);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x0C), (ushort)headerSize);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x0E), (ushort)metadataSize);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(0x10), position);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x18), (ushort)entries);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x1A), 0x22);
        var row = 0x20;
        void Entry(ulong flags, long offset, long size)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(row), flags);
            BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(row + 8), offset);
            BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(row + 16), size);
            BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(row + 24), size);
            row += 0x20;
        }

        for (var i = 0; i < layout.Count; i++)
        {
            var (segment, hashAt, hashSize, dataAt) = layout[i];
            Entry(0x10004UL | (ulong)(2 * i + 1) << 20, hashAt, hashSize);
            Entry(0x2804UL | (ulong)segment.Index << 20, dataAt, segment.FileSize);
            elf.AsSpan(checked((int)segment.Offset), checked((int)segment.FileSize)).CopyTo(output.AsSpan((int)dataAt));
        }

        var table = checked((int)BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(32)));
        elf.AsSpan(0, 0x40).CopyTo(output.AsSpan(elfAt));
        elf.AsSpan(table, 0x38 * programs).CopyTo(output.AsSpan(elfAt + 0x40));
        output[extendedAt] = (byte)(BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(16)) == 0xFE18 ? 2 : 1); // thư viện / chương trình
        output[extendedAt + 7] = 0x31;
        output[extendedAt + 8] = 1;
        SHA256.HashData(elf, output.AsSpan(extendedAt + 0x20, 32));
        output[extendedAt + 0x40] = 3;
        output[headerSize + entries * 0x50 + 0x32] = 1;
        elf.AsSpan(checked((int)version.Offset), checked((int)versionSize)).CopyTo(output.AsSpan((int)position));
        return output;
    }
}
