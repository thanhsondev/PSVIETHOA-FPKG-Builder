using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Khoá của PFS ngoài: mã hoá AES-XTS từng sector 4 KiB và ký HMAC-SHA256 từng khối 64 KiB. Khoá suy từ passcode của gói, như mọi gói giả.</summary>
internal sealed class Ps4OuterKeys
{
    public const int SectorSize = 0x1000;

    /// <param name="newKeys">SDK từ 5.00: khoá gốc đi qua thêm một lượt HMAC (cờ 0x2000000000000000 của header).</param>
    public Ps4OuterKeys(byte[] ekpfs, byte[] seed, bool newKeys)
    {
        Seed = seed;
        NewKeys = newKeys;
        var root = newKeys ? HMACSHA256.HashData(ekpfs, seed) : ekpfs;
        var encryption = Derive(root, seed, 1);
        Tweak = encryption[..16];
        Data = encryption[16..];
        Sign = Derive(root, seed, 2);
    }

    public byte[] Seed { get; }

    public bool NewKeys { get; }

    public byte[] Tweak { get; }

    public byte[] Data { get; }

    public byte[] Sign { get; }

    private static byte[] Derive(byte[] key, byte[] seed, uint index)
    {
        var message = new byte[4 + seed.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(message, index);
        seed.CopyTo(message, 4);
        return HMACSHA256.HashData(key, message);
    }
}

/// <summary>AES-XTS cho một luồng (đối tượng Aes không dùng chung giữa các luồng).</summary>
internal sealed class Ps4Xts : IDisposable
{
    private readonly Aes _data = Aes.Create();
    private readonly Aes _tweak = Aes.Create();
    private readonly byte[] _masks = new byte[Ps4InnerImage.BlockSize];

    public Ps4Xts(Ps4OuterKeys keys)
    {
        _data.Key = keys.Data;
        _tweak.Key = keys.Tweak;
    }

    /// <summary>Mã hoá tại chỗ một khối 64 KiB, <paramref name="sector"/> là số sector đầu tính từ đầu PFS.</summary>
    public void EncryptBlock(Span<byte> block, ulong sector)
    {
        FillMasks(sector);
        Xor(block, _masks);
        _data.EncryptEcb(block, block, PaddingMode.None);
        Xor(block, _masks);
    }

    public void DecryptBlock(Span<byte> block, ulong sector)
    {
        FillMasks(sector);
        Xor(block, _masks);
        _data.DecryptEcb(block, block, PaddingMode.None);
        Xor(block, _masks);
    }

    private void FillMasks(ulong sector)
    {
        const int Sectors = Ps4InnerImage.BlockSize / Ps4OuterKeys.SectorSize;
        Span<byte> tweaks = stackalloc byte[Sectors * 16];
        tweaks.Clear();
        for (var i = 0; i < Sectors; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(tweaks[(16 * i)..], sector + (uint)i);
        }

        _tweak.EncryptEcb(tweaks, tweaks, PaddingMode.None);
        var masks = MemoryMarshal.Cast<byte, ulong>(_masks.AsSpan());
        var at = 0;
        for (var i = 0; i < Sectors; i++)
        {
            var low = BinaryPrimitives.ReadUInt64LittleEndian(tweaks[(16 * i)..]);
            var high = BinaryPrimitives.ReadUInt64LittleEndian(tweaks[(16 * i + 8)..]);
            for (var j = 0; j < Ps4OuterKeys.SectorSize / 16; j++)
            {
                masks[at++] = low;
                masks[at++] = high;
                var carry = high >> 63;
                high = high << 1 | low >> 63;
                low = low << 1 ^ carry * 0x87;
            }
        }
    }

    private static void Xor(Span<byte> data, ReadOnlySpan<byte> mask)
    {
        var target = MemoryMarshal.Cast<byte, System.Numerics.Vector<byte>>(data);
        var source = MemoryMarshal.Cast<byte, System.Numerics.Vector<byte>>(mask);
        for (var i = 0; i < target.Length; i++)
        {
            target[i] ^= source[i];
        }
    }

    public void Dispose()
    {
        _data.Dispose();
        _tweak.Dispose();
    }
}
