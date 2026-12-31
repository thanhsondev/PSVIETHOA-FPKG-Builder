using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Nội dung một tệp trong ảnh PFS. Nhiều luồng đọc cùng lúc, mỗi luồng có <see cref="Ps4ReadCache"/> riêng.</summary>
internal abstract class Ps4Content
{
    public abstract long Length { get; }

    public abstract void Read(long offset, Span<byte> buffer, Ps4ReadCache cache);

    public byte[] ReadAll()
    {
        using var cache = new Ps4ReadCache();
        var data = new byte[checked((int)Length)];
        Read(0, data, cache);
        return data;
    }
}

/// <summary>Tệp nguồn đang mở của một luồng: đọc liên tiếp các khối của cùng một tệp thì không mở lại.</summary>
internal sealed class Ps4ReadCache : IDisposable
{
    private string? _path;
    private SafeFileHandle? _handle;

    public SafeFileHandle Open(string path)
    {
        if (_handle != null && _path == path)
        {
            return _handle;
        }

        _handle?.Dispose();
        _path = path;
        return _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public void Dispose()
    {
        _handle?.Dispose();
        _handle = null;
    }
}

internal sealed class Ps4FileContent(string path, long length) : Ps4Content
{
    public string Path { get; } = path;

    public override long Length { get; } = length;

    public override void Read(long offset, Span<byte> buffer, Ps4ReadCache cache)
    {
        var handle = cache.Open(Path);
        while (buffer.Length > 0)
        {
            var read = RandomAccess.Read(handle, buffer, offset);
            if (read <= 0)
            {
                throw new IOException(Loc.F("Ps4.Native.SourceChanged", Path));
            }

            offset += read;
            buffer = buffer[read..];
        }
    }
}

internal sealed class Ps4MemoryContent(byte[] data) : Ps4Content
{
    public override long Length => data.Length;

    public override void Read(long offset, Span<byte> buffer, Ps4ReadCache cache) => data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
}

/// <summary>Toàn byte 0: chỗ dành sẵn, nội dung thật được ghi sau khi biết vị trí mọi tệp.</summary>
internal sealed class Ps4ZeroContent(long length) : Ps4Content
{
    public override long Length { get; } = length;

    public override void Read(long offset, Span<byte> buffer, Ps4ReadCache cache) => buffer.Clear();
}
