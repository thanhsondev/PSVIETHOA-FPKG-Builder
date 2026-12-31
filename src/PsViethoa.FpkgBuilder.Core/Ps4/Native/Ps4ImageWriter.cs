using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Bố trí của PFS ngoài, chọn theo dung lượng pfs_image.dat.</summary>
/// <param name="PfsOffset">Vị trí PFS trong PKG.</param>
/// <param name="IndirectBlocks">Số khối chữ ký gián tiếp dành cho pfs_image.dat.</param>
internal readonly record struct Ps4OuterLayout(long PfsOffset, long IndirectBlocks)
{
    /// <summary>Khối đầu của pfs_image.dat (sau superblock, inode, thư mục gốc, bảng đường dẫn, khối trống, khối gián tiếp và thư mục uroot).</summary>
    public long DataBlock => 5 + IndirectBlocks + 1;
}

/// <summary>Kết quả ghi ảnh.</summary>
internal sealed record Ps4ImageResult(Ps4OuterLayout Layout, long DataLength, long OuterBlocks, long[] BlockOffsets, long RootBlock, byte[] ChunkHashes)
{
    /// <summary>Phần đầu PFS mà máy đọc khi gắn ảnh: tới hết bảng PFSC, inode và bảng đường dẫn của ảnh trong.</summary>
    public long CacheSize => (Layout.DataBlock + (BlockOffsets[RootBlock] + Ps4InnerImage.BlockSize - 1) / Ps4InnerImage.BlockSize) * Ps4InnerImage.BlockSize;

    public long PfsSize => OuterBlocks * Ps4InnerImage.BlockSize;

    public long PackageSize => Layout.PfsOffset + PfsSize;
}

/// <summary>
/// Ghi PFS ngoài thẳng vào tệp PKG trong một lượt đọc nguồn: mọi nhân đọc và nén khối 64 KiB, luồng gọi xếp đúng thứ tự, rồi mọi nhân ký, mã hoá,
/// băm và ghi. Không có tệp tạm, không ghi ảnh hai lần.
/// <para>
/// Vị trí dữ liệu phụ thuộc dung lượng sau nén (số khối chữ ký, độ dài playgo-chunk.sha). Vì vậy kết quả nén được giữ trong bộ nhớ tới khi vị trí
/// chắc chắn. Gói lớn hơn <see cref="PendingLimit"/> byte thì ghi theo cận trên rồi, khi đã biết vị trí thật, dời dữ liệu tại chỗ (<see cref="Relocate"/>):
/// kết quả giống hệt Publishing Tools ở mọi dung lượng, đổi lại một lượt đọc và ghi nữa cho các gói đó (nhanh hơn nhiều so với nén lại).
/// </para>
/// </summary>
internal sealed class Ps4ImageWriter
{
    public const int BlockSize = Ps4InnerImage.BlockSize;

    /// <summary>Khối nén ra lớn hơn mức này (15/16) thì để nguyên, như Publishing Tools.</summary>
    public const int CompressLimit = 0xF000;

    /// <summary>Khối chữ ký chứa được bấy nhiêu mục 36 byte.</summary>
    public const int SignaturesPerBlock = BlockSize / 36;

    private const int ChunkBlocks = 32;
    private const int GroupBlocks = 16;
    public const long DefaultPendingLimit = 512L << 20;

    /// <summary>Khối toàn byte 0 nén ra 84 byte: không khối nào nhỏ hơn.</summary>
    private const long SmallestBlock = 84;

    private static readonly byte[] ZeroBlock = CompressZeros();

    private readonly Ps4InnerImage _image;
    private readonly SafeFileHandle _output;
    private readonly Ps4OuterKeys _keys;
    private readonly Func<long, Ps4OuterLayout> _layoutFor;
    private readonly long _unixTime;
    private readonly int _threads;
    private readonly Action<long>? _progress;
    private readonly CancellationToken _token;

