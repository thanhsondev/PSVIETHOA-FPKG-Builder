using System.Buffers.Binary;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>Một đoạn khối liền nhau của ảnh trong thuộc về một nhóm chunk PlayGo.</summary>
public readonly record struct DeltaBlockRange(int Chunk, int Start, int Count);

/// <summary>
/// Bảng chuyển chỗ của bản cập nhật. Mỗi khối 64 KiB của gói mới (tính từ đầu tệp) có một số 32 bit: 4 bit cao là nguồn (0 = gói gốc, 1 = tệp cập
/// nhật), 28 bit thấp là số khối trong nguồn đó. Bốn tệp RLC và tệp RIS trong vùng SI là cùng một bảng nhìn từ các phía khác nhau.
/// </summary>
public static class DeltaRelocation
{
    public const uint FromUpdate = 0x10000000;

    /// <summary>Khối không có mặt trong góc nhìn của bảng.</summary>
    public const uint Hole = 0xFFFFFFFF;

    private const int TableOffset = 0x1000;
    private const uint FormatDate = 0x20221019;

    public enum Kind
    {
        /// <summary>Khối nào còn lấy từ gói gốc đầu tiên.</summary>
        Origin,

        /// <summary>Khối nào lấy từ trạng thái ngay trước bản cập nhật; bằng Origin khi đứng thẳng trên gói gốc.</summary>
        Target,

        /// <summary>Khối nào nằm trong tệp cập nhật.</summary>
        Gathered,

        /// <summary>Bảng máy dùng để ghép: gói trước hoặc tệp cập nhật.</summary>
        Update,
    }

    /// <summary>Một gói được nhắc tới trong các bảng.</summary>
    public readonly record struct Stamp(uint Version, int Blocks, byte[] Digest);

    /// <summary>Một trạng thái trước đây của game và các khối còn lấy được từ nó.</summary>
    public sealed record State(Stamp Stamp, uint[] Table);

    /// <summary>Bảng ghép cùng những gì mọi tệp chuyển chỗ ghi lại.</summary>
    /// <param name="Table">Một số cho mỗi khối của gói mới, tính cả khối FIH.</param>
    /// <param name="OriginTable">Cùng thứ tự: số khối trong gói gốc đầu tiên, hoặc <see cref="Hole"/>.</param>
    /// <param name="Generation">1 = đứng trên gói gốc, 2 = trên một bản cập nhật, …</param>
    /// <param name="Between">Các trạng thái nằm giữa gói gốc và trạng thái ngay trước, từ cũ tới mới (có từ thế hệ 3), cùng thứ tự khối như <paramref name="Table"/>.</param>
    public sealed record Map(Stamp New, Stamp Origin, Stamp Target, uint[] Table, uint[] OriginTable, int Generation, int InnerBlocks, int UpdateBlocks, IReadOnlyList<State> Between)
    {
        public int Reused => Table.Count(value => value < FromUpdate);

        public int ReusedFromOrigin => OriginTable.Count(value => value != Hole);
    }

