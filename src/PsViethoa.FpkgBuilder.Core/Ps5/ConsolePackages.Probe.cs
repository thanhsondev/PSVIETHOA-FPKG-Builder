using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public static partial class PkgProbe
{
    /// <summary>
    /// Đọc một gói đang nằm trên PS5: chỉ lấy header, bảng CNT, tên, phiên bản và ảnh bìa qua vài lần đọc ngắn, không tải gói về. Ném
    /// <see cref="InvalidDataException"/> (đã dịch) khi tệp không phải gói cài được hoặc bị cụt.
    /// </summary>
    public static async Task<InstallPackage> ReadConsoleAsync(ConsoleLink link, string path, CancellationToken ct = default)
    {
        await link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var entry = await new ConsoleFiles(link).StatAsync(path, ct).ConfigureAwait(false);
        if (entry is not { Kind: EntryKind.File or EntryKind.Link })
        {
            throw new InvalidDataException(Loc.F("Install.MissingFile", path));
        }

        return await ReadConsoleAsync(link, entry.Path, entry.Size, entry.ModifiedUtc, ct).ConfigureAwait(false);
    }

    internal static async Task<InstallPackage> ReadConsoleAsync(ConsoleLink link, string path, long size, DateTime? modified, CancellationToken ct)
    {
        const int HeaderSize = 4096;
        if (size < HeaderSize)
        {
            throw Truncated();
        }

        Task<byte[]> ReadAsync(long offset, int count) => ReadConsoleRangeAsync(link.Client, path, offset, count, ct);

        var header = await ReadAsync(0, HeaderSize).ConfigureAwait(false);
        var offset = CntOffset(header, size);
        if (offset != 0)
        {
            header = await ReadAsync(offset, HeaderSize).ConfigureAwait(false);
        }

        var package = ReadHeader(path[(path.LastIndexOf('/') + 1)..], size, modified ?? DateTime.MinValue, header, offset, out var count, out var table) with
        {
            ConsolePath = path,
        };
        if (count is 0 or > 8192)
        {
            return package;
        }

        // Bảng và toạ độ các mục đều tính từ đầu CNT.
        var entries = await ReadAsync(offset + table, (int)count * 32).ConfigureAwait(false);

        async Task<byte[]?> EntryAsync(uint id, int limit)
        {
            for (var i = 0; i < entries.Length; i += 32)
            {
                var entry = entries.AsSpan(i, 32);
                if (BinaryPrimitives.ReadUInt32BigEndian(entry) != id)
                {
                    continue;
                }

                var start = BinaryPrimitives.ReadUInt32BigEndian(entry[16..]);
                var length = BinaryPrimitives.ReadUInt32BigEndian(entry[20..]);
                var encrypted = (entry[8] & 0x80) != 0;
                return encrypted || length == 0 || length > limit || (long)start + length > size - offset
                    ? null
                    : await ReadAsync(offset + start, (int)length).ConfigureAwait(false);
            }

            return null;
        }

        var ps4 = package.Platform == SavePlatform.Ps4;
        var param = await EntryAsync(ps4 ? 0x1000u : 0x2000u, 1 << 20).ConfigureAwait(false);
        var icon = await EntryAsync(0x1200, 2 << 20).ConfigureAwait(false);
        string? title = null, version = null, installsOver = null;
        try
        {
            if (param != null && ps4)
            {
                var sfo = Ps4SfoDocument.Parse(param);
                title = sfo["TITLE"]?.Display;
                version = sfo[package.Role == PackageRole.Addon ? "VERSION" : "APP_VER"]?.Display;
            }
            else if (param != null)
            {
                var json = PackageInspector.ParseParamJson(param);
                title = json.Title;
                version = json.ContentVersion ?? json.MasterVersion;
                installsOver = json.TargetContentVersion;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            // Không đọc được phần mô tả thì vẫn cài theo header, như gói ở máy tính.
        }

        return package with { Title = title?.Trim() ?? "", Version = version?.Trim() ?? "", Icon = icon, InstallsOver = installsOver?.Trim() };
    }

    /// <summary>Đọc đúng <paramref name="count"/> byte ở <paramref name="offset"/> của một tệp trên PS5.</summary>
    private static async Task<byte[]> ReadConsoleRangeAsync(HelperClient client, string path, long offset, int count, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(client, bulkTransfer: false, limit.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                string[] fields = ["GET", path, offset.ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture)];
                await stream.WriteAsync(Encoding.UTF8.GetBytes(string.Join('\t', fields.Select(HelperReply.Encode)) + "\n"), limit.Token).ConfigureAwait(false);
                using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 64 * 1024);
                var (tag, reply) = ConsoleFilesProtocol.ParseSingleLine(await reader.ReadLineAsync(limit.Token).ConfigureAwait(false));
                if (tag == "ERR")
                {
                    throw new HelperException(reply.GetValueOrDefault("error", "io"), reply.GetValueOrDefault("detail", path));
                }

                if (tag != "OK")
                {
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                }

                // Tệp ngắn lại giữa chừng: phần xin nằm ngoài tệp.
                if (reply.GetValueOrDefault("send") != count.ToString(CultureInfo.InvariantCulture))
                {
                    throw Truncated();
                }

                return await reader.ReadExactBytesAsync(count, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(Loc.F("Ps5.Error.NoAnswer", client.Host));
        }
    }
}
