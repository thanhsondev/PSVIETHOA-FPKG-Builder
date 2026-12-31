using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public sealed partial class ConsoleFiles
{
    private static readonly DateTimeOffset ZipMinTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ZipMaxTimestamp = new(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);

    // Các định dạng đã nén sẵn hoặc tệp ảnh đĩa/gói PS5: nén deflate không nhỏ hơn bao nhiêu mà chỉ làm chậm đường truyền.
    private static readonly HashSet<string> IncompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pkg", ".fpkg", ".exfat", ".ffpkg", ".ffpfs", ".ffpfsc",
        ".zip", ".7z", ".rar", ".gz", ".tgz", ".xz", ".txz", ".bz2", ".tbz2", ".tbz", ".zst", ".tzst", ".lz4", ".lzma", ".br", ".cab", ".jar", ".apk", ".ipa", ".deb", ".rpm",
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".webp", ".gif", ".avif", ".heic", ".heif", ".jp2", ".jxl",
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv", ".ts", ".m2ts", ".3gp", ".ogv", ".bik", ".bk2",
        ".mp3", ".aac", ".m4a", ".ogg", ".oga", ".opus", ".flac", ".wma", ".at9", ".wem",
    };

    /// <summary>
    /// Tải các tệp và thư mục đã chọn trên PS5 thành một tệp .zip duy nhất trên máy tính, truyền thẳng luồng không tạo bản sao tạm của từng tệp.
    /// Khi <paramref name="compress"/> là true, chỉ nén nhẹ (deflate mức 1) cho các tệp nén được, bỏ qua tệp đã nén sẵn (.pkg, .exfat, ảnh, media…).
    /// Hỗ trợ ZIP64, tên tệp UTF-8 và giữ thời gian sửa đổi. Huỷ sẽ không để lại tệp .zip; mục không đọc được sẽ được báo trong <see cref="FileJobResult.Failed"/>.
    /// </summary>
    public async Task<FileJobResult> DownloadAsZipAsync(
        IReadOnlyList<ConsoleEntry> items,
        string localZipPath,
        bool compress = true,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrWhiteSpace(localZipPath))
        {
            throw new ArgumentException(Loc.T("Files.Error.InvalidName"), nameof(localZipPath));
        }

        if (items.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        var fullZipPath = Path.GetFullPath(localZipPath);
        var zipDir = Path.GetDirectoryName(fullZipPath) ?? ".";
        Directory.CreateDirectory(zipDir);

        var reporter = new FileProgressReporter(FileJobKind.Download, progress, startScanning: true);
        var problems = new List<BackupProblem>();
        var smallFiles = new List<ZipSourceFile>();
        var largeFiles = new List<ZipSourceFile>();
        var emptyDirs = new List<ZipSourceDir>();
        var usedTopNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        long totalFiles = 0;
        long totalBytes = 0;
        long skipped = 0;

        // 1. Quét danh sách tệp và thư mục cần đóng gói trên PS5 (không đi theo liên kết tượng trưng).
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Kind is EntryKind.Link or EntryKind.Other)
            {
                skipped++;
                continue;
            }

            var safeLeaf = PickUniqueZipSegment(SanitizeLocalName(item.Name), isDir: item.Kind == EntryKind.Folder, usedTopNames);
            if (item.Kind == EntryKind.File)
            {
                var src = new ZipSourceFile(ConsoleFilesProtocol.NormalizeRemotePath(item.Path), safeLeaf, Math.Max(0, item.Size), item.ModifiedUtc);
                AddZipSourceFile(src, smallFiles, largeFiles);
                totalFiles++;
                totalBytes += src.Size;
                reporter.SetScanning(true, totalFiles, totalBytes, safeLeaf, force: false);
            }
            else if (item.Kind == EntryKind.Folder)
            {
                var dirQueue = new Queue<(string RemoteDir, string ZipDir, DateTime? ModifiedUtc, int Depth)>();
                dirQueue.Enqueue((ConsoleFilesProtocol.NormalizeRemotePath(item.Path), safeLeaf, item.ModifiedUtc, 0));

                while (dirQueue.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var (remoteDir, zipRelDir, dirMtime, depth) = dirQueue.Dequeue();
                    if (depth > 64)
                    {
                        problems.Add(new BackupProblem(remoteDir, ConsoleFilesProtocol.LocalizeError("too_deep", string.Empty)));
                        continue;
                    }

                    IReadOnlyList<ConsoleEntry> children;
                    try
                    {
                        children = await RetryTransientAsync(token => ListAsync(remoteDir, token), ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is HelperException or IOException && !ct.IsCancellationRequested)
                    {
                        problems.Add(new BackupProblem(remoteDir, ex.Message));
                        continue;
                    }

                    var hasVisibleChild = false;
                    var usedChildNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var child in children)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (child.Kind is EntryKind.Link or EntryKind.Other)
                        {
                            skipped++;
                            continue;
                        }

                        hasVisibleChild = true;
                        var childSafe = PickUniqueZipSegment(SanitizeLocalName(child.Name), isDir: child.Kind == EntryKind.Folder, usedChildNames);
                        var childZipPath = zipRelDir + "/" + childSafe;

                        if (child.Kind == EntryKind.Folder)
                        {
                            dirQueue.Enqueue((child.Path, childZipPath, child.ModifiedUtc, depth + 1));
                        }
                        else if (child.Kind == EntryKind.File)
                        {
                            var src = new ZipSourceFile(child.Path, childZipPath, Math.Max(0, child.Size), child.ModifiedUtc);
                            AddZipSourceFile(src, smallFiles, largeFiles);
                            totalFiles++;
                            totalBytes += src.Size;
                            reporter.SetScanning(true, totalFiles, totalBytes, childZipPath, force: false);
                        }
                    }

                    if (!hasVisibleChild)
                    {
                        emptyDirs.Add(new ZipSourceDir(zipRelDir + "/", dirMtime));
                    }
                }
            }
        }

        reporter.SetScanning(false, totalFiles, totalBytes, force: true);

        // 2. Ghi trực tiếp luồng ZIP vào tệp đích tạm cạnh tệp cuối; chỉ đổi tên khi hoàn tất (huỷ không để lại .zip dở).
        var tempZipPath = Path.Combine(zipDir, $".psvh-zip-{Guid.NewGuid():N}.part");
        long doneFiles = 0;
        long doneBytes = 0;
        var completed = false;

        try
        {
            await using (var zipFs = new FileStream(tempZipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 256 * 1024, useAsync: true))
            using (var archive = new ZipArchive(zipFs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                // Tạo mục thư mục trống để giữ nguyên cấu trúc thư mục.
                foreach (var dir in emptyDirs)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(dir.EntryPath, CompressionLevel.NoCompression);
                    entry.LastWriteTime = ClampZipTimestamp(dir.ModifiedUtc);
                }

                // Tệp nhỏ (< 1 MiB): gom lô GET_BATCH rồi ghi thẳng vào từng mục ZIP, không tạo tệp tạm.
                foreach (var batch in BuildZipDownloadBatches(smallFiles))
                {
                    ct.ThrowIfCancellationRequested();
                    var (bf, bb) = await StreamSmallBatchToZipAsync(archive, batch, compress, reporter, problems, ct).ConfigureAwait(false);
                    doneFiles += bf;
                    doneBytes += bb;
                }

                // Tệp lớn (>= 1 MiB): tải thẳng từng tệp qua GET (có nối lại từ offset khi đứt mạng ngắn) vào mục ZIP.
                foreach (var large in largeFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var (lf, lb) = await StreamLargeFileToZipAsync(archive, large, compress, reporter, problems, ct).ConfigureAwait(false);
                    doneFiles += lf;
                    doneBytes += lb;
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempZipPath, fullZipPath, overwrite: true);
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                HelperFtp.TryDeleteFile(tempZipPath);
            }
        }

        reporter.Complete();
        return new FileJobResult(doneFiles, doneBytes, skipped, problems.OrderBy(p => p.Item, StringComparer.Ordinal).ToList());
    }

    internal static CompressionLevel ChooseZipCompressionLevel(string entryPath, long size, bool compress)
    {
        if (!compress || size <= 0)
        {
            return CompressionLevel.NoCompression;
        }

        var ext = Path.GetExtension(entryPath);
        if (!string.IsNullOrEmpty(ext) && IncompressibleExtensions.Contains(ext))
        {
            return CompressionLevel.NoCompression;
        }

        return CompressionLevel.Fastest;
    }

    private static DateTimeOffset ClampZipTimestamp(DateTime? utc)
    {
        // Múi giờ DOS trong tệp ZIP lưu theo giờ địa phương (không ghi kèm múi giờ); chuyển UTC sang giờ địa phương để giữ đúng thời điểm khi giải nén.
        var local = utc.HasValue
            ? DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime()
            : DateTime.Now;
        var dto = new DateTimeOffset(local);
        if (dto < ZipMinTimestamp)
        {
            return ZipMinTimestamp;
        }

        if (dto > ZipMaxTimestamp)
        {
            return ZipMaxTimestamp;
        }

        return dto;
    }

    private static string PickUniqueZipSegment(string baseName, bool isDir, HashSet<string> used)
    {
        var clean = baseName.Normalize(NormalizationForm.FormC);
        if (used.Add(clean))
        {
            return clean;
        }

        var ext = !isDir && clean.LastIndexOf('.') is > 0 and var dot ? clean[dot..] : string.Empty;
        var stem = ext.Length > 0 ? clean[..^ext.Length] : clean;
        for (var i = 2; i < 100_000; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }

        var fallback = $"{stem} ({Guid.NewGuid():N}){ext}";
        used.Add(fallback);
        return fallback;
    }

    private static void AddZipSourceFile(ZipSourceFile item, List<ZipSourceFile> small, List<ZipSourceFile> large)
    {
        if (item.Size < SmallFileThreshold)
        {
            small.Add(item);
        }
        else
        {
            large.Add(item);
        }
    }

    private static List<List<ZipSourceFile>> BuildZipDownloadBatches(List<ZipSourceFile> items)
    {
        var batches = new List<List<ZipSourceFile>>();
        var cur = new List<ZipSourceFile>();
        long bytes = 0;

        foreach (var item in items)
        {
            if (cur.Count >= MaxBatchFiles || (cur.Count > 0 && bytes + item.Size > MaxBatchBytes))
            {
                batches.Add(cur);
                cur = [];
                bytes = 0;
            }

            cur.Add(item);
            bytes += item.Size;
        }

        if (cur.Count > 0)
        {
            batches.Add(cur);
        }

        return batches;
    }

    private async Task<(long Files, long Bytes)> StreamSmallBatchToZipAsync(
        ZipArchive archive,
        List<ZipSourceFile> batch,
        bool compress,
        FileProgressReporter reporter,
        List<BackupProblem> problems,
        CancellationToken ct)
    {
        var remaining = new List<ZipSourceFile>(batch);
        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        long totalDoneFiles = 0;
        long totalDoneBytes = 0;

        while (remaining.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var completed = new HashSet<string>(StringComparer.Ordinal);
            ZipSourceFile? openFile = null;
            Stream? openEntryStream = null;
            long openWritten = 0;
            long openSize = 0;
            long openMtime = 0;

            try
            {
                var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    var sb = new StringBuilder(4096);
                    sb.Append("GET_BATCH\t").Append(remaining.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    foreach (var item in remaining)
                    {
                        sb.Append(HelperReply.Encode(item.RemotePath)).Append('\n');
                    }

                    await stream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);

                    using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 256 * 1024);
                    var ack = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    var (ackTag, ackFields) = ConsoleFilesProtocol.ParseSingleLine(ack);
                    if (ackTag == "ERR")
                    {
                        throw ConsoleFilesProtocol.ToUserException(ackFields.GetValueOrDefault("error", "io"), ackFields.GetValueOrDefault("detail", string.Empty));
                    }

                    if (ackTag != "OK")
                    {
                        throw new IOException(Loc.T("Ps5.Error.Cut"));
                    }

                    var index = 0;
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (line == "END")
                        {
                            break;
                        }

                        var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(line);
                        var targetItem = index < remaining.Count ? remaining[index++] : null;
                        if (tag == "E")
                        {
                            var p = fields.GetValueOrDefault("path", targetItem?.RemotePath ?? string.Empty);
                            problems.Add(new BackupProblem(p, ConsoleFilesProtocol.LocalizeError(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty))));
                            if (targetItem is not null)
                            {
                                completed.Add(targetItem.RemotePath);
                            }

                            continue;
                        }

                        if (tag != "F" || targetItem is null)
                        {
                            throw new IOException(Loc.T("Ps5.Error.Cut"));
                        }

                        if (!long.TryParse(fields.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fsize)
                            || !long.TryParse(fields.GetValueOrDefault("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fmtime)
                            || fsize < 0 || fmtime < 0 || fsize != targetItem.Size)
                        {
                            throw new InvalidDataException(Loc.T("Files.Error.RemoteChanged"));
                        }

                        var level = ChooseZipCompressionLevel(targetItem.EntryPath, fsize, compress);
                        var zipEntry = archive.CreateEntry(targetItem.EntryPath, level);
                        zipEntry.LastWriteTime = ClampZipTimestamp(fmtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(fmtime).UtcDateTime : targetItem.ModifiedUtc);

                        openFile = targetItem;
                        openSize = fsize;
                        openMtime = fmtime;
                        openWritten = 0;
                        openEntryStream = zipEntry.Open();

                        await reader.CopyExactToAsync(
                            openEntryStream,
                            fsize,
                            delta =>
                            {
                                stallClock.Restart();
                                attempt = 0;
                                openWritten += delta;
                                reporter.AddDelta(targetItem.EntryPath, delta);
                            },
                            ct).ConfigureAwait(false);

                        await openEntryStream.DisposeAsync().ConfigureAwait(false);
                        openEntryStream = null;
                        openFile = null;

                        completed.Add(targetItem.RemotePath);
                        totalDoneFiles++;
                        totalDoneBytes += fsize;
                        reporter.AddDelta(targetItem.EntryPath, 0, deltaFiles: 1);
                    }

                    break;
                }
            }
            catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
            {
                // Nếu đứt mạng giữa chừng một mục đã mở sẵn trong ZIP, nối tiếp phần byte còn lại của mục đó qua GET rồi mới quay lại GET_BATCH.
                if (openEntryStream is not null && openFile is not null)
                {
                    try
                    {
                        await FinishOpenZipEntryAsync(openEntryStream, openFile, openSize, openMtime, openWritten, reporter, stallClock, ct).ConfigureAwait(false);
                        await openEntryStream.DisposeAsync().ConfigureAwait(false);
                        completed.Add(openFile.RemotePath);
                        totalDoneFiles++;
                        totalDoneBytes += openSize;
                        reporter.AddDelta(openFile.EntryPath, 0, deltaFiles: 1);
                    }
                    finally
                    {
                        openEntryStream = null;
                        openFile = null;
                    }
                }

                if (completed.Count > 0)
                {
                    remaining.RemoveAll(x => completed.Contains(x.RemotePath));
                    stallClock.Restart();
                    attempt = 0;
                }

                if (stallClock.Elapsed >= NetworkRetryWindow)
                {
                    throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                }

                if (remaining.Count > 0)
                {
                    await DelayForRetryAsync(++attempt, stallClock, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                if (openEntryStream is not null)
                {
                    await openEntryStream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        return (totalDoneFiles, totalDoneBytes);
    }

    private async Task<(long Files, long Bytes)> StreamLargeFileToZipAsync(
        ZipArchive archive,
        ZipSourceFile item,
        bool compress,
        FileProgressReporter reporter,
        List<BackupProblem> problems,
        CancellationToken ct)
    {
        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        Stream? entryStream = null;
        long expectedSize = -1;
        long expectedMtime = -1;
        long written = 0;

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
                        var req = string.Join('\t', new[] { "GET", item.RemotePath, written.ToString(CultureInfo.InvariantCulture) }.Select(HelperReply.Encode)) + "\n";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);

                        using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, ConsoleFilesProtocol.StreamChunkBytes);
                        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(line);
                        if (tag == "ERR")
                        {
                            var reason = ConsoleFilesProtocol.LocalizeError(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty));
                            if (entryStream is null)
                            {
                                // Chưa tạo mục trong ZIP nên chỉ cần ghi nhận lỗi và tiếp tục các tệp khác.
                                problems.Add(new BackupProblem(item.RemotePath, reason));
                                return (0, 0);
                            }

                            throw new IOException(reason);
                        }

                        if (tag != "OK")
                        {
                            throw new IOException(Loc.T("Ps5.Error.Cut"));
                        }

                        if (!long.TryParse(fields.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteSize)
                            || !long.TryParse(fields.GetValueOrDefault("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteMtime)
                            || !long.TryParse(fields.GetValueOrDefault("send"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sendLen)
                            || remoteSize < 0 || remoteMtime < 0 || sendLen < 0 || sendLen > remoteSize - written)
                        {
                            throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                        }

                        if (remoteSize > 0 && sendLen == 0)
                        {
                            throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                        }

                        if (entryStream is null)
                        {
                            expectedSize = remoteSize;
                            expectedMtime = remoteMtime;
                            var level = ChooseZipCompressionLevel(item.EntryPath, remoteSize, compress);
                            var zipEntry = archive.CreateEntry(item.EntryPath, level);
                            zipEntry.LastWriteTime = ClampZipTimestamp(remoteMtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(remoteMtime).UtcDateTime : item.ModifiedUtc);
                            entryStream = zipEntry.Open();
                        }
                        else if (remoteSize != expectedSize || remoteMtime != expectedMtime || sendLen != expectedSize - written)
                        {
                            throw new IOException(Loc.T("Files.Error.RemoteChanged"));
                        }

                        await reader.CopyExactToAsync(
                            entryStream,
                            sendLen,
                            delta =>
                            {
                                stallClock.Restart();
                                attempt = 0;
                                written += delta;
                                reporter.AddDelta(item.EntryPath, delta);
                            },
                            ct).ConfigureAwait(false);

                        await entryStream.DisposeAsync().ConfigureAwait(false);
                        entryStream = null;

                        reporter.AddDelta(item.EntryPath, 0, deltaFiles: 1);
                        return (1, expectedSize);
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
        finally
        {
            if (entryStream is not null)
            {
                await entryStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task FinishOpenZipEntryAsync(
        Stream entryStream,
        ZipSourceFile item,
        long expectedSize,
        long expectedMtime,
        long alreadyWritten,
        FileProgressReporter reporter,
        Stopwatch stallClock,
        CancellationToken ct)
    {
        var written = alreadyWritten;
        var attempt = 0;

        while (written < expectedSize)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    var req = string.Join('\t', new[] { "GET", item.RemotePath, written.ToString(CultureInfo.InvariantCulture) }.Select(HelperReply.Encode)) + "\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);

                    using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, ConsoleFilesProtocol.StreamChunkBytes);
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(line);
                    if (tag == "ERR")
                    {
                        throw ConsoleFilesProtocol.ToUserException(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty));
                    }

                    if (tag != "OK")
                    {
                        throw new IOException(Loc.T("Ps5.Error.Cut"));
                    }

                    if (!long.TryParse(fields.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteSize)
                        || !long.TryParse(fields.GetValueOrDefault("mtime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteMtime)
                        || !long.TryParse(fields.GetValueOrDefault("send"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sendLen)
                        || remoteSize < 0 || remoteMtime < 0 || sendLen < 0 || sendLen > expectedSize - written)
                    {
                        throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                    }

                    if (remoteSize != expectedSize || remoteMtime != expectedMtime || sendLen != expectedSize - written)
                    {
                        throw new IOException(Loc.T("Files.Error.RemoteChanged"));
                    }

                    await reader.CopyExactToAsync(
                        entryStream,
                        sendLen,
                        delta =>
                        {
                            stallClock.Restart();
                            attempt = 0;
                            written += delta;
                            reporter.AddDelta(item.EntryPath, delta);
                        },
                        ct).ConfigureAwait(false);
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

    private sealed record ZipSourceFile(string RemotePath, string EntryPath, long Size, DateTime? ModifiedUtc);

    private sealed record ZipSourceDir(string EntryPath, DateTime? ModifiedUtc);
}
