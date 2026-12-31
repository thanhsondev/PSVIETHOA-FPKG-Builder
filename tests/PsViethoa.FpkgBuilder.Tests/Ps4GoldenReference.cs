using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Ps4.Native;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Bản mô tả từng phần của một PKG PS4 (header, mục metadata, PFS ngoài, bảng nén, PFS trong, từng tệp) để so gói của ta với bản đã ghi từ công cụ
/// của Sony. Chỉ là chữ: giá trị và SHA-256, không có dữ liệu gói.
/// </summary>
internal sealed class Ps4GoldenReference
{
    public string Case { get; init; } = string.Empty;

    /// <summary>Những gì được đặt cố định để hai lần đóng gói giống nhau.</summary>
    public SortedDictionary<string, string> Fixed { get; init; } = new(StringComparer.Ordinal);

    public SortedDictionary<string, string> Parts { get; init; } = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "golden", "ps4", name + ".json");

    public static Ps4GoldenReference Load(string name) => JsonSerializer.Deserialize<Ps4GoldenReference>(File.ReadAllText(PathOf(name)), Json)!;

    public string ToJson() => JsonSerializer.Serialize(this, Json).ReplaceLineEndings("\n") + "\n";

    /// <summary>Các phần khác nhau, mỗi phần một dòng; rỗng khi giống hệt.</summary>
    public IReadOnlyList<string> Differences(Ps4GoldenReference other) => Parts.Keys.Union(other.Parts.Keys).Order(StringComparer.Ordinal)
        .Where(key => Parts.GetValueOrDefault(key) != other.Parts.GetValueOrDefault(key))
        .Select(key => $"{key}: {Parts.GetValueOrDefault(key) ?? "(không có)"} ≠ {other.Parts.GetValueOrDefault(key) ?? "(không có)"}").ToArray();

    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static byte[] Seed(string package)
    {
        using var opened = new Ps4NativePackage(package, Ps4Defaults.Passcode);
        return opened.PfsSize == 0 ? new byte[16] : opened.Keys.Seed;
    }

    public static Ps4GoldenReference Describe(string name, string path)
    {
        using var package = new Ps4NativePackage(path, Ps4Defaults.Passcode);
        var parts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using (var file = File.OpenRead(path))
        {
            parts["package.sha256"] = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        }

        parts["package.bytes"] = package.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (field, at, size) in new[]
        {
            ("flags", 0x04, 4), ("entry_count", 0x10, 4), ("entry_table", 0x18, 4), ("system_entries_size", 0x1C, 4), ("body_offset", 0x20, 8), ("body_size", 0x28, 8), ("content_type", 0x74, 4),
            ("content_flags", 0x78, 4), ("promote_size", 0x7C, 4), ("version_date", 0x80, 4), ("version_hash", 0x84, 4), ("referable_blocks", 0x88, 16), ("pfs_flags", 0x408, 8),
            ("pfs_offset", 0x410, 8), ("pfs_size", 0x418, 8), ("mount_size", 0x428, 8), ("package_size", 0x430, 8), ("pfs_signed_size", 0x438, 4), ("pfs_cache_size", 0x43C, 4),
            ("pfs_image_digest", 0x440, 32), ("pfs_signed_digest", 0x460, 32), ("body_digest", 0x160, 32), ("digest_table_hash", 0x140, 32), ("header_digest", 0xFE0, 32),
        })
        {
            parts["header." + field] = Convert.ToHexString(package.Header.AsSpan(at, size)).ToLowerInvariant();
        }

        parts["header.signature"] = Hash(package.Header.AsSpan(0x1000, 256));
        foreach (var entry in package.Entries)
        {
            var stored = (entry.Flags1 & 0x80000000) != 0 ? (entry.Size + 15) & ~15L : entry.Size;
            parts[$"entry.{entry.Id:x4}"] = $"flags {entry.Flags1:x8} offset {entry.Offset:x} size {entry.Size:x} sha256 {Hash(package.ReadRaw(entry.Offset, (int)stored))}";
        }

        if (package.PfsSize > 0)
        {
            DescribeImage(package, parts);
        }

        return new Ps4GoldenReference
        {
            Case = name,
            Fixed = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["volume_ts"] = DateTimeOffset.FromUnixTimeSeconds(Ps4SyntheticSource.UnixTime).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                ["c_date"] = "2026-01-02",
                ["pfs_seed"] = package.PfsSize == 0 ? string.Empty : Convert.ToHexString(package.Keys.Seed).ToLowerInvariant(),
            },
            Parts = parts,
        };
    }

    private static void DescribeImage(Ps4NativePackage package, SortedDictionary<string, string> parts)
    {
        using var cipher = new Ps4Xts(package.Keys);
        parts["outer.superblock"] = Hash(package.Super);
        parts["outer.inodes"] = Hash(package.Inodes);
        parts["outer.data"] = $"block {package.DataBlock} compressed {package.DataLength} plain {package.PlainLength}";
        var head = new byte[0x30];
        package.ReadImage(0, head, cipher);
        parts["pfsc.header"] = Convert.ToHexString(head).ToLowerInvariant();
        var table = new byte[8 * package.BlockOffsets.Length];
        for (var i = 0; i < package.BlockOffsets.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(8 * i), package.BlockOffsets[i]);
        }

        parts["pfsc.table"] = $"{package.BlockOffsets.Length - 1} blocks {Hash(table)}";
        const int BlockSize = Ps4NativePackage.BlockSize;
        byte[] Block(long number)
        {
            var packed = new byte[package.BlockOffsets[number + 1] - package.BlockOffsets[number]];
            package.ReadImage(package.BlockOffsets[number], packed, cipher);
            if (packed.Length == BlockSize)
            {
                return packed;
            }

            var plain = new byte[BlockSize];
            using var stream = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
            stream.ReadExactly(plain);
            return plain;
        }

        var super = Block(0);
        parts["inner.superblock"] = Hash(super);
        var inodeCount = BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(0x30));
        parts["inner.blocks"] = BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(0x38)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        const int PerBlock = BlockSize / Ps4InnerImage.InodeSize;
        var inodes = new List<byte[]>();
        for (long number = 0; inodes.Count < inodeCount; number++)
        {
            var block = Block(1 + number);
            for (var i = 0; i < PerBlock && inodes.Count < inodeCount; i++)
            {
                inodes.Add(block.AsSpan(i * Ps4InnerImage.InodeSize, Ps4InnerImage.InodeSize).ToArray());
            }
        }

        byte[] Data(int inode)
        {
            var start = BinaryPrimitives.ReadInt32LittleEndian(inodes[inode].AsSpan(0x64));
            var blocks = BinaryPrimitives.ReadUInt32LittleEndian(inodes[inode].AsSpan(0x60));
            return Enumerable.Range(0, (int)blocks).SelectMany(i => Block(start + i)).ToArray();
        }

        List<(int Inode, int Type, string Name)> Entries(int inode)
        {
            var data = Data(inode);
            var list = new List<(int, int, string)>();
            for (var at = 0; at + 16 < data.Length;)
            {
                var size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 12));
                if (size == 0)
                {
                    break;
                }

                list.Add((BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at)), BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 4)),
                    Encoding.UTF8.GetString(data, at + 16, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 8)))));
                at += size;
            }

            return list;
        }

        var root = Entries(0);
        parts["inner.path_table"] = Hash(Data(root.First(e => e.Name == "flat_path_table").Inode));
        if (root.FirstOrDefault(e => e.Name == "collision_resolver") is { Inode: > 0 } resolver)
        {
            parts["inner.collision_resolver"] = Hash(Data(resolver.Inode));
        }

        var folders = 0;
        var otherFolders = new StringBuilder(); // rất nhiều thư mục: một dòng chung cho phần còn lại
        void Walk(int inode, string path)
        {
            var folder = $"inode {inode} {Hash(inodes[inode])} {Hash(Data(inode))}";
            if (++folders > 100)
            {
                otherFolders.Append(path).Append(' ').Append(folder).Append('\n');
            }
            else
            {
                parts["inner.dir " + (path.Length == 0 ? "/" : path)] = folder;
            }

            var entries = Entries(inode);
            var many = entries.Count > 100 ? new StringBuilder() : null; // thư mục rất nhiều tệp: một dòng cho cả thư mục
            foreach (var (child, type, name) in entries)
            {
                if (type == 3)
                {
                    Walk(child, path + "/" + name);
                }
                else if (type == 2)
                {
                    var size = BinaryPrimitives.ReadInt64LittleEndian(inodes[child].AsSpan(8));
                    var line = $"inode {child} {Hash(inodes[child])} size {size}" + (size < 64 << 20 ? " sha256 " + Hash(Data(child).AsSpan(0, (int)size)) : string.Empty);
                    if (many != null)
                    {
                        many.Append(name).Append(' ').Append(line).Append('\n');
                    }
                    else
                    {
                        parts[$"inner.file {path}/{name}"] = line;
                    }
                }
            }

            if (many != null)
            {
                parts[$"inner.files {path}/*"] = $"{entries.Count - 2} entries {Hash(Encoding.UTF8.GetBytes(many.ToString()))}";
            }
        }

        Walk(root.First(e => e.Name == "uroot").Inode, string.Empty);
        if (folders > 100)
        {
            parts["inner.dirs"] = $"{folders} {Hash(Encoding.UTF8.GetBytes(otherFolders.ToString()))}";
        }

    }
}
