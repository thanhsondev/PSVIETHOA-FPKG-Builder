using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Bản mô tả từng phần của một bản cập nhật PS5 và gói đầy đủ đi kèm: chỉ là chữ (giá trị và SHA-256), không có dữ liệu gói. Phần nào lệch thì tên phần nói
/// ngay lệch ở đâu.
/// </summary>
internal sealed class DeltaGoldenReference
{
    public string Case { get; init; } = string.Empty;

    /// <summary>Thời điểm Publishing Tools ghi vào từng bản cập nhật (mili giây Unix): thứ duy nhất đổi giữa hai lượt cùng nguồn. Engine của ta được đặt đúng giờ đó.</summary>
    public List<long> BuildTimes { get; init; } = [];

    /// <summary>Từng bản cập nhật của trường hợp này, đúng như Publishing Tools 2.79 đã ghi.</summary>
    public List<SortedDictionary<string, string>> Sony { get; init; } = [];

    /// <summary>Chỗ ứng dụng cố ý làm khác, bằng lời.</summary>
    public string OnPurpose { get; init; } = string.Empty;

    /// <summary>Giá trị của ứng dụng với cách chọn khối của nó (<see cref="DeltaOptions"/> mặc định), cho từng bản cập nhật.</summary>
    public List<SortedDictionary<string, string>> App { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "golden", "ps5-delta", name + ".json");

    public static DeltaGoldenReference Load(string name) => JsonSerializer.Deserialize<DeltaGoldenReference>(File.ReadAllText(PathOf(name)), Json)!;

    public string ToJson() => JsonSerializer.Serialize(this, Json).ReplaceLineEndings("\n") + "\n";

    /// <summary>Các phần khác nhau, mỗi phần một dòng; rỗng khi giống hệt.</summary>
    public static IReadOnlyList<string> Differences(SortedDictionary<string, string> expected, SortedDictionary<string, string> actual) => expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal)
        .Where(key => expected.GetValueOrDefault(key) != actual.GetValueOrDefault(key))
        .Select(key => $"{key}: {expected.GetValueOrDefault(key) ?? "(không có)"} ≠ {actual.GetValueOrDefault(key) ?? "(không có)"}").ToArray();

    /// <summary>Thời điểm ghi trong bảng inode của PFS ngoài, chính xác tới mili giây.</summary>
    public static long BuildTime(string update)
    {
        using var package = DeltaPackageStack.OpenAlone(update);
        var fih = package.Read(0, DeltaPackageImage.Block);
        var inodes = package.Read(BinaryPrimitives.ReadInt64LittleEndian(fih.AsSpan(0x20)) + DeltaPackageImage.Block, 0x100);
        return BinaryPrimitives.ReadInt64LittleEndian(inodes.AsSpan(0x18)) * 1000 + BinaryPrimitives.ReadUInt32LittleEndian(inodes.AsSpan(0x38)) / 1_000_000;
    }

    public static SortedDictionary<string, string> Describe(string update, string full)
    {
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["update.sha256"] = HashFile(update),
            ["full.sha256"] = HashFile(full),
            ["update.bytes"] = Text(new FileInfo(update).Length),
            ["full.bytes"] = Text(new FileInfo(full).Length),
        };
        using var view = DeltaUpdateView.Open(update);
        using var package = DeltaPackageStack.OpenAlone(update);
        parts["lih.header"] = Hex(view.Read(0, 0x60));
        var fih = package.Read(0, DeltaPackageImage.Block);
        foreach (var (name, at, size) in new[]
        {
            ("head", 0x00, 0x10), ("pfs", 0x10, 0x20), ("superblock_digest", 0x30, 32), ("cnt", 0x58, 8), ("content_digest", 0x70, 32), ("blocks", 0x90, 0x20), ("layout_digest", 0xB0, 32), ("origin_digest", 0xD0, 32),
        })
        {
            parts["fih." + name] = Hex(fih.AsSpan(at, size));
        }

        parts["fih.all"] = Hash(fih);
        parts["blocks.table"] = Runs(view.Table);
        for (var index = 0; index < view.Table.Length; index++)
        {
            if (view.Table[index] >= DeltaRelocation.FromUpdate && index > 0)
            {
                parts[$"blocks.new.{index:d5}"] = Hash(package.Read((long)index * DeltaPackageImage.Block, DeltaPackageImage.Block))[..16];
            }
        }

        var cnt = view.Container;
        foreach (var (name, at, size) in new[]
        {
            ("counts", 0x10, 0x10), ("body", 0x20, 0x10), ("types", 0x74, 0x0C), ("dates", 0x80, 8), ("generation", 0x88, 0x10), ("digests", 0x100, 0x80), ("image", 0x400, 0x80), ("sizes", 0x4A0, 0x40), ("header_digest", 0xFE0, 32),
        })
        {
            parts["cnt.header." + name] = Hex(cnt.AsSpan(at, size));
        }

        parts["cnt.header.all"] = Hash(cnt.AsSpan(0, 0x2000));
        foreach (var entry in DeltaCnt.ParseEntries(cnt))
        {
            parts[$"cnt.entry.{entry.Id:x4}"] = $"flags {entry.Flags1:x8} {entry.Flags2:x8} size {entry.Size:x} sha256 {Hash(entry.Data)}";
        }

        var supplement = view.ReadSupplement();
        parts["si.all"] = Hash(supplement);
        using var archive = new ZipArchive(new MemoryStream(supplement), ZipArchiveMode.Read);
        var order = 0;
        foreach (var member in archive.Entries)
        {
            using var stream = member.Open();
            using var data = new MemoryStream();
            stream.CopyTo(data);
            parts[$"si.{order++:d2}.{member.FullName}"] = $"size {data.Length:x} sha256 {Hash(data.ToArray())}";
        }

        return parts;
    }

    /// <summary>"0 u1; 1-40 b1-40; …": từng đoạn khối liền nhau của gói mới và nơi lấy nó (b = trạng thái trước, u = tệp cập nhật).</summary>
    private static string Runs(uint[] table)
    {
        var text = new StringBuilder();
        for (var index = 0; index < table.Length;)
        {
            var count = 1;
            while (index + count < table.Length && table[index + count] == table[index] + count)
            {
                count++;
            }

            var number = table[index] & ~DeltaRelocation.FromUpdate;
            text.Append(index).Append(count > 1 ? $"-{index + count - 1}" : string.Empty).Append(table[index] >= DeltaRelocation.FromUpdate ? " u" : " b").Append(number).Append(count > 1 ? $"-{number + count - 1}" : string.Empty).Append("; ");
            index += count;
        }

        return text.ToString().TrimEnd(' ', ';');
    }

    private static string Text(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(data).ToLowerInvariant();

    private static string Hash(ReadOnlySpan<byte> data) => Hex(SHA256.HashData(data));

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Hex(SHA256.HashData(stream));
    }
}
