using System.Buffers.Binary;
using LibProsperoPkg.PFS;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// Lớp PFS ngoài dạng rõ (PLAINTEXT_NOAUTH): pfs_image.dat đứng đầu, rồi naps_pkg_layout.dat và vài sector cấu trúc. Vì dữ liệu đứng trước nên ảnh
/// trong được ghi thẳng vào chỗ cuối cùng của nó; phần đuôi chỉ cần digest của từng sector.
/// </summary>
internal sealed class OuterImage
{
    private const int Sector = InnerModel.Sector;
    private const int DirectBlocks = 12;
    private const int IndirectEntries = 1820;
    private const int IndirectLevels = 5;
    private const int SignatureSize = 36;
    private static readonly string[] Names = ["pfs_image.dat", "naps_pkg_layout.dat"];

    /// <summary>Đứng ở chỗ của seed ngẫu nhiên khi lớp ngoài không mã hoá.</summary>
    public static ReadOnlySpan<byte> PlainMarker => "PPRPLAIN-NOAUTH!"u8;

    /// <summary>Phần nối sau pfs_image.dat.</summary>
    public required byte[] Tail { get; init; }

    /// <summary>SHA3-256 của mọi sector của lớp ngoài, kể cả pfs_image.dat.</summary>
    public required byte[] Digests { get; init; }

    public required int SuperblockIndex { get; init; }

    public long Size => (long)Digests.Length / 32 * Sector;

    /// <param name="innerDigests">SHA3-256 của từng sector của pfs_image.dat.</param>
    /// <param name="innerLogicalSize">Cỡ ảnh trong khi giải nén.</param>
    public static OuterImage Build(ReadOnlySpan<byte> innerDigests, long innerLogicalSize, byte[] layout, long seconds, uint nanoseconds)
    {
        var innerSectors = innerDigests.Length / 32;
        var layoutSectors = Math.Max(1, (layout.Length + Sector - 1) / Sector);
        int[] first = [0, innerSectors];
        int[] count = [innerSectors, layoutSectors];
        long[] sizes = [(long)innerSectors * Sector, layout.Length];
        long[] logical = [innerLogicalSize, layout.Length];
        var superblock = innerSectors + layoutSectors;
        int inodeTable = superblock + 1, superRoot = superblock + 2, pathTable = superblock + 3, next = superblock + 4;
        var trees = count.Select(blocks => PlanTrees(blocks, ref next)).ToArray();
        var root = next;
        var total = root + 1;
        var tail = new byte[checked((total - innerSectors) * Sector)];
        var digests = new byte[total * 32];
        innerDigests.CopyTo(digests);
        layout.CopyTo(tail, 0);
        for (var sector = innerSectors; sector < superblock; sector++)
        {
            Seal(sector);
        }

        Dirents(superRoot, [("inode_flat_path_table", 1, DirentType.File), ("uroot", 2, DirentType.Directory)]);
        PathTable(At(pathTable));
        Seal(pathTable);
        Dirents(root, [(".", 2, DirentType.Dot), ("..", 2, DirentType.DotDot), .. Names.Select((name, index) => (name, 3 + index, DirentType.File))]);

        using (var inodes = new MemoryStream())
        {
            MetaInode(0x416D, 1, 0x2000C, Sector, superRoot).WriteToStream(inodes);
            MetaInode(0x816D, 1, 0x2000C, 64 + Names.Length * 16, pathTable).WriteToStream(inodes);
            MetaInode(0x416D, 3, 0xC, Sector, root).WriteToStream(inodes);
            for (var file = 0; file < Names.Length; file++)
            {
                var inode = Inode(0x816D, 1, (uint)(InodeFlags.compressed | InodeFlags.unk2 | InodeFlags.unk3), sizes[file]);
                inode.SizeCompressed = logical[file];
                inode.Blocks = (uint)count[file];
                for (var index = 0; index < Math.Min(count[file], DirectBlocks); index++)
                {
                    inode.db[index].sig = Digest(first[file] + index);
                    inode.db[index].block = first[file] + index;
                }

                for (var level = 0; level < trees[file].Count; level++)
                {
                    WriteTree(trees[file][level], first[file]);
                    inode.ib[level].sig = Digest(trees[file][level].Sector);
                    inode.ib[level].block = trees[file][level].Sector;
                }

                inode.WriteToStream(inodes);
            }

            inodes.ToArray().CopyTo(At(inodeTable));
            Seal(inodeTable);
        }

        var header = new PfsHeader
        {
            Version = 2,
            ReadOnly = 1,
            Mode = PfsMode.Signed | PfsMode.Encrypted | PfsMode.UnknownFlagAlwaysSet,
            BlockSize = Sector,
            NBlock = 1,
            DinodeCount = 3 + Names.Length,
            Ndblock = total,
            DinodeBlockCount = 1,
            UnknownIndex = 1,
            Seed = PlainMarker.ToArray(),
            InodeBlockSig = TableInode(),
        };
        using (var stream = new MemoryStream())
        {
            header.WriteToStream(stream);
            stream.ToArray().CopyTo(At(superblock));
        }

        ProsperoOuterPfsSignature.WriteSuperblockIcv(At(superblock));
        Seal(superblock);
        return new OuterImage { Tail = tail, Digests = digests, SuperblockIndex = superblock };

        Span<byte> At(int sector) => tail.AsSpan((sector - innerSectors) * Sector, Sector);

        void Seal(int sector) => Fast.FastNative.Sha3(At(sector), digests.AsSpan(sector * 32, 32));

        byte[] Digest(int sector) => digests.AsSpan(sector * 32, 32).ToArray();

        void Dirents(int sector, IEnumerable<(string Name, int Inode, DirentType Type)> entries)
        {
            using var stream = new MemoryStream();
            foreach (var (name, inode, type) in entries)
            {
                new PfsDirent { Name = name, InodeNumber = (uint)inode, Type = type }.WriteToStream(stream);
            }

            stream.ToArray().CopyTo(At(sector));
            Seal(sector);
        }

        DinodeS32 Inode(ushort mode, ushort links, uint flags, long size) => new()
        {
            Mode = (InodeMode)mode,
            Nlink = links,
            Flags = (InodeFlags)flags,
            Size = size,
            SizeCompressed = size,
            Time1_sec = seconds,
            Time2_sec = seconds,
            Time3_sec = seconds,
            Time4_sec = seconds,
            Time1_nsec = nanoseconds,
            Time2_nsec = nanoseconds,
            Time3_nsec = nanoseconds,
            Time4_nsec = nanoseconds,
        };

        DinodeS32 MetaInode(ushort mode, ushort links, uint flags, long size, int sector)
        {
            var inode = Inode(mode, links, flags, size);
            inode.Blocks = 1;
            inode.db[0].sig = Digest(sector);
            inode.db[0].block = sector;
            return inode;
        }

        DinodeS64 TableInode()
        {
            var inode = new DinodeS64
            {
                Mode = 0,
                Flags = 0,
                Nlink = 1,
                Size = Sector,
                SizeCompressed = Sector,
                Blocks = 1,
                Time1_sec = seconds,
                Time2_sec = seconds,
                Time3_sec = seconds,
                Time4_sec = seconds,
                Time1_nsec = nanoseconds,
                Time2_nsec = nanoseconds,
                Time3_nsec = nanoseconds,
                Time4_nsec = nanoseconds,
            };
            inode.db[0].sig = Digest(inodeTable);
            inode.db[0].block = inodeTable;
            return inode;
        }

        void WriteTree(Tree tree, int firstSector)
        {
            var map = At(tree.Sector);
            if (tree.Children.Count == 0)
            {
                for (var index = 0; index < tree.Count; index++)
                {
                    Write(map, index, firstSector + tree.First + index);
                }
            }
            else
            {
                for (var index = 0; index < tree.Children.Count; index++)
                {
                    WriteTree(tree.Children[index], firstSector);
                    Write(At(tree.Sector), index, tree.Children[index].Sector);
                }
            }

            Seal(tree.Sector);
        }

        void Write(Span<byte> map, int index, int sector)
        {
            digests.AsSpan(sector * 32, 32).CopyTo(map[(index * SignatureSize)..]);
            BinaryPrimitives.WriteInt32LittleEndian(map[(index * SignatureSize + 32)..], sector);
        }
    }

