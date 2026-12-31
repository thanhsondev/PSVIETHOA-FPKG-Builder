using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PsViethoa.FpkgBuilder.Core.Fast;

/// <summary>
/// Nạp thư viện C tăng tốc (<c>Native/fast</c>: nén Kraken, giải nén để tự kiểm tra, SHA3-256). Thư viện chỉ là phần tăng tốc: thiếu hoặc
/// không nạp được thì <see cref="IsAvailable"/> = false và mọi nơi dùng bản .NET như trước.
/// <para>
/// Bản phát hành đặt tệp cạnh tệp chạy (đã ký cùng app); chạy từ mã nguồn thì giải bản nhúng trong Core.dll ra thư mục dữ liệu, tên thư
/// mục theo mã băm nên bản mới không đè bản đang được tiến trình khác nạp.
/// </para>
/// </summary>
public static unsafe class FastNative
{
    /// <summary>Phiên bản giao diện C (FF_VERSION) mà mã này viết cho.</summary>
    public const int ExpectedVersion = 6;

    /// <summary>Đặt biến này thành 1 để chạy như không có thư viện (so sánh, xử lý sự cố).</summary>
    public const string DisableEnvironmentVariable = "PSVIETHOA_NO_FAST";

    private static readonly Lazy<Exports?> Library = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    internal sealed class Exports(nint handle, string path)
    {
        public string Path { get; } = path;
        public nint Handle { get; } = handle;
        public readonly delegate* unmanaged[Cdecl]<int> Version = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(handle, "ff_version");
        public readonly delegate* unmanaged[Cdecl]<long> WorkSize = (delegate* unmanaged[Cdecl]<long>)NativeLibrary.GetExport(handle, "ff_work_size");
        public readonly delegate* unmanaged[Cdecl]<long> Mismatches = (delegate* unmanaged[Cdecl]<long>)NativeLibrary.GetExport(handle, "ff_mismatches");
        public readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int, void*, BlockInfo*, int> Encode =
            (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, int, void*, BlockInfo*, int>)NativeLibrary.GetExport(handle, "ff_kraken_encode_checked");
        public readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, byte*, int, void*, int> Decode =
            (delegate* unmanaged[Cdecl]<byte*, int, int, int, byte*, int, void*, int>)NativeLibrary.GetExport(handle, "ff_kraken_decode");
        public readonly delegate* unmanaged[Cdecl]<byte*, nuint, byte*, void> Sha3 =
            (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, void>)NativeLibrary.GetExport(handle, "ff_sha3_256");
        public readonly delegate* unmanaged[Cdecl]<byte*, byte*, nuint, byte*, byte*, void> Sha3Pair =
            (delegate* unmanaged[Cdecl]<byte*, byte*, nuint, byte*, byte*, void>)NativeLibrary.GetExport(handle, "ff_sha3_256_pair");
        public readonly delegate* unmanaged[Cdecl]<int, void> Uncached = (delegate* unmanaged[Cdecl]<int, void>)NativeLibrary.GetExport(handle, "ff_uncached");
        public readonly delegate* unmanaged[Cdecl]<byte*, long, ulong*, void> BlockSums =
            (delegate* unmanaged[Cdecl]<byte*, long, ulong*, void>)NativeLibrary.GetExport(handle, "ff_block_sums");
        public readonly delegate* unmanaged[Cdecl]<byte*, long, uint> Crc32C =
            (delegate* unmanaged[Cdecl]<byte*, long, uint>)NativeLibrary.GetExport(handle, "ff_crc32c");
        public readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, int, byte*, void> Bc7 =
            (delegate* unmanaged[Cdecl]<byte*, int, int, int, int, byte*, void>)NativeLibrary.GetExport(handle, "ff_bc7_encode");
    }

    /// <summary>ff_block_info: cỡ khối đã nén, cỡ chunk đầu, cờ biên NAPS, số chunk.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BlockInfo
    {
        public int PayloadSize;
        public int FirstChunkSize;
        public int Flags;
        public int Chunks;
    }

    internal static Exports? Native => Library.Value;

    public static bool IsAvailable => Library.Value != null;

    /// <summary>Tệp thư viện đã nạp (null khi không dùng được).</summary>
    public static string? LoadedPath => Library.Value?.Path;

    /// <summary>Số khối nén xong nhưng giải lại không khớp (đã được lưu nguyên thay thế). Luôn phải là 0.</summary>
    public static long Mismatches => Library.Value is { } native ? native.Mismatches() : 0;

    /// <summary>
    /// Tên tệp cạnh tệp chạy của bản phát hành; null = hệ điều hành/kiến trúc không có bản dựng sẵn. Bản Windows không nhúng vào Core và không đi theo
    /// ứng dụng (ở đó công cụ của Sony chạy thẳng): chỉ có khi tệp nằm sẵn cạnh tệp chạy, như trong thư mục của bộ kiểm thử.
    /// </summary>
    public static string? FileName =>
        OperatingSystem.IsMacOS() ? "libfpkgfast.dylib"
        : OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is (Architecture.X64 or Architecture.Arm64) ? "libfpkgfast.so"
        : OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 ? "fpkgfast-win-x64.dll"
        : null;

    /// <summary>SHA3-256 của một vùng nhớ.</summary>
    public static void Sha3(ReadOnlySpan<byte> data, Span<byte> digest)
    {
        if (digest.Length < 32)
        {
            throw new ArgumentException("digest < 32 byte", nameof(digest));
        }

        if (Library.Value is not { } native)
        {
            LibProsperoPkg.Util.ProsperoSha3.HashData(data, digest);
            return;
        }

        fixed (byte* source = data)
        fixed (byte* target = digest)
        {
            native.Sha3(source, (nuint)data.Length, target);
        }
    }

