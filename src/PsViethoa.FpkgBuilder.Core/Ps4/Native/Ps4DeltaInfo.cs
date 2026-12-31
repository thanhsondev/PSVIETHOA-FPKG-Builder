using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// origin-deltainfo.dat của bản update đóng ở chế độ đầy đủ: khối 64 KiB nào của PFS mới đã có sẵn (cùng nội dung) trong gói base và ở byte nào. So
/// bằng băm của từng khối nén trong các tệp cho nén; tệp chạy và bảng discmap không được tính, như Publishing Tools.
/// </summary>
internal static class Ps4DeltaInfo
{
    private const int HeaderSize = 0x400;
    private const int BlockSize = Ps4InnerImage.BlockSize;
    private const ulong Referable = 1UL << 63;
    private const ulong Continues = 1UL << 62;

    /// <summary>Số cách ghép thử cho một khối có nhiều bản giống nhau trong base (ví dụ khối toàn số 0).</summary>
    private const int MaxCandidates = 32;
    private const int LookAhead = 32;

    internal sealed record Result(byte[] Data, int Blocks);

    public static long FileSize(long outerBlocks) => (HeaderSize + 8 * outerBlocks + 15) & ~15L;

    /// <param name="hashes">Băm từng khối nén của ảnh mới, 0 cho khối không so.</param>
    public static Result Build(Ps4NativePackage origin, Ps4ImageResult image, UInt128[] hashes, byte[] contentDigest, byte[] originContentDigest, byte[] seed, int threads,
        Action<long, long>? progress, CancellationToken token)
    {
        var matches = Match(image.BlockOffsets, hashes, origin, HashOrigin(origin, image.BlockOffsets, hashes, threads, progress, token));
        var data = new byte[FileSize(image.OuterBlocks)];
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void U64(int at, long value) => BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(at), value);
        var count = 0;
        var comparable = 0;
        ulong previous = 0;
        var piece = 0;
        for (var block = image.Layout.DataBlock; block < image.OuterBlocks; block++)
        {
            var start = (block - image.Layout.DataBlock) * BlockSize;
            var value = Locate(image.BlockOffsets, hashes, matches, origin, start, ref piece, ref comparable);
            if (value == 0)
            {
                previous = 0;
                continue;
            }

            count++;
            if (previous != 0 && previous + BlockSize == value)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan((int)(HeaderSize + 8 * block)), value | Referable | Continues);
            }
            else
            {
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan((int)(HeaderSize + 8 * block)), value | Referable);
            }

            previous = value;
        }

        U32(0, 0x544C447F); // 0x7F "DLT"
        U32(4, 0x00010001);
        U32(8, 0x0D);
        U32(0x10, 0x01000101);
        U32(0x14, BlockSize);
        U64(0x18, image.OuterBlocks);
        U64(0x20, HeaderSize);
        U64(0x28, 8 * image.OuterBlocks);
        U64(0x30, HeaderSize);
        U64(0x48, image.Layout.PfsOffset);
        U64(0x50, data.Length);
        U32(0x58, 1);
        U32(0x5C, 0x20190729);
        U64(0x60, count);
        U64(0x70, origin.PfsSize / BlockSize);
        U64(0x78, comparable);
        contentDigest.CopyTo(data, 0x80);
        originContentDigest.CopyTo(data, 0xA0);
        originContentDigest.CopyTo(data, 0xC0);
        seed.CopyTo(data, 0xE0);
        origin.Keys.Seed.CopyTo(data, 0xF0);
        return new Result(data, count);
    }

    /// <summary>Vị trí trong PFS base của 64 KiB bắt đầu tại <paramref name="start"/>, 0 nếu không đủ khối liền nhau.</summary>
    /// <param name="comparable">Tăng một khi cả 64 KiB này nằm trong các tệp cho nén, dù có tìm thấy trong base hay không.</param>
    private static ulong Locate(long[] offsets, UInt128[] hashes, int[] matches, Ps4NativePackage origin, long start, ref int piece, ref int comparable)
    {
        var end = start + BlockSize;
        if (end > offsets[^1] || start < offsets[0])
        {
            return 0;
        }

        while (offsets[piece + 1] <= start)
        {
            piece++;
        }

        var found = true;
        for (var i = piece; offsets[i] < end; i++)
        {
            if (hashes[i] == UInt128.Zero)
            {
                return 0;
            }

            found &= matches[i] >= 0 && matches[i] == matches[piece] + (i - piece);
        }

        comparable++;
        if (!found)
        {
            return 0;
        }

        return (ulong)(origin.DataBlock * BlockSize + origin.BlockOffsets[matches[piece]] + (start - offsets[piece]));
    }

    /// <summary>Ghép từng khối nén mới với một khối của base, ưu tiên nối tiếp khối trước rồi tới dãy dài nhất.</summary>
    private static int[] Match(long[] offsets, UInt128[] hashes, Ps4NativePackage origin, UInt128[] originHashes)
    {
        var first = new Dictionary<UInt128, int>();
        var next = new int[originHashes.Length];
        for (var i = originHashes.Length - 1; i >= 0; i--)
        {
            if (originHashes[i] != UInt128.Zero)
            {
                next[i] = first.TryGetValue(originHashes[i], out var later) ? later : -1;
                first[originHashes[i]] = i;
            }
        }

        var matches = new int[hashes.Length];
        Array.Fill(matches, -1);
        for (var i = 0; i < hashes.Length; i++)
        {
            if (hashes[i] == UInt128.Zero)
            {
                continue;
            }

            if (i > 0 && matches[i - 1] >= 0 && matches[i - 1] + 1 < originHashes.Length && originHashes[matches[i - 1] + 1] == hashes[i])
            {
                matches[i] = matches[i - 1] + 1;
                continue;
            }

            if (!first.TryGetValue(hashes[i], out var candidate))
            {
                continue;
            }

            var bestLength = 0;
            for (var tried = 0; candidate >= 0 && tried < MaxCandidates; tried++, candidate = next[candidate])
            {
                var length = 1;
                while (length < LookAhead && i + length < hashes.Length && candidate + length < originHashes.Length && hashes[i + length] != UInt128.Zero &&
                    hashes[i + length] == originHashes[candidate + length])
                {
                    length++;
                }

                if (length > bestLength)
                {
                    bestLength = length;
                    matches[i] = candidate;
                }
            }
        }

        return matches;
    }

    /// <summary>Băm các khối nén của base có độ dài trùng với một khối nào đó của bản update (các khối khác chắc chắn không giống).</summary>
    private static UInt128[] HashOrigin(Ps4NativePackage origin, long[] offsets, UInt128[] hashes, int threads, Action<long, long>? progress, CancellationToken token)
    {
        var lengths = new bool[BlockSize + 1];
        for (var i = 0; i < hashes.Length; i++)
        {
            if (hashes[i] != UInt128.Zero)
            {
                lengths[offsets[i + 1] - offsets[i]] = true;
            }
        }

        var comparable = ComparableBlocks(origin);
        var result = new UInt128[comparable.Length];
        const int Group = 64;
        long done = 0;
        var gate = new object();
        Parallel.For(0, (comparable.Length + Group - 1) / Group, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, () => new Ps4Xts(origin.Keys), (group, _, cipher) =>
        {
            var from = group * Group;
            var to = Math.Min(comparable.Length, from + Group);
            for (var i = from; i < to; i++)
            {
                comparable[i] &= lengths[origin.BlockOffsets[i + 1] - origin.BlockOffsets[i]];
            }

            while (from < to && !comparable[from])
            {
                from++;
            }

            while (to > from && !comparable[to - 1])
            {
                to--;
            }

            if (from < to)
            {
                var start = origin.BlockOffsets[from];
                var data = new byte[origin.BlockOffsets[to] - start];
                origin.ReadImage(start, data, cipher);
                for (var i = from; i < to; i++)
                {
                    if (comparable[i])
                    {
                        result[i] = Hash(data.AsSpan((int)(origin.BlockOffsets[i] - start), (int)(origin.BlockOffsets[i + 1] - origin.BlockOffsets[i])));
                    }
                }
            }

            lock (gate)
            {
                done += Group;
                progress?.Invoke(Math.Min(done, comparable.Length) * BlockSize, (long)comparable.Length * BlockSize);
            }

            return cipher;
        }, cipher => cipher.Dispose());
        return result;
    }

    public static UInt128 Hash(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    /// <summary>Khối nào của ảnh base thuộc một tệp cho nén (cờ 0x20 trong inode).</summary>
    private static bool[] ComparableBlocks(Ps4NativePackage origin)
    {
        using var cipher = new Ps4Xts(origin.Keys);
        byte[] Block(long number)
        {
            var packed = new byte[origin.BlockOffsets[number + 1] - origin.BlockOffsets[number]];
            origin.ReadImage(origin.BlockOffsets[number], packed, cipher);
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
        var inodes = BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(0x30));
        var comparable = new bool[origin.BlockOffsets.Length - 1];
        const int PerBlock = BlockSize / Ps4InnerImage.InodeSize;
        for (long at = 0; at < inodes; at += PerBlock)
        {
            var block = Block(1 + at / PerBlock);
            for (var i = 0; i < PerBlock && at + i < inodes; i++)
            {
                var inode = block.AsSpan(i * Ps4InnerImage.InodeSize, Ps4InnerImage.InodeSize);
                if ((BinaryPrimitives.ReadUInt32LittleEndian(inode[4..]) & 0x20) != 0)
                {
                    var start = BinaryPrimitives.ReadInt32LittleEndian(inode[0x64..]);
                    comparable.AsSpan(start, (int)BinaryPrimitives.ReadUInt32LittleEndian(inode[0x60..])).Fill(true);
                }
            }
        }

        return comparable;
    }
}