    private sealed record Tree(int Sector, int First, int Count, List<Tree> Children);

    /// <summary>12 sector đầu nằm trong inode; sau đó cây một cấp, hai cấp… mỗi sector bảng chỉ tới 1820 sector.</summary>
    private static List<Tree> PlanTrees(int blocks, ref int next)
    {
        var trees = new List<Tree>();
        var first = DirectBlocks;
        long capacity = 1;
        for (var level = 0; level < IndirectLevels && first < blocks; level++)
        {
            capacity *= IndirectEntries;
            var count = (int)Math.Min(blocks - first, capacity);
            trees.Add(PlanTree(first, count, capacity / IndirectEntries, ref next));
            first += count;
        }

        return trees;
    }

    private static Tree PlanTree(int first, int count, long perChild, ref int next)
    {
        var tree = new Tree(next++, first, count, []);
        if (perChild > 1)
        {
            for (var done = 0; done < count;)
            {
                var size = (int)Math.Min(count - done, perChild);
                tree.Children.Add(PlanTree(first + done, size, perChild / IndirectEntries, ref next));
                done += size;
            }
        }

        return tree;
    }

    private static void PathTable(Span<byte> table)
    {
        BinaryPrimitives.WriteInt32LittleEndian(table, 1);
        BinaryPrimitives.WriteInt32LittleEndian(table[4..], 16);
        BinaryPrimitives.WriteInt32LittleEndian(table[8..], 64);
        "\u007fFLT"u8.CopyTo(table[32..]);
        BinaryPrimitives.WriteInt32LittleEndian(table[44..], Names.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(table[48..], 0x92CA8AAB26A24F51);
        BinaryPrimitives.WriteUInt64LittleEndian(table[56..], 0x09BBB761A41BC44D);
        for (var index = 0; index < Names.Length; index++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(table[(64 + index * 16)..], ProsperoPs5FlatPathTable.HashPath(Names[index]));
            BinaryPrimitives.WriteUInt64LittleEndian(table[(72 + index * 16)..], (ulong)(3 + index) | (ulong)index << 40);
        }
    }
}
