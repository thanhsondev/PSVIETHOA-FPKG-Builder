using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Kết quả truyền trực tiếp một tệp từ liên kết HTTP(S) vào thư mục trên PS5.</summary>
public sealed record LinkTransferResult(string RemotePath, string FileName, long Bytes, bool Skipped);

public sealed partial class ConsoleFiles
{
    private const int LinkProbeBytes = 64 * 1024;

    /// <summary>
    /// Tải một tệp bất kỳ từ liên kết HTTP(S) thẳng vào <paramref name="toFolder"/> trên PS5, không ghi ra ổ máy tính.
    /// Dùng lại <see cref="PkgLinkHttp"/> (phân giải liên kết chia sẻ, thử lại, nối tiếp), tự lấy và làm sạch tên tệp từ tiêu đề hoặc địa chỉ,
    /// nối tiếp khi đứt mạng ở bất kỳ phía nào và báo lỗi rõ nếu liên kết trả về trang web thay vì tệp.
    /// </summary>
    public Task<LinkTransferResult> UploadFromLinkAsync(
        string url,
        string toFolder,
        ConflictChoice onConflict,
        string? fileName = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
        => UploadFromLinkInternalAsync(url, browserLink: null, toFolder, onConflict, fileName, handler: null, progress, ct);

    /// <summary>
    /// Tải một tệp bất kỳ từ liên kết trình duyệt (<see cref="CaughtLink"/>, kèm cookie/referer/user-agent) thẳng vào <paramref name="toFolder"/> trên PS5, không ghi ra ổ máy tính.
    /// </summary>
    public Task<LinkTransferResult> UploadFromLinkAsync(
        CaughtLink link,
        string toFolder,
        ConflictChoice onConflict,
        string? fileName = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        var validated = link.Validate();
        return UploadFromLinkInternalAsync(validated.Url, validated, toFolder, onConflict, fileName, handler: null, progress, ct);
    }

    internal async Task<LinkTransferResult> UploadFromLinkInternalAsync(
        string url,
        CaughtLink? browserLink,
        string toFolder,
        ConflictChoice onConflict,
        string? fileName,
        HttpMessageHandler? handler,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var destDir = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        await CreateFolderAsync(destDir, ct).ConfigureAwait(false);

        var reporter = new FileProgressReporter(FileJobKind.Upload, progress, startScanning: true);
        using var http = new PkgLinkHttp(url, package: null, handler: handler, browserLink: browserLink)
        {
            AnyFile = true,
            MaxFailures = 8,
            WaitsForHost = true,
        };

        // 1. Dò liên kết: phân giải chuyển hướng / trang xác nhận Drive-MediaFire, chặn trang web, lấy kích thước + tên tệp + khối đầu tiên trong RAM.
        var probeBuf = new byte[LinkProbeBytes];
        var (probeLen, nonRange) = await http.ReadAnyFileChunkAsync(0, probeBuf, ct).ConfigureAwait(false);

        if (nonRange is not null)
        {
            using (nonRange)
            {
                var safeName = ResolveSafeLinkFileName(fileName, nonRange.FileName, browserLink?.FileName, url);
                var remotePath = ConsoleFilesProtocol.CombineRemote(destDir, safeName);
                var mtimeUnix = UnixSeconds(nonRange.ModifiedUtc ?? DateTime.UtcNow);
                return await StreamNonRangeLinkToConsoleAsync(
                    nonRange, remotePath, safeName, mtimeUnix, onConflict, reporter, ct).ConfigureAwait(false);
            }
        }

        var identity = http.Identity ?? throw new InvalidDataException(Loc.T("Install.LinkNoRange"));
        var totalSize = identity.Size;
        var resolvedName = ResolveSafeLinkFileName(fileName, http.FileName, browserLink?.FileName, url);
        var targetRemotePath = ConsoleFilesProtocol.CombineRemote(destDir, resolvedName);

        // Chốt mtime một lần duy nhất để tên tệp tạm .psvh-part.<size>.<mtime> giữ nguyên khi nối tiếp sau khi đứt mạng phía PS5.
        var stableMtimeUnix = UnixSeconds(identity.ModifiedUtc ?? DateTime.UtcNow);
        reporter.SetScanning(false, 1, totalSize, resolvedName, force: true);

        return await StreamRangedLinkToConsoleAsync(
            http,
            probeBuf.AsMemory(0, probeLen),
            targetRemotePath,
            resolvedName,
            totalSize,
            stableMtimeUnix,
            onConflict,
            reporter,
            ct).ConfigureAwait(false);
    }

    private async Task<LinkTransferResult> StreamRangedLinkToConsoleAsync(
        PkgLinkHttp http,
        ReadOnlyMemory<byte> initialChunk,
        string initialRemotePath,
        string displayName,
        long totalSize,
        long mtimeUnix,
        ConflictChoice onConflict,
        FileProgressReporter reporter,
        CancellationToken ct)
    {
        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        long reported = 0;
        var activeRemotePath = initialRemotePath;
        var activeConflict = onConflict;
        var createdPart = false;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        var req = string.Join('\t', new[]
                        {
                            "PUT",
                            activeRemotePath,
                            totalSize.ToString(CultureInfo.InvariantCulture),
                            mtimeUnix.ToString(CultureInfo.InvariantCulture),
                            "644",
                            ConsoleFilesProtocol.ConflictWire(activeConflict),
                        }.Select(HelperReply.Encode)) + "\n";

                        await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);

                        using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 8192);
                        var line1 = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        var (tag1, f1) = ConsoleFilesProtocol.ParseSingleLine(line1);
                        if (tag1 == "ERR")
                        {
                            var code = f1.GetValueOrDefault("error", "io");
                            long? missing = f1.TryGetValue("missing", out var ms) && long.TryParse(ms, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mv) ? mv : null;
                            throw ConsoleFilesProtocol.ToUserException(code, f1.GetValueOrDefault("detail", string.Empty), missing);
                        }

