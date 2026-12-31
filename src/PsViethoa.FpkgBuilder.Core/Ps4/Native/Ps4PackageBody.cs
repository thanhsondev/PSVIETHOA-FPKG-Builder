using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LibOrbisPkg.PKG;
using LibOrbisPkg.Rif;
using LibOrbisPkg.Util;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Một mục metadata của gói (vùng Sc0), theo thứ tự nằm trong tệp.</summary>
internal sealed class Ps4Entry(uint id, string name, byte[] data)
{
    public uint Id { get; } = id;

    public string Name { get; } = name;

    public byte[] Data { get; set; } = data;

    public uint Flags1 { get; init; }

    public uint Flags2 { get; init; }

    public uint NameOffset { get; set; }

    public uint Offset { get; set; }

    public bool Encrypted => (Flags1 & 0x80000000) != 0;
}

/// <summary>Các giá trị header phụ thuộc loại gói.</summary>
internal sealed record Ps4HeaderInfo(int ContentType, uint ContentFlags, bool FullDigest, bool HasPromoteSize, byte[]? OriginContentDigest, byte[]? OriginGameDigest, int ReferableBlocks);

/// <summary>
/// Header và phần thân (metadata) của PKG: bảng mục, khoá, digest và chữ ký của gói giả. Khoá dùng ở đây là các khoá công khai của gói giả mà
/// LibOrbisPkg mang sẵn.
/// </summary>
internal sealed class Ps4PackageBody
{
    private const int BodyOffset = 0x2000;
    private const int SystemEntries = 6;

    private readonly string _contentId;
    private readonly string _passcode;
    private readonly List<Ps4Entry> _entries;
    private readonly Ps4Entry _digests;
    private readonly Ps4Entry _generalDigests;
    private readonly Ps4Entry _metas;
    private readonly Ps4Entry _names;

    /// <param name="files">Mục sau sáu mục hệ thống, đúng thứ tự trong tệp.</param>
    /// <param name="newKeySeed">Seed của PFS khi gói dùng cách suy khoá mới: khoá ảnh lưu trong gói đã qua một lượt HMAC với seed.</param>
    public Ps4PackageBody(string contentId, string passcode, IEnumerable<Ps4Entry> files, bool patch, byte[]? newKeySeed)
    {
        _contentId = contentId;
        _passcode = passcode;
        Ekpfs = Crypto.ComputeKeys(contentId, passcode, 1);
        var list = files.ToList();
        var keymap = list.Any(e => e.Name.StartsWith("keymap_rp/", StringComparison.Ordinal));
        GeneralDigestType = keymap ? 0x102 : patch ? 0x101 : 0x100;
        var count = list.Count + SystemEntries;
        _generalDigests = new Ps4Entry(0x80, string.Empty, new byte[GeneralDigestType switch { 0x100 => 0x180, 0x101 => 0x1C0, _ => 0x1E0 }]) { Flags1 = 0x60000000 };
        _metas = new Ps4Entry(0x100, string.Empty, new byte[count * 32]) { Flags1 = 0x60000000 };
        _digests = new Ps4Entry(0x1, string.Empty, new byte[count * 32]) { Flags1 = 0x40000000 };
        _names = new Ps4Entry(0x200, string.Empty, []) { Flags1 = 0x40000000 };
        var keys = new MemoryStream();
        new KeysEntry(contentId, passcode).Write(keys);
        _entries =
        [
            new Ps4Entry(0x10, string.Empty, keys.ToArray()) { Flags1 = 0x60000000 },
            new Ps4Entry(0x20, string.Empty, Crypto.RSA2048EncryptKey(RSAKeyset.FakeKeyset.Modulus, newKeySeed == null ? Ekpfs : HMACSHA256.HashData(Ekpfs, newKeySeed))) { Flags1 = 0xE0000000, Flags2 = 0x3000 },
            _generalDigests,
            _metas,
            _digests,
            _names,
            .. list,
        ];
        var names = new MemoryStream();
        names.WriteByte(0);
        foreach (var entry in _entries.Where(e => e.Name.Length > 0).OrderBy(e => e.Id))
        {
            entry.NameOffset = (uint)names.Position;
            names.Write(Encoding.UTF8.GetBytes(entry.Name));
            names.WriteByte(0);
        }

        _names.Data = names.ToArray();
        Place();
    }

    /// <summary>Bỏ một mục không tên; hai bảng của mọi mục ngắn lại theo.</summary>
    public void Remove(uint id)
    {
        _entries.RemoveAll(e => e.Id == id && e.Name.Length == 0);
        _metas.Data = new byte[_entries.Count * 32];
        _digests.Data = new byte[_entries.Count * 32];
        Place();
    }

    /// <summary>Khoá gốc của PFS, suy từ passcode.</summary>
    public byte[] Ekpfs { get; }

    private int GeneralDigestType { get; }

    public IReadOnlyList<Ps4Entry> Entries => _entries;

    /// <summary>Vị trí PFS (hết phần thân, căn 512 KiB).</summary>
    public long PfsOffset { get; private set; }