    private readonly object _gate = new();
    private readonly Queue<Group> _groups = new();
    private readonly Stack<byte[]> _groupBuffers = new();
    private readonly Stack<byte[]> _chunkBuffers = new();
    private readonly Dictionary<long, CompressedChunk> _ready = new();
    private readonly long _chunkCount;
    private long _nextChunk;
    private long _consumed;
    private int _groupsRunning;
    private bool _stop;
    private Exception? _failure;
    private long _sourceBytes;
    private UInt128[]? _blockHashes;

    private Ps4OuterLayout _layout;
    private byte[] _signatures = [];
    private byte[] _chunkHashes = [];

    private readonly HashSet<long> _movedReads = [];
    private Ps4OuterLayout _movedFrom;
    private long _movedReadUpTo;

    /// <param name="Move">Nhóm đã nằm trong tệp ở bố trí <see cref="_movedFrom"/>, chỉ cần dời sang <see cref="_layout"/>.</param>
    private readonly record struct Group(byte[] Buffer, long FirstBlock, int Count, bool Move = false);

    private readonly record struct CompressedChunk(byte[] Data, int Length, int[] Sizes);

    /// <param name="layoutFor">Bố trí ứng với dung lượng pfs_image.dat (không giảm khi dung lượng tăng).</param>
    public Ps4ImageWriter(Ps4InnerImage image, SafeFileHandle output, Ps4OuterKeys keys, Func<long, Ps4OuterLayout> layoutFor, long unixTime, int threads,
        Action<long>? progress, CancellationToken token)
    {
        _image = image;
        _output = output;
        _keys = keys;
        _layoutFor = layoutFor;
        _unixTime = unixTime;
        _threads = Math.Max(1, threads);
        _progress = progress;
        _token = token;
        _chunkCount = (image.TotalBlocks + ChunkBlocks - 1) / ChunkBlocks;
    }

    /// <summary>Tối đa bấy nhiêu byte đã nén được giữ trong bộ nhớ để chờ biết vị trí.</summary>
    public long PendingLimit { get; init; } = DefaultPendingLimit;

    /// <summary>Để nguyên các khối trống của cận trên thay vì dời dữ liệu: nhanh hơn, nhưng gói không còn giống hệt Publishing Tools.</summary>
    public bool KeepUnusedBlocks { get; init; }

    /// <summary>Tiến độ của lượt dời dữ liệu: (số byte đã xong, tổng).</summary>
    public Action<long, long>? MoveProgress { get; init; }

    /// <summary>Đặt trước khi chạy: băm mọi khối nén của tệp cho nén, để so với gói base (<see cref="Ps4DeltaInfo"/>).</summary>
    public UInt128[]? BlockHashes
    {
        get => _blockHashes;
        init => _blockHashes = value;
    }

    private static byte[] CompressZeros()
    {
        using var deflate = new Ps4Deflate();
        var output = new byte[CompressLimit + 0x14000];
        return output[..deflate.Compress(new byte[BlockSize], output, CompressLimit)];
    }

    /// <summary>Số khối gián tiếp cho <paramref name="blocks"/> khối dữ liệu (12 trực tiếp, một cấp, hai cấp).</summary>
    public static long IndirectBlocksFor(long blocks)
    {
        if (blocks <= 12)
        {
            return 0;
        }

        blocks -= 12 + SignaturesPerBlock;
        return blocks <= 0 ? 1 : 2 + (blocks + SignaturesPerBlock - 1) / SignaturesPerBlock;
    }

    /// <summary>Dung lượng phần đầu PFSC: bảng vị trí mỗi khối 8 byte, căn 64 KiB.</summary>
    public static long PfscHeaderSize(long blocks) => (0x400 + 8 * (blocks + 1) + BlockSize - 1) / BlockSize * BlockSize;

