using System.Buffers.Binary;
using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Kiểm tra và xoá dấu vết tài khoản trong tệp <c>sce_sys/param.sfo</c> khi xuất save đã giải mã.
/// Cấu trúc khớp với <c>payload/psviethoa-helper/src/save_sfo.c</c> và <c>saves.c</c>:
/// đặt 0 cho <c>ACCOUNT_ID</c>, mã người dùng (<c>USER_ID</c> và <c>PARAMS+4</c>) và dấu người dùng 32 byte (<c>PARAMS+8</c>).
/// </summary>
internal static class SaveSfoScrubber
{
    private const int HeaderSize = 20;
    private const int EntrySize = 16;
    private const int ParamsUserIdOffset = 4;
    private const int ParamsUserIdLength = 4;
    private const int ParamsUserMarkOffset = 8;
    private const int ParamsUserMarkLength = 32;

    /// <summary>
    /// Nếu <paramref name="data"/> là một <c>param.sfo</c> hợp lệ, trả về bản sao đã xoá <c>ACCOUNT_ID</c>, mã người dùng và dấu 32 byte ở <c>PARAMS+8</c>.
    /// Nếu không hợp lệ (ví dụ vùng giữ chỗ toàn số 0), giữ nguyên dữ liệu.
    /// </summary>
    public static byte[] Scrub(byte[] data)
    {
        if (!TryParseEntries(data, out var entries))
        {
            return data;
        }

        var copy = (byte[])data.Clone();
        foreach (var entry in entries)
        {
            if (entry.Key == "ACCOUNT_ID")
            {
                if (entry.Length >= 8)
                {
                    copy.AsSpan(entry.ValueOffset, entry.Length).Clear();
                }
            }
            else if (entry.Key == "USER_ID")
            {
                if (entry.Length >= ParamsUserIdLength)
                {
                    copy.AsSpan(entry.ValueOffset, ParamsUserIdLength).Clear();
                }
            }
            else if (entry.Key == "PARAMS")
            {
                if (entry.Length >= ParamsUserIdOffset + ParamsUserIdLength)
                {
                    copy.AsSpan(entry.ValueOffset + ParamsUserIdOffset, ParamsUserIdLength).Clear();
                }

                if (entry.Length >= ParamsUserMarkOffset + ParamsUserMarkLength)
                {
                    copy.AsSpan(entry.ValueOffset + ParamsUserMarkOffset, ParamsUserMarkLength).Clear();
                }
            }
        }

        return copy;
    }

    /// <summary>Kiểm tra cấu trúc <c>param.sfo</c> đúng như <c>save_sfo_valid</c> của helper.</summary>
    public static bool IsValid(ReadOnlySpan<byte> buf) => TryParseEntries(buf, out _);

    private readonly record struct SfoEntry(string Key, int ValueOffset, int Length, int Capacity);

    private static bool TryParseEntries(ReadOnlySpan<byte> buf, out List<SfoEntry> entries)
    {
        entries = [];
        if (buf.Length < HeaderSize)
        {
            return false;
        }

        if (buf[0] != 0 || buf[1] != (byte)'P' || buf[2] != (byte)'S' || buf[3] != (byte)'F')
        {
            return false;
        }

        var keyTableOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(8, 4));
        var dataTableOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(12, 4));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(16, 4));
        if (count == 0 || count > (uint)((buf.Length - HeaderSize) / EntrySize))
        {
            return false;
        }

        var entriesEnd = (ulong)HeaderSize + (ulong)count * EntrySize;
        if (keyTableOffset < entriesEnd || keyTableOffset >= dataTableOffset || dataTableOffset > (ulong)buf.Length)
        {
            return false;
        }

        entries = new List<SfoEntry>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var offset = HeaderSize + (int)i * EntrySize;
            var keyRel = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(offset, 2));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset + 4, 4));
            var capacity = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset + 8, 4));
            var valueRel = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset + 12, 4));

            var keyPos = (ulong)keyTableOffset + keyRel;
            var valPos = (ulong)dataTableOffset + valueRel;
            if (keyPos >= dataTableOffset || length > capacity || valPos > (ulong)buf.Length || capacity > (ulong)buf.Length - valPos)
            {
                entries = [];
                return false;
            }

            var keySpan = buf.Slice((int)keyPos, (int)(dataTableOffset - keyPos));
            var nul = keySpan.IndexOf((byte)0);
            if (nul < 0)
            {
                entries = [];
                return false;
            }

            var key = Encoding.ASCII.GetString(keySpan[..nul]);
            entries.Add(new SfoEntry(key, (int)valPos, (int)length, (int)capacity));
        }

        return true;
    }
}
