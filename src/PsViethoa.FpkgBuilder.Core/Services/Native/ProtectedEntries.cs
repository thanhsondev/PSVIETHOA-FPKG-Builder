using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LibProsperoPkg.Util;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// Các mục CNT được mã hoá (license.dat, license.info, nptitle.dat, npbind.dat). Khoá của mỗi mục suy ra từ Content ID, passcode và chính hàng của
/// nó trong bảng mục, nên mục nào dời chỗ mà không mã hoá lại thì PS5 đọc ra rác.
/// </summary>
public static class ProtectedEntries
{
    private const int RowSize = 32;
    private const uint ProtectedFlag = 0x80000000;

    /// <param name="row">Hàng 32 byte của mục trong bảng mục.</param>
    /// <param name="data">Dữ liệu, độ dài là bội của 16.</param>
    public static byte[] Transform(ReadOnlySpan<byte> row, ReadOnlySpan<byte> data, string contentId, string passcode, bool encrypt)
    {
        var secret = Crypto.ComputeKeys(contentId, passcode, (BinaryPrimitives.ReadUInt32BigEndian(row[12..]) & 0xF000) >> 12, true);
        var key = NapsTables.Sha3([.. row, .. secret]);
        using var aes = Aes.Create();
        aes.Key = key[16..];
        return encrypt ? aes.EncryptCbc(data, key.AsSpan(0, 16), PaddingMode.None) : aes.DecryptCbc(data, key.AsSpan(0, 16), PaddingMode.None);
    }

    /// <summary>
    /// Giải mã thử mọi mục được bảo vệ mà ta biết nội dung phải bắt đầu thế nào. Digest của chúng băm trên dữ liệu đã mã hoá nên không lộ ra lỗi này.
    /// </summary>
    /// <param name="read">Đọc (vị trí, độ dài) tính từ đầu CNT.</param>
    /// <param name="count">Số mục đã xem.</param>
    /// <returns>Tên các mục máy sẽ đọc ra rác.</returns>
    public static IReadOnlyList<string> FindUnreadable(Func<long, int, byte[]> read, string passcode, out int count)
    {
        var header = read(0, 0x80);
        var contentId = Encoding.ASCII.GetString(header, 0x40, 36);
        var rows = read(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x18)), checked((int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x10)) * RowSize));
        var unreadable = new List<string>();
        count = 0;
        for (var offset = 0; offset < rows.Length; offset += RowSize)
        {
            var row = rows.AsSpan(offset, RowSize);
            if ((BinaryPrimitives.ReadUInt32BigEndian(row[8..]) & ProtectedFlag) == 0 || NameOf(BinaryPrimitives.ReadUInt32BigEndian(row)) is not { } name)
            {
                continue;
            }

            count++;
            var data = read(BinaryPrimitives.ReadUInt32BigEndian(row[16..]), (checked((int)BinaryPrimitives.ReadUInt32BigEndian(row[20..])) + 15) & ~15);
            if (!IsReadable(name, Transform(row, data, contentId, passcode, false), contentId))
            {
                unreadable.Add(name);
            }
        }

        return unreadable;
    }

    /// <summary>Như trên cho một tệp gói đầy đủ (FIH), gói cập nhật (LIH) hoặc một CNT đứng riêng.</summary>
    public static IReadOnlyList<string> FindUnreadable(string packagePath, string passcode, out int count)
    {
        using var stream = File.OpenRead(packagePath);
        var origin = 0L;
        var start = Read(0, 0x60);
        if (start.AsSpan(1, 3).SequenceEqual("FIH"u8))
        {
            origin = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(0x58));
        }
        else if (start.AsSpan(1, 3).SequenceEqual("LIH"u8))
        {
            origin = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(0x30));
        }

        return FindUnreadable(Read, passcode, out count);

        byte[] Read(long offset, int size)
        {
            var data = new byte[size];
            stream.Position = origin + offset;
            stream.ReadExactly(data);
            return data;
        }
    }

    public static bool IsNpbind(ReadOnlySpan<byte> data) => data.StartsWith((ReadOnlySpan<byte>)[0xD2, 0x94, 0xA0, 0x18]);

    private static string? NameOf(uint id) => id switch
    {
        0x400 => "license.dat",
        0x401 => "license.info",
        0x402 => "nptitle.dat",
        0x403 => "npbind.dat",
        0x2020 => "uds/npbind.dat",
        0x2021 => "trophy2/npbind.dat",
        _ => null,
    };

    private static bool IsReadable(string name, byte[] plain, string contentId) => Path.GetFileName(name) switch
    {
        "license.dat" => plain.AsSpan().StartsWith("RIF\0"u8),
        "license.info" => plain.AsSpan().StartsWith(Encoding.ASCII.GetBytes(contentId)),
        "nptitle.dat" => plain.AsSpan().StartsWith("NPTD"u8),
        _ => IsNpbind(plain),
    };
}
