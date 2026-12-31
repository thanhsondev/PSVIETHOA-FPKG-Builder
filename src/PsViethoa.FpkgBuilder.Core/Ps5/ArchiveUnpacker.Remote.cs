using System.Buffers;
using PsViethoa.FpkgBuilder.Core.Localization;
using SharpCompress.Archives;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public static partial class ArchiveUnpacker
{
    /// <summary>
    /// Giải nén một kho lưu trữ đang nằm trên PS5 vào <paramref name="toFolder"/> trên PS5:
    /// đọc theo dải có đọc trước qua mạng (giữ Central Directory và tiêu đề trong RAM, không tải cả kho về máy tính trước),
    /// giải nén tại chỗ rồi đẩy ngược lại PS5 qua đường tải lên PUT / PUT_BATCH hiện có.
    /// Áp dụng đầy đủ quy tắc an toàn đường dẫn, mật khẩu, xử lý xung đột, tiến độ và huỷ như với kho cục bộ.
    /// </summary>
    public static async Task<FileJobResult> UnpackRemoteToConsoleAsync(
        ConsoleFiles files,
        string remoteArchivePath,
        string toFolder,
        ConflictChoice onConflict,
        ArchiveUnpackOptions? options = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteArchivePath);
        ct.ThrowIfCancellationRequested();

        options ??= new ArchiveUnpackOptions();
        var destRoot = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        var volumes = await ArchiveInspector.ResolveRemoteVolumesAsync(files, remoteArchivePath, ct).ConfigureAwait(false);
        if (volumes.Format == ArchiveFormat.Unknown)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", ArchiveInspector.RemoteLeafName(remoteArchivePath)));
        }

        if (volumes.MissingParts.Count > 0)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.MissingPart", string.Join(", ", volumes.MissingParts)));
        }

        await files.CreateFolderAsync(destRoot, ct).ConfigureAwait(false);

        var streams = await ArchiveInspector.OpenRemoteVolumeStreamsAsync(files, volumes, ct).ConfigureAwait(false);
        try
        {
            if (ArchiveInspector.IsSingleFileCompressedFormat(volumes.Format))
            {
                return await UnpackRemoteSingleCompressedAsync(files, volumes, streams, destRoot, onConflict, progress, ct).ConfigureAwait(false);
            }

            if (ArchiveInspector.IsCompressedTarFormat(volumes.Format))
            {
                return await UnpackRemoteCompressedTarAsync(files, volumes, streams, destRoot, onConflict, options, progress, ct).ConfigureAwait(false);
            }

            return await UnpackRemoteContainerAsync(files, volumes, streams, destRoot, onConflict, options, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in streams)
            {
                s.Dispose();
            }
        }
    }

    private static async Task<FileJobResult> UnpackRemoteSingleCompressedAsync(
        ConsoleFiles files,
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        string destRoot,
        ConflictChoice onConflict,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        var rawInner = ArchiveInspector.StripSingleCompressionExtension(ArchiveInspector.RemoteLeafName(volumes.PrimaryPath));
        var innerName = ArchiveInspector.SanitizeEntryPath(rawInner) ?? throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", rawInner));
        var remotePath = ConsoleFilesProtocol.CombineRemote(destRoot, innerName);
        var mtime = streams[0].ModifiedUnix > 0 ? streams[0].ModifiedUnix : UnixSeconds(DateTime.UtcNow);
        var reporter = new FileProgressReporter(FileJobKind.Unpack, progress, startScanning: true);
        var problems = new List<BackupProblem>();

        byte[]? buffered = null;
        long exactSize = 0;

        try
        {
            var (decoded, wrapper) = ArchiveInspector.OpenRemoteSingleCompressedStream(volumes, streams);
            var source = wrapper ?? streams[0];
            await using (decoded.ConfigureAwait(false))
            {
                using var ms = new MemoryStream();
                var chunk = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    var overflowed = false;
                    while (true)
                    {
                        var n = await decoded.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        exactSize += n;
                        if (!overflowed)
                        {
                            if (ms.Length + n <= UnknownSizeRamLimit)
                            {
                                ms.Write(chunk, 0, n);
                            }
                            else
                            {
                                overflowed = true;
                                ms.SetLength(0);
                            }
                        }
                    }

                    if (!overflowed)
                    {
                        buffered = ms.ToArray();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }
            }

            // GZipStream có thể trả EOF cho dữ liệu bị cắt mà không báo lỗi. Kiểm tra
            // trailer sau khi đã đọc hết để không đẩy phần giải nén dở lên PS5.
            if (volumes.Format is ArchiveFormat.GZip or ArchiveFormat.TarGZip)
            {
                await ArchiveInspector.CheckGzipSizeAsync(source, exactSize, innerName, ct).ConfigureAwait(false);
            }

            wrapper?.Dispose();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
        }

        reporter.SetScanning(false, 1, exactSize, innerName, force: true);

        if (buffered is not null)
        {
            using var mem = new MemoryStream(buffered, writable: false);
            var (doneFiles, doneBytes, skipped) = await UploadLargeEntryStreamAsync(
                files, mem, remotePath, innerName, exactSize, mtime, "644", onConflict,
                isEncrypted: false, passwordProvided: false, volumes.PrimaryPath,
                reporter, problems, ct).ConfigureAwait(false);
            reporter.Complete(innerName);
            return new FileJobResult(doneFiles, doneBytes, skipped, problems);
        }
        else
        {
            var (decoded, wrapper) = ArchiveInspector.OpenRemoteSingleCompressedStream(volumes, streams);
            await using (wrapper is not null ? wrapper : Stream.Null)
            await using (decoded.ConfigureAwait(false))
            {
                var (doneFiles, doneBytes, skipped) = await UploadLargeEntryStreamAsync(
                    files, decoded, remotePath, innerName, exactSize, mtime, "644", onConflict,
                    isEncrypted: false, passwordProvided: false, volumes.PrimaryPath,
                    reporter, problems, ct).ConfigureAwait(false);
                reporter.Complete(innerName);
                return new FileJobResult(doneFiles, doneBytes, skipped, problems);
            }
        }
    }

    private static async Task<FileJobResult> UnpackRemoteCompressedTarAsync(
        ConsoleFiles files,
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        string destRoot,
        ConflictChoice onConflict,
        ArchiveUnpackOptions options,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        var reporter = new FileProgressReporter(FileJobKind.Unpack, progress, startScanning: true);
        var summary = await ArchiveInspector.InspectRemoteAsync(files, volumes.PrimaryPath, options.Password, options.FallbackEncoding, ct).ConfigureAwait(false);
        var (effectiveRoot, stripPrefix) = await ResolveTargetLayoutAsync(files, destRoot, ArchiveInspector.RemoteLeafName(volumes.PrimaryPath), summary.SingleTopFolder, options, ct).ConfigureAwait(false);

        reporter.SetScanning(false, summary.EntryCount ?? 0, summary.UnpackedSize ?? 0, force: true);

        var problems = new List<BackupProblem>();
        var knownRemoteDirs = new HashSet<string>(StringComparer.Ordinal) { effectiveRoot };
        long doneFiles = 0, doneBytes = 0, skipped = 0;

        var opts = ArchiveInspector.CreateReaderOptions(options.Password, options.FallbackEncoding, leaveStreamOpen: true);
        await using (var batch = new StreamingBatchSender(files, effectiveRoot, onConflict, reporter, problems))
        {
            try
            {
                var (reader, wrapper) = ArchiveInspector.OpenRemoteCompressedTarReader(volumes, streams, opts);
                using (wrapper)
                using (reader)
                {
                    while (reader.MoveToNextEntry())
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = reader.Entry;
                        if (ArchiveInspector.IsLinkEntry(entry))
                        {
                            skipped++;
                            continue;
                        }

                        var rel = ArchiveInspector.SanitizeEntryPath(entry.Key ?? string.Empty);
                        if (rel is null)
                        {
                            continue;
                        }

                        rel = ApplyStripPrefix(rel, stripPrefix);
                        if (string.IsNullOrEmpty(rel))
                        {
                            continue;
                        }

                        if (entry.IsDirectory)
                        {
                            await batch.AddDirectoryAsync(rel, ExtractUnixMode(entry, isDir: true), ct).ConfigureAwait(false);
                            continue;
                        }

                        var size = entry.Size;
                        if (size < 0)
                        {
                            throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", rel));
                        }

                        var mtime = UnixSeconds(entry.LastModifiedTime?.ToUniversalTime() ?? DateTime.UtcNow);
                        var mode = ExtractUnixMode(entry, isDir: false);

                        using var entryStream = reader.OpenEntryStream();
                        if (size < SmallFileThreshold)
                        {
                            await StreamSmallEntryToBatchAsync(
                                batch, entryStream, rel, (int)size, mtime, mode,
                                isEncrypted: false, passwordProvided: false, volumes.PrimaryPath, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            var (bf, bb, bs) = await batch.FlushAndCloseAsync(ct).ConfigureAwait(false);
                            doneFiles += bf;
                            doneBytes += bb;
                            skipped += bs;

                            var remotePath = ConsoleFilesProtocol.CombineRemote(effectiveRoot, rel);
                            await EnsureRemoteParentAsync(files, remotePath, knownRemoteDirs, ct).ConfigureAwait(false);
                            var (lf, lb, ls) = await UploadLargeEntryStreamAsync(
                                files, entryStream, remotePath, rel, size, mtime, mode, onConflict,
                                isEncrypted: false, passwordProvided: false, volumes.PrimaryPath,
                                reporter, problems, ct).ConfigureAwait(false);
                            doneFiles += lf;
                            doneBytes += lb;
                            skipped += ls;
                        }
                    }
                }

                var (remF, remB, remS) = await batch.FlushAndCloseAsync(ct).ConfigureAwait(false);
                doneFiles += remF;
                doneBytes += remB;
                skipped += remS;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await batch.AbortAsync().ConfigureAwait(false);
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
            }
            catch (OperationCanceledException)
            {
                await batch.AbortAsync().ConfigureAwait(false);
                throw;
            }
        }

        reporter.Complete();
        return new FileJobResult(doneFiles, doneBytes, skipped, problems);
    }

    private static async Task<FileJobResult> UnpackRemoteContainerAsync(
        ConsoleFiles files,
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        string destRoot,
        ConflictChoice onConflict,
        ArchiveUnpackOptions options,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        var reporter = new FileProgressReporter(FileJobKind.Unpack, progress, startScanning: true);
        var passwordProvided = !string.IsNullOrEmpty(options.Password);

        IArchive archive;
        Stream? wrapper;
        List<IArchiveEntry> entries;
        try
        {
            (archive, wrapper, entries) = await Task.Run(() =>
            {
                var (a, w) = ArchiveInspector.OpenRemoteContainerArchive(volumes, streams, options.Password, options.FallbackEncoding);
                try
                {
                    if (!a.IsComplete)
                    {
                        throw new ArchiveCorruptException(Loc.F("Archive.Error.Truncated", ArchiveInspector.RemoteLeafName(volumes.PrimaryPath)));
                    }

                    return (a, w, a.Entries.ToList());
                }
                catch
                {
                    a.Dispose();
                    w?.Dispose();
                    throw;
                }
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided);
        }

        using (wrapper)
        using (archive)
        {
            var topItems = new HashSet<string>(StringComparer.Ordinal);
            var topHasLooseFile = false;
            long totalFiles = 0, totalBytes = 0;
            var anyEncrypted = archive.IsEncrypted;

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsEncrypted)
                {
                    anyEncrypted = true;
                }

                if (ArchiveInspector.IsLinkEntry(entry))
                {
                    continue;
                }

                var sanitized = ArchiveInspector.SanitizeEntryPath(entry.Key ?? string.Empty);
                if (sanitized is null)
                {
                    continue;
                }

                var slash = sanitized.IndexOf('/');
                if (slash > 0)
                {
                    topItems.Add(sanitized[..slash]);
                }
                else if (entry.IsDirectory)
                {
                    topItems.Add(sanitized);
                }
                else
                {
                    topHasLooseFile = true;
                    topItems.Add(sanitized);
                }

                if (!entry.IsDirectory)
                {
                    totalFiles++;
                    totalBytes += Math.Max(0, entry.Size);
                }
            }

            if (anyEncrypted && !passwordProvided)
            {
                throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordRequired"), passwordWasProvided: false);
            }

            string? singleTop = !topHasLooseFile && topItems.Count == 1 ? topItems.First() : null;
            var (effectiveRoot, stripPrefix) = await ResolveTargetLayoutAsync(files, destRoot, ArchiveInspector.RemoteLeafName(volumes.PrimaryPath), singleTop, options, ct).ConfigureAwait(false);
            reporter.SetScanning(false, totalFiles, totalBytes, force: true);

            var problems = new List<BackupProblem>();
            var knownRemoteDirs = new HashSet<string>(StringComparer.Ordinal) { effectiveRoot };
            long doneFiles = 0, doneBytes = 0, skipped = 0;

            await using var batch = new StreamingBatchSender(files, effectiveRoot, onConflict, reporter, problems);
            try
            {
                if (archive.IsSolid)
                {
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry())
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = reader.Entry;
                        var (f, b, s) = await ProcessOneEntryAsync(
                            files, batch, entry, () => reader.OpenEntryStream(),
                            effectiveRoot, stripPrefix, onConflict,
                            entry.IsEncrypted || anyEncrypted, passwordProvided,
                            volumes.PrimaryPath, knownRemoteDirs, reporter, problems, ct).ConfigureAwait(false);
                        doneFiles += f;
                        doneBytes += b;
                        skipped += s;
                    }
                }
                else
                {
                    foreach (var entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (f, b, s) = await ProcessOneEntryAsync(
                            files, batch, entry, entry.OpenEntryStream,
                            effectiveRoot, stripPrefix, onConflict,
                            entry.IsEncrypted || anyEncrypted, passwordProvided,
                            volumes.PrimaryPath, knownRemoteDirs, reporter, problems, ct).ConfigureAwait(false);
                        doneFiles += f;
                        doneBytes += b;
                        skipped += s;
                    }
                }

                var (remF, remB, remS) = await batch.FlushAndCloseAsync(ct).ConfigureAwait(false);
                doneFiles += remF;
                doneBytes += remB;
                skipped += remS;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await batch.AbortAsync().ConfigureAwait(false);
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, anyEncrypted, passwordProvided);
            }
            catch (OperationCanceledException)
            {
                await batch.AbortAsync().ConfigureAwait(false);
                throw;
            }

            reporter.Complete();
            return new FileJobResult(doneFiles, doneBytes, skipped, problems);
        }
    }
}
