using LibProsperoPkg.PFS.Compression;
using System.Buffers.Binary;
using System.Text;
using LibProsperoPkg.PKG;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// naps_meta_18.dat: danh sách bản ghi (thẻ 4 byte ghi ngược, u32 phiên bản, u64 độ dài, dữ liệu). Bộ công cụ Sony kèm theo ghi tệp này dạng rõ;
/// LibProsperoPkg mã hoá bản của chính nó, nên khi đọc phải thử cả hai.
/// </summary>
public sealed class DeltaMeta18
{
    private readonly List<(string Tag, uint Version, byte[] Data)> _records;

    private DeltaMeta18(List<(string, uint, byte[])> records) => _records = records;

    /// <summary>Null khi không đọc được (tệp thiếu, hoặc mã hoá bằng khoá lạ).</summary>
    public static DeltaMeta18? Read(byte[]? data)
    {
        if (data == null || data.Length == 0)
        {
            return null;
        }

        return Parse(data) ?? (data.Length % 16 == 0 ? Parse(ProsperoNapsMeta.DecryptMeta18(data)) : null);
    }

    public byte[]? this[string tag, int occurrence = 0]
    {
        get => _records.Where(record => record.Tag == tag).Skip(occurrence).Select(record => record.Data).FirstOrDefault();
        set
        {
            var index = _records.Select((record, position) => (record.Tag, position)).Where(item => item.Tag == tag).Skip(occurrence).First().position;
            _records[index] = _records[index] with { Data = value! };
        }
    }

    public byte[] Write()
    {
        using var output = new MemoryStream();
        Span<byte> header = stackalloc byte[16];
        foreach (var (tag, version, data) in _records)
        {
            for (var index = 0; index < 4; index++)
            {
                header[index] = (byte)tag[3 - index];
            }

            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], version);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], data.Length);
            output.Write(header);
            output.Write(data);
        }

        return output.ToArray();
    }

    private static DeltaMeta18? Parse(byte[] data)
    {
        var records = new List<(string, uint, byte[])>();
        var offset = 0;
        while (offset < data.Length)
        {
            if (offset + 16 > data.Length)
            {
                return null;
            }

            var tag = Encoding.Latin1.GetString([data[offset + 3], data[offset + 2], data[offset + 1], data[offset]]);
            var size = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset + 8));
            if (tag.Any(letter => !char.IsAsciiLetterOrDigit(letter)) || size < 0 || size > data.Length - offset - 16)
            {
                return null;
            }

            records.Add((tag, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4)), data.AsSpan(offset + 16, (int)size).ToArray()));
            offset += 16 + (int)size;
        }

        return records.Count > 0 && records[0].Item1 == "phdr" ? new DeltaMeta18(records) : null;
    }

    /// <summary>
    /// Mỗi dòng của các bảng theo khối (i2ob, ihsh…) nói về khối nén nào; -1 = chỗ trống trong bảng tệp. Gói của LibProsperoPkg có dòng cho chỗ trống, gói của
    /// Publishing Tools và engine mới thì không. Null khi số dòng không khớp bố cục.
    /// </summary>
    public static int[]? SpanOfRows(NapsLayoutDocument layout, IReadOnlyList<ProsperoNapsSpan> spans, int rows)
    {
        var order = spans.Select((span, index) => (Offset: span.UncompressedOffset, Span: index));
        if (rows != spans.Count)
        {
            order = order.Concat(layout.FileOffsets.Take(layout.FileOffsets.Count - 1).Where(file => file.Continuation).Select(file => (Offset: (long)file.UncompressedOffsetStart, Span: -1)));
        }

        var result = order.OrderBy(row => row.Offset).Select(row => row.Span).ToArray();
        return result.Length == rows ? result : null;
    }
}
