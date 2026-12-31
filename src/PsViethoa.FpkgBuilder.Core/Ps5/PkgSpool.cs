using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Chỗ chứa dữ liệu của một liên kết từ lúc tải về tới lúc PS5 lấy: một tệp đệm trên ổ, chia ô 1 MiB và dùng xoay vòng, tối đa 4 GiB dù gói lớn bao nhiêu. Tệp tự biến mất khi đóng, kể cả
/// khi ứng dụng bị tắt ngang. Gói nhỏ, hoặc ổ tạm không còn chỗ, thì dùng RAM với một trần thấp.
/// </summary>
internal sealed partial class PkgSpool : IDisposable
{
    internal const int SlotSize = 1 << 20;
    private const int MostSlots = 4096;

    /// <summary>Ít hơn chừng này thì các đoạn tải lại phải ngắn như khi dùng RAM, mở tệp không được lợi gì.</summary>
    private const int LeastSlots = 1024;

    /// <summary>Trần RAM (ô 1 MiB) khi không dùng tệp.</summary>
    internal static readonly int MemorySlots = (int)Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 32 / SlotSize, 64, 256);

    private readonly SafeFileHandle? _file;
    private readonly byte[]?[]? _memory;
    private readonly Stack<int> _free;

    private PkgSpool(SafeFileHandle? file, int slots)
    {
        _file = file;
        _memory = file == null ? new byte[]?[slots] : null;
        Slots = slots;
        _free = new Stack<int>(Enumerable.Range(0, slots).Reverse());
    }

    /// <summary>Thư mục tạm người dùng tự chọn; null = thư mục tạm của hệ thống.</summary>
    internal static Func<string?>? Folder { get; set; }

    internal int Slots { get; }

    internal int Free => _free.Count;

    internal bool IsOnDisk => _file != null;

    internal static PkgSpool Open(long size)
    {
        var needed = (int)Math.Min(MostSlots, size / SlotSize + 2);
        if (needed <= MemorySlots)
        {
            return new PkgSpool(null, Math.Max(8, needed));
        }

        foreach (var folder in new[] { Folder?.Invoke(), Path.GetTempPath() })
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(folder);
                // Chừa lại cho người dùng quá nửa chỗ trống, và ít nhất 2 GiB.
                var free = DiskSpaceAdvisor.Probe(folder)?.FreeBytes ?? 0;
                var slots = (int)Math.Min(needed, Math.Min(free / 2, free - (2L << 30)) / SlotSize);
                if (slots >= Math.Min(LeastSlots, needed))
                {
                    return new PkgSpool(OpenFile(folder), slots);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Không ghi được ở đó: vẫn cài được, chỉ chậm hơn.
            }
        }

        return new PkgSpool(null, MemorySlots);
    }

    private static SafeFileHandle OpenFile(string folder)
    {
        var path = Path.Combine(folder, $"psviethoa-link-{Guid.NewGuid():N}.tmp");
        var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Tạm: còn RAM trống thì Windows giữ trong bộ nhớ đệm, không vội ghi xuống ổ. Thưa: ghi vào giữa tệp không phải lấp số 0 từ đầu tệp tới đó.
                File.SetAttributes(path, FileAttributes.Temporary);
                _ = DeviceIoControl(file, 0x000900C4, 0, 0, 0, 0, out _, 0);
            }
            else
            {
                // Bỏ tên ngay: tắt ngang thì hệ thống tự thu hồi chỗ.
                File.Delete(path);
            }

            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Một ô trống, -1 khi đã dùng hết. Người gọi tự khoá.</summary>
    internal int Take() => _free.TryPop(out var slot) ? slot : -1;

    internal void Return(int slot) => _free.Push(slot);

    internal async ValueTask WriteAsync(int slot, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_memory != null)
        {
            data.CopyTo(_memory[slot] ??= GC.AllocateUninitializedArray<byte>(SlotSize));
            return;
        }

        try
        {
            await RandomAccess.WriteAsync(_file!, data, (long)slot * SlotSize, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Phải khác lỗi mạng: lỗi mạng thì thử lại mãi, ổ đầy thì không.
            throw new InvalidDataException(Loc.T("Install.LinkSpool"), ex);
        }
    }

    internal async ValueTask ReadAsync(int slot, int offset, Memory<byte> into, CancellationToken ct)
    {
        if (_memory != null)
        {
            _memory[slot].AsMemory(offset, into.Length).CopyTo(into);
            return;
        }

        for (var at = (long)slot * SlotSize + offset; into.Length > 0;)
        {
            var count = await RandomAccess.ReadAsync(_file!, into, at, ct).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException();
            }

            into = into[count..];
            at += count;
        }
    }

    public void Dispose() => _file?.Dispose();

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, nint input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);
}
