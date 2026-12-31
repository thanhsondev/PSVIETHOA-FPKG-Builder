using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Services.Delta;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Bản mô tả từng phần của một gói PS5 đầy đủ: chỉ là chữ (giá trị và SHA-256), không có dữ liệu gói. Phần nào lệch thì tên phần nói ngay lệch ở đâu.
/// </summary>
internal sealed class Ps5GoldenReference
{
    public string Case { get; init; } = string.Empty;

    /// <summary>Thời điểm Publishing Tools ghi vào gói (mili giây Unix): thứ duy nhất đổi giữa hai lượt cùng nguồn. Engine của ta được đặt đúng giờ đó.</summary>
    public long BuildTime { get; init; }

    /// <summary>Đúng như Publishing Tools 2.79 đã ghi.</summary>
    public SortedDictionary<string, string> Sony { get; init; } = [];

    /// <summary>Chỗ ứng dụng cố ý làm khác, bằng lời; rỗng = không có chỗ nào.</summary>
    public string OnPurpose { get; init; } = string.Empty;

    /// <summary>Giá trị của ứng dụng cho những phần khác với <see cref="Sony"/>.</summary>
    public SortedDictionary<string, string> App { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "golden", "ps5", name + ".json");

    public static Ps5GoldenReference Load(string name) => JsonSerializer.Deserialize<Ps5GoldenReference>(File.ReadAllText(PathOf(name)), Json)!;

    public string ToJson() => JsonSerializer.Serialize(this, Json).ReplaceLineEndings("\n") + "\n";

