using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>Kết quả của lượt ghi dữ liệu.</summary>
/// <param name="Offsets">Vị trí của từng khối trong pfs_image.dat.</param>
/// <param name="StartsRun">Khối không nối liền khối đứng trước.</param>
internal sealed record InnerData(List<InnerBlock> Blocks, List<long> Offsets, List<bool> StartsRun);

/// <summary>
/// Đọc, băm, nén và ghi mọi khối của ảnh trong thẳng vào chỗ cuối cùng của chúng trong gói, không qua tệp tạm. Mọi nhân đọc và nén các khối theo
/// thứ tự ghi; một luồng xếp chỗ (khối trùng nội dung chỉ giữ một bản) và gom thành từng đoạn vài MiB; các luồng khác băm và ghi từng đoạn.
/// </summary>
internal sealed unsafe class InnerImageWriter : IDisposable
{
    private const int SegmentSize = 4 << 20;
    private const int Window = 1536;

    /// <summary>Số khối liền nhau của một tệp mà mỗi luồng nhận một lượt: đọc một lần 1 MiB, băm từng cặp.</summary>
    private const int Batch = 4;

    private const int PageSize = 16384;

    private readonly SafeFileHandle _output;
    private readonly long _origin;
    private readonly int _workers;
    private readonly int _level;
    private readonly Func<int>? _liveThreads;
    private readonly Func<IOException, bool>? _retry;
    private readonly CancellationTokenSource _stop;
    private readonly List<Task> _writes = [];
    private readonly SemaphoreSlim _writeSlots;
    private Exception? _writeFailure;
    private readonly ConcurrentBag<nint> _segments = [];
    private nint _segment;
    private long _segmentStart;
    private int _segmentLength;

    /// <summary>SHA3-256 của từng sector 64 KiB đã ghi.</summary>
    public byte[] Digests { get; private set; } = [];

    /// <summary>CRC-32C của từng sector, little-endian (playgo-chunk.crc và bảng obcc).</summary>
    public byte[] Crcs { get; private set; } = [];

    /// <param name="origin">Vị trí của pfs_image.dat trong tệp gói.</param>
    /// <param name="retry">Gọi khi ghi lỗi (đĩa đầy): true = thử lại.</param>
    public InnerImageWriter(SafeFileHandle output, long origin, int level, int threads, Func<int>? liveThreads, Func<IOException, bool>? retry, CancellationToken cancellationToken)
    {
        _output = output;
        _origin = origin;
        _level = level;
        _workers = threads > 0 && liveThreads == null ? threads : Environment.ProcessorCount;
        _liveThreads = liveThreads;
        _retry = retry;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _writeSlots = new SemaphoreSlim(Math.Max(2, _workers));
        _segment = RentSegment();
    }

    /// <summary>Đoạn ghi nằm ngoài bộ nhớ quản lý và canh theo trang: chỉ vùng nhớ như vậy mới đi thẳng ra ổ đĩa được.</summary>
    private nint RentSegment() => _segments.TryTake(out var segment) ? segment : (nint)NativeMemory.AlignedAlloc(SegmentSize, PageSize);

    private Span<byte> Segment => new((void*)_segment, SegmentSize);

    // ───────── Dữ liệu ─────────

    private sealed class Source(InnerFile file, int blocks)
    {
        private readonly object _gate = new();
        private SafeFileHandle? _handle;
        private int _left = blocks;

        public readonly InnerFile File = file;

        public void Read(Span<byte> buffer, long offset)
        {
            if (File.Data is { } data)
            {
                data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
                return;
            }

            SafeFileHandle handle;
            lock (_gate)
            {
                var first = _handle == null;
                handle = _handle ??= System.IO.File.OpenHandle(File.Source!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (first && File.Length >= InnerModel.Unit * Batch)
                {
                    Fast.FastNative.BypassCache(handle);
                }
            }

            for (var done = 0; done < buffer.Length;)
            {
                var count = RandomAccess.Read(handle, buffer[done..], offset + done);
                done += count > 0 ? count : throw new EndOfStreamException(File.Source);
            }
        }

        /// <summary>Khối cuối cùng đọc xong thì đóng tệp.</summary>
        public void Release(int blocks)
        {
            if (Interlocked.Add(ref _left, -blocks) == 0)
            {
                Close();
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _handle?.Dispose();
                _handle = null;
            }
        }
    }

