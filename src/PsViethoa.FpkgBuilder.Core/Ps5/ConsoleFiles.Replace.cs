using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public sealed partial class ConsoleFiles
{
    /// <summary>
    /// Thay thế một tệp đang có trên PS5 bằng một tệp từ máy tính, giữ nguyên quyền truy cập (mode) của tệp cũ.
    /// Nguyên tử (tất cả hoặc không gì cả): chép toàn bộ sang tệp tạm trên PS5, đồng bộ đĩa, đặt lại đúng quyền cũ rồi mới đổi tên thay thế;
    /// nếu lỗi hoặc huỷ giữa chừng, tệp tạm bị dọn và tệp cũ trên PS5 còn nguyên vẹn.
    /// </summary>
    public async Task<ConsoleEntry> ReplaceFileAsync(
        string localFilePath,
        string remoteFilePath,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            throw new FileNotFoundException(Loc.F("Files.Error.LocalMissing", localFilePath ?? string.Empty), localFilePath);
        }

        var norm = ConsoleFilesProtocol.NormalizeRemotePath(remoteFilePath);

        // 1. Kiểm tra tệp nguồn cục bộ có đọc được không và chốt kích thước / mtime trước khi đụng tới PS5.
        var localInfo = new FileInfo(localFilePath);
        if (localInfo.Attributes.HasFlag(FileAttributes.Directory))
        {
            throw new ArgumentException(Loc.F("Files.Error.LocalMissing", localFilePath), nameof(localFilePath));
        }

        await using var localStream = new FileStream(
            localFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            128 * 1024,
            useAsync: true);

        var fileSize = localStream.Length;
        var mtimeUnix = UnixSeconds(localInfo.LastWriteTimeUtc);

        // 2. Đọc thông tin tệp đích trên PS5: phải tồn tại, phải là tệp thường, lấy quyền Unix để giữ nguyên.
        var existing = await StatAsync(norm, ct).ConfigureAwait(false);
        if (existing is null)
        {
            throw new HelperException("missing", norm);
        }

        if (existing.Kind == EntryKind.Folder)
        {
            throw new HelperException("is_dir", norm);
        }

        if (existing.Kind != EntryKind.File)
        {
            throw new HelperException("not_file", norm);
        }

        var preservedMode = existing.Mode > 0
            ? Convert.ToString(existing.Mode & 0xFFF, 8).PadLeft(3, '0')
            : "644";

        var reporter = new FileProgressReporter(FileJobKind.Upload, progress, startScanning: false);
        reporter.SetScanning(false, 1, fileSize, existing.Name, force: true);

        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        long reported = 0;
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
                            norm,
                            fileSize.ToString(CultureInfo.InvariantCulture),
                            mtimeUnix.ToString(CultureInfo.InvariantCulture),
                            preservedMode,
                            "replace",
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

                        createdPart = true;
                        var offset = long.TryParse(f1.GetValueOrDefault("offset", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 0;
                        if (offset > reported)
                        {
                            reporter.AddDelta(existing.Name, offset - reported);
                            reported = offset;
                        }

                        localStream.Seek(offset, SeekOrigin.Begin);
                        var buffer = ArrayPool<byte>.Shared.Rent(ConsoleFilesProtocol.StreamChunkBytes);
                        try
                        {
                            var left = fileSize - offset;
                            while (left > 0)
                            {
                                var want = (int)Math.Min(buffer.Length, left);
                                var read = await localStream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                                if (read == 0)
                                {
                                    throw new IOException(Loc.F("Files.Error.LocalUnreadable", localFilePath, Loc.T("Files.Error.TransferIncomplete")));
                                }

                                await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                                left -= read;
                                stallClock.Restart();
                                attempt = 0;

                                var sentNow = fileSize - left;
                                if (sentNow > reported)
                                {
                                    reporter.AddDelta(existing.Name, sentNow - reported);
                                    reported = sentNow;
                                }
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
                        reporter.AddDelta(existing.Name, 0, deltaFiles: 1);
                        break;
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
        catch
        {
            if (createdPart)
            {
                await CleanPartialByPathBestEffortAsync(norm, fileSize, mtimeUnix).ConfigureAwait(false);
            }

            throw;
        }

        var updated = await StatAsync(norm, ct).ConfigureAwait(false);
        reporter.Complete(existing.Name);
        return updated ?? existing with
        {
            Size = fileSize,
            ModifiedUtc = DateTimeOffset.FromUnixTimeSeconds(mtimeUnix).UtcDateTime,
        };
    }

    private async Task CleanPartialByPathBestEffortAsync(string remotePath, long size, long mtimeUnix)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Link.Client.SendAsync(
                TimeSpan.FromSeconds(2),
                cts.Token,
                "PUT_CLEAN",
                remotePath,
                size.ToString(CultureInfo.InvariantCulture),
                mtimeUnix.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
