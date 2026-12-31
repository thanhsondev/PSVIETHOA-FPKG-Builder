using System.Runtime.InteropServices;
using PsViethoa.FpkgBuilder.Core.Fast;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>Kết quả đọc một khối: nội dung lưu trữ và mọi thứ các bảng cần. <see cref="Stored"/> null = trùng một khối đứng trước.</summary>
internal readonly record struct EncodedBlock(ReadOnlyMemory<byte> Stored, int StoredSize, int FirstPartSize, byte Even, byte Odd);

/// <summary>
/// Nén một khối 256 KiB bằng thư viện C (mỗi khối được giải lại và so trước khi dùng). Mỗi luồng một đối tượng vì có vùng nhớ làm việc riêng.
/// </summary>
internal sealed unsafe class BlockEncoder : IDisposable
{
    private readonly FastNative.Exports _native;
    private readonly void* _work;
    private readonly byte[] _packed = GC.AllocateUninitializedArray<byte>(InnerModel.Unit + 4096);
    private readonly int _level;

    /// <param name="level">Mức Kraken; 0 = không nén.</param>
    public BlockEncoder(int level)
    {
        _native = FastNative.Native ?? throw new NotSupportedException("The fast library is not available.");
        _level = level;
        _work = NativeMemory.AlignedAlloc((nuint)_native.WorkSize(), 64);
    }

    /// <summary>Nén; <see cref="EncodedBlock.Stored"/> trỏ vào vùng đệm của đối tượng này hoặc vào chính <paramref name="plain"/>.</summary>
    public EncodedBlock Encode(ReadOnlyMemory<byte> plain)
    {
        if (_level != 0)
        {
            FastNative.BlockInfo info;
            int written;
            fixed (byte* source = plain.Span)
            fixed (byte* target = _packed)
            {
                written = _native.Encode(source, plain.Length, target, _packed.Length, _level, _work, &info);
            }

            if (written < 0)
            {
                throw new InvalidOperationException("ff_kraken_encode: " + written);
            }

            if (written > 0 && written < plain.Length)
            {
                return new EncodedBlock(_packed.AsMemory(0, written), written, info.FirstChunkSize, HalfMode(info.Flags, true), info.Chunks > 1 ? HalfMode(info.Flags >> 4, false) : (byte)0);
            }
        }

        return Raw(plain);
    }

    public static EncodedBlock Raw(ReadOnlyMemory<byte> plain) =>
        new(plain, plain.Length, Math.Min(plain.Length, InnerModel.Half), 1, plain.Length > InnerModel.Half ? (byte)1 : (byte)0);

    /// <summary>Cờ của bộ nén (2 = Kraken, 1 = literal thô) thành kiểu nửa khối của NAPS.</summary>
    private static byte HalfMode(int flags, bool first) =>
        (byte)((flags & 2) == 0 ? 1 : 4 | (flags & 1) << 1 | (first ? 1 : 0));

    public void Dispose() => NativeMemory.AlignedFree(_work);
}
