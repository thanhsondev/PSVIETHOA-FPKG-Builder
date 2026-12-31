using System.Buffers.Binary;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// playgo-chunk.dat: 256 byte đầu có bảy con trỏ (offset, size) từ 0xC0. Mục 0 là thuộc tính chunk (32 byte mỗi chunk), mục 1 danh sách số thứ tự
/// đoạn của từng chunk, mục 3 các đoạn (offset, size) phủ kín ảnh. Đổi bố cục vật lý chỉ phải viết lại mục 1, mục 3 và hai trường của mục 0.
/// </summary>
public static class DeltaPlayGo
{
    private const int HeaderSize = 256;
    private const int Pointers = 0xC0;
    private const int Sections = 7;

    public static byte[][] ReadSections(byte[] data) => Enumerable.Range(0, Sections).Select(index =>
    {
        var offset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(Pointers + index * 8));
        var size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(Pointers + index * 8 + 4));
        return data.AsSpan(offset, size).ToArray();
    }).ToArray();

    /// <summary>Cùng tệp với các đoạn mới. <paramref name="extents"/> phải liền nhau và phủ từ 0 tới hết ảnh.</summary>
    public static byte[] Rebuild(byte[] source, IReadOnlyList<DeltaPlayGoExtent> extents)
    {
        var sections = ReadSections(source);
        var chunkCount = sections[0].Length / 32;
        var references = Enumerable.Range(0, chunkCount).Select(_ => new List<int>()).ToArray();
        for (var index = 0; index < extents.Count; index++)
        {
            foreach (var chunk in extents[index].Chunks.Split(',').Select(int.Parse))
            {
                references[chunk].Add(index);
            }
        }

        sections[1] = new byte[references.Sum(list => list.Count) * 4];
        var cursor = 0;
        for (var chunk = 0; chunk < chunkCount; chunk++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(sections[0].AsSpan(chunk * 32 + 4), checked((ushort)references[chunk].Count));
            BinaryPrimitives.WriteUInt32LittleEndian(sections[0].AsSpan(chunk * 32 + 24), (uint)cursor);
            foreach (var index in references[chunk])
            {
                BinaryPrimitives.WriteInt32LittleEndian(sections[1].AsSpan(cursor), index);
                cursor += 4;
            }
        }

        sections[3] = new byte[extents.Count * 16];
        for (var index = 0; index < extents.Count; index++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sections[3].AsSpan(index * 16), extents[index].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(sections[3].AsSpan(index * 16 + 8), extents[index].Size);
        }

        var total = sections.Aggregate(HeaderSize, (sum, section) => (sum + section.Length + 15) & ~15);
        var result = new byte[total];
        source.AsSpan(0, HeaderSize).CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x10), total);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x20), extents.Count);
        var offset = HeaderSize;
        for (var index = 0; index < Sections; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(Pointers + index * 8), offset);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(Pointers + index * 8 + 4), sections[index].Length);
            sections[index].CopyTo(result, offset);
            offset = (offset + sections[index].Length + 15) & ~15;
        }

        return result;
    }
}