                        if (tag1 != "OK")
                        {
                            throw new IOException(Loc.T("Ps5.Error.Cut"));
                        }

                        var resolvedPath = f1.GetValueOrDefault("path", activeRemotePath);
                        var finalName = ArchiveInspector.RemoteLeafName(resolvedPath);
                        if (f1.GetValueOrDefault("skipped") == "1")
                        {
                            reporter.Complete(finalName);
                            return new LinkTransferResult(resolvedPath, finalName, 0, Skipped: true);
                        }

                        // Khoá đường dẫn đích đã chọn (đặc biệt với KeepBoth) để lần nối lại sau đứt mạng ghi tiếp đúng vào tệp .part này.
                        activeRemotePath = resolvedPath;
                        activeConflict = ConflictChoice.Replace;
                        createdPart = true;

                        var offset = long.TryParse(f1.GetValueOrDefault("offset", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 0;
                        if (offset < 0 || offset > totalSize)
                        {
                            throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                        }

                        if (offset > reported)
                        {
                            reporter.AddDelta(finalName, offset - reported);
                            reported = offset;
                        }

                        var pos = offset;

                        // Gửi lại phần còn nằm trong khối đầu đã dò ở RAM nếu PS5 cần từ vị trí nhỏ hơn khối đầu.
                        if (pos < initialChunk.Length)
                        {
                            var slice = initialChunk[(int)pos..];
                            await stream.WriteAsync(slice, ct).ConfigureAwait(false);
                            pos += slice.Length;
                            stallClock.Restart();
                            attempt = 0;
                            if (pos > reported)
                            {
                                reporter.AddDelta(finalName, pos - reported);
                                reported = pos;
                            }
                        }

                        // Nhiều kết nối cùng kéo, đọc đón trước trong RAM. Đứt mạng hay hết hạn URL phía HTTP được nối lại ở trong đó mà không làm đứt luồng sang PS5.
                        using (var pipe = new PkgLinkCache(http, totalSize))
                        {
                            await foreach (var data in pipe.StreamAsync(pos, ct).ConfigureAwait(false))
                            {
                                await stream.WriteAsync(data, ct).ConfigureAwait(false);
                                pos += data.Length;
                                stallClock.Restart();
                                attempt = 0;
                                if (pos > reported)
                                {
                                    reporter.AddDelta(finalName, pos - reported);
                                    reported = pos;
                                }
                            }

                            await stream.FlushAsync(ct).ConfigureAwait(false);
                        }

                        var line2 = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        var (tag2, f2) = ConsoleFilesProtocol.ParseSingleLine(line2);
                        if (tag2 == "ERR")
                        {
                            throw ConsoleFilesProtocol.ToUserException(f2.GetValueOrDefault("error", "io"), f2.GetValueOrDefault("detail", string.Empty));
                        }

                        if (tag2 != "OK")
                        {
                            throw new IOException(Loc.T("Ps5.Error.Cut"));
                        }

                        createdPart = false;
                        var finalPath = f2.GetValueOrDefault("path", activeRemotePath);
                        var leaf = ArchiveInspector.RemoteLeafName(finalPath);
                        reporter.AddDelta(leaf, 0, deltaFiles: 1);
                        reporter.Complete(leaf);
                        return new LinkTransferResult(finalPath, leaf, totalSize, Skipped: false);
                    }
                }
                catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
                {
                    if (stallClock.Elapsed >= NetworkRetryWindow)
                    {
                        throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                    }

                    await DelayForRetryAsync(++attempt, stallClock, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (createdPart)
            {
                await CleanPartialByPathBestEffortAsync(activeRemotePath, totalSize, mtimeUnix).ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task<LinkTransferResult> StreamNonRangeLinkToConsoleAsync(
        PkgLinkHttp.OpenedNonRange source,
        string remotePath,
        string displayName,
        long mtimeUnix,
        ConflictChoice onConflict,
        FileProgressReporter reporter,
        CancellationToken ct)
    {
        var totalSize = source.Size;
        reporter.SetScanning(false, 1, totalSize, displayName, force: true);

        var activeRemotePath = remotePath;
        var createdPart = false;

        try
        {
            var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var req = string.Join('\t', new[]
                {
                    "PUT",
                    activeRemotePath,
                    totalSize.ToString(CultureInfo.InvariantCulture),
                    mtimeUnix.ToString(CultureInfo.InvariantCulture),
                    "644",
                    ConsoleFilesProtocol.ConflictWire(onConflict),
                }.Select(HelperReply.Encode)) + "\n";

                await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 8192);
                var line1 = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                var (tag1, f1) = ConsoleFilesProtocol.ParseSingleLine(line1);
                if (tag1 == "ERR")
                {
                    var code = f1.GetValueOrDefault("error", "io");
                    long? missing = f1.TryGetValue("missing", out var ms) && long.TryParse(ms, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mv) ? mv : null;
                    throw ConsoleFilesProtocol.ToUserException(code, f1.GetValueOrDefault("detail", string.Empty), missing);
                }

                if (tag1 != "OK")
                {
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                }

                activeRemotePath = f1.GetValueOrDefault("path", activeRemotePath);
                var finalName = ArchiveInspector.RemoteLeafName(activeRemotePath);
                if (f1.GetValueOrDefault("skipped") == "1")
                {
                    reporter.Complete(finalName);
                    return new LinkTransferResult(activeRemotePath, finalName, 0, Skipped: true);
                }

                createdPart = true;
                var offset = long.TryParse(f1.GetValueOrDefault("offset", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 0;
                if (offset < 0 || offset > totalSize || source.InitialBytes.Length > totalSize)
                {
                    throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                }

                long pos = 0;
                if (source.InitialBytes.Length > 0)
                {
                    if (offset < source.InitialBytes.Length)
                    {
                        var skip = (int)offset;
                        await stream.WriteAsync(source.InitialBytes.AsMemory(skip), ct).ConfigureAwait(false);
                        reporter.AddDelta(finalName, source.InitialBytes.Length - skip);
                    }

                    pos = source.InitialBytes.Length;
                }

                var buffer = ArrayPool<byte>.Shared.Rent(ConsoleFilesProtocol.StreamChunkBytes);
                try
                {
                    while (pos < totalSize)
                    {
                        var want = (int)Math.Min(buffer.Length, totalSize - pos);
                        var n = await source.Body.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            throw new IOException(Loc.T("Files.Error.TransferIncomplete"));
                        }

                        if (pos + n > offset)
                        {
                            var startIdx = pos < offset ? (int)(offset - pos) : 0;
                            await stream.WriteAsync(buffer.AsMemory(startIdx, n - startIdx), ct).ConfigureAwait(false);
                            reporter.AddDelta(finalName, n - startIdx);
                        }

                        pos += n;
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                var line2 = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                var (tag2, f2) = ConsoleFilesProtocol.ParseSingleLine(line2);
                if (tag2 == "ERR")
                {
                    throw ConsoleFilesProtocol.ToUserException(f2.GetValueOrDefault("error", "io"), f2.GetValueOrDefault("detail", string.Empty));
                }

                if (tag2 != "OK")
                {
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                }

                createdPart = false;
                var finalPath = f2.GetValueOrDefault("path", activeRemotePath);
                var leaf = ArchiveInspector.RemoteLeafName(finalPath);
                reporter.AddDelta(leaf, 0, deltaFiles: 1);
                reporter.Complete(leaf);
                return new LinkTransferResult(finalPath, leaf, totalSize, Skipped: false);
            }
        }
        catch
        {
            if (createdPart)
            {
                await CleanPartialByPathBestEffortAsync(activeRemotePath, totalSize, mtimeUnix).ConfigureAwait(false);
            }

            throw;
        }
    }

    internal static string ResolveSafeLinkFileName(string? explicitName, string? headerOrUrlName, string? browserName, string rawUrl)
    {
        var candidate = !string.IsNullOrWhiteSpace(explicitName)
            ? explicitName
            : !string.IsNullOrWhiteSpace(headerOrUrlName)
                ? headerOrUrlName
                : !string.IsNullOrWhiteSpace(browserName)
                    ? browserName
                    : ExtractFallbackNameFromUrl(rawUrl);

        return SanitizeLinkFileName(candidate);
    }

    internal static string SanitizeLinkFileName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "download";
        }

        // Bỏ đường dẫn kèm theo nếu tiêu đề chứa '/' hoặc '\', chuẩn hoá NFC và loại mọi ký tự cấm trên PS5/exFAT/Windows.
        var leaf = rawName.Trim().Trim('"').Replace('\\', '/').Split('/').Last().Normalize(NormalizationForm.FormC);
        var safe = HelperFtp.SanitizeWindowsSegment(leaf, "download", maxLength: 180);
        if (string.IsNullOrWhiteSpace(safe) || safe is "." or "..")
        {
            return "download";
        }

        return safe;
    }

    private static string ExtractFallbackNameFromUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return "download";
        }

        for (var i = uri.Segments.Length - 1; i >= 0; i--)
        {
            var seg = Uri.UnescapeDataString(uri.Segments[i]).Trim('/');
            if (seg.Length > 0)
            {
                return seg;
            }
        }

        return "download";
    }
}
