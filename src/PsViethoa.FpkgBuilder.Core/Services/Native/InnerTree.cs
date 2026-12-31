using System.Buffers.Binary;
using LibProsperoPkg.PFS;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// Cây thư mục của ảnh PFS trong: số thứ tự tệp (AFID), inode, bảng đường dẫn và mục thư mục. Kết quả đối chiếu được từng byte với metadata trong
/// gói của Publishing Tools (chỉ khác thời gian tạo gói).
/// </summary>
public sealed class InnerTree
{
    private const int InodesPerSector = 390;
    private const uint SystemFlag = 0x20000;

    private sealed class Folder(string name, string path, Folder? parent)
    {
        public readonly string Name = name;
        public readonly string Path = path;
        public readonly Folder? Parent = parent;
        public readonly SortedDictionary<string, Folder> Folders = new(StringComparer.Ordinal);
        public readonly SortedDictionary<string, InnerFile> Files = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> DirentOffsets = new(StringComparer.Ordinal);
        public uint Inode;
        public byte[] Dirents = [];

        public bool IsSystem => Path == "sce_sys" || Path.StartsWith("sce_sys/", StringComparison.Ordinal);
    }

    private readonly Folder _root = new("uroot", string.Empty, null);
    private readonly List<InnerFile> _empty;

    /// <param name="files">Mọi tệp theo thứ tự ghi (chunk 0 trước, rồi từng chunk).</param>
    /// <param name="folders">Thư mục phải có dù rỗng.</param>
    public InnerTree(IReadOnlyList<InnerFile> files, IEnumerable<string> folders)
    {
        foreach (var folder in folders)
        {
            GetFolder(folder.Replace('\\', '/').Trim('/'));
        }

        foreach (var file in files)
        {
            var cut = file.Path.LastIndexOf('/');
            if (!GetFolder(cut < 0 ? string.Empty : file.Path[..cut]).Files.TryAdd(file.Path[(cut + 1)..], file))
            {
                throw new InvalidDataException("Duplicate path in the package: " + file.Path);
            }
        }

        Files = files.Where(file => file.Length > 0).ToList();
        _empty = files.Where(file => file.Length == 0).ToList();
    }

    public IReadOnlyList<InnerFile> Files { get; }

    public IReadOnlyList<InnerFile> EmptyFiles => _empty;

    public List<long> SlotOffsets { get; } = [];

    public HashSet<int> Holes { get; } = [];

    public long DataEnd { get; private set; }

    public long MetaBase { get; private set; }

    /// <summary>
    /// PS5 tìm khối nén theo cửa sổ 256 KiB logic; mỗi cửa sổ chỉ được có 32 mục trong bảng khối nén, kể cả mục "bắt đầu dãy". Hết chỗ thì bỏ trống
    /// một số thứ tự để nhảy sang cửa sổ kế. Đo trên gói của Publishing Tools: cùng luật, cùng vị trí bỏ trống.
    /// </summary>
    /// <param name="blocks">Các khối của mọi tệp, theo thứ tự ghi.</param>
    /// <param name="entries">Số mục mỗi khối thêm vào bảng (<see cref="NapsTables.EntryCounts"/>), theo thứ tự khối của mọi tệp.</param>
    public void AssignSlots(IReadOnlyList<int> entries, IReadOnlyList<InnerBlock> blocks)
    {
        SlotOffsets.Clear();
        Holes.Clear();
        long position = 0, window = -1;
        var used = 0;
        var block = 0;
        foreach (var file in Files)
        {
            Enter(position / InnerModel.Unit);
            if (used + entries[block] > NapsTables.EntriesPerWindow)
            {
                Holes.Add(SlotOffsets.Count);
                SlotOffsets.Add(position);
                position += InnerModel.Unit;
                Enter(position / InnerModel.Unit);
            }

            file.Afid = (uint)SlotOffsets.Count;
            file.LogicalOffset = position;
            file.FirstBlock = block;
            SlotOffsets.Add(position);
            for (long offset = 0; offset < file.Length; offset += blocks[block++].PlainSize)
            {
                Enter((position + offset) / InnerModel.Unit);
                used += entries[block];
            }

            position += file.Length;
        }

        DataEnd = position;
        for (var index = 0; index < _empty.Count; index++)
        {
            _empty[index].Afid = (uint)(SlotOffsets.Count + 2 + index);
            _empty[index].LogicalOffset = position;
        }

        void Enter(long next)
        {
            if (next != window)
            {
                window = next;
                used = 0;
            }
        }
    }

