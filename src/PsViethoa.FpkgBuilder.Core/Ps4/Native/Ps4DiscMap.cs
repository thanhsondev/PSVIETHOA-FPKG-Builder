using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// sce_discmap.plt / sce_discmap_patch.plt: MD5 của đường dẫn → khoảng khối 64 KiB trong PKG, mỗi 32 MiB của tệp một bản ghi, xếp theo MD5 (tệp rỗng không có), phần còn
/// lại toàn 0. Bản update mang theo bảng của base để biết tệp nào nằm ở đâu.
/// </summary>
internal static class Ps4DiscMap
{
    public const string BaseName = "sce_discmap.plt";
    public const string PatchName = "sce_discmap_patch.plt";

    public const int HeaderSize = 24;
    private const int RecordSize = 24;
    private const int BlocksPerRecord = 512;

    public static int RecordBytes(IEnumerable<Ps4ImageFile> files) => HeaderSize + RecordSize * checked((int)files.Where(f => f.Content.Length > 0).Sum(f => (f.Blocks + BlocksPerRecord - 1) / BlocksPerRecord));

    private const long OldSize = 857_976;
    private const long NewSize = 3_288_792;

    /// <summary>
    /// Bảng cũ sắp đầy thì gói cần hệ thống 1.70 (bảng lớn), như orbis-pub-cmd đặt. Đo được: 28.000 bản ghi còn dùng bảng cũ, 35.748 (vừa khít bảng cũ) đã
    /// chuyển sang bảng lớn; ranh giới đúng giữa hai số đó chưa đo.
    /// </summary>
    public static uint RequiredVersion(IEnumerable<Ps4ImageFile> files) => RecordBytes(files) + RecordSize >= OldSize ? Ps4SystemParameters.DdsVersion : 0;

    /// <summary>Kích thước tệp: cố định theo phiên bản hệ thống, chỉ lớn hơn khi số bản ghi không vừa (khi đó chừa thêm chỗ cho bản ghi của chính tệp này).</summary>
    public static long FileSize(uint systemVersion, int recordBytes) => systemVersion < Ps4SystemParameters.DdsVersion ? OldSize : Math.Max(NewSize, recordBytes + RecordSize * 4L);

    /// <param name="offsets">Vị trí từng khối trong pfs_image.dat.</param>
    /// <param name="imageStart">Vị trí pfs_image.dat trong PKG.</param>
    public static byte[] Build(IReadOnlyList<Ps4ImageFile> files, long[] offsets, long imageStart, long packageBlocks, uint systemVersion)
    {
        var records = new List<byte[]>();
        foreach (var file in files.Where(f => f.Content.Length > 0))
        {
            var hash = MD5.HashData(Encoding.UTF8.GetBytes(file.Path));
            for (long part = 0; part * BlocksPerRecord < file.Blocks; part++)
            {
                var first = file.StartBlock + part * BlocksPerRecord;
                var last = Math.Min(file.StartBlock + file.Blocks, first + BlocksPerRecord);
                var from = (imageStart + offsets[first]) >> 16;
                var to = (imageStart + offsets[last] - 2) >> 16; // byte cuối nằm đúng đầu một khối thì orbis-pub-cmd không tính khối đó
                var record = new byte[RecordSize];
                hash.CopyTo(record, 0);
                BinaryPrimitives.WriteInt64BigEndian(record.AsSpan(16), part << 40 | from << 16 | to - from + 1);
                records.Add(record);
            }
        }

        records.Sort((a, b) => a.AsSpan().SequenceCompareTo(b));
        var data = new byte[HeaderSize + RecordSize * records.Count];
        "PLT "u8.CopyTo(data);
        data[4] = 2;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), records.Count);
        if (systemVersion >= Ps4SystemParameters.DdsVersion)
        {
            data[13] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(14), (uint)packageBlocks);
        }

        for (var i = 0; i < records.Count; i++)
        {
            records[i].CopyTo(data, HeaderSize + RecordSize * i);
        }

        return data;
    }
}
