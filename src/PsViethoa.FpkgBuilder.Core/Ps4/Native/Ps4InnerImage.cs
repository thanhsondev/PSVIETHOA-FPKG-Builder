using System.Buffers.Binary;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Một tệp trong ảnh PFS bên trong. Thứ tự danh sách là thứ tự dữ liệu trong ảnh.</summary>
internal sealed class Ps4ImageFile(string path, Ps4Content content)
{
    public string Path { get; } = path;

    public Ps4Content Content { get; } = content;

    /// <summary>Cho nén (cờ 0x20). SELF và bảng discmap của chính gói luôn để nguyên.</summary>
    public bool Compress { get; init; }

    public int[] Chunks { get; init; } = [0];

    public uint Inode { get; set; }

    public long StartBlock { get; set; }

    public long Blocks => Math.Max(1, (Content.Length + Ps4InnerImage.BlockSize - 1) / Ps4InnerImage.BlockSize);
}

/// <summary>
/// Ảnh PFS bên trong (không mã hoá, không ký): superblock, inode, thư mục, flat_path_table rồi dữ liệu tệp, mỗi thứ căn 64 KiB. Mọi khối trừ
/// dữ liệu tệp được dựng sẵn trong bộ nhớ vì chỉ phụ thuộc tên và kích thước.
/// </summary>
internal sealed class Ps4InnerImage
{
    public const int BlockSize = 0x10000;
    public const int InodeSize = 0xA8;
    private const int DirectoryMode = 0x416D;
    private const int FileMode = 0x816D;

    /// <summary>sce_sys từ SDK 3.00: cờ hệ thống trong inode và bảng đường dẫn, bỏ quyền đọc của "other".</summary>
    private const string ProtectedFolder = "/sce_sys";
    private const uint ProtectedInode = 0x20000;
    private const uint ProtectedPath = 0x40000000;
    private const int OtherPermissions = 7;

    private sealed class Directory(string name, Directory? parent)
    {
        public string Name { get; } = name;

        public Directory? Parent { get; } = parent;

        public SortedDictionary<string, Directory> Directories { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, Ps4ImageFile> Files { get; } = new(StringComparer.Ordinal);

        public uint Inode { get; set; }

        public long StartBlock { get; set; }

        public byte[] Data { get; set; } = [];

        public string Path => Parent == null ? string.Empty : Parent.Path + "/" + Name;
    }

    public required IReadOnlyList<Ps4ImageFile> Files { get; init; }

    /// <summary>Số khối đứng trước dữ liệu tệp: superblock, inode, bảng đường dẫn và các thư mục.</summary>
    public required long MetadataBlocks { get; init; }

    /// <summary>Các khối trước thư mục gốc.</summary>
    private byte[] _head = [];

    /// <summary>Thư mục gốc rồi mọi thư mục khác, theo thứ tự khối. Chỉ giữ nội dung, không giữ phần đệm: mỗi thư mục chiếm trọn 64 KiB trong ảnh.</summary>
    private Directory[] _directories = [];

    /// <summary>Chép một khối trong <see cref="MetadataBlocks"/> khối đầu (gọi được từ nhiều luồng).</summary>
    public void ReadMetadata(long block, Span<byte> target)
    {
        target = target[..BlockSize];
        if (block < RootBlock)
        {
            _head.AsSpan((int)(block * BlockSize), BlockSize).CopyTo(target);
            return;
        }

        int low = 0, high = _directories.Length - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            (low, high) = _directories[middle].StartBlock <= block ? (middle, high) : (low, middle - 1);
        }

        target.Clear();
        var data = _directories[low].Data;
        var from = (int)Math.Min(data.Length, (block - _directories[low].StartBlock) * BlockSize);
        data.AsSpan(from, Math.Min(BlockSize, data.Length - from)).CopyTo(target);
    }

    public required long TotalBlocks { get; init; }

    /// <summary>Khối đầu của thư mục gốc (uroot): mọi khối trước nó là phần máy đọc ngay khi gắn ảnh.</summary>
    public required long RootBlock { get; init; }