    public static uint[] ReadTable(byte[] data)
    {
        var offset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x20));
        var table = new uint[BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x24)) / 4];
        for (var index = 0; index < table.Length; index++)
        {
            table[index] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + index * 4));
        }

        return table;
    }

    /// <summary>Các bảng trong etc/relocinfoset.dat: gói gốc, rồi từng trạng thái cho tới trạng thái ngay trước.</summary>
    public static IReadOnlyList<State> ReadSet(byte[] data)
    {
        var rows = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x28));
        return Enumerable.Range(0, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x14))).Select(index =>
        {
            var row = data.AsSpan(rows + index * 0x40);
            var table = data.AsSpan(BinaryPrimitives.ReadInt32LittleEndian(row[0x10..]), BinaryPrimitives.ReadInt32LittleEndian(row[0x18..])).ToArray();
            return new State(
                new Stamp(BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(0x140)), BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(0x144)), table.AsSpan(0x160, 32).ToArray()),
                ReadTable(table));
        }).ToList();
    }

    public static byte[] BuildTable(Kind kind, Map map) => BuildTable(kind, map, null, 0);

    /// <param name="between">Bảng của một trạng thái nằm giữa, cách bản mới <paramref name="steps"/> bước; null = theo <paramref name="kind"/>.</param>
    private static byte[] BuildTable(Kind kind, Map map, State? between, int steps)
    {
        var values = between?.Table ?? kind switch
        {
            Kind.Origin => map.OriginTable,
            Kind.Target => map.Table.Select(value => value >= FromUpdate ? Hole : value).ToArray(),
            Kind.Gathered => map.Table.Select(value => value >= FromUpdate ? value & ~FromUpdate : Hole).ToArray(),
            _ => map.Table,
        };
        var data = new byte[TableOffset + values.Length * 4];
        data[0] = 0x7F;
        "RLC"u8.CopyTo(data.AsSpan(1));
        W16(data, 4, kind switch { Kind.Gathered => 1, Kind.Update => 2, _ => 0 });
        W16(data, 6, 1);
        W32(data, 0x10, DeltaPackageImage.Block);
        W32(data, 0x14, (uint)values.Length);
        W32(data, 0x18, (uint)data.Length);
        W32(data, 0x1C, FormatDate);
        W32(data, 0x20, TableOffset);
        W32(data, 0x24, (uint)values.Length * 4);
        map.Origin.Digest.CopyTo(data, 0xA0);
        Put(0x100, map.New);
        switch (kind)
        {
            case Kind.Origin or Kind.Target:
                W32(data, 0x30, (uint)map.Generation);
                W32(data, 0x34, between != null ? (uint)steps : kind == Kind.Origin ? (uint)map.Generation : 1);
                W32(data, 0x38, (uint)values.Count(value => value != Hole));
                W32(data, 0x3C, (uint)map.InnerBlocks);
                Put(0x140, between?.Stamp ?? (kind == Kind.Origin ? map.Origin : map.Target));
                break;
            case Kind.Gathered:
                W32(data, 0x28, (uint)map.UpdateBlocks);
                break;
            default:
                W32(data, 0x2C, 2);
                W32(data, 0xC0, (uint)map.Reused);
                W32(data, 0xC4, (uint)(map.Table.Length - map.Reused));
                Put(0x140, map.Target);
                break;
        }

        for (var index = 0; index < values.Length; index++)
        {
            W32(data, TableOffset + index * 4, values[index]);
        }

        return data;

        void Put(int offset, Stamp stamp)
        {
            W32(data, offset, stamp.Version);
            W32(data, offset + 4, (uint)stamp.Blocks);
            stamp.Digest.CopyTo(data, offset + 0x20);
        }
    }

    /// <summary>
    /// etc/relocinfoset.dat: một bảng cho mỗi trạng thái trước đây (gói gốc đầu tiên, …, trạng thái ngay trước) kèm SHA3-256, rồi ba bản đồ bit; chỉ bản đầu có dữ liệu: khối nào không nằm trong
    /// tệp cập nhật.
    /// </summary>
    public static byte[] BuildSet(Map map, byte[] origin, byte[] target)
    {
        const int SetOffset = 0x400, SetSize = 0x40;
        List<(uint Version, byte[] Table)> tables = [(map.Origin.Version, origin)];
        tables.AddRange(map.Between.Select((state, index) => (state.Stamp.Version, BuildTable(Kind.Target, map, state, map.Between.Count + 1 - index))));
        if (map.Generation > 1)
        {
            tables.Add((map.Target.Version, target));
        }

        var bitmapBytes = (map.Table.Length + 63) / 64 * 8;
        var bitmaps = new byte[8 + 3 * (8 + bitmapBytes)];
        bitmaps[0] = 0x7F;
        "bmp"u8.CopyTo(bitmaps.AsSpan(1));
        W32(bitmaps, 4, 3);
        for (var index = 0; index < 3; index++)
        {
            var start = 8 + index * (8 + bitmapBytes);
            bitmaps[start] = 0x7F;
            "bit"u8.CopyTo(bitmaps.AsSpan(start + 1));
            W32(bitmaps, start + 4, (uint)map.Table.Length);
        }

        for (var index = 0; index < map.Table.Length; index++)
        {
            if (map.Table[index] < FromUpdate)
            {
                bitmaps[16 + index / 8] |= (byte)(1 << (index % 8));
            }
        }

        var tableOffset = SetOffset + SetSize * tables.Count;
        var bitmapOffset = tables.Aggregate(tableOffset, (offset, item) => offset + ((item.Table.Length + 15) & ~15));
        var data = new byte[bitmapOffset + bitmaps.Length];
        data[0] = 0x7F;
        "RIS"u8.CopyTo(data.AsSpan(1));
        W16(data, 6, 1);
        W32(data, 0x10, DeltaPackageImage.Block);
        W32(data, 0x14, (uint)tables.Count);
        W32(data, 0x1C, FormatDate);
        W32(data, 0x20, (uint)data.Length);
        W32(data, 0x28, SetOffset);
        W32(data, 0x2C, (uint)(tableOffset - SetOffset));
        W32(data, 0x30, (uint)tableOffset);
        W32(data, 0x38, (uint)(bitmapOffset - tableOffset));
        W32(data, 0x40, (uint)bitmapOffset);
        W32(data, 0x48, (uint)bitmaps.Length);
        W32(data, 0x80, map.New.Version);
        W32(data, 0x84, (uint)map.New.Blocks);
        map.New.Digest.CopyTo(data, 0xA0);
        map.Origin.Digest.CopyTo(data, 0xC0);
        var cursor = tableOffset;
        for (var index = 0; index < tables.Count; index++)
        {
            var (version, table) = tables[index];
            var row = SetOffset + index * SetSize;
            W32(data, row, map.New.Version);
            W32(data, row + 4, version);
            W32(data, row + 0x10, (uint)cursor);
            W32(data, row + 0x18, (uint)table.Length);
            DeltaCnt.Sha3(table).CopyTo(data, row + 0x20);
            table.CopyTo(data, cursor);
            cursor += (table.Length + 15) & ~15;
        }

        bitmaps.CopyTo(data, bitmapOffset);
        DeltaCnt.Sha3(data.AsSpan(SetOffset, tableOffset - SetOffset)).CopyTo(data, 0xE0);
        DeltaCnt.Sha3(bitmaps).CopyTo(data, 0x100);
        DeltaCnt.Sha3(data.AsSpan(0, 0x3E0)).CopyTo(data, 0x3E0);
        return data;
    }

    /// <summary>64 KiB đầu của tệp cập nhật: vị trí và kích thước khối FIH, CNT và vùng SI.</summary>
    public static byte[] BuildContainerHeader(int updateBlocks, long cntSize, long supplementSize)
    {
        var data = new byte[DeltaPackageImage.Block];
        var cntOffset = (long)updateBlocks * DeltaPackageImage.Block;
        data[0] = 0x7F;
        "LIH"u8.CopyTo(data.AsSpan(1));
        W16(data, 6, 1);
        W32(data, 0x10, DeltaPackageImage.Block);
        W32(data, 0x14, (uint)updateBlocks);
        long[] values = [cntOffset + cntSize + supplementSize, DeltaPackageImage.Block, DeltaPackageImage.Block, cntOffset, cntSize, cntOffset + cntSize, supplementSize];
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(0x18 + index * 8), values[index]);
        }

        return data;
    }

    /// <summary>naps_meta_300/301/302/308: các bản ghi 24 byte (chunk, vị trí byte, số byte).</summary>
    public static byte[] BuildExtents(IEnumerable<DeltaBlockRange> ranges)
    {
        using var output = new MemoryStream();
        Span<byte> row = stackalloc byte[24];
        foreach (var range in ranges)
        {
            BinaryPrimitives.WriteInt64LittleEndian(row, range.Chunk);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], (long)range.Start * DeltaPackageImage.Block);
            BinaryPrimitives.WriteInt64LittleEndian(row[16..], (long)range.Count * DeltaPackageImage.Block);
            output.Write(row);
        }

        return output.ToArray();
    }

    /// <summary>naps_meta_304: các bản ghi 12 byte (chunk, khối đầu, số khối) của gói gốc không còn dùng.</summary>
    public static byte[] BuildReleased(IEnumerable<DeltaBlockRange> ranges)
    {
        using var output = new MemoryStream();
        Span<byte> row = stackalloc byte[12];
        foreach (var range in ranges)
        {
            BinaryPrimitives.WriteInt32LittleEndian(row, range.Chunk);
            BinaryPrimitives.WriteInt32LittleEndian(row[4..], range.Start);
            BinaryPrimitives.WriteInt32LittleEndian(row[8..], range.Count);
            output.Write(row);
        }

        return output.ToArray();
    }

    private static void W16(byte[] data, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);

    private static void W32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
}