    /// <summary>Các phần khác nhau, mỗi phần một dòng; rỗng khi giống hệt.</summary>
    public static IReadOnlyList<string> Differences(SortedDictionary<string, string> expected, SortedDictionary<string, string> actual) => expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal)
        .Where(key => expected.GetValueOrDefault(key) != actual.GetValueOrDefault(key))
        .Select(key => $"{key}: {expected.GetValueOrDefault(key) ?? "(không có)"} ≠ {actual.GetValueOrDefault(key) ?? "(không có)"}").ToArray();

    /// <summary>Những phần của <paramref name="actual"/> khác với <paramref name="expected"/>.</summary>
    public static SortedDictionary<string, string> Changed(SortedDictionary<string, string> expected, SortedDictionary<string, string> actual) =>
        new(expected.Keys.Union(actual.Keys).Where(key => expected.GetValueOrDefault(key) != actual.GetValueOrDefault(key)).ToDictionary(key => key, key => actual.GetValueOrDefault(key) ?? "(none)"), StringComparer.Ordinal);

    /// <summary>Giá trị ứng dụng phải ra: của Sony, trừ những phần cố ý khác.</summary>
    public SortedDictionary<string, string> Expected()
    {
        var result = new SortedDictionary<string, string>(Sony, StringComparer.Ordinal);
        foreach (var (key, value) in App)
        {
            if (value == "(none)")
            {
                result.Remove(key);
            }
            else
            {
                result[key] = value;
            }
        }

        return result;
    }

    /// <summary>
    /// Phần mang thời điểm tạo gói, hoặc mã băm phủ lên nó. Hai lượt của Publishing Tools chỉ khác nhau ở đây, nên đối chiếu một lượt mới với tệp đã lưu thì
    /// bỏ các phần này. Khi nén thì metadata mang giờ cũng được nén, cỡ của nó đổi theo giờ và kéo theo bảng khối.
    /// </summary>
    public static bool CarriesTime(string key, bool compressed) =>
        (compressed && key is "layout" or "fih.layout_digest" or "si.meta18.i2ob" or "si.meta18.i2op") ||
        key is "package.sha256" or "fih.all" or "image.metadata" or "image.digests" or "outer.all" or "cnt.header.all" or "cnt.header.digests" or "si.all" ||
        key is "cnt.entry.0001" or "cnt.entry.0080" or "cnt.entry.040a" or "cnt.entry.2000" ||
        key.StartsWith("fih.superblock", StringComparison.Ordinal) || key.EndsWith("playgo-chunk.crc", StringComparison.Ordinal) ||
        key is "si.meta18.obdg" or "si.meta18.obcc" or "si.meta18.ihsh" or "si.meta18.rhsh";

    /// <summary>Thời điểm ghi trong bảng inode của PFS ngoài, chính xác tới mili giây.</summary>
    public static long ReadBuildTime(string path)
    {
        using var package = DeltaPackageImage.Open(path);
        var inodes = package.Read(package.SuperblockOffset + DeltaPackageImage.Block, 0x100);
        return BinaryPrimitives.ReadInt64LittleEndian(inodes.AsSpan(0x18)) * 1000 + BinaryPrimitives.ReadUInt32LittleEndian(inodes.AsSpan(0x38)) / 1_000_000;
    }

    public static SortedDictionary<string, string> Describe(string path)
    {
        using var package = DeltaPackageImage.Open(path);
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["package.bytes"] = Text(new FileInfo(path).Length) };
        using (var stream = File.OpenRead(path))
        {
            parts["package.sha256"] = Hex(SHA256.HashData(stream));
            stream.Position = package.SupplementOffset;
            var supplement = new byte[stream.Length - stream.Position];
            stream.ReadExactly(supplement);
            DescribeSupplement(parts, supplement, package);
        }

        var fih = package.Fih;
        foreach (var (name, at, size) in new[]
        {
            ("head", 0x00, 0x10), ("pfs", 0x10, 0x20), ("superblock_digest", 0x30, 32), ("logical", 0x50, 0x20), ("blocks", 0x90, 0x20), ("layout_digest", 0xB0, 32), ("files", 0xF0, 0x10),
        })
        {
            parts["fih." + name] = Hex(fih.AsSpan(at, size));
        }

        parts["fih.all"] = Hash(fih);
        var image = (long)package.InnerBlocks * DeltaPackageImage.Block;
        var layoutSize = (int)BinaryPrimitives.ReadInt64LittleEndian(fih.AsSpan(0xA8));
        parts["layout.header"] = Hex(package.Read(DeltaPackageImage.Block + image, 0x10));
        parts["layout"] = $"size {layoutSize:x} sha256 {Hash(package.Read(DeltaPackageImage.Block + image, layoutSize))}";
        parts["outer.all"] = Hash(package.Read(DeltaPackageImage.Block + image, checked((int)(package.CntOffset - DeltaPackageImage.Block - image))));

        var cnt = package.Cnt;
        foreach (var (name, at, size) in new[]
        {
            ("counts", 0x10, 0x10), ("body", 0x20, 0x20), ("types", 0x70, 0x30), ("digests", 0x100, 0x80), ("image", 0x400, 0x80), ("sizes", 0x4A0, 0x40),
        })
        {
            parts["cnt.header." + name] = Hex(cnt.AsSpan(at, size));
        }

        // Ở 0x440 và 0x460 là digest của ảnh, phủ lên metadata mang giờ.
        parts["cnt.header.image"] = Hex(cnt.AsSpan(0x400, 0x40));
        parts["cnt.header.all"] = Hash(cnt.AsSpan(0, 0x2000));
        var rows = BinaryPrimitives.ReadUInt32BigEndian(cnt.AsSpan(0x18));
        foreach (var entry in package.Entries)
        {
            var row = (int)rows;
            while (BinaryPrimitives.ReadUInt32BigEndian(cnt.AsSpan(row)) != entry.Id)
            {
                row += 32;
            }

            parts[$"cnt.entry.{entry.Id:x4}"] = $"{(entry.Name.Length > 0 ? entry.Name + " " : string.Empty)}at {BinaryPrimitives.ReadUInt32BigEndian(cnt.AsSpan(row + 16)):x} flags {entry.Flags1:x8} {entry.Flags2:x8} size {entry.Size:x} sha256 {Hash(entry.Data)}";
        }

        return parts;
    }

    private static void DescribeSupplement(SortedDictionary<string, string> parts, byte[] supplement, DeltaPackageImage package)
    {
        parts["si.all"] = Hash(supplement);
        using var archive = new ZipArchive(new MemoryStream(supplement), ZipArchiveMode.Read);
        var order = 0;
        foreach (var member in archive.Entries)
        {
            using var stream = member.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var data = memory.ToArray();
            var name = $"si.{order++:d2}.{member.FullName}";
            if (!member.FullName.EndsWith("naps_meta_18.dat", StringComparison.Ordinal))
            {
                parts[name] = $"size {data.Length:x} sha256 {Hash(data)}";
            }
            else
            {
                parts[name] = $"size {data.Length:x}";
                var seen = 0;
                foreach (var (tag, table) in NapsTables.ReadMeta18(data)!)
                {
                    parts[$"si.meta18.{tag}{(tag == "ibcl" && seen++ > 0 ? ".2" : string.Empty)}"] = $"size {table.Length:x} sha256 {Hash(table)}";
                }
            }

            // Từng đoạn của ảnh trong theo chunk PlayGo; đoạn cuối (1001) là phần đệm và metadata, nơi có giờ tạo gói.
            if (member.FullName.EndsWith("naps_meta_300.dat", StringComparison.Ordinal))
            {
                for (var at = 0; at < data.Length; at += 24)
                {
                    var chunk = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(at));
                    var offset = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(at + 8));
                    var size = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(at + 16));
                    parts[chunk == InnerModel.MetadataChunk ? "image.metadata" : $"image.{at / 24:d3}.chunk{chunk}"] = $"at {offset:x} size {size:x} sha256 {Hash(package.Read(DeltaPackageImage.Block + offset, checked((int)size)))}";
                }
            }
        }
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(data).ToLowerInvariant();

    private static string Hash(ReadOnlySpan<byte> data) => Hex(SHA256.HashData(data));
}