    /// <param name="reserved">Tệp chừa chỗ và số byte đầu cần ghi sau cùng.</param>
    /// <param name="fillReserved">Dựng nội dung các byte đó khi đã biết vị trí từng khối: (vị trí khối trong pfs_image.dat, bố trí, số khối PFS ngoài).</param>
    public Ps4ImageResult Run(Ps4ImageFile? reserved, int reservedBytes, Func<long[], Ps4OuterLayout, long, byte[]>? fillReserved)
    {
        var workers = new Thread[_threads];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = new Thread(Work) { IsBackground = true, Name = "ps4-pkg-" + i, Priority = ThreadPriority.BelowNormal };
            workers[i].Start();
        }

        try
        {
            return Assemble(reserved, reservedBytes, fillReserved);
        }
        finally
        {
            lock (_gate)
            {
                _stop = true;
                Monitor.PulseAll(_gate);
            }

            foreach (var worker in workers)
            {
                worker.Join();
            }
        }
    }

    // ── Luồng xếp thứ tự ────────────────────────────────────────────────────────────────────────────────────────────

    private Ps4ImageResult Assemble(Ps4ImageFile? reserved, int reservedBytes, Func<long[], Ps4OuterLayout, long, byte[]>? fillReserved)
    {
        var total = _image.TotalBlocks;
        var headerSize = PfscHeaderSize(total);
        var offsets = new long[total + 1];
        offsets[0] = headerSize;

        // Phần đầu pfs_image.dat (bảng PFSC, và tới hết các byte chừa chỗ) được giữ lại, ghi sau cùng.
        var heldBlocks = reserved == null ? 0 : reserved.StartBlock + (reservedBytes + BlockSize - 1) / BlockSize;
        var held = new List<byte[]>();
        for (long at = 0; at < headerSize; at += BlockSize)
        {
            held.Add(new byte[BlockSize]);
        }

        var heldTail = 0;
        byte[]? group = null;
        var groupLength = 0;
        long groupBlock = 0, streamed = -1, index = 0;
        var pending = new List<CompressedChunk>();
        long pendingBytes = 0, position = headerSize;
        var started = false;
        var storedBlocks = StoredBlocksPerChunk();
        var remainingMax = total * BlockSize;
        var remainingMin = storedBlocks.Sum() * (BlockSize - SmallestBlock) + total * SmallestBlock;

        void Append(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                group ??= RentGroup();
                var take = Math.Min(data.Length, group.Length - groupLength);
                data[..take].CopyTo(group.AsSpan(groupLength));
                groupLength += take;
                data = data[take..];
                if (groupLength == group.Length)
                {
                    Submit(new Group(group, groupBlock, GroupBlocks));
                    groupBlock += GroupBlocks;
                    group = null;
                    groupLength = 0;
                }
            }
        }

        void Hold(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                if (heldTail == 0)
                {
                    held.Add(new byte[BlockSize]);
                }

                var take = Math.Min(data.Length, BlockSize - heldTail);
                data[..take].CopyTo(held[^1].AsSpan(heldTail));
                heldTail = (heldTail + take) % BlockSize;
                data = data[take..];
            }
        }

        void Emit(CompressedChunk chunk)
        {
            var from = 0;
            foreach (var size in chunk.Sizes)
            {
                var data = chunk.Data.AsSpan(from, size);
                from += size;
                if (streamed < 0)
                {
                    if (index < heldBlocks || heldTail != 0)
                    {
                        var keep = index < heldBlocks ? size : Math.Min(size, BlockSize - heldTail);
                        Hold(data[..keep]);
                        data = data[keep..];
                    }

                    if (index >= heldBlocks && heldTail == 0)
                    {
                        streamed = groupBlock = held.Count;
                    }
                }

                index++;
                if (data.Length > 0)
                {
                    Append(data);
                }
            }
        }

        void Start(long dataLength)
        {
            _layout = _layoutFor(dataLength);
            var most = (dataLength + BlockSize - 1) / BlockSize;
            _signatures = new byte[most * 32];
            _chunkHashes = new byte[(_layout.PfsOffset / BlockSize + _layout.DataBlock + most) * 4];
            started = true;
        }

        for (long number = 0; number < _chunkCount; number++)
        {
            var chunk = Take(number);
            var first = number * ChunkBlocks;
            for (var i = 0; i < chunk.Sizes.Length; i++)
            {
                position += chunk.Sizes[i];
                offsets[first + i + 1] = position;
            }

            remainingMax -= (long)chunk.Sizes.Length * BlockSize;
            remainingMin -= storedBlocks[number] * (BlockSize - SmallestBlock) + (long)chunk.Sizes.Length * SmallestBlock;
            if (!started)
            {
                // Số byte còn lại chưa biết chỉ còn trong khoảng này; hai đầu cho cùng bố trí thì vị trí đã chắc chắn.
                if (_layoutFor(position + remainingMax) == _layoutFor(position + remainingMin) || pendingBytes > PendingLimit)
                {
                    Start(position + remainingMax);
                    foreach (var waiting in pending)
                    {
                        Emit(waiting);
                    }

                    pending.Clear();
                }
                else
                {
                    pending.Add(chunk with { Data = chunk.Data.AsSpan(0, chunk.Length).ToArray() });
                    pendingBytes += chunk.Length;
                }
            }

            if (started)
            {
                Emit(chunk);
            }

            Release(chunk);
        }

        var dataBlocks = (position + BlockSize - 1) / BlockSize;
        if (group != null)
        {
            group.AsSpan(groupLength).Clear();
            Submit(new Group(group, groupBlock, (groupLength + BlockSize - 1) / BlockSize));
        }

        WaitForGroups();
        if (!KeepUnusedBlocks && _layoutFor(position) is var exact && exact != _layout)
        {
            Relocate(exact, held.Count, dataBlocks);
        }

        var outerBlocks = _layout.DataBlock + dataBlocks;
        WriteHeldBlocks(held, offsets, headerSize, position, reserved, reservedBytes, fillReserved, outerBlocks);
        WriteOuterMetadata(position, dataBlocks, outerBlocks);
        return new Ps4ImageResult(_layout, position, outerBlocks, offsets, _image.RootBlock, _chunkHashes.AsSpan(0, checked((int)((_layout.PfsOffset / BlockSize + outerBlocks) * 4))).ToArray());
    }

    /// <summary>
    /// Dời các khối dữ liệu đã ghi về bố trí thật (luôn ở phía trước bố trí cận trên) ngay trong tệp. Khoá XTS theo số khối nên mỗi khối được giải mã rồi mã hoá
    /// lại; chữ ký tính trên bản rõ nên giữ nguyên.
    /// </summary>
    private void Relocate(Ps4OuterLayout exact, long firstBlock, long dataBlocks)
    {
        if (exact.PfsOffset + exact.DataBlock * BlockSize > _layout.PfsOffset + _layout.DataBlock * BlockSize)
        {
            throw new InvalidOperationException("layout");
        }

        _movedFrom = _layout;
        _movedReadUpTo = firstBlock;
        _layout = exact;
        Array.Clear(_chunkHashes);
        for (var block = firstBlock; block < dataBlocks; block += GroupBlocks)
        {
            var buffer = RentGroup();
            Submit(new Group(buffer, block, (int)Math.Min(GroupBlocks, dataBlocks - block), Move: true));
            MoveProgress?.Invoke((block - firstBlock) * BlockSize, (dataBlocks - firstBlock) * BlockSize);
        }

        WaitForGroups();
        RandomAccess.SetLength(_output, exact.PfsOffset + (exact.DataBlock + dataBlocks) * BlockSize);
    }

    /// <summary>
    /// Dời một nhóm. Chỗ ghi của nhóm này là chỗ cũ của chính nó và các nhóm trước, nên chỉ ghi khi mọi nhóm trước đã đọc xong; các nhóm được lấy ra theo thứ tự
    /// và việc đọc không chờ ai nên không khoá nhau.
    /// </summary>
    private void Move(Group group, Ps4Xts cipher)
    {
        var data = group.Buffer.AsSpan(0, group.Count * BlockSize);
        var from = _movedFrom.PfsOffset + (_movedFrom.DataBlock + group.FirstBlock) * BlockSize;
        for (var done = 0; done < data.Length;)
        {
            var read = RandomAccess.Read(_output, data[done..], from + done);
            if (read <= 0)
            {
                throw new EndOfStreamException();
            }

            done += read;
        }

        lock (_gate)
        {
            _movedReads.Add(group.FirstBlock);
            while (_movedReads.Remove(_movedReadUpTo))
            {
                _movedReadUpTo += GroupBlocks;
            }

            Monitor.PulseAll(_gate);
        }

        for (var i = 0; i < group.Count; i++)
        {
            var block = data.Slice(i * BlockSize, BlockSize);
            var number = group.FirstBlock + i;
            if (_movedFrom.DataBlock != _layout.DataBlock)
            {
                cipher.DecryptBlock(block, (ulong)(_movedFrom.DataBlock + number) * 16);
                cipher.EncryptBlock(block, (ulong)(_layout.DataBlock + number) * 16);
            }

            Store(_layout.DataBlock + number, block);
        }

        lock (_gate)
        {
            while (_movedReadUpTo <= group.FirstBlock)
            {
                if (_stop || _failure != null)
                {
                    return;
                }

                Monitor.Wait(_gate);
            }
        }

        RandomAccess.Write(_output, data, _layout.PfsOffset + (_layout.DataBlock + group.FirstBlock) * BlockSize);
    }

    private void WriteHeldBlocks(List<byte[]> held, long[] offsets, long headerSize, long dataLength, Ps4ImageFile? reserved, int reservedBytes,
        Func<long[], Ps4OuterLayout, long, byte[]>? fillReserved, long outerBlocks)
    {
        void Put(long at, ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var within = (int)(at % BlockSize);
                var take = Math.Min(data.Length, BlockSize - within);
                data[..take].CopyTo(held[(int)(at / BlockSize)].AsSpan(within));
                at += take;
                data = data[take..];
            }
        }

        var header = new byte[0x30];
        "PFSC"u8.CopyTo(header);
        // 6 khi tệp cuối ảnh không cho nén, 2 trong các trường hợp khác (đo từ orbis-pub-cmd).
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), _image.Files is [.., { Compress: false }] ? 6 : 2);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), BlockSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), BlockSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), 0x400);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), headerSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40), _image.TotalBlocks * BlockSize);
        Put(0, header);
        var table = new byte[8 * offsets.Length];
        for (var i = 0; i < offsets.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(8 * i), offsets[i]);
        }

        Put(0x400, table);
        if (reserved != null && fillReserved != null)
        {
            var content = fillReserved(offsets, _layout, outerBlocks);
            if (content.Length > reservedBytes)
            {
                throw new InvalidOperationException("discmap");
            }

            Put(offsets[reserved.StartBlock], content);
        }

        for (var i = 0; i < held.Count && i * (long)BlockSize < dataLength; i++)
        {
            var buffer = RentGroup();
            var count = Math.Min(GroupBlocks, held.Count - i);
            for (var k = 0; k < count; k++)
            {
                held[i + k].CopyTo(buffer.AsSpan(k * BlockSize));
            }

            Submit(new Group(buffer, i, count));
            i += count - 1;
        }

        WaitForGroups();
    }

    /// <summary>Superblock, inode, thư mục và chữ ký của PFS ngoài.</summary>
    private void WriteOuterMetadata(long dataLength, long dataBlocks, long outerBlocks)
    {
        const int InodeSize = 0x2C8;
        const uint Flags = 0xC;
        using var cipher = new Ps4Xts(_keys);
        var inodes = new byte[BlockSize];
        void Inode(int number, int mode, int links, uint flags, long size, long plain, long blocks) =>
            Ps4InnerImage.WriteInode(inodes.AsSpan(number * InodeSize, InodeSize), mode, links, flags, size, plain, _unixTime, (uint)blocks);
        void Sign(ReadOnlySpan<byte> block, Span<byte> target, long number)
        {
            HMACSHA256.HashData(_keys.Sign, block, target);
            BinaryPrimitives.WriteInt32LittleEndian(target[32..], (int)number);
        }

        void Direct(int inode, int slot, ReadOnlySpan<byte> block, long number) => Sign(block, inodes.AsSpan(inode * InodeSize + 0x64 + 36 * slot), number);
        void Write(long number, Span<byte> block)
        {
            if (number is not 0 and not 4)
            {
                cipher.EncryptBlock(block, (ulong)number * 16);
            }

            Store(number, block);
            RandomAccess.Write(_output, block, _layout.PfsOffset + number * BlockSize);
        }

        Inode(0, 0x416D, 1, 0x20000 | Flags, BlockSize, BlockSize, 1);
        Inode(1, 0x816D, 1, 0x20000 | Flags, 8, 8, 1);
        Inode(2, 0x416D, 3, Flags, BlockSize, BlockSize, 1);
        Inode(3, 0x816D, 1, Flags | 1, dataLength, _image.TotalBlocks * BlockSize, dataBlocks);

        // Chữ ký của dữ liệu: 12 khối đầu nằm trong inode, còn lại qua một hoặc hai cấp khối gián tiếp.
        void CopySignature(long block, Span<byte> target)
        {
            _signatures.AsSpan((int)(block * 32), 32).CopyTo(target);
            BinaryPrimitives.WriteInt32LittleEndian(target[32..], (int)(_layout.DataBlock + block));
        }

        for (var i = 0; i < 12 && i < dataBlocks; i++)
        {
            CopySignature(i, inodes.AsSpan(3 * InodeSize + 0x64 + 36 * i));
        }

        byte[] SignatureBlock(long from)
        {
            var block = new byte[BlockSize];
            for (var i = 0; i < SignaturesPerBlock && from + i < dataBlocks; i++)
            {
                CopySignature(from + i, block.AsSpan(36 * i));
            }

            return block;
        }

        long used = 5;
        if (dataBlocks > 12)
        {
            var block = SignatureBlock(12);
            Direct(3, 12, block, used);
            Write(used++, block);
        }

        if (dataBlocks > 12 + SignaturesPerBlock)
        {
            var parent = new byte[BlockSize];
            var parentNumber = used++;
            var slot = 0;
            for (long from = 12 + SignaturesPerBlock; from < dataBlocks; from += SignaturesPerBlock)
            {
                var block = SignatureBlock(from);
                Sign(block, parent.AsSpan(36 * slot++), used);
                Write(used++, block);
            }

            Direct(3, 13, parent, parentNumber);
            Write(parentNumber, parent);
        }

        for (; used < _layout.DataBlock - 1; used++)
        {
            Write(used, new byte[BlockSize]);
        }

        static byte[] Page(params byte[][] parts)
        {
            var block = new byte[BlockSize];
            var at = 0;
            foreach (var part in parts)
            {
                part.CopyTo(block, at);
                at += part.Length;
            }

            return block;
        }

        void Single(int inode, long number, byte[] block)
        {
            Direct(inode, 0, block, number);
            Write(number, block);
        }

        var hash = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(hash, Ps4InnerImage.PathHash("/pfs_image.dat"));
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(4), 3);
        Single(0, 2, Page(Ps4InnerImage.Dirent(1, 2, "flat_path_table"), Ps4InnerImage.Dirent(2, 3, "uroot")));
        Single(1, 3, Page(hash));
        Single(2, _layout.DataBlock - 1, Page(Ps4InnerImage.Dirent(2, 4, "."), Ps4InnerImage.Dirent(2, 5, ".."), Ps4InnerImage.Dirent(3, 2, "pfs_image.dat")));
        Write(4, new byte[BlockSize]);

        var super = new byte[BlockSize];
        Ps4InnerImage.WriteSuperblock(super, 0xD, 4, outerBlocks, 1, _unixTime, 0);
        HMACSHA256.HashData(_keys.Sign, inodes, super.AsSpan(0xB8, 32));
        BinaryPrimitives.WriteInt32LittleEndian(super.AsSpan(0x36C), 1);
        _keys.Seed.CopyTo(super, 0x370);
        HMACSHA256.HashData(_keys.Sign, super.AsSpan(0, 0x5A0), super.AsSpan(0x380, 32));
        Write(1, inodes);
        Write(0, super);
    }

    private void Store(long block, ReadOnlySpan<byte> encrypted)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(encrypted, hash);
        hash[..4].CopyTo(_chunkHashes.AsSpan((int)((_layout.PfsOffset / BlockSize + block) * 4)));
    }

    /// <summary>Mỗi đoạn có bao nhiêu khối chắc chắn không nén (SELF, discmap): biết trước thì cận dưới của dung lượng chặt hơn.</summary>
    private long[] StoredBlocksPerChunk()
    {
        var stored = new long[_chunkCount];
        foreach (var file in _image.Files.Where(f => !f.Compress))
        {
            for (var block = file.StartBlock; block < file.StartBlock + file.Blocks;)
            {
                var chunk = block / ChunkBlocks;
                var end = Math.Min(file.StartBlock + file.Blocks, (chunk + 1) * ChunkBlocks);
                stored[chunk] += end - block;
                block = end;
            }
        }

        return stored;
    }

    // ── Trao đổi với các luồng làm việc ─────────────────────────────────────────────────────────────────────────────

    private void Check()
    {
        if (_failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_failure).Throw();
        }

        _token.ThrowIfCancellationRequested();
    }

    private void Wait() => Monitor.Wait(_gate, 200);

    private CompressedChunk Take(long number)
    {
        CompressedChunk chunk;
        long read;
        lock (_gate)
        {
            while (!_ready.Remove(number, out chunk))
            {
                Check();
                Wait();
            }

            Check();
            read = _sourceBytes;
        }

        _progress?.Invoke(read);
        return chunk;
    }

    private void Release(CompressedChunk chunk)
    {
        lock (_gate)
        {
            _chunkBuffers.Push(chunk.Data);
            _consumed++;
            Monitor.PulseAll(_gate);
        }
    }

    private byte[] RentGroup()
    {
        lock (_gate)
        {
            while (_groupsRunning + _groups.Count >= 2 * _threads + 4)
            {
                Check();
                Wait();
            }

            return _groupBuffers.TryPop(out var buffer) ? buffer : new byte[GroupBlocks * BlockSize];
        }
    }

    private void Submit(Group group)
    {
        lock (_gate)
        {
            Check();
            _groups.Enqueue(group);
            Monitor.PulseAll(_gate);
        }
    }

    private void WaitForGroups()
    {
        lock (_gate)
        {
            while (_groups.Count + _groupsRunning > 0)
            {
                Check();
                Wait();
            }

            Check();
        }
    }

    private void Work()
    {
        try
        {
            using var deflate = new Ps4Deflate();
            using var cipher = new Ps4Xts(_keys);
            using var cache = new Ps4ReadCache();
            var plain = new byte[BlockSize];
            var scratch = new byte[CompressLimit + 0x14000];
            while (true)
            {
                Group group = default;
                long number = -1;
                byte[]? buffer = null;
                lock (_gate)
                {
                    while (true)
                    {
                        if (_stop || _failure != null)
                        {
                            return;
                        }

                        if (_groups.TryDequeue(out group))
                        {
                            _groupsRunning++;
                            break;
                        }

                        if (_nextChunk < _chunkCount && _nextChunk < _consumed + 2 * _threads + 2)
                        {
                            number = _nextChunk++;
                            _chunkBuffers.TryPop(out buffer);
                            break;
                        }

                        Monitor.Wait(_gate);
                    }
                }

                if (number < 0)
                {
                    Finish(group, cipher);
                    lock (_gate)
                    {
                        _groupsRunning--;
                        _groupBuffers.Push(group.Buffer);
                        Monitor.PulseAll(_gate);
                    }

                    continue;
                }

                var chunk = CompressChunk(number, buffer is { Length: ChunkBlocks * BlockSize } ? buffer : new byte[ChunkBlocks * BlockSize], deflate, cache, plain, scratch, out var bytes);
                lock (_gate)
                {
                    _ready[number] = chunk;
                    _sourceBytes += bytes;
                    Monitor.PulseAll(_gate);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _failure ??= ex;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private CompressedChunk CompressChunk(long number, byte[] target, Ps4Deflate deflate, Ps4ReadCache cache, byte[] plain, byte[] scratch, out long bytes)
    {
        var first = number * ChunkBlocks;
        var count = (int)Math.Min(ChunkBlocks, _image.TotalBlocks - first);
        var sizes = new int[count];
        var at = 0;
        bytes = 0;
        var metadataBlocks = _image.MetadataBlocks;
        var fileIndex = FileAt(first);
        for (var i = 0; i < count; i++)
        {
            _token.ThrowIfCancellationRequested();
            var block = first + i;
            var compress = true;
            if (block < metadataBlocks)
            {
                _image.ReadMetadata(block, plain);
            }
            else
            {
                while (block >= _image.Files[fileIndex].StartBlock + _image.Files[fileIndex].Blocks)
                {
                    fileIndex++;
                }

                var file = _image.Files[fileIndex];
                var offset = (block - file.StartBlock) * BlockSize;
                var length = (int)Math.Min(BlockSize, file.Content.Length - offset);
                file.Content.Read(offset, plain.AsSpan(0, length), cache);
                plain.AsSpan(length).Clear();
                compress = file.Compress;
                bytes += length;
            }

            var size = 0;
            if (compress && !plain.AsSpan().ContainsAnyExcept((byte)0))
            {
                ZeroBlock.CopyTo(scratch, 0); // vùng đệm toàn số 0 rất hay gặp: không nén lại
                size = ZeroBlock.Length;
            }
            else if (compress)
            {
                size = deflate.Compress(plain, scratch, CompressLimit);
            }

            if (size > 0)
            {
                scratch.AsSpan(0, size).CopyTo(target.AsSpan(at));
            }
            else
            {
                size = BlockSize;
                plain.CopyTo(target, at);
            }

            if (_blockHashes != null && block >= metadataBlocks && compress)
            {
                _blockHashes[block] = Ps4DeltaInfo.Hash(target.AsSpan(at, size));
            }

            sizes[i] = size;
            at += size;
        }

        return new CompressedChunk(target, at, sizes);
    }

    private int FileAt(long block)
    {
        int low = 0, high = _image.Files.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_image.Files[middle].StartBlock <= block)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return Math.Max(0, low);
    }

    /// <summary>Ký, mã hoá, băm và ghi một nhóm khối liên tiếp của pfs_image.dat.</summary>
    private void Finish(Group group, Ps4Xts cipher)
    {
        if (group.Move)
        {
            Move(group, cipher);
            return;
        }

        for (var i = 0; i < group.Count; i++)
        {
            var block = group.Buffer.AsSpan(i * BlockSize, BlockSize);
            var number = group.FirstBlock + i;
            HMACSHA256.HashData(_keys.Sign, block, _signatures.AsSpan((int)(number * 32), 32));
            cipher.EncryptBlock(block, (ulong)(_layout.DataBlock + number) * 16);
            Store(_layout.DataBlock + number, block);
        }

        RandomAccess.Write(_output, group.Buffer.AsSpan(0, group.Count * BlockSize), _layout.PfsOffset + (_layout.DataBlock + group.FirstBlock) * BlockSize);
    }
}
