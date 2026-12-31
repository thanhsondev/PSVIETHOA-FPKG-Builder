using System.Buffers.Binary;
using System.Text;
using LibProsperoPkg.PKG;
using LibProsperoPkg.Util;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>Một mục của CNT: số hiệu, tên (rỗng khi không có), hai trường cờ và dữ liệu đúng như nằm trong tệp.</summary>
/// <param name="LogicalSize">Cỡ ghi trong bảng mục khi khác độ dài dữ liệu: mục mã hoá (npbind.dat…) nằm trong tệp với độ dài làm tròn lên 16 byte, cắt phần
/// đệm đó đi là hỏng khối cuối.</param>
public sealed record DeltaCntEntry(uint Id, string Name, uint Flags1, uint Flags2, byte[] Data, int? LogicalSize = null)
{
    public const uint EncryptedFlag = 0x80000000;

    public int Size => LogicalSize ?? Data.Length;
}

/// <summary>
/// Đọc và niêm phong lại CNT. Mọi công thức digest ở đây đã đối chiếu với giá trị Publishing Tools ghi trong gói đầy đủ và gói remastered.
/// </summary>
public static class DeltaCnt
{
    public const uint Digests = 0x001;
    public const uint EntryKeys = 0x010;
    public const uint ImageKey = 0x020;
    public const uint GeneralDigests = 0x080;
    public const uint Metas = 0x100;
    public const uint Names = 0x200;
    public const uint ImageDigests = 0x40A;
    // Hai mục này chỉ khác nhau từ bản cập nhật thứ hai trở đi; đo trên hai gói thế hệ 2 của Publishing Tools.
    public const uint TargetRelocation = 0x40B;
    public const uint OriginRelocation = 0x40C;
    public const uint PlayGoChunkDat = 0x1001;
    public const uint ParamJson = 0x2000;
    public const uint OriginParamJson = 0x2100;
    public const uint TargetParamJson = 0x2101;
    public const uint PlayGoScenarioJson = 0x3000;

    private const int BodyOffset = 0x2000;

    /// <summary>trophy2/trophyNN.ucp từ 0x1480, uds/udsNN.ucp từ 0x14A0.</summary>
    private const uint FirstUcp = 0x1480;
    private const uint LastUcp = 0x14C0;
    private const int Block = DeltaPackageImage.Block;

    // Mục CNT thuộc PlayGo, theo thứ tự số hiệu: digest PlayGo là SHA3 của các SHA3 nối lại.
    private static readonly uint[] PlayGoIds = [0x1001, 0x2010, 0x2011, 0x3000];

    /// <summary>Đọc các mục theo thứ tự nằm trong tệp.</summary>
    public static List<DeltaCntEntry> ParseEntries(byte[] cnt)
    {
        var count = U32(cnt, 0x10);
        var table = (int)U32(cnt, 0x18);
        var rows = Enumerable.Range(0, (int)count).Select(index => cnt.AsMemory(table + index * 32, 32)).ToList();
        var names = rows.First(row => U32(row.Span, 0) == Names);
        var nameData = cnt.AsSpan((int)U32(names.Span, 16), (int)U32(names.Span, 20)).ToArray();
        return rows.OrderBy(row => U32(row.Span, 16)).Select(row =>
        {
            var name = (int)U32(row.Span, 4);
            var text = name == 0 ? string.Empty : Encoding.ASCII.GetString(nameData, name, Array.IndexOf(nameData, (byte)0, name) - name);
            var flags = U32(row.Span, 8);
            var size = (int)U32(row.Span, 20);
            var stored = (flags & DeltaCntEntry.EncryptedFlag) != 0 ? (size + 15) & ~15 : size;
            return new DeltaCntEntry(U32(row.Span, 0), text, flags, U32(row.Span, 12), cnt.AsSpan((int)U32(row.Span, 16), stored).ToArray(), stored == size ? null : size);
        }).ToList();
    }