    private readonly record struct Slot(InnerBlock Block, byte[]? Buffer, bool Ready);

    /// <param name="known">Bản cập nhật: vị trí, cỡ và nội dung từng khối đã biết trước; khối gói gốc đã có thì không đọc, không nén.</param>
    public InnerData Write(IReadOnlyList<InnerFile> files, IBlockPlacer placer, Action<long, long> progress, IReadOnlyList<KnownBlock>? known = null)
    {
        // Mỗi khối: tệp nào, đoạn nào.
        var sources = new Source[files.Count];
        var starts = new int[files.Count + 1];
        long total = 0;
        for (var index = 0; index < files.Count; index++)
        {
            // Khối của bản cập nhật có cỡ riêng (dữ liệu dời chỗ), khối của gói đầy đủ luôn 256 KiB.
            var count = known == null ? checked((int)((files[index].Length + InnerModel.Unit - 1) / InnerModel.Unit)) : CountBlocks(known, starts[index], files[index].Length);
            sources[index] = new Source(files[index], count);
            starts[index + 1] = checked(starts[index] + count);
            total += files[index].Length;
        }

        var blocks = starts[^1];
        var slots = new Slot[Window];
        var gate = new object();
        var first = new ConcurrentDictionary<(int, ulong, ulong, ulong, ulong), int>();
        int next = 0, nextFile = 0, consumed = 0, active = 0;
        Exception? failure = null;
        Grow(total / InnerModel.Sector + files.Count * 2L + 1024);

        var threads = new Thread[Math.Min(_workers, Math.Max(1, blocks))];
        for (var index = 0; index < threads.Length; index++)
        {
            threads[index] = new Thread(Work) { IsBackground = true, Name = "fpkg-block-" + index };
            threads[index].Start();
        }

        var result = new InnerData(new List<InnerBlock>(blocks), new List<long>(blocks), new List<bool>(blocks));
        try
        {
            long expected = -1, shift = 0, done = 0;
            for (var index = 0; index < blocks; index++)
            {
                Slot slot;
                lock (gate)
                {
                    while (!(slot = slots[index % Window]).Ready && failure == null && !_stop.IsCancellationRequested)
                    {
                        Monitor.Wait(gate, 200);
                    }

                    Rethrow();
                    slots[index % Window] = default;
                    consumed = index + 1;
                    Monitor.PulseAll(gate);
                }

                var place = placer.Place(slot.Block, index);
                if (place.Stored)
                {
                    PadTo(place.File);
                    Append(slot.Buffer.AsSpan(0, slot.Block.StoredSize));
                }

                if (slot.Buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(slot.Buffer);
                }

                result.Blocks.Add(slot.Block);
                result.Offsets.Add(place.Image);
                var delta = place.Storage - place.Image / InnerModel.Sector;
                result.StartsRun.Add(place.Image != expected || delta != shift || slot.Block.Chunk != result.Blocks[Math.Max(0, index - 1)].Chunk);
                (expected, shift) = (place.Image + slot.Block.StoredSize, delta);
                progress(done += slot.Block.PlainSize, total);
            }
        }
        catch
        {
            _stop.Cancel();
            throw;
        }
        finally
        {
            lock (gate)
            {
                Monitor.PulseAll(gate);
            }

            foreach (var thread in threads)
            {
                thread.Join();
            }

            foreach (var source in sources)
            {
                source.Close();
            }

            foreach (var slot in slots)
            {
                if (slot.Buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(slot.Buffer);
                }
            }
        }

        return result;

        void Rethrow()
        {
            if (failure != null)
            {
                ExceptionDispatchInfo.Throw(failure);
            }

            ThrowIfStopped();
        }

        void Work()
        {
            try
            {
                using var encoder = new BlockEncoder(_level);
                var plain = AllocateRead();
                var contents = new KnownBlock[Batch];
                while (Take(out var index, out var file, out var count))
                {
                    try
                    {
                        var source = sources[file];
                        var offset = (long)(index - starts[file]) * InnerModel.Unit;
                        var size = (int)Math.Min((long)InnerModel.Unit * count, source.File.Length - offset);
                        if (known == null)
                        {
                            source.Read(plain.Span[..size], offset);
                            Identify(plain.Span[..size], contents);
                        }

                        for (var part = 0; part < count; part++)
                        {
                            var content = known?[index + part] ?? contents[part];
                            var data = plain.Slice(part * InnerModel.Unit, known != null ? content.Size : Math.Min(InnerModel.Unit, size - part * InnerModel.Unit));
                            if (content.Reuse is { } shape)
                            {
                                Put(index + part, new Slot(Describe(source.File, data.Length, content, new EncodedBlock(default, shape.StoredSize, shape.FirstPartSize, shape.Even, shape.Odd)), null, true));
                                continue;
                            }

                            if (known != null)
                            {
                                source.Read(data.Span, content.Offset);
                            }

                            Put(index + part, Encode(encoder, source.File, index + part, data, content, first));
                        }

                        source.Release(count);
                    }
                    finally
                    {
                        lock (gate)
                        {
                            active--;
                            Monitor.PulseAll(gate);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lock (gate)
                {
                    failure ??= ex;
                    Monitor.PulseAll(gate);
                }
            }
        }

        bool Take(out int index, out int file, out int count)
        {
            lock (gate)
            {
                while (true)
                {
                    index = next;
                    file = nextFile;
                    count = 0;
                    if (failure != null || _stop.IsCancellationRequested || next >= blocks)
                    {
                        return false;
                    }

                    // Không chạy quá xa phần đã ghi, và không quá số nhân người dùng cho phép lúc này.
                    if (next - consumed <= Window - Batch && (_liveThreads?.Invoke() is not (> 0 and var limit) || active < limit))
                    {
                        break;
                    }

                    Monitor.Wait(gate, 200);
                }

                active++;
                count = Math.Min(Batch, starts[nextFile + 1] - next);
                next += count;
                while (nextFile < files.Count && next >= starts[nextFile + 1])
                {
                    nextFile++;
                }

                return true;
            }
        }

        void Put(int index, Slot slot)
        {
            lock (gate)
            {
                slots[index % Window] = slot;
                Monitor.PulseAll(gate);
            }
        }
    }

    private static int CountBlocks(IReadOnlyList<KnownBlock> known, int first, long length)
    {
        var count = 0;
        for (long offset = 0; offset < length; count++)
        {
            offset += known[first + count].Size > 0 ? known[first + count].Size : throw new ArgumentException("A block has no size.", nameof(known));
        }

        return count;
    }

    /// <summary>Các tổng của từng khối 256 KiB trong <paramref name="plain"/>.</summary>
    private static void Identify(ReadOnlySpan<byte> plain, Span<KnownBlock> contents)
    {
        for (var index = 0; plain.Length > 0; index++)
        {
            var block = plain[..Math.Min(InnerModel.Unit, plain.Length)];
            plain = plain[block.Length..];
            var digest = new byte[32];
            if (plain.Length >= block.Length)
            {
                var other = new byte[32];
                var pair = plain[..block.Length];
                plain = plain[pair.Length..];
                Fast.FastNative.Sha3Pair(block, pair, digest, other);
                contents[index++] = Sum(block, digest);
                contents[index] = Sum(pair, other);
                continue;
            }

            Fast.FastNative.Sha3(block, digest);
            contents[index] = Sum(block, digest);
        }

        static KnownBlock Sum(ReadOnlySpan<byte> block, byte[] digest)
        {
            var (checksum, rolling) = BlockSums.Compute(block);
            return new KnownBlock(digest, checksum, rolling);
        }
    }

    private static InnerBlock Describe(InnerFile file, int size, KnownBlock content, in EncodedBlock encoded) =>
        new(0, file.Path, file.Chunk, 0, size, encoded.StoredSize, encoded.FirstPartSize, encoded.Even, encoded.Odd, file.Executable, content.PlainSha3, content.InputChecksum, content.RollingHash);

    /// <summary>Vùng đọc 1 MiB canh theo trang.</summary>
    private static Memory<byte> AllocateRead()
    {
        var array = GC.AllocateUninitializedArray<byte>(InnerModel.Unit * Batch + PageSize, pinned: true);
        var address = (long)Marshal.UnsafeAddrOfPinnedArrayElement(array, 0);
        return array.AsMemory((int)(-address & (PageSize - 1)), InnerModel.Unit * Batch);
    }

    /// <summary>
    /// Quét nguồn mà chưa ghi gì: các tổng của mọi khối, theo thứ tự ghi. Bản cập nhật dùng nó để biết khối nào gói gốc đã có trước khi phải nén.
    /// </summary>
    public static KnownBlock[] Scan(IReadOnlyList<InnerFile> files, int threads, Action<long, long>? progress, CancellationToken cancellationToken)
    {
        var total = files.Sum(file => file.Length);
        long done = 0;
        var parts = new List<(int File, long Offset, int First)>();
        var sources = new List<Source>(files.Count);
        var count = 0;
        foreach (var file in files)
        {
            var before = parts.Count;
            for (long offset = 0; offset < file.Length; offset += InnerModel.Unit * Batch)
            {
                parts.Add((sources.Count, offset, count + (int)(offset / InnerModel.Unit)));
            }

            count += checked((int)((file.Length + InnerModel.Unit - 1) / InnerModel.Unit));
            sources.Add(new Source(file, parts.Count - before));
        }

        var result = new KnownBlock[count];
        try
        {
            var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount };
            Parallel.For(0, parts.Count, options, AllocateRead, (index, _, buffer) =>
            {
                var (file, offset, first) = parts[index];
                var plain = buffer.Span[..(int)Math.Min(InnerModel.Unit * Batch, files[file].Length - offset)];
                sources[file].Read(plain, offset);
                sources[file].Release(1);
                Identify(plain, result.AsSpan(first));
                progress?.Invoke(Interlocked.Add(ref done, plain.Length), total);
                return buffer;
            }, _ => { });
        }
        finally
        {
            sources.ForEach(source => source.Close());
        }

        return result;
    }

    private static Slot Encode(BlockEncoder encoder, InnerFile file, int index, ReadOnlyMemory<byte> plain, KnownBlock content, ConcurrentDictionary<(int, ulong, ulong, ulong, ulong), int> first)
    {
        EncodedBlock encoded;
        var keep = true;
        if (file.Executable)
        {
            encoded = BlockEncoder.Raw(plain);
        }
        else
        {
            // Khối đứng trước có cùng nội dung (cùng chunk) đang giữ dữ liệu: bộ nén là hàm thuần nên chỉ cần lấy lại cỡ, dữ liệu thì bỏ.
            var (a, b, c, d) = SequentialPlacer.Key(content.PlainSha3);
            var key = (file.Chunk, a, b, c, d);
            keep = first.AddOrUpdate(key, index, (_, other) => Math.Min(other, index)) == index;
            encoded = encoder.Encode(plain);
        }

        byte[]? buffer = null;
        if (keep)
        {
            buffer = ArrayPool<byte>.Shared.Rent(encoded.StoredSize);
            encoded.Stored.Span.CopyTo(buffer);
        }

        return new Slot(Describe(file, plain.Length, content, encoded), buffer, true);
    }

    // ───────── Ghi ra gói ─────────

    /// <summary>Lỗi ghi đứng trước việc huỷ: chính nó làm cả lượt dừng.</summary>
    private void ThrowIfStopped()
    {
        if (_writeFailure is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        _stop.Token.ThrowIfCancellationRequested();
    }

    /// <summary>Vị trí (trong pfs_image.dat) của byte kế tiếp.</summary>
    private long Position => _segmentStart + _segmentLength;

    /// <summary>Lấp số 0 tới <paramref name="position"/>.</summary>
    public void PadTo(long position)
    {
        while (Position < position)
        {
            var count = (int)Math.Min(position - Position, SegmentSize - _segmentLength);
            Segment.Slice(_segmentLength, count).Clear();
            Advance(count);
        }
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var count = Math.Min(data.Length, SegmentSize - _segmentLength);
            data[..count].CopyTo(Segment[_segmentLength..]);
            data = data[count..];
            Advance(count);
        }
    }

    private void Advance(int count)
    {
        _segmentLength += count;
        if (_segmentLength == SegmentSize)
        {
            Flush();
        }
    }

    /// <summary>Đẩy đoạn đang gom sang luồng băm và ghi. Cỡ đoạn luôn là bội của 64 KiB.</summary>
    private void Flush()
    {
        if (_segmentLength == 0)
        {
            return;
        }

        var (data, start, length) = (_segment, _segmentStart, _segmentLength);
        ThrowIfStopped();
        _writeSlots.Wait();
        Grow((start + length) / InnerModel.Sector);
        _writes.RemoveAll(task => task.IsCompletedSuccessfully);
        _writes.Add(Task.Run(() =>
        {
            try
            {
                var segment = new ReadOnlySpan<byte>((void*)data, length);
                Seal(segment, start / InnerModel.Sector);
                WriteAt(segment, _origin + start);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _writeFailure, ex, null);
                _stop.Cancel();
            }
            finally
            {
                _segments.Add(data);
                _writeSlots.Release();
            }
        }));
        _segment = RentSegment();
        _segmentStart += length;
        _segmentLength = 0;
    }

    /// <summary>Ghi nốt và chờ mọi đoạn xong.</summary>
    public void Finish(long length)
    {
        PadTo(length);
        Flush();
        Task.WaitAll([.. _writes]);
        _writes.Clear();
        ThrowIfStopped();
        var sectors = checked((int)(length / InnerModel.Sector));
        Digests = Digests[..(sectors * 32)];
        Crcs = Crcs[..(sectors * 4)];
    }

    /// <summary>Ghi vào tệp gói; đĩa đầy thì hỏi người dùng rồi thử lại từ đầu đoạn.</summary>
    public void WriteAt(ReadOnlySpan<byte> data, long offset)
    {
        while (true)
        {
            try
            {
                RandomAccess.Write(_output, data, offset);
                return;
            }
            catch (IOException ex) when (_retry?.Invoke(ex) == true)
            {
            }
        }
    }

    private void Seal(ReadOnlySpan<byte> data, long firstSector)
    {
        var first = checked((int)firstSector);
        var count = data.Length / InnerModel.Sector;
        for (var index = 0; index < count; index++)
        {
            var sector = data.Slice(index * InnerModel.Sector, InnerModel.Sector);
            BitConverter.TryWriteBytes(Crcs.AsSpan((first + index) * 4), BlockSums.Crc32C(sector));
            if (index % 2 == 1)
            {
                Fast.FastNative.Sha3Pair(data.Slice((index - 1) * InnerModel.Sector, InnerModel.Sector), sector, Digests.AsSpan((first + index - 1) * 32, 32), Digests.AsSpan((first + index) * 32, 32));
            }
            else if (index == count - 1)
            {
                Fast.FastNative.Sha3(sector, Digests.AsSpan((first + index) * 32, 32));
            }
        }
    }

    /// <summary>Chỗ cho các bảng theo sector. Chỉ lớn thêm khi không còn đoạn nào đang ghi vào bảng cũ.</summary>
    private void Grow(long sectors)
    {
        if (sectors * 32 <= Digests.Length)
        {
            return;
        }

        Task.WaitAll([.. _writes]);
        var size = checked((int)(sectors + sectors / 4));
        (Digests, Crcs) = (Resize(Digests, size * 32), Resize(Crcs, size * 4));

        static byte[] Resize(byte[] data, int size)
        {
            var larger = new byte[size];
            data.CopyTo(larger, 0);
            return larger;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        Task.WaitAll([.. _writes]);
        _segments.Add(_segment);
        foreach (var segment in _segments)
        {
            NativeMemory.AlignedFree((void*)segment);
        }

        _writeSlots.Dispose();
        _stop.Dispose();
    }
}