    /// <summary>Metadata chưa nén: superblock, bảng inode, bốn bảng hệ thống rồi mục của từng thư mục.</summary>
    public byte[] BuildMetadata(long seconds, uint nanoseconds)
    {
        uint inode = 0;
        uint superRoot = inode++, inodeTable = inode++, aprTable = inode++, slotTable = inode++;
        var folders = new List<Folder>();
        PreOrder(_root, folders);
        foreach (var folder in folders)
        {
            folder.Inode = inode++;
        }

        var inodes = new Dictionary<InnerFile, uint>(ReferenceEqualityComparer.Instance);
        var files = new List<(InnerFile File, Folder Folder, string Name)>();
        PostOrder(_root, folder =>
        {
            foreach (var (name, file) in folder.Files)
            {
                inodes.Add(file, inode++);
                files.Add((file, folder, name));
            }
        });

        var paths = new List<ProsperoPs5FlatPathTable.Entry>();
        var apr = new List<ProsperoPs5FlatPathTable.Entry>();
        foreach (var folder in folders.Skip(1))
        {
            paths.Add(new(ProsperoPs5FlatPathTable.HashPath(folder.Path), ProsperoPs5FlatPathTable.PackInodeEntry(folder.Inode, true, folder.IsSystem, 0, false)));
        }

        foreach (var (file, folder, _) in files)
        {
            var hash = ProsperoPs5FlatPathTable.HashPath("/" + file.Path);
            paths.Add(new(hash, ProsperoPs5FlatPathTable.PackInodeEntry(inodes[file], false, folder.IsSystem, file.Afid, file.Length == 0)));
            if (!folder.IsSystem)
            {
                apr.Add(new(hash, ProsperoPs5FlatPathTable.PackAprEntry(file.Length, file.Afid)));
            }
        }

        foreach (var folder in folders)
        {
            BuildDirents(folder, inodes);
        }

        var payloads = new List<byte[]>
        {
            Dirents(
            [
                Entry("inode_flat_path_table", inodeTable, DirentType.File), Entry("apr_flat_path_table", aprTable, DirentType.File),
                Entry("afid_to_ino_table", slotTable, DirentType.File), Entry("uroot", _root.Inode, DirentType.Directory),
            ]),
            ProsperoPs5FlatPathTable.ToBytes(paths),
            ProsperoPs5FlatPathTable.ToBytes(apr),
            SlotTable(inodes),
        };
        payloads.AddRange(folders.Select(folder => folder.Dirents));

        // Metadata bắt đầu trên 60 sector sau phần dữ liệu (làm tròn 256 KiB) và luôn có số sector chẵn.
        var count = (int)inode;
        var inodeSectors = (count + InodesPerSector - 1) / InodesPerSector;
        var used = 1 + inodeSectors + payloads.Sum(Sectors);
        var padded = (used + 1) & ~1;
        var baseSector = InnerModelUnits(DataEnd) * (InnerModel.Unit / InnerModel.Sector) + 60;
        MetaBase = baseSector * InnerModel.Sector;
        var cursor = MetaBase + (1L + inodeSectors) * InnerModel.Sector;
        var offsets = payloads.Select(payload =>
        {
            var offset = cursor;
            cursor += (long)Sectors(payload) * InnerModel.Sector;
            return offset;
        }).ToList();
        if (padded != used)
        {
            payloads.Add([]);
        }

        var nodes = new List<ProsperoPs5MetaNode>(count)
        {
            new() { Inode = superRoot, IsDirectory = true, Mode = 0x416D, Nlink = 1, Flags = SystemFlag | 0x10, Size = (long)Sectors(payloads[0]) * InnerModel.Sector, LogicalOffset = (ulong)offsets[0] },
            Table(inodeTable, 1), Table(aprTable, 2), Table(slotTable, 3),
        };
        for (var index = 0; index < folders.Count; index++)
        {
            var folder = folders[index];
            nodes.Add(new ProsperoPs5MetaNode
            {
                Name = folder.Name,
                FullPath = folder.Path,
                Inode = folder.Inode,
                IsDirectory = true,
                Mode = (ushort)(folder.IsSystem ? 0x4168 : 0x416D),
                Nlink = (ushort)(2 + folder.Folders.Count + (folder == _root ? 1 : 0)),
                Flags = folder.IsSystem ? SystemFlag | 0x10 : 0x10,
                Size = (long)Sectors(folder.Dirents) * InnerModel.Sector,
                LogicalOffset = (ulong)offsets[4 + index],
                ParentInode = folder.Parent == null ? -1 : (int)folder.Parent.Inode,
                DirentOffset = folder.Parent == null ? -1 : folder.Parent.DirentOffsets[folder.Name],
            });
        }

        foreach (var (file, folder, name) in files)
        {
            nodes.Add(new ProsperoPs5MetaNode
            {
                Name = name,
                FullPath = "/" + file.Path,
                Inode = inodes[file],
                Mode = (ushort)(folder.IsSystem ? 0x8168 : 0x816D),
                Flags = 0x10 | (file.Executable ? 0x40u : 0x20u) | (folder.IsSystem ? SystemFlag : 0),
                Afid = file.Afid,
                Size = file.Length,
                LogicalOffset = (ulong)file.LogicalOffset,
                ParentInode = (int)folder.Inode,
                DirentOffset = folder.DirentOffsets[name],
            });
        }

        var metadata = new ProsperoPs5InnerMetadata(seconds, nanoseconds).Build(nodes, baseSector + padded, payloads);
        // Superblock có chỗ cho 12 sector của bảng inode; Publishing Tools ghi số thật cho sector đầu và -1 cho các sector sau, thư viện để 0.
        for (var sector = 1; sector < Math.Min(inodeSectors, 12); sector++)
        {
            metadata.AsSpan(0xD8 + sector * 0x28, 8).Fill(0xFF);
        }

        return metadata;

        ProsperoPs5MetaNode Table(uint number, int payload) => new()
        {
            Inode = number,
            Mode = 0x816D,
            Flags = SystemFlag | 0x10,
            Size = payloads[payload].Length,
            LogicalOffset = (ulong)offsets[payload],
        };
    }

