using System.Buffers.Binary;
using LibProsperoPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// So lớp ngoài của gói với bảng SHA3-256 nằm trong chính gói đó, từng khối 64 KiB, ngay lúc đọc để giải nén. Gói tải lỗi hay ổ đĩa hỏng một đoạn thì biết đúng
/// chỗ nào sai, thay vì xả ra tệp hỏng mà vẫn báo xong. Mỗi khối chỉ băm một lần.
/// </summary>
internal sealed class OuterBlockGuard(Func<Stream> open, long offset, long size)
{
    private const int Block = 0x10000;
    private const int DigestSize = 32;
    private const long MaxContainer = 1L << 30;
    private const byte Good = 1;
    private const byte Bad = 2;

    private byte[]? _digests;
    private byte[] _states = [];
    private int _bad;

    public bool HasBad => Volatile.Read(ref _bad) > 0;

    /// <summary>Bật so sánh. False: gói không mang bảng, hoặc bảng không khớp bố cục, nên không so được.</summary>
    public bool Enable()
    {
        if (_digests != null)
        {
            return true;
        }

        try
        {
            using var stream = open();
            Span<byte> field = stackalloc byte[8];
            stream.Position = 0x58;
            stream.ReadExactly(field);
            var container = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(field));
            stream.Position = container + 0x4B8;
            stream.ReadExactly(field);
            var length = checked((long)BinaryPrimitives.ReadUInt64BigEndian(field));
            if (offset != Block || size % Block != 0 || length is <= 0 or > MaxContainer)
            {
                return false;
            }

            var cnt = new byte[length];
            stream.Position = container;
            stream.ReadExactly(cnt);
            var table = ProsperoImageDigests.ToStoredImageDigestTable(DeltaCnt.ParseEntries(cnt).First(entry => entry.Id == DeltaCnt.ImageDigests).Data);
            if (table.Length / DigestSize != size / Block)
            {
                return false;
            }

            _states = new byte[size / Block];
            Volatile.Write(ref _digests, table);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>Đoạn này của lớp ngoài có chạm vào khối sai nào không.</summary>
    public bool IsBad(long start, long length)
    {
        for (var index = start / Block; index * Block < start + length && index < _states.Length; index++)
        {
            if (_states[index] == Bad)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Luồng đọc lớp ngoài: chưa bật thì chuyển thẳng, bật rồi thì khối nào chưa xem được đọc trọn để băm.</summary>
    public Stream Wrap(Stream window) => new GuardedStream(this, window);

    private void Look(long index, ReadOnlySpan<byte> block)
    {
        var isGood = DeltaCnt.Sha3(block).AsSpan().SequenceEqual(_digests.AsSpan((int)(index * DigestSize), DigestSize));
        lock (_states)
        {
            if (_states[index] == 0)
            {
                _states[index] = isGood ? Good : Bad;
                _bad += isGood ? 0 : 1;
            }
        }
    }

    private sealed class GuardedStream(OuterBlockGuard guard, Stream window) : Stream
    {
        private readonly long _length = window.Length;
        private byte[]? _block;
        private long _held = -1;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int start, int count) => Read(buffer.AsSpan(start, count));

        public override int Read(Span<byte> buffer)
        {
            if (Volatile.Read(ref guard._digests) == null)
            {
                window.Position = Position;
                var read = window.Read(buffer);
                Position += read;
                return read;
            }

            var done = 0;
            while (done < buffer.Length && Position < _length)
            {
                var index = Position / Block;
                var within = (int)(Position - index * Block);
                var count = Math.Min(buffer.Length - done, Block - within);
                if (_held != index && guard._states[index] == 0)
                {
                    _block ??= new byte[Block];
                    _held = -1;
                    window.Position = index * Block;
                    window.ReadExactly(_block);
                    guard.Look(index, _block);
                    _held = index;
                }

                if (_held == index)
                {
                    _block.AsSpan(within, count).CopyTo(buffer[done..]);
                }
                else
                {
                    window.Position = Position;
                    window.ReadExactly(buffer.Slice(done, count));
                }

                Position += count;
                done += count;
            }

            return done;
        }

        public override long Seek(long target, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => target,
            SeekOrigin.Current => Position + target,
            _ => _length + target,
        };

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int start, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                window.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
