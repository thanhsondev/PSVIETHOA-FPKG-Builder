using System.Buffers.Binary;
using System.Text;
using LibProsperoPkg.PKG;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// Các bảng mô tả ảnh trong: <c>naps_pkg_layout.dat</c> (PS5 dùng để tìm và giải nén từng khối), <c>naps_meta_18.dat</c> và
/// <c>naps_meta_300…308.dat</c> trong phần phụ (công cụ dùng khi tạo bản cập nhật). Bộ công cụ kèm theo ghi naps_meta_18 dạng rõ nên ở đây cũng
/// vậy, không cần khoá nào.
/// </summary>
public static class NapsTables
{
    /// <summary>Số mục bảng khối nén tối đa cho một cửa sổ 256 KiB logic.</summary>
    public const int EntriesPerWindow = 32;

    /// <summary>Cứ 16 mục phải có một mục "bắt đầu dãy".</summary>
    private const int EntriesPerRunBase = 16;

    /// <summary>Gói đầy đủ chỉ có một lớp dữ liệu.</summary>
    private const int FullLayer = 1;

    private readonly record struct Item(bool StartsRun, long Physical, long Logical, int First, int Stored, byte Even, byte Odd, byte Shuffle, bool End);

    // ───────── naps_pkg_layout.dat ─────────

    /// <summary>
    /// Số mục mỗi khối dữ liệu thêm vào bảng, tính cả mục bắt đầu dãy đứng trước nó. <paramref name="startsRun"/>: khối không nối liền khối trước.
    /// </summary>
    public static int[] EntryCounts(IReadOnlyList<bool> startsRun)
    {
        // Sau dữ liệu luôn là phần đệm: một dãy mới dài hơn 16 mục.
        var flags = new bool[startsRun.Count + EntriesPerRunBase + 1];
        for (var index = 0; index < startsRun.Count; index++)
        {
            flags[index] = startsRun[index];
        }

        flags[startsRun.Count] = true;
        var counts = new int[startsRun.Count];
        var total = 0;
        for (var index = 0; index < counts.Length; index++)
        {
            var before = total;
            total += RunRecords(flags, index, total) + 1;
            counts[index] = total - before;
        }

        return counts;
    }

    /// <summary>
    /// Cần mấy mục bắt đầu dãy trước khối này. Hai mục như vậy không được đứng cạnh nhau: nếu một chuỗi dãy mới ngay phía sau sẽ rơi đúng trước mục
    /// bắt buộc thứ 16 thì chèn thêm một mục ở đây, trước khối nối liền cuối cùng, để cả chuỗi lệch đi một chỗ.
    /// </summary>
    private static int RunRecords(bool[] startsRun, int index, int count)
    {
        if (startsRun[index] || count % EntriesPerRunBase == 0)
        {
            return 1;
        }

        count++;
        for (index++; index < startsRun.Length && startsRun[index] && count % EntriesPerRunBase != 0; index++)
        {
            if (++count % EntriesPerRunBase == 0)
            {
                return 1;
            }

            count++;
        }

        return 0;
    }

    public static byte[] Layout(InnerModel model, PhysicalPlan plan)
    {
        var items = Items(model, plan);
        var flags = items.Select(item => item.StartsRun).ToArray();
        var records = new List<NapsCblockInfoEntry>(items.Count * 5 / 4);
        var starts = new List<(int Record, long Logical)>(items.Count);
        // Trước khối đầu tiên không có gì: "vị trí kết thúc" là chính chỗ nó bắt đầu (gói đầy đủ: 0; bản cập nhật: sau các khối lấy lại).
        var cursor = items.Count > 0 ? items[0].Physical : 0;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var runs = RunRecords(flags, index, records.Count);
            for (var run = 0; run < runs; run++)
            {
                var end = (uint)(cursor % InnerModel.Unit);
                cursor = item.StartsRun ? item.Physical : cursor;
                records.Add(new NapsCblockInfoEntry
                {
                    Raw = new byte[9],
                    IsRunBase = true,
                    CoffsetEndMod256K = end,
                    TweakIdxStart = item.End ? 0 : Storage(plan, cursor),
                    CoffsetStart256K = (uint)(cursor / InnerModel.Unit),
                });
            }

            starts.Add((records.Count, item.Logical));
            records.Add(new NapsCblockInfoEntry
            {
                Raw = new byte[9],
                CoffsetStartMod256K = (uint)(cursor % InnerModel.Unit),
                ReservedBit19 = item.End,
                UoffsetStart = (uint)(item.Logical % InnerModel.Unit),
                ClenEvenMinus1 = item.End ? 0 : (uint)Math.Min(item.First - 1, InnerModel.Half - 1),
                Even = item.Even,
                Odd = item.Odd,
                ShuffleIdx = item.Shuffle,
            });
            cursor += item.Stored;
        }