    /// <summary>
    /// Dựng lại CNT từ CNT mẫu với các mục mới: xếp chỗ, bảng mục, bảng tên, mọi digest và lớp bọc header. <paramref name="fih"/> là khối FIH cuối cùng
    /// của gói mới. <paramref name="reference"/> null = gói đầy đủ thường; khác null = gói đứng trên <paramref name="reference"/> với
    /// <paramref name="reusedBlocks"/> khối lấy lại, trong đó <paramref name="reusedFromOrigin"/> khối vốn của gói gốc đầu tiên.
    /// </summary>
    /// <param name="passcode">
    /// Passcode của gói. Mục có cờ mã hoá (license, nptitle…) dùng khoá suy ra từ chính hàng của nó trong bảng mục, nên dời chỗ là phải mã hoá lại.
    /// </param>
    public static byte[] Build(byte[] template, IReadOnlyList<DeltaCntEntry> source, byte[] fih, DeltaReference? reference, int reusedBlocks, string? passcode = null, int reusedFromOrigin = 0)
    {
        var entries = source.Select(entry => entry with { Data = entry.Data.ToArray() }).ToList();
        var byId = entries.OrderBy(entry => entry.Id).ToList();
        var nameTable = new MemoryStream();
        nameTable.WriteByte(0);
        var nameOffsets = new Dictionary<uint, uint>();
        foreach (var entry in byId.Where(entry => entry.Name.Length > 0))
        {
            nameOffsets[entry.Id] = (uint)nameTable.Position;
            nameTable.Write(Encoding.ASCII.GetBytes(entry.Name + "\0"));
        }

        Replace(entries, Names, nameTable.ToArray());
        Replace(entries, Metas, new byte[entries.Count * 32]);
        Replace(entries, Digests, new byte[entries.Count * 32]);
        byId = entries.OrderBy(entry => entry.Id).ToList();

        var offsets = new Dictionary<uint, long>();
        var cursor = (long)BodyOffset;
        foreach (var entry in entries)
        {
            offsets[entry.Id] = cursor;
            cursor = (cursor + entry.Data.Length + 15) & ~15L;
        }

        // Thân tối thiểu bằng thân cũ của engine nếu gói mẫu chừa rộng hơn mức cần.
        var size = checked((int)((cursor + Block - 1) / Block * Block));
        var cnt = new byte[size];
        template.AsSpan(0, BodyOffset).CopyTo(cnt);
        var metas = byId.First(entry => entry.Id == Metas).Data;
        for (var index = 0; index < byId.Count; index++)
        {
            var entry = byId[index];
            var row = metas.AsSpan(index * 32, 32);
            BinaryPrimitives.WriteUInt32BigEndian(row, entry.Id);
            BinaryPrimitives.WriteUInt32BigEndian(row[4..], nameOffsets.GetValueOrDefault(entry.Id));
            BinaryPrimitives.WriteUInt32BigEndian(row[8..], entry.Flags1);
            BinaryPrimitives.WriteUInt32BigEndian(row[12..], entry.Flags2);
            BinaryPrimitives.WriteUInt32BigEndian(row[16..], checked((uint)offsets[entry.Id]));
            BinaryPrimitives.WriteUInt32BigEndian(row[20..], (uint)entry.Size);
        }

        Reencrypt(template, entries, metas, passcode ?? new string('0', 32));

        // Header.
        W32(cnt, 0x10, (uint)entries.Count);
        BinaryPrimitives.WriteUInt16BigEndian(cnt.AsSpan(0x16), (ushort)entries.Count);
        W32(cnt, 0x18, (uint)offsets[Metas]);
        var mainIds = new[] { EntryKeys, ImageKey, GeneralDigests, Metas, Digests };
        W32(cnt, 0x1C, (uint)entries.Where(entry => mainIds.Contains(entry.Id)).Sum(entry => entry.Data.Length));
        W64(cnt, 0x28, size - BodyOffset);
        W64(cnt, 0x30, offsets[ImageDigests]);
        if (U32(template, 0x7C) != 0)
        {
            // Gói DLC để trống ô này.
            W32(cnt, 0x7C, (uint)size);
        }

        if (reference != null)
        {
            // Hai bit "bản cập nhật" trong content flags, số lần cập nhật kể từ gói gốc và số khối lấy lại.
            W32(cnt, 0x78, U32(cnt, 0x78) | 0x40400000);
            W32(cnt, 0x88, (uint)reusedBlocks);
            W32(cnt, 0x8C, (uint)reference.Generation + 1);
            W32(cnt, 0x90, (uint)reusedBlocks);
            W32(cnt, 0x94, (uint)reusedFromOrigin);
        }

        var pfsSize = BinaryPrimitives.ReadInt64LittleEndian(fih.AsSpan(0x18));
        W64(cnt, 0x410, Block);
        W64(cnt, 0x418, pfsSize);
        W64(cnt, 0x428, Block + pfsSize + size);
        W64(cnt, 0x430, Block + pfsSize + size);
        fih.AsSpan(0x30, 32).CopyTo(cnt.AsSpan(0x440));
        Sha3(fih).CopyTo(cnt, 0x460);
        W64(cnt, 0x4B0, Block + pfsSize);
        W64(cnt, 0x4B8, size);
        W32(cnt, 0x510, (uint)offsets[ImageKey]);
        W32(cnt, 0x514, (uint)byId.First(entry => entry.Id == ImageKey).Data.Length);
        W32(cnt, 0x518, (uint)offsets[ImageDigests]);
        W32(cnt, 0x51C, (uint)byId.First(entry => entry.Id == ImageDigests).Data.Length);

        SealGeneralDigests(cnt, byId, fih, reference);
        var digests = byId.First(entry => entry.Id == Digests).Data;
        for (var index = 0; index < byId.Count; index++)
        {
            if (byId[index].Id != Digests)
            {
                Sha3(byId[index].Data).CopyTo(digests, index * 32);
            }
        }

        foreach (var entry in entries)
        {
            entry.Data.CopyTo(cnt, offsets[entry.Id]);
        }

        // Dấu niêm phong của header: theo đúng thứ tự SonySdkConverter dùng cho gói Sony.
        Sha3(cnt.AsSpan(BodyOffset, (int)U32(cnt, 0x1C))).CopyTo(cnt, 0x100);
        var scRows = BinaryPrimitives.ReadUInt16BigEndian(cnt.AsSpan(0x14)) * 32;
        Sha3([.. Data(byId, EntryKeys), .. Data(byId, ImageKey), .. Data(byId, GeneralDigests), .. metas.AsSpan(0, scRows)]).CopyTo(cnt, 0x120);
        Sha3(digests).CopyTo(cnt, 0x140);
        Sha3(cnt.AsSpan(BodyOffset)).CopyTo(cnt, 0x160);
        Sha3(Data(byId, ImageKey)).CopyTo(cnt, 0x520);
        Sha3(Data(byId, ImageDigests)).CopyTo(cnt, 0x540);
        Sha3(cnt.AsSpan(0, 0xFE0)).CopyTo(cnt, 0xFE0);
        ProsperoPublisherRsa.BuildCntHeaderWrap(cnt.AsSpan(0, 0x1000)).CopyTo(cnt, 0x1000);
        return cnt;
    }