    /// <summary>Dung lượng gói không có PFS (DLC không dữ liệu): căn 64 KiB, ít nhất 128 KiB.</summary>
    public long BareSize { get; private set; }

    public Ps4Entry Find(uint id) => _entries.First(e => e.Id == id);

    /// <summary>Xếp chỗ mọi mục theo độ dài hiện tại.</summary>
    public void Place()
    {
        long position = BodyOffset;
        foreach (var entry in _entries)
        {
            entry.Offset = checked((uint)position);
            position = (position + entry.Data.Length + 15) & ~15L;
        }

        PfsOffset = (position + 0x7FFFF) / 0x80000 * 0x80000;
        BareSize = Math.Max(0x20000, (position + 0xFFFF) / 0x10000 * 0x10000);
    }

    /// <summary>Vị trí PFS nếu các mục dài như <paramref name="lengthOf"/> trả về.</summary>
    public long OffsetWith(Func<Ps4Entry, long> lengthOf)
    {
        long position = BodyOffset;
        foreach (var entry in _entries)
        {
            position = (position + lengthOf(entry) + 15) & ~15L;
        }

        return (position + 0x7FFFF) / 0x80000 * 0x80000;
    }

    /// <summary>Mục có mã hoá đọc lại khi nào cũng theo khối 16 byte, nên digest tính trên cả phần đệm.</summary>
    private static int StoredLength(Ps4Entry entry) => entry.Encrypted ? (entry.Data.Length + 15) & ~15 : entry.Data.Length;