        var offsets = model.SlotOffsets.Select((offset, slot) => new NapsFileOffsetEntry(model.Holes.Contains(slot) ? (byte)0x40 : (byte)0, (ulong)offset)).ToList();
        offsets.Add(new NapsFileOffsetEntry(0, (ulong)model.DataEnd));
        offsets.Add(new NapsFileOffsetEntry(0, (ulong)model.MetaBase));
        offsets.Add(new NapsFileOffsetEntry(0x40, (ulong)model.LogicalSize));
        var units = checked((int)((model.LogicalSize + InnerModel.Unit - 1) / InnerModel.Unit));
        var counts = new NapsLayoutCounts(offsets.Count, 2, 1, 0, units, plan.SectorCount, records.Count);
        var document = new NapsLayoutDocument
        {
            Counts = counts,
            Map = ProsperoNapsLayout.SectionMap(counts),
            OuterBlockDigests = Enumerable.Repeat(new byte[8], plan.SectorCount).ToArray(),
            ShufflePatterns = [],
            FileOffsets = offsets,
            CblockInfoOffsetByUblock = FirstRecords(starts, counts),
            CblockInfos = records,
        };
        // Mục cuối dài 9 byte được đọc bằng hai lần 8 byte: chừa đủ 7 byte sau nó rồi làm tròn 8.
        var map = document.Map;
        var size = (map.CblockInfo.Offset + map.CblockInfo.Size + 14) & ~7L;
        return ProsperoNapsLayout.BuildLayout(document, checked((int)(size - map.TotalSize)));
    }

    /// <summary>Mục đầu tiên bắt đầu trong từng cửa sổ 256 KiB, gói 8 cửa sổ một nhóm.</summary>
    private static List<NapsU2cEntry> FirstRecords(List<(int Record, long Logical)> starts, NapsLayoutCounts counts)
    {
        var last = counts.NumCblockInfo - 1;
        var first = new int[counts.UBlockCount];
        var next = 0;
        for (var unit = 0; unit < first.Length; unit++)
        {
            while (next < starts.Count - 1 && starts[next].Logical < (long)unit * InnerModel.Unit)
            {
                next++;
            }

            first[unit] = starts[next].Record;
        }

        var groups = new List<NapsU2cEntry>(counts.NumU2cEntries);
        for (var group = 0; group < counts.NumU2cEntries; group++)
        {
            var origin = first[group * 8];
            var deltas = new byte[7];
            for (var index = 0; index < deltas.Length; index++)
            {
                var unit = group * 8 + 1 + index;
                var delta = (unit < first.Length ? first[unit] : last) - origin;
                deltas[index] = delta is >= 0 and <= 255 ? (byte)delta : throw new InvalidDataException($"NAPS: too many blocks in one 2 MiB range ({delta}).");
            }

            groups.Add(new NapsU2cEntry((uint)origin, deltas));
        }

        return groups;
    }

    /// <summary>Các khối theo thứ tự logic: dữ liệu, phần đệm, metadata, mục kết thúc.</summary>
    private static List<Item> Items(InnerModel model, PhysicalPlan plan)
    {
        var items = new List<Item>(model.Blocks.Count + model.PaddingBlocks + model.MetadataBlocks.Count + 1);
        long expected = -1, shift = 0;
        for (var index = 0; index < model.Blocks.Count; index++)
        {
            var block = model.Blocks[index];
            var shape = plan.Shapes?[index];
            // Mỗi chunk PlayGo mở một dãy mới dù nằm liền chunk trước.
            expected = index > 0 && block.Chunk != model.Blocks[index - 1].Chunk ? -1 : expected;
            Add(plan.BlockOffsets[index], block.LogicalOffset, shape?.FirstPartSize ?? block.FirstPartSize, shape?.StoredSize ?? block.StoredSize,
                shape?.Even ?? block.Even, shape?.Odd ?? block.Odd, shape?.ShuffleIndex ?? 0, false);
        }

        expected = -1;
        var physical = plan.BlockInfoOffset;
        for (var index = 0; index < model.PaddingBlocks; index++)
        {
            var (stored, first, even, odd) = model.PaddingShape(index);
            Add(physical, model.DataEnd + (long)index * InnerModel.Unit, first, stored, even, odd, 0, false);
            physical += stored;
        }

        expected = -1;
        physical = plan.MetadataOffset;
        foreach (var block in model.MetadataBlocks)
        {
            Add(physical, block.LogicalOffset, block.FirstPartSize, block.StoredSize, block.Even, block.Odd, 0, false);
            physical += block.StoredSize;
        }

        items.Add(new Item(true, physical, model.LogicalSize, 0, 0, 0, 0, 0, true));
        return items;

        void Add(long offset, long logical, int first, int stored, byte even, byte odd, byte shuffle, bool end)
        {
            var delta = Storage(plan, offset) - offset / InnerModel.Sector;
            items.Add(new Item(offset != expected || delta != shift, offset, logical, first, stored, even, odd, shuffle, end));
            expected = offset + stored;
            shift = delta;
        }
    }

    /// <summary>Số khối lưu trữ của vị trí này: chính nó trong gói đầy đủ, số của gói gốc trong bản cập nhật.</summary>
    private static uint Storage(PhysicalPlan plan, long offset) =>
        plan.StorageBlocks is { } blocks && offset / InnerModel.Sector < blocks.Length ? blocks[offset / InnerModel.Sector] : (uint)(offset / InnerModel.Sector);

    // ───────── Phần đệm ─────────

    /// <summary>
    /// Dữ liệu nén của khoảng toàn số 0 giữa dữ liệu và metadata: mỗi nửa 128 KiB là một mảng Huffman chỉ có một ký hiệu (8 byte).
    /// </summary>
    public static byte[] PaddingBytes(InnerModel model)
    {
        if (model.Uncompressed)
        {
            return new byte[model.MetaBase - model.DataEnd];
        }

        using var stream = new MemoryStream();
        for (var index = 0; index < model.PaddingBlocks; index++)
        {
            var size = model.PaddingSize(index);
            stream.Write(ConstantHalf(Math.Min(size, InnerModel.Half), 0));
            if (size > InnerModel.Half)
            {
                stream.Write(ConstantHalf(size - InnerModel.Half, 0));
            }
        }

        return stream.ToArray();
    }

    /// <summary>Nửa khối gồm <paramref name="size"/> byte giống nhau.</summary>
    public static byte[] ConstantHalf(int size, byte value)
    {
        var data = new byte[8];
        var header = 0x200000u | (uint)(size - 1) << 2;
        data[0] = (byte)(header >> 16);
        data[1] = (byte)(header >> 8);
        data[2] = (byte)header;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), 0x03004000u | (uint)value << 6);
        return data;
    }

    // ───────── naps_meta_300 / 301 / 302 / 308 ─────────

    /// <summary>24 byte mỗi đoạn: chunk, vị trí, cỡ; đoạn cuối là phần đệm và metadata.</summary>
    public static byte[] Meta300(IReadOnlyList<ChunkExtent> extents)
    {
        var data = new byte[extents.Count * 24];
        for (var index = 0; index < extents.Count; index++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(index * 24), extents[index].Chunk);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(index * 24 + 8), extents[index].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(index * 24 + 16), extents[index].Size);
        }

        return data;
    }

    // ───────── naps_meta_18 ─────────

    /// <param name="all">Mọi đoạn của ảnh mới (tệp 300 và 308).</param>
    /// <param name="added">Đoạn mới, tính trong phần dữ liệu mới (tệp 301); gói đầy đủ: như <paramref name="all"/>.</param>
    /// <param name="addedInImage">Đoạn mới, tính trong ảnh mới (tệp 302); gói đầy đủ: như <paramref name="all"/>.</param>
    /// <param name="sectorDigests">SHA3-256 của từng sector 64 KiB của pfs_image.dat.</param>
    /// <param name="sectorCrcs">CRC-32C của từng sector (ở dạng rõ cột "obcc" không qua mã hoá).</param>
    public static byte[] Meta18(InnerModel model, PhysicalPlan plan, byte[] all, byte[] added, byte[] addedInImage, ReadOnlySpan<byte> sectorDigests, ReadOnlySpan<byte> sectorCrcs)
    {
        var padding = model.PaddingBlocks;
        var total = model.Blocks.Count + padding + model.MetadataBlocks.Count;
        var layers = plan.Layers;
        using var output = new MemoryStream();

        var header = new byte[24];
        W32(header, 0, (uint)(layers?.Layer ?? FullLayer));
        W32(header, 4, 80);
        W32(header, 8, (uint)plan.SectorCount);
        W32(header, 12, 0x40000);
        W32(header, 16, 1);
        W32(header, 20, InnerModel.Sector);
        Record(output, "phdr", 1, header);

        var files = new byte[(model.Files.Count + 1) * 24];
        var types = new byte[(model.Files.Count + 1) * 56];
        for (var index = 0; index <= model.Files.Count; index++)
        {
            var file = index < model.Files.Count ? model.Files[index] : null;
            var size = file?.Length ?? model.Metadata.Length;
            // Bảng "file" đếm khối thật, bảng "ftyp" luôn đếm theo bước 256 KiB, kể cả khi bản cập nhật cắt tệp ở chỗ khác.
            var units = (size + InnerModel.Unit - 1) / InnerModel.Unit;
            var blocks = file == null ? units : (index + 1 < model.Files.Count ? model.Files[index + 1].FirstBlock : model.Blocks.Count) - file.FirstBlock;
            var row = files.AsSpan(index * 24);
            BinaryPrimitives.WriteInt64LittleEndian(row, size);
            W32(row, 8, (uint)(file?.FirstBlock ?? model.Blocks.Count + padding));
            W32(row, 12, (uint)blocks);
            W32(row, 16, (uint)(file?.Chunk ?? InnerModel.MetadataChunk));
            W32(row, 20, file is { Executable: true } ? 1u : 0u);
            row = types.AsSpan(index * 56);
            BinaryPrimitives.WriteInt64LittleEndian(row, 1);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], size);
            BinaryPrimitives.WriteInt64LittleEndian(row[16..], size);
            BinaryPrimitives.WriteInt64LittleEndian(row[24..], units);
        }

        Record(output, "file", 2, files);
        Record(output, "ftyp", 1, types);

        var classes = new byte[total];
        var mapping = new byte[total * 40];
        var positions = new byte[total * 16];
        var hashes = new byte[total * 48];
        var rolling = new byte[total * 8];
        var at = 0;
        for (var index = 0; index < model.Blocks.Count; index++)
        {
            var block = model.Blocks[index];
            var shape = plan.Shapes?[index];
            Fill(block, plan.BlockOffsets[index], shape, block.Chunk);
        }

        var physical = plan.BlockInfoOffset;
        var zeros = new byte[InnerModel.Unit];
        var cached = new Dictionary<int, InnerBlock>();
        for (var index = 0; index < padding; index++)
        {
            var size = model.PaddingSize(index);
            if (!cached.TryGetValue(size, out var block))
            {
                var (checksum, roll) = BlockSums.Compute(zeros.AsSpan(0, size));
                var (stored, first, even, odd) = model.PaddingShape(index);
                cached[size] = block = new InnerBlock(0, string.Empty, 0, 0, size, stored, first, even, odd, false, Sha3(zeros.AsSpan(0, size)), checksum, roll);
            }

            Fill(block, physical, null, InnerModel.MetadataChunk);
            physical += block.StoredSize;
        }

        physical = plan.MetadataOffset;
        foreach (var block in model.MetadataBlocks)
        {
            Fill(block, physical, null, InnerModel.MetadataChunk);
            physical += block.StoredSize;
        }

        Record(output, "ibcl", 1, classes);
        Record(output, "ibcl", 1, new byte[total]);
        Record(output, "i2ob", 1, mapping);
        Record(output, "i2op", 1, positions);
        Record(output, "ihsh", 1, hashes);
        Record(output, "rhsh", 1, rolling);
        Record(output, "fstr", 1, Encoding.UTF8.GetBytes(string.Concat(model.Files.Select(file => file.Path + "\0")) + "*PFSmetadata\0"));
        var tweak = new byte[20];
        W32(tweak, 4, layers?.StorageTotal ?? (uint)plan.SectorCount);
        Record(output, "twek", 1, tweak);
        Record(output, "obdg", 1, sectorDigests);
        Record(output, "obcc", 1, sectorCrcs);
        Record(output, "pgpl", 1, added);
        Record(output, "pgil", 1, all);
        Record(output, "pgpi", 1, addedInImage);
        Record(output, "pgpu", 1, all);
        // Phiên bản thư viện nén mà bộ công cụ kèm theo tự ghi.
        Record(output, "gitt", 1, "v1.5.0\0"u8);
        Record(output, "gith", 1, "7553c74caeba25754fbd4bee717652da631c08e4\0"u8);
        Record(output, "zero", 1, new byte[(16 - (int)output.Length % 16) % 16]);
        return output.ToArray();

        void Fill(InnerBlock block, long offset, BlockShape? shape, int chunk)
        {
            var stored = shape?.StoredSize ?? block.StoredSize;
            var first = shape?.FirstPartSize ?? block.FirstPartSize;
            var storage = Storage(plan, offset);
            var (layer, source) = layers?.Locate(offset) ?? (FullLayer, offset);
            classes[at] = layers?.ClassOf(at) ?? (block.Executable || model.Uncompressed ? (byte)1 : (byte)15);
            var row = mapping.AsSpan(at * 40);
            BinaryPrimitives.WriteInt64LittleEndian(row, offset);
            W32(row, 8, (uint)stored);
            W32(row, 12, (uint)block.PlainSize);
            W32(row, 16, (uint)first);
            W32(row, 20, (uint)(stored - first));
            W32(row, 24, storage);
            W32(row, 32, (uint)layer);
            W32(row, 36, Flags(block.PlainSize, stored, first, shape?.Even ?? block.Even, shape?.Odd ?? block.Odd));
            row = positions.AsSpan(at * 16);
            BinaryPrimitives.WriteInt64LittleEndian(row, source);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], storage);
            row = hashes.AsSpan(at * 48);
            BinaryPrimitives.WriteUInt64LittleEndian(row, block.InputChecksum);
            block.PlainSha3.CopyTo(row[8..]);
            BinaryPrimitives.WriteInt64LittleEndian(row[40..], chunk);
            BinaryPrimitives.WriteUInt64LittleEndian(rolling.AsSpan(at * 8), block.RollingHash);
            at++;
        }
    }

    /// <summary>Kiểu của hai nửa khối: 1 chỉ entropy, 4–7 Kraken, thêm 8 = lưu nguyên.</summary>
    private static uint Flags(int plain, int stored, int first, byte even, byte odd)
    {
        uint a = even, b = odd;
        if (first == Math.Min(plain, InnerModel.Half))
        {
            a |= 8;
        }

        if (plain > InnerModel.Half && stored - first == plain - InnerModel.Half)
        {
            b |= 8;
        }

        return 0x40000000 | (a | b << 4) << 16;
    }

    /// <summary>Tách naps_meta_18 dạng rõ thành các bản ghi; null khi tệp không phải dạng đó (gói của engine cũ mã hoá tệp này).</summary>
    public static IReadOnlyList<(string Tag, byte[] Data)>? ReadMeta18(ReadOnlySpan<byte> data)
    {
        var records = new List<(string, byte[])>();
        var offset = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 16)
            {
                return null;
            }

            var tag = Encoding.Latin1.GetString([data[offset + 3], data[offset + 2], data[offset + 1], data[offset]]);
            var size = BinaryPrimitives.ReadUInt64LittleEndian(data[(offset + 8)..]);
            if (size > (ulong)(data.Length - offset - 16) || records.Count == 0 && tag != "phdr")
            {
                return null;
            }

            records.Add((tag, data.Slice(offset + 16, (int)size).ToArray()));
            offset += 16 + (int)size;
        }

        return records.Count > 0 ? records : null;
    }

    internal static byte[] Sha3(ReadOnlySpan<byte> data)
    {
        var digest = new byte[32];
        Fast.FastNative.Sha3(data, digest);
        return digest;
    }

    private static void Record(MemoryStream output, string tag, uint version, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[16];
        for (var index = 0; index < 4; index++)
        {
            header[index] = (byte)tag[3 - index];
        }

        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], version);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)data.Length);
        output.Write(header);
        output.Write(data);
    }

    private static void W32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);
}
