using PsViethoa.FpkgBuilder.Core.Fast;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>Hai tổng kiểm tra nhỏ của mỗi khối nội dung mà naps_meta_18 mang theo (cột đầu của ihsh và bảng rhsh), và CRC-32C của sector.</summary>
internal static unsafe class BlockSums
{
    public static (ulong Checksum, ulong Rolling) Compute(ReadOnlySpan<byte> data)
    {
        var sums = stackalloc ulong[2];
        fixed (byte* source = data)
        {
            Library.BlockSums(source, data.Length, sums);
        }

        return (sums[0], sums[1]);
    }

    public static uint Crc32C(ReadOnlySpan<byte> data)
    {
        fixed (byte* source = data)
        {
            return Library.Crc32C(source, data.Length);
        }
    }

    private static FastNative.Exports Library => FastNative.Native ?? throw new NotSupportedException("The fast library is not available.");
}