    /// <param name="protectSystem">Đánh dấu sce_sys là thư mục hệ thống (SDK từ 3.00).</param>
    public static Ps4InnerImage Build(IReadOnlyList<Ps4ImageFile> files, IEnumerable<string> directories, long unixTime, bool protectSystem)
    {
        bool IsProtected(string path) => protectSystem && (path == ProtectedFolder || path.StartsWith(ProtectedFolder + "/", StringComparison.Ordinal));

        var root = new Directory("uroot", null);
        Directory Find(string path)
        {
            var current = root;
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                CheckName(part);
                if (!current.Directories.TryGetValue(part, out var next))
                {
                    current.Directories[part] = next = new Directory(part, current);
                }

                current = next;
            }

            return current;
        }

        foreach (var directory in directories)
        {
            Find(directory);
        }

        foreach (var file in files)
        {
            var slash = file.Path.LastIndexOf('/');
            var name = file.Path[(slash + 1)..];
            CheckName(name);
            var parent = Find(slash < 0 ? string.Empty : file.Path[..slash]);
            if (parent.Directories.ContainsKey(name) || !parent.Files.TryAdd(name, file))
            {
                throw Ps4NativeProject.Invalid(file.Path);
            }
        }

        var allDirectories = new List<Directory>();
        var allFiles = new List<Ps4ImageFile>();
        void CollectDirectories(Directory directory)
        {
            foreach (var child in directory.Directories.Values)
            {
                allDirectories.Add(child);
                CollectDirectories(child);
            }
        }

        void CollectFiles(Directory directory)
        {
            foreach (var child in directory.Directories.Values)
            {
                CollectFiles(child);
            }

            allFiles.AddRange(directory.Files.Values);
        }

        CollectDirectories(root);
        CollectFiles(root);
        var hashes = new SortedDictionary<uint, List<(string Path, bool Directory, Func<uint> Inode)>>();
        void Hash(string path, bool directory, Func<uint> inode)
        {
            var key = PathHash(path);
            if (!hashes.TryGetValue(key, out var list))
            {
                hashes[key] = list = [];
            }

            list.Add((path, directory, inode));
        }

        foreach (var directory in allDirectories)
        {
            Hash(directory.Path, true, () => directory.Inode);
        }

        foreach (var file in allFiles)
        {
            Hash("/" + file.Path, false, () => file.Inode);
        }

        var collision = hashes.Values.Any(l => l.Count > 1);
        var inode = collision ? 3u : 2u;
        root.Inode = inode++;
        foreach (var directory in allDirectories)
        {
            directory.Inode = inode++;
        }

        foreach (var file in allFiles)
        {
            file.Inode = inode++;
        }