    /// <summary>Giải mã theo hàng cũ, mã hoá theo hàng mới cho mọi mục có cờ mã hoá.</summary>
    private static void Reencrypt(byte[] template, List<DeltaCntEntry> entries, byte[] rows, string passcode)
    {
        var contentId = Encoding.ASCII.GetString(template, 0x40, 36);
        var oldRows = template.AsSpan((int)U32(template, 0x18), (int)U32(template, 0x10) * 32).ToArray();
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if ((entry.Flags1 & 0x80000000) == 0)
            {
                continue;
            }

            var from = RowOf(oldRows, entry.Id);
            var to = RowOf(rows, entry.Id);
            if (from.SequenceEqual(to))
            {
                continue;
            }

            var plain = ProtectedEntries.Transform(from, entry.Data, contentId, passcode, false);
            var data = ProtectedEntries.Transform(to, plain, contentId, passcode, true);
            data.CopyTo(entry.Data, 0);
        }
    }

    /// <summary>Tính lại mọi digest của một CNT đã ghi; trả về tên những chỗ không khớp.</summary>
    public static List<string> FindDigestErrors(byte[] cnt, byte[] fih)
    {
        var errors = new List<string>();
        var entries = ParseEntries(cnt).OrderBy(entry => entry.Id).ToList();
        var table = Data(entries, Digests);
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Id != Digests && !Sha3(entries[index].Data).AsSpan().SequenceEqual(table.AsSpan(index * 32, 32)))
            {
                errors.Add($"entry 0x{entries[index].Id:X4}");
            }
        }

        Check("header", 0xFE0, Sha3(cnt.AsSpan(0, 0xFE0)));
        Check("body", 0x160, Sha3(cnt.AsSpan(BodyOffset)));
        Check("digest table", 0x140, Sha3(table));
        Check("package header", 0x460, Sha3(fih));
        Check("image", 0x440, fih.AsSpan(0x30, 32).ToArray());
        if (!ProsperoPublisherRsa.VerifyCntHeaderWrap(cnt.AsSpan(0, 0x1000), cnt.AsSpan(0x1000, ProsperoPublisherRsa.ModulusSize)))
        {
            errors.Add("header seal");
        }

        return errors;

        void Check(string name, int offset, byte[] expected)
        {
            if (!cnt.AsSpan(offset, 32).SequenceEqual(expected))
            {
                errors.Add(name);
            }
        }
    }

    private static byte[] RowOf(byte[] rows, uint id)
    {
        for (var offset = 0; offset < rows.Length; offset += 32)
        {
            if (U32(rows, offset) == id)
            {
                return rows.AsSpan(offset, 32).ToArray();
            }
        }

        throw new InvalidDataException($"CNT entry 0x{id:X} is missing.");
    }

    public static byte[] Sha3(ReadOnlySpan<byte> data)
    {
        var digest = new byte[32];
        ProsperoSha3.HashData(data, digest);
        return digest;
    }

    private static void SealGeneralDigests(byte[] cnt, List<DeltaCntEntry> byId, byte[] fih, DeltaReference? reference)
    {
        var table = byId.First(entry => entry.Id == GeneralDigests).Data;
        var game = fih.AsSpan(0x30, 32).ToArray();
        var descriptor = new byte[56];
        cnt.AsSpan(0x40, 36).CopyTo(descriptor);
        cnt.AsSpan(0x70, 8).CopyTo(descriptor.AsSpan(48));
        Sha3([.. descriptor, .. game, .. new byte[32]]).CopyTo(table, 0x20);
        game.CopyTo(table, 0x40);
        Sha3([.. cnt.AsSpan(0, 0x40), .. cnt.AsSpan(0x400, 0x80)]).CopyTo(table, 0x60);
        Sha3(Data(byId, ParamJson)).CopyTo(table, 0xC0);
        Sha3(byId.Where(entry => PlayGoIds.Contains(entry.Id)).SelectMany(entry => Sha3(entry.Data)).ToArray()).CopyTo(table, 0xE0);
        // Cúp và hoạt động: một digest chung cho mọi tệp .ucp, theo số hiệu. Đo trên gói của Publishing Tools có một và có hai tệp.
        var ucps = byId.Where(entry => entry.Id is >= FirstUcp and < LastUcp).SelectMany(entry => Sha3(entry.Data)).ToArray();
        if (ucps.Length > 0)
        {
            W32(table, 0x1C, U32(table, 0x1C) | 0x100);
            Sha3(ucps).CopyTo(table, 0x100);
        }

        if (reference == null)
        {
            game.CopyTo(table, 0x180);
            return;
        }

        // Gói gốc đầu tiên rồi tới trạng thái ngay trước: digest nội dung (0x140, 0x160) và digest ảnh (0x180, 0x1A0).
        W32(table, 0x1C, U32(table, 0x1C) | 0x2C00);
        reference.Origin.ContentDigest.CopyTo(table, 0x140);
        reference.ContentDigest.CopyTo(table, 0x160);
        reference.Origin.Digest.CopyTo(table, 0x180);
        reference.Image.Digest.CopyTo(table, 0x1A0);
    }

    private static byte[] Data(List<DeltaCntEntry> entries, uint id) => entries.First(entry => entry.Id == id).Data;

    private static void Replace(List<DeltaCntEntry> entries, uint id, byte[] data)
    {
        var index = entries.FindIndex(entry => entry.Id == id);
        entries[index] = entries[index] with { Data = data };
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);

    private static void W32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), value);

    private static void W64(byte[] data, int offset, long value) => BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(offset), value);
}
