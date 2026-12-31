using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// ELF trần của CPU → SELF ký giả, đúng từng byte như Publishing Tools đổi khi gặp một tệp như vậy trong nguồn (homebrew, bản vá chưa ký). Không có
/// chữ ký nào: các vùng chữ ký và mã băm đều là số 0.
/// </summary>
public static class SelfConverter
{
    private const uint ElfMagic = 0x464C457F;
    private const int ElfHeaderSize = 64;
    private const int ProgramHeaderSize = 56;
    private const int EntrySize = 32;
    private const int PageSize = 0x4000;
    private const uint Load = 1;
    private const uint DynamicLibraryData = 0x61000000;
    private const uint Relro = 0x61000010;
    private const uint Comment = 0x6FFFFF00;
    private const uint Version = 0x6FFFFF01;

    /// <summary>false khi tệp không phải ELF 64 bit lành lặn (Publishing Tools cũng báo lỗi).</summary>
    public static bool TryConvert(ReadOnlySpan<byte> elf, out byte[] self)
    {
        self = [];
        if (elf.Length < ElfHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(elf) != ElfMagic || elf[4] != 2 || elf[5] != 1)
        {
            return false;
        }

        var type = BinaryPrimitives.ReadUInt16LittleEndian(elf[16..]);
        var table = BinaryPrimitives.ReadInt64LittleEndian(elf[32..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(elf[56..]);
        if (table != ElfHeaderSize || BinaryPrimitives.ReadUInt16LittleEndian(elf[54..]) != ProgramHeaderSize || elf.Length < ElfHeaderSize + count * ProgramHeaderSize)
        {
            return false;
        }

        var segments = new List<(int Index, int Offset, int Size)>();
        var version = ReadOnlySpan<byte>.Empty;
        for (var index = 0; index < count; index++)
        {
            var header = elf[(ElfHeaderSize + index * ProgramHeaderSize)..];
            var kind = BinaryPrimitives.ReadUInt32LittleEndian(header);
            var offset = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
            var size = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
            if (kind is not (Load or DynamicLibraryData or Relro or Comment or Version) || size == 0)
            {
                continue;
            }

            if (offset < 0 || size < 0 || offset > elf.Length - size)
            {
                return false;
            }

            if (kind == Version)
            {
                version = elf.Slice((int)offset, (int)size);
            }
            else
            {
                segments.Add((index, (int)offset, (int)size));
            }
        }

        if (segments.Count == 0)
        {
            return false;
        }

        // Mỗi đoạn hai mục: bảng mã băm của từng trang 16 KiB (toàn số 0) rồi dữ liệu.
        var entries = segments.Count * 2;
        var headers = ElfHeaderSize + count * ProgramHeaderSize;
        var info = Align(EntrySize + entries * EntrySize + headers);
        var headerSize = info + 0x70;
        var metadataSize = entries * 0x60 + 0x1B0;
        var rows = new List<(ulong Flags, int Offset, int Size, int Source)>();
        var cursor = headerSize + metadataSize;
        foreach (var (index, offset, size) in segments)
        {
            var digests = (size + PageSize - 1) / PageSize * 32;
            rows.Add((0x10004 | (ulong)(rows.Count + 1) << 20, cursor, digests, -1));
            cursor = Align(cursor + digests);
            rows.Add((0x2804 | (ulong)index << 20, cursor, size, offset));
            cursor += size;
            if (index != segments[^1].Index)
            {
                cursor = Align(cursor);
            }
        }

        var result = new byte[cursor + version.Length];
        ReadOnlySpan<byte> magic = [0x54, 0x14, 0xF5, 0xEE, 0x10, 0x01, 0x01, 0x12, 0x01, 0x01, 0x00, 0x10];
        magic.CopyTo(result);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12), checked((ushort)headerSize));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), checked((ushort)metadataSize));
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(16), cursor);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(24), (ushort)entries);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(26), 0x32);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = result.AsSpan(EntrySize + index * EntrySize);
            BinaryPrimitives.WriteUInt64LittleEndian(row, rows[index].Flags);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], rows[index].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(row[16..], rows[index].Size);
            BinaryPrimitives.WriteInt64LittleEndian(row[24..], rows[index].Size);
            if (rows[index].Source >= 0)
            {
                elf.Slice(rows[index].Source, rows[index].Size).CopyTo(result.AsSpan(rows[index].Offset));
            }
        }

        elf[..headers].CopyTo(result.AsSpan(EntrySize + entries * EntrySize));
        // Authority ID giả: thư viện (ET_DYN, SCE_DYNAMIC) và chương trình.
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(info), type is 3 or 0xFE18 ? 0x4100000000000002UL : 0x4100000000000001UL);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(info + 8), 1);
        SHA256.HashData(elf, result.AsSpan(info + 32, 32));
        result[info + 0x40] = 3;
        version.CopyTo(result.AsSpan(cursor));
        self = result;
        return true;
    }

    private static int Align(int value) => (value + 15) & ~15;
}
