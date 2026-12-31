using System.Buffers.Binary;
using LibProsperoPkg.PFS.Compression;
using LibProsperoPkg.PKG;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Sửa một lỗi đọc của LibProsperoPkg: nửa khối 128 KiB chỉ gồm một giá trị byte được Publishing Tools (và engine của ứng dụng) lưu bằng bảng Huffman có đúng
/// một ký hiệu, thư viện giải nó ra toàn số 0 thay vì giá trị đó. Đo trên gói của cả hai bên: chỉ những nửa khối như vậy sai, mọi thứ khác đúng.
/// </summary>
internal sealed class NapsConstantBlocks
{
    private const int Half = 0x20000;
    private const int PackedSize = 8;

    private readonly List<(long Start, int Length, long Stored)> _candidates = [];

    public NapsConstantBlocks(IEnumerable<ProsperoNapsSpan> spans)
    {
        foreach (var span in spans)
        {
            var first = Math.Min(Half, span.UncompressedLength);
            Add(span.UncompressedOffset, first, span.StoredOffset, span.UncompressedLength > Half ? span.FirstChunkCompressedLength : span.CompressedLength, span.Even);
            if (span.UncompressedLength > Half)
            {
                Add(span.UncompressedOffset + Half, span.UncompressedLength - Half, span.StoredOffset + span.FirstChunkCompressedLength, span.CompressedLength - span.FirstChunkCompressedLength, span.Odd);
            }
        }

        _candidates.Sort((a, b) => a.Start.CompareTo(b.Start));

        // Kiểu 1 = không có LZ; dữ liệu dài đúng 8 byte thì lưu thẳng, không phải bảng một ký hiệu.
        void Add(long start, int length, long stored, int packed, byte mode)
        {
            if (packed == PackedSize && mode == 1 && length > PackedSize)
            {
                _candidates.Add((start, length, stored));
            }
        }
    }

    /// <summary>Giải nén một đoạn của ảnh lôgic, đúng cả ở các nửa khối một giá trị.</summary>
    public static byte[] Decompress(Stream image, NapsLayoutDocument layout, ProsperoNapsSpan span)
    {
        var data = ProsperoNapsImage.DecompressRange(image, layout, span.UncompressedOffset, span.UncompressedLength);
        if (span.CompressedLength < span.UncompressedLength)
        {
            new NapsConstantBlocks([span]).Repair(image, span.UncompressedOffset, data);
        }

        return data;
    }

    /// <summary>Điền lại các nửa khối một giá trị nằm trong <paramref name="data"/>, dữ liệu thư viện vừa giải từ <paramref name="offset"/>.</summary>
    public void Repair(Stream image, long offset, Span<byte> data)
    {
        // Nửa khối đầu tiên có thể chạm vào đoạn này: mọi nửa khối dài tối đa 128 KiB.
        int low = 0, high = _candidates.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_candidates[middle].Start + Half <= offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        Span<byte> packed = stackalloc byte[PackedSize];
        for (; low < _candidates.Count && _candidates[low].Start < offset + data.Length; low++)
        {
            var (start, length, stored) = _candidates[low];
            var from = Math.Max(start, offset);
            var to = Math.Min(start + length, offset + data.Length);
            if (from >= to)
            {
                continue;
            }

            image.Position = stored;
            image.ReadExactly(packed);
            if (TryReadConstant(packed, length, out var value))
            {
                data[(int)(from - offset)..(int)(to - offset)].Fill(value);
            }
        }
    }

    /// <summary>Mảng Huffman của Kraken với một ký hiệu: 5 byte đầu ghi cỡ, rồi "00", số ký hiệu (8 bit) = 1, ký hiệu (8 bit).</summary>
    internal static bool TryReadConstant(ReadOnlySpan<byte> packed, int length, out byte value)
    {
        value = 0;
        if (packed.Length != PackedSize || (packed[0] & 0xF0) != 0x20)
        {
            return false;
        }

        var sizes = BinaryPrimitives.ReadUInt32BigEndian(packed[1..]);
        var count = (int)((sizes >> 18 | (uint)packed[0] << 14) & 0x3FFFF) + 1;
        var table = packed[5] << 16 | packed[6] << 8 | packed[7];
        if ((sizes & 0x3FFFF) != 3 || count != length || table >> 14 != 1)
        {
            return false;
        }

        value = (byte)(table >> 6);
        return true;
    }
}