    private static long InnerModelUnits(long bytes) => (Math.Max(bytes, 1) + InnerModel.Unit - 1) / InnerModel.Unit;

    private static int Sectors(byte[] payload) => Math.Max(1, (payload.Length + InnerModel.Sector - 1) / InnerModel.Sector);

    private byte[] SlotTable(Dictionary<InnerFile, uint> inodes)
    {
        var slots = Enumerable.Repeat(-1, SlotOffsets.Count + 2 + _empty.Count).ToArray();
        foreach (var file in Files.Concat(_empty))
        {
            slots[file.Afid] = (int)inodes[file];
        }

        var table = new byte[(slots.Length + 1) * 4];
        BinaryPrimitives.WriteInt32LittleEndian(table, slots.Length);
        for (var index = 0; index < slots.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan((index + 1) * 4), slots[index]);
        }

        return table;
    }

    private Folder GetFolder(string path)
    {
        var folder = _root;
        if (path.Length == 0)
        {
            return folder;
        }

        var start = 0;
        while (start < path.Length)
        {
            var end = path.IndexOf('/', start);
            end = end < 0 ? path.Length : end;
            var name = path[start..end];
            if (!folder.Folders.TryGetValue(name, out var next))
            {
                next = new Folder(name, path[..end], folder);
                folder.Folders.Add(name, next);
            }

            folder = next;
            start = end + 1;
        }

        return folder;
    }

    private static void PreOrder(Folder folder, List<Folder> output)
    {
        output.Add(folder);
        foreach (var child in folder.Folders.Values)
        {
            PreOrder(child, output);
        }
    }

    private static void PostOrder(Folder folder, Action<Folder> visit)
    {
        foreach (var child in folder.Folders.Values)
        {
            PostOrder(child, visit);
        }

        visit(folder);
    }

    private static PfsDirent Entry(string name, uint inode, DirentType type) => new() { Name = name, InodeNumber = inode, Type = type };

    private static void BuildDirents(Folder folder, Dictionary<InnerFile, uint> inodes)
    {
        var entries = new List<PfsDirent>
        {
            Entry(".", folder.Inode, DirentType.Dot),
            Entry("..", (folder.Parent ?? folder).Inode, DirentType.DotDot),
        };
        entries.AddRange(folder.Folders.Select(child => Entry(child.Key, child.Value.Inode, DirentType.Directory)));
        entries.AddRange(folder.Files.Select(file => Entry(file.Key, inodes[file.Value], DirentType.File)));
        var position = 0;
        for (var index = 0; index < entries.Count; index++)
        {
            // Một mục không được vắt qua ranh giới 64 KiB: mục đứng trước kéo dài tới hết sector.
            var free = InnerModel.Sector - position % InnerModel.Sector;
            if (free != InnerModel.Sector && entries[index].EntSize > free)
            {
                entries[index - 1].EntSize += free;
                position += free;
            }

            folder.DirentOffsets[entries[index].Name] = position;
            position += entries[index].EntSize;
        }

        folder.Dirents = Dirents(entries);
    }

    private static byte[] Dirents(IEnumerable<PfsDirent> entries)
    {
        using var stream = new MemoryStream();
        foreach (var entry in entries)
        {
            entry.WriteToStream(stream);
        }

        return stream.ToArray();
    }
}