    /// <summary>Header và thân gói, dài đúng <paramref name="pfsOffset"/> byte.</summary>
    public byte[] Build(Ps4HeaderInfo info, Ps4SystemParameters parameters, Ps4ImageResult? image, byte[]? newKeySeed, byte[] signedDigest, byte[] imageDigest, long pfsOffset)
    {
        var output = new byte[pfsOffset];
        var table = _entries.OrderBy(e => e.Id).ToArray();
        for (var i = 0; i < table.Length; i++)
        {
            MetaRow(table[i]).CopyTo(_metas.Data, 32 * i);
        }

        var header = output.AsSpan(0, BodyOffset);
        void U32(Span<byte> target, int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(target[at..], value);
        void U64(Span<byte> target, int at, long value) => BinaryPrimitives.WriteInt64BigEndian(target[at..], value);
        new byte[] { 0x7F, 0x43, 0x4E, 0x54 }.CopyTo(header);
        U32(header, 0x04, info.FullDigest ? 0x00000001u : 0x40000001u);
        U32(header, 0x0C, image != null ? 0xFu : 0xC);
        U32(header, 0x10, (uint)table.Length);
        BinaryPrimitives.WriteUInt16BigEndian(header[0x14..], SystemEntries);
        BinaryPrimitives.WriteUInt16BigEndian(header[0x16..], (ushort)table.Length);
        U32(header, 0x18, _metas.Offset);
        U32(header, 0x1C, (uint)_entries.Take(5).Sum(e => e.Data.Length));
        U64(header, 0x20, BodyOffset);
        U64(header, 0x28, pfsOffset - BodyOffset);
        Encoding.ASCII.GetBytes(_contentId).CopyTo(header[0x40..]);
        U32(header, 0x70, 0xF);
        U32(header, 0x74, (uint)info.ContentType);
        U32(header, 0x78, info.ContentFlags);
        U32(header, 0x7C, info.HasPromoteSize ? (uint)pfsOffset : 0);
        U32(header, 0x80, 0x20190801);
        U32(header, 0x84, 0x0EA8A9BD);
        U32(header, 0x88, (uint)info.ReferableBlocks);
        U32(header, 0x94, (uint)info.ReferableBlocks);
        U32(header, 0x9C, 1);
        if (image != null)
        {
            U32(header, 0x400, 1);
            U32(header, 0x404, 1);
            U64(header, 0x408, unchecked((long)(0x80000000000003CC | (newKeySeed != null ? 0x2000000000000000UL : 0))));
            U64(header, 0x410, pfsOffset);
            U64(header, 0x418, image.PfsSize);
            U64(header, 0x428, image.PackageSize);
            U64(header, 0x430, image.PackageSize);
            U32(header, 0x438, 0x10000);
            U32(header, 0x43C, (uint)image.CacheSize);
            imageDigest.CopyTo(header[0x440..]);
            signedDigest.CopyTo(header[0x460..]);
            newKeySeed?.CopyTo(header[0x4A0..]);
        }

        WriteGeneralDigests(info, parameters, header, image != null);
        foreach (var entry in _entries)
        {
            Stored(entry).CopyTo(output, entry.Offset);
        }

        for (var i = 0; i < table.Length; i++)
        {
            if (table[i] != _digests)
            {
                SHA256.HashData(output.AsSpan((int)table[i].Offset, StoredLength(table[i])), _digests.Data.AsSpan(32 * i));
            }
        }

        _digests.Data.CopyTo(output, _digests.Offset);
        var system = _entries.Take(5).SelectMany(e => output.AsSpan((int)e.Offset, e.Data.Length).ToArray()).ToArray();
        SHA256.HashData(system, header[0x100..]);
        SHA256.HashData(system.AsSpan(0, _entries.Take(3).Sum(e => e.Data.Length) + SystemEntries * 32), header[0x120..]);
        SHA256.HashData(_digests.Data, header[0x140..]);
        SHA256.HashData(output.AsSpan(BodyOffset), header[0x160..]);
        SHA256.HashData(header[..0xFE0], header[0xFE0..]);
        Crypto.RSA2048EncryptKey(Keys.PkgSignKey, SHA256.HashData(header[..0x1000])).CopyTo(header[0x1000..]);
        return output;
    }

    private static byte[] MetaRow(Ps4Entry entry)
    {
        var row = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(row, entry.Id);
        BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(4), entry.NameOffset);
        BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(8), entry.Flags1);
        BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(12), entry.Flags2);
        BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(16), entry.Offset);
        BinaryPrimitives.WriteUInt32BigEndian(row.AsSpan(20), (uint)entry.Data.Length);
        return row;
    }

    private byte[] Stored(Ps4Entry entry)
    {
        if (!entry.Encrypted)
        {
            return entry.Data;
        }

        var padded = new byte[StoredLength(entry)];
        entry.Data.CopyTo(padded, 0);
        var key = SHA256.HashData([.. MetaRow(entry), .. Crypto.ComputeKeys(_contentId, _passcode, (entry.Flags2 & 0xF000) >> 12)]);
        using var aes = Aes.Create();
        aes.Key = key[16..];
        return aes.EncryptCbc(padded, key[..16], PaddingMode.None);
    }

    private void WriteGeneralDigests(Ps4HeaderInfo info, Ps4SystemParameters parameters, ReadOnlySpan<byte> header, bool hasImage)
    {
        var data = _generalDigests.Data;
        Array.Clear(data);
        uint set = 0;
        void Set(int bit, byte[] digest)
        {
            digest.CopyTo(data, 32 * bit);
            set |= 1u << bit;
        }

        byte[] Combined(IEnumerable<Ps4Entry> entries) => SHA256.HashData(entries.SelectMany(e => SHA256.HashData(e.Data)).ToArray());
        var major = parameters.MajorDigest();
        Set(1, ContentDigest(_contentId, info.ContentType, hasImage ? header[0x440..0x460].ToArray() : [], major));
        if (hasImage)
        {
            Set(2, header[0x440..0x460].ToArray());
        }

        Set(3, SHA256.HashData([.. header[..0x40], .. header[0x400..0x480]]));
        Set(5, major);
        Set(6, SHA256.HashData(Find(0x1000).Data));
        void Group(int bit, Func<Ps4Entry, bool> member)
        {
            var entries = _entries.Where(member).ToArray();
            if (entries.Length > 0)
            {
                Set(bit, Combined(entries));
            }
        }

        Group(4, e => IsSystemMedia(e.Id));
        Group(7, e => e.Id is >= 0x1001 and <= 0x1003 or >= 0x1008 and <= 0x100A);
        Group(8, e => e.Id is >= 0x1400 and < 0x1500);
        if (info.OriginContentDigest != null)
        {
            Set(10, info.OriginContentDigest);
            Set(12, info.OriginGameDigest ?? new byte[32]);
        }

        Group(14, e => e.Id is >= 0x1600 and < 0x1800);
        BinaryPrimitives.WriteUInt16BigEndian(data, 0xD256);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)GeneralDigestType);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x1C), set);
    }

    /// <summary>Digest nội dung: CONTENT_ID, loại gói, digest ảnh (nếu có ảnh) và digest các trường chính.</summary>
    public static byte[] ContentDigest(string contentId, int contentType, byte[] imageDigest, byte[] majorDigest)
    {
        var head = new byte[0x38];
        Encoding.ASCII.GetBytes(contentId).CopyTo(head, 0);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(0x30), 0xF);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(0x34), contentType);
        return SHA256.HashData([.. head, .. imageDigest, .. majorDigest]);
    }

    private static bool IsSystemMedia(uint id) => id is >= 0x1004 and <= 0x1006 or >= 0x100B and <= 0x100E or >= 0x1200 and < 0x1400;

    /// <summary>license.dat của gói giả (chỉ base và DLC).</summary>
    public static byte[] License(string contentId, int contentType, byte[]? entitlementKey)
    {
        var stream = new MemoryStream();
        var license = new LicenseDat(contentId, (ContentType)contentType, entitlementKey);
        if (license.ContentType == ContentType.AL)
        {
            license.Flags = 1;
            license.Sign();
        }

        license.Write(stream);
        var data = stream.ToArray();
        Array.Resize(ref data, 0x400);
        return data;
    }

    public static byte[] LicenseInfo(string contentId, int contentType, byte[]? entitlementKey)
    {
        var data = new byte[0x200];
        Encoding.ASCII.GetBytes(contentId).CopyTo(data, 0);
        entitlementKey?.CopyTo(data, 0x30);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(0x40), contentType == (int)ContentType.AL ? 1 : 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(0x44), contentType);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(0x4C), 1);
        return data;
    }
}