        // flat_path_table: băm đường dẫn → inode; trùng băm thì trỏ vào collision_resolver.
        var table = new byte[hashes.Count * 8];
        var resolver = new MemoryStream();
        var row = 0;
        foreach (var (key, list) in hashes)
        {
            uint value;
            if (list.Count == 1)
            {
                value = list[0].Inode() | (list[0].Directory ? 0x20000000u : 0) | (IsProtected(list[0].Path) ? ProtectedPath : 0);
            }
            else
            {
                value = 0x80000000u | (uint)resolver.Position;
                foreach (var (path, directory, number) in list)
                {
                    resolver.Write(Dirent(number(), directory ? 3 : 2, UpperAscii(path)));
                }

                resolver.Write(new byte[0x18]);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(row), key);
            BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(row + 4), value);
            row += 8;
        }

        root.Data = DirectoryData(root, root.Inode);
        foreach (var directory in allDirectories)
        {
            directory.Data = DirectoryData(directory, directory.Parent!.Inode);
        }

        // Bố trí khối: superblock, inode, thư mục gốc hệ thống, flat_path_table, khối trống (hoặc collision_resolver), thư mục, tệp.
        var perBlock = BlockSize / InodeSize;
        var inodeBlocks = (inode + perBlock - 1) / perBlock;
        var tableBlocks = Math.Max(1, Blocks(table.Length));
        long block = 1 + inodeBlocks;
        var superRoot = block++;
        var tableStart = block;
        block += tableBlocks;
        var resolverStart = block;
        var resolverBlocks = Math.Max(1, Blocks(resolver.Length));
        block += resolverBlocks;
        root.StartBlock = block;
        block += Blocks(root.Data.Length);
        foreach (var directory in allDirectories)
        {
            directory.StartBlock = block;
            block += Blocks(directory.Data.Length);
        }

        var metadataBlocks = block;
        var metadata = new byte[checked((int)(root.StartBlock * BlockSize))];
        foreach (var file in files)
        {
            file.StartBlock = block;
            block += file.Blocks;
        }

        if (block > int.MaxValue)
        {
            throw new IOException(Loc.T("Ps4.Native.TooLarge"));
        }

        WriteSuperblock(metadata, mode: 8, inode, block, inodeBlocks, unixTime, 0x10);
        BinaryPrimitives.WriteInt32LittleEndian(metadata.AsSpan(0x368), 1);
        void Inode(uint number, int mode, int links, uint flags, long size, long start, long blocks)
        {
            var at = BlockSize * (1 + number / perBlock) + number % perBlock * InodeSize;
            var data = metadata.AsSpan((int)at, InodeSize);
            WriteInode(data, mode, links, flags, size, size, unixTime, (uint)blocks);
            BinaryPrimitives.WriteInt32LittleEndian(data[0x64..], (int)start);
            for (var i = 1; i < 12 && i < blocks; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(data[(0x64 + 4 * i)..], -1);
            }
        }

        Inode(0, DirectoryMode, 1, 0x20010, BlockSize, superRoot, 1);
        Inode(1, FileMode, 1, 0x20010, table.Length, tableStart, tableBlocks);
        if (collision)
        {
            Inode(2, FileMode, 1, 0x20010, resolver.Length, resolverStart, resolverBlocks);
        }

        Inode(root.Inode, DirectoryMode, 3 + root.Directories.Count, 0x10, root.Data.Length, root.StartBlock, Blocks(root.Data.Length));
        foreach (var directory in allDirectories)
        {
            var hidden = IsProtected(directory.Path);
            Inode(directory.Inode, hidden ? DirectoryMode & ~OtherPermissions : DirectoryMode, 2 + directory.Directories.Count, 0x10 | (hidden ? ProtectedInode : 0), directory.Data.Length, directory.StartBlock, Blocks(directory.Data.Length));
        }

        foreach (var file in allFiles)
        {
            var hidden = IsProtected("/" + file.Path);
            Inode(file.Inode, hidden ? FileMode & ~OtherPermissions : FileMode, 1, 0x10u | (file.Compress ? 0x20u : 0) | (hidden ? ProtectedInode : 0), file.Content.Length, file.StartBlock, file.Blocks);
        }

        var super = new MemoryStream();
        super.Write(Dirent(1, 2, "flat_path_table"));
        if (collision)
        {
            super.Write(Dirent(2, 2, "collision_resolver"));
        }

        super.Write(Dirent(root.Inode, 3, "uroot"));
        super.ToArray().CopyTo(metadata, superRoot * BlockSize);
        table.CopyTo(metadata, tableStart * BlockSize);
        resolver.ToArray().CopyTo(metadata, resolverStart * BlockSize);
        return new Ps4InnerImage
        {
            Files = files,
            MetadataBlocks = metadataBlocks,
            RootBlock = root.StartBlock,
            TotalBlocks = block,
            _head = metadata,
            _directories = [root, .. allDirectories],
        };
    }

    private static long Blocks(long length) => (length + BlockSize - 1) / BlockSize;

    private static void CheckName(string name)
    {
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > 255)
        {
            throw Ps4NativeProject.Invalid(name);
        }
    }

    /// <summary>Phần đầu superblock dùng chung cho ảnh trong và ảnh ngoài.</summary>
    internal static void WriteSuperblock(Span<byte> block, ushort mode, long inodes, long blocks, long inodeBlocks, long unixTime, uint inodeFlags)
    {
        BinaryPrimitives.WriteInt64LittleEndian(block, 1);
        BinaryPrimitives.WriteInt64LittleEndian(block[8..], 20130315);
        block[0x1A] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(block[0x1C..], mode);
        BinaryPrimitives.WriteUInt32LittleEndian(block[0x20..], BlockSize);
        BinaryPrimitives.WriteInt64LittleEndian(block[0x28..], 1);
        BinaryPrimitives.WriteInt64LittleEndian(block[0x30..], inodes);
        BinaryPrimitives.WriteInt64LittleEndian(block[0x38..], blocks);
        BinaryPrimitives.WriteInt64LittleEndian(block[0x40..], inodeBlocks);
        WriteInode(block[0x50..], 0, 1, inodeFlags, inodeBlocks * BlockSize, inodeBlocks * BlockSize, unixTime, (uint)inodeBlocks);

        // Bản ghi inode của superblock dùng số khối 64 bit: 32 byte chữ ký + 8 byte số khối.
        for (var i = 0; i < 12 && i < inodeBlocks; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(block[(0xB8 + 40 * i + 32)..], (mode & 1) != 0 || i == 0 ? 1 + i : -1);
        }
    }

    internal static void WriteInode(Span<byte> data, int mode, int links, uint flags, long size, long plainSize, long unixTime, uint blocks)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)mode);
        BinaryPrimitives.WriteUInt16LittleEndian(data[2..], (ushort)links);
        BinaryPrimitives.WriteUInt32LittleEndian(data[4..], flags);
        BinaryPrimitives.WriteInt64LittleEndian(data[8..], size);
        BinaryPrimitives.WriteInt64LittleEndian(data[16..], plainSize);
        for (var i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data[(24 + 8 * i)..], unixTime);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(data[0x60..], blocks);
    }

    internal static byte[] Dirent(uint inode, int type, string name)
    {
        var text = Encoding.UTF8.GetBytes(name);
        var data = new byte[(text.Length + 17 + 7) & ~7];
        BinaryPrimitives.WriteUInt32LittleEndian(data, inode);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), type);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), text.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), data.Length);
        text.CopyTo(data, 16);
        return data;
    }

    private static byte[] DirectoryData(Directory directory, uint parentInode)
    {
        var output = new MemoryStream();
        long last = 0;
        void Add(byte[] entry)
        {
            // Mục thư mục không vắt qua hai khối, và cũng không kết thúc đúng ở cuối khối (đo từ orbis-pub-cmd): mục cuối khối kéo dài tới hết khối.
            if (output.Position % BlockSize + entry.Length >= BlockSize)
            {
                var end = (output.Position / BlockSize + 1) * BlockSize;
                Span<byte> size = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(size, (int)(end - last));
                output.Position = last + 12;
                output.Write(size);
                output.Position = end;
            }

            last = output.Position;
            output.Write(entry);
        }

        Add(Dirent(directory.Inode, 4, "."));
        Add(Dirent(parentInode, 5, ".."));
        foreach (var child in directory.Directories.Values)
        {
            Add(Dirent(child.Inode, 3, child.Name));
        }

        foreach (var (name, file) in directory.Files)
        {
            Add(Dirent(file.Inode, 2, name));
        }

        output.SetLength(Blocks(output.Length) * BlockSize);
        return output.ToArray();
    }

    /// <summary>Chỉ đổi a–z: tên có dấu giữ nguyên.</summary>
    private static string UpperAscii(string path) => string.Create(path.Length, path, (span, source) =>
    {
        for (var i = 0; i < span.Length; i++)
        {
            span[i] = source[i] is >= 'a' and <= 'z' ? (char)(source[i] - 32) : source[i];
        }
    });

    internal static uint PathHash(string path)
    {
        uint hash = 0;
        foreach (var value in Encoding.UTF8.GetBytes(path))
        {
            hash = (value is >= (byte)'a' and <= (byte)'z' ? value - 32u : value) + 31 * hash;
        }

        return hash;
    }
}
