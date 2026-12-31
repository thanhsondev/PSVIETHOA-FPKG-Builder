using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using LibOrbisPkg.Util;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Kiểm tra một gói vừa đóng mà không cần img_verify: mọi digest của header và metadata, chữ ký của từng khối PFS, băm PlayGo, digest toàn ảnh (nếu
/// gói có), và giải nén lại từng khối.
/// </summary>
internal static class Ps4NativeVerifier
{
    private const int GroupBlocks = 32;

    /// <summary>Sai chỗ nào thì ném lỗi nêu tên chỗ đó.</summary>
    public static void Verify(string path, string passcode, Ps4JobContext job)
    {
        var watch = Stopwatch.StartNew();
        var meter = new Ps4RateMeter();
        double last = -1;
        Verify(path, passcode, Environment.ProcessorCount, (done, total) =>
        {
            var now = watch.Elapsed.TotalSeconds;
            if (now - last < 0.2)
            {
                return;
            }

            last = now;
            var rate = meter.Update(done, total);
            job.Progress(new Ps4Progress(Loc.T("Ps4.Phase.Integrity"), Loc.T("Ps4.Run.IntegrityDetail"), 97 + 2 * done / (double)Math.Max(1, total), done, total, rate.Speed, rate.Eta));
        }, job.Token);
    }

    public static void Verify(string path, string passcode, int threads, Action<long, long>? progress, CancellationToken token)
    {
        using var package = new Ps4NativePackage(path, passcode);
        VerifyMetadata(package);
        if (package.PfsSize == 0)
        {
            return;
        }

        Require(SHA256.HashData(package.Super), package.Header.AsSpan(0x460, 32), "pfs-signed-digest");
        var signatures = VerifyOuterMetadata(package);
        var hashes = package.Entries.Where(e => e.Id == 0x1002).Select(e => package.ReadRaw(e.Offset, checked((int)e.Size))).FirstOrDefault();
        var groups = (package.DataLength + GroupBlocks * (long)Ps4NativePackage.BlockSize - 1) / (GroupBlocks * (long)Ps4NativePackage.BlockSize);
        long done = 0;
        var gate = new object();
        try
        {
            Parallel.For(0L, groups, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, () => new State(package.Keys), (group, _, state) =>
            {
                VerifyGroup(package, group, signatures, hashes, state);
                lock (gate)
                {
                    done = Math.Min(package.DataLength, done + GroupBlocks * (long)Ps4NativePackage.BlockSize);
                    progress?.Invoke(done, package.DataLength);
                }

                return state;
            }, state => state.Dispose());
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions is [var inner, ..])
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
        }

        if (package.Header.AsSpan(0x440, 32).ContainsAnyExcept((byte)0))
        {
            Require(Ps4NativeBuilder.ImageDigest(package.Handle, package.PfsOffset, package.PfsSize, progress, token), package.Header.AsSpan(0x440, 32), "pfs-image-digest");
        }
    }

    private sealed class State(Ps4OuterKeys keys) : IDisposable
    {
        public Ps4Xts Cipher { get; } = new(keys);

        public byte[] Raw { get; } = new byte[(GroupBlocks + 1) * Ps4NativePackage.BlockSize];

        public byte[] Plain { get; } = new byte[Ps4NativePackage.BlockSize + 1];

        public void Dispose() => Cipher.Dispose();
    }

    private static void Require(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected, string part)
    {
        if (!actual.SequenceEqual(expected))
        {
            throw Ps4NativePackage.Damaged(part);
        }
    }

    private static void VerifyMetadata(Ps4NativePackage package)
    {
        var header = package.Header;
        Require(SHA256.HashData(header.AsSpan(0, 0xFE0)), header.AsSpan(0xFE0, 32), "header-digest");
        Require(Crypto.RSA2048EncryptKey(Keys.PkgSignKey, SHA256.HashData(header.AsSpan(0, 0x1000))), header.AsSpan(0x1000, 256), "header-signature");
        var bodyOffset = package.U64(0x20);
        Require(SHA256.HashData(package.ReadRaw(bodyOffset, checked((int)package.U64(0x28)))), header.AsSpan(0x160, 32), "body-digest");
        var digests = package.Entries.First(e => e.Id == 1);
        var table = package.ReadRaw(digests.Offset, checked((int)digests.Size));
        Require(SHA256.HashData(table), header.AsSpan(0x140, 32), "digest-table");
        for (var i = 0; i < package.Entries.Length; i++)
        {
            var entry = package.Entries[i];
            if (entry.Id != 1)
            {
                var stored = (entry.Flags1 & 0x80000000) != 0 ? (entry.Size + 15) & ~15L : entry.Size;
                Require(SHA256.HashData(package.ReadRaw(entry.Offset, checked((int)stored))), table.AsSpan(32 * i, 32), $"entry {entry.Id:x4}");
            }
        }
    }

    /// <summary>Superblock, inode, thư mục và các khối chữ ký; trả về chữ ký của từng khối dữ liệu (36 byte mỗi mục).</summary>
    private static byte[] VerifyOuterMetadata(Ps4NativePackage package)
    {
        var keys = package.Keys;
        using var cipher = new Ps4Xts(keys);
        var super = package.Super.AsSpan(0, 0x5A0).ToArray();
        super.AsSpan(0x380, 32).Clear();
        Require(HMACSHA256.HashData(keys.Sign, super), package.Super.AsSpan(0x380, 32), "superblock");
        Require(HMACSHA256.HashData(keys.Sign, package.Inodes), package.Super.AsSpan(0xB8, 32), "inodes");
        byte[] Signed(ReadOnlySpan<byte> record, string part)
        {
            var block = package.ReadBlock(BinaryPrimitives.ReadInt32LittleEndian(record[32..]), cipher);
            Require(HMACSHA256.HashData(keys.Sign, block), record[..32], part);
            return block;
        }

        const int InodeSize = 0x2C8;
        for (var i = 0; i < 3; i++)
        {
            Signed(package.Inodes.AsSpan(i * InodeSize + 0x64, 36), "directory");
        }

        var blocks = (package.DataLength + Ps4NativePackage.BlockSize - 1) / Ps4NativePackage.BlockSize;
        var records = new byte[blocks * 36];
        var inode = package.Inodes.AsSpan(3 * InodeSize + 0x64);
        var direct = (int)Math.Min(12, blocks);
        inode[..(36 * direct)].CopyTo(records);
        const int PerBlock = Ps4ImageWriter.SignaturesPerBlock;
        void Fill(long from, byte[] block) => block.AsSpan(0, (int)Math.Min(PerBlock, blocks - from) * 36).CopyTo(records.AsSpan((int)(from * 36)));
        if (blocks > 12)
        {
            Fill(12, Signed(inode.Slice(12 * 36, 36), "indirect"));
        }

        if (blocks > 12 + PerBlock)
        {
            var parent = Signed(inode.Slice(13 * 36, 36), "indirect");
            for (long from = 12 + PerBlock, slot = 0; from < blocks; from += PerBlock, slot++)
            {
                Fill(from, Signed(parent.AsSpan((int)slot * 36, 36), "indirect"));
            }
        }

        return records;
    }

    private static void VerifyGroup(Ps4NativePackage package, long group, byte[] signatures, byte[]? hashes, State state)
    {
        const int BlockSize = Ps4NativePackage.BlockSize;
        var total = (package.DataLength + BlockSize - 1) / BlockSize;
        var first = group * GroupBlocks;
        var count = (int)Math.Min(GroupBlocks, total - first);
        var withNext = (int)Math.Min(GroupBlocks + 1, total - first); // khối nén cuối nhóm có thể kéo sang khối kế
        var data = state.Raw.AsSpan(0, withNext * BlockSize);
        package.ReadRaw(package.PfsOffset + (package.DataBlock + first) * BlockSize, data);
        Span<byte> hash = stackalloc byte[32];
        for (var i = 0; i < withNext; i++)
        {
            var block = data.Slice(i * BlockSize, BlockSize);
            var number = package.DataBlock + first + i;
            if (i < count && hashes != null)
            {
                SHA256.HashData(block, hash);
                Require(hash[..4], hashes.AsSpan((int)(package.PfsOffset / BlockSize + number) * 4, 4), "playgo-chunk.sha");
            }

            state.Cipher.DecryptBlock(block, (ulong)number * 16);
            if (i < count)
            {
                HMACSHA256.HashData(package.Keys.Sign, block, hash);
                var record = signatures.AsSpan((int)(first + i) * 36, 36);
                Require(hash, record[..32], "pfs-signature");
                if (BinaryPrimitives.ReadInt32LittleEndian(record[32..]) != number)
                {
                    throw Ps4NativePackage.Damaged("pfs-signature");
                }
            }
        }

        // Giải nén mọi khối bắt đầu trong nhóm này.
        var start = first * BlockSize;
        var index = Array.BinarySearch(package.BlockOffsets, start);
        index = index < 0 ? ~index : index;
        while (index > 0 && package.BlockOffsets[index - 1] == start)
        {
            index--;
        }

        for (; index < package.BlockOffsets.Length - 1 && package.BlockOffsets[index] < start + (long)count * BlockSize; index++)
        {
            var size = (int)(package.BlockOffsets[index + 1] - package.BlockOffsets[index]);
            if (size < BlockSize)
            {
                Inflate(data.Slice((int)(package.BlockOffsets[index] - start), size), state);
            }
        }
    }

    private static unsafe void Inflate(ReadOnlySpan<byte> packed, State state)
    {
        try
        {
            fixed (byte* source = packed)
            {
                using var stream = new ZLibStream(new UnmanagedMemoryStream(source, packed.Length), CompressionMode.Decompress);
                if (stream.ReadAtLeast(state.Plain, state.Plain.Length, throwOnEndOfStream: false) == Ps4NativePackage.BlockSize)
                {
                    return;
                }
            }
        }
        catch (InvalidDataException)
        {
        }

        throw Ps4NativePackage.Damaged("PFSC");
    }
}