    /// <summary>
    /// macOS: đọc/ghi tệp này thẳng với ổ đĩa. Gói vài chục GB đi qua bộ đệm tệp chỉ tốn thêm một lần chép và đẩy dữ liệu của app khác ra khỏi RAM.
    /// </summary>
    public static void BypassCache(Microsoft.Win32.SafeHandles.SafeFileHandle file)
    {
        if (OperatingSystem.IsMacOS() && Library.Value is { } native)
        {
            native.Uncached((int)file.DangerousGetHandle());
        }
    }

    /// <summary>SHA3-256 của hai vùng nhớ cùng cỡ một lúc (nhanh gấp đôi trên Apple Silicon).</summary>
    public static void Sha3Pair(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, Span<byte> firstDigest, Span<byte> secondDigest)
    {
        if (first.Length != second.Length || firstDigest.Length < 32 || secondDigest.Length < 32)
        {
            throw new ArgumentException("Two blocks of the same size and 32 bytes for each digest are needed.", nameof(second));
        }

        if (Library.Value is not { } native)
        {
            Sha3(first, firstDigest);
            Sha3(second, secondDigest);
            return;
        }

        fixed (byte* a = first, b = second, x = firstDigest, y = secondDigest)
        {
            native.Sha3Pair(a, b, (nuint)first.Length, x, y);
        }
    }

    /// <summary>
    /// Nén một khối tối đa 256 KiB (đã tự giải lại để kiểm tra). Trả về số byte trong <paramref name="destination"/> (cần dư 1024 byte so với
    /// nguồn), 0 = khối nên lưu nguyên.
    /// </summary>
    public static int EncodeBlock(ReadOnlySpan<byte> source, Span<byte> destination, int level, out BlockInfo info)
    {
        var native = Library.Value ?? throw new NotSupportedException();
        var work = NativeMemory.AlignedAlloc((nuint)native.WorkSize(), 64);
        try
        {
            BlockInfo result;
            int written;
            fixed (byte* s = source)
            fixed (byte* d = destination)
            {
                written = native.Encode(s, source.Length, d, destination.Length, level, work, &result);
            }

            info = result;
            return written >= 0 ? written : throw new ArgumentException("ff_kraken_encode", nameof(source));
        }
        finally
        {
            NativeMemory.AlignedFree(work);
        }
    }

    /// <summary>Giải một khối của <see cref="EncodeBlock"/>; false = dữ liệu hỏng.</summary>
    public static bool DecodeBlock(ReadOnlySpan<byte> packed, in BlockInfo info, Span<byte> destination)
    {
        var native = Library.Value ?? throw new NotSupportedException();
        var work = NativeMemory.AlignedAlloc((nuint)native.WorkSize(), 64);
        try
        {
            fixed (byte* s = packed)
            fixed (byte* d = destination)
            {
                return native.Decode(s, packed.Length, info.Flags, info.FirstChunkSize, d, destination.Length, work) == 0;
            }
        }
        finally
        {
            NativeMemory.AlignedFree(work);
        }
    }

    private static Exports? Load()
    {
        try
        {
            if (FileName is not { } name || Environment.GetEnvironmentVariable(DisableEnvironmentVariable) == "1")
            {
                return null;
            }

            var path = Path.Combine(AppContext.BaseDirectory, name);
            if (!File.Exists(path))
            {
                path = Extract(name);
            }

            if (path == null || !NativeLibrary.TryLoad(path, out var handle))
            {
                return null;
            }

            var exports = new Exports(handle, path);
            return exports.Version() == ExpectedVersion && SelfTest(exports) ? exports : null;
        }
        catch (Exception)
        {
            // Tăng tốc là phần thêm: mọi lỗi nạp đều quay về bản .NET.
            return null;
        }
    }

    /// <summary>Thử một khối và SHA3 của chuỗi rỗng trước khi tin dùng thư viện.</summary>
    private static bool SelfTest(Exports native)
    {
        Span<byte> digest = stackalloc byte[32];
        fixed (byte* target = digest)
        {
            byte none = 0;
            native.Sha3(&none, 0, target);
        }

        if (Convert.ToHexString(digest) != "A7FFC6F8BF1ED76651C14756A061D662F580FF4DE43B49FA82D80A4B80F8434A")
        {
            return false;
        }

        var work = NativeMemory.Alloc((nuint)native.WorkSize());
        try
        {
            var source = new byte[4096];
            for (var i = 0; i < source.Length; i++)
            {
                source[i] = (byte)((i % 97) ^ (i >> 9));
            }

            var packed = new byte[source.Length + 4096];
            BlockInfo info;
            fixed (byte* s = source)
            fixed (byte* d = packed)
            {
                return native.Encode(s, source.Length, d, packed.Length, 4, work, &info) > 0 && native.Mismatches() == 0;
            }
        }
        finally
        {
            NativeMemory.Free(work);
        }
    }

    private static string? Extract(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var resourceName = "PsViethoa.FpkgBuilder.Core.Fast." + (OperatingSystem.IsMacOS()
            ? name
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "libfpkgfast-linux-arm64.so" : "libfpkgfast-linux-x64.so");
        using var resource = typeof(FastNative).Assembly.GetManifestResourceStream(resourceName);
        if (resource == null)
        {
            return null;
        }

        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        var folder = Path.Combine(
            string.IsNullOrEmpty(root) ? Path.GetTempPath() : root,
            "PSVIETHOA FPKG Builder",
            "fast",
            Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant());
        var target = Path.Combine(folder, name);
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
        {
            return target;
        }

        Directory.CreateDirectory(folder);
        var temporary = target + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, target, true);
        return target;
    }
}
