using System.Buffers;
using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Giải nén kho lưu trữ trực tiếp sang PS5 qua luồng tải lên của <see cref="ConsoleFiles"/> (PUT / PUT_BATCH), không tạo bản giải nén trên máy tính.
/// </summary>
public static partial class ArchiveUnpacker
{
    private const long SmallFileThreshold = 1024 * 1024; // < 1 MiB: gom vào PUT_BATCH
    private const int MaxBatchFiles = 256;
    private const long MaxBatchBytes = 16 * 1024 * 1024;
    private const int LargeHoldBackBytes = 64 * 1024;
    private const int UnknownSizeRamLimit = 4 * 1024 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Đọc từng mục từ kho lưu trữ và đẩy thẳng lên <paramref name="toFolder"/> trên PS5.
    /// Kiểm tra an toàn đường dẫn, bỏ qua liên kết và tệp rác, kiểm tra kích thước đúng với tiêu đề, không để lại tệp dở khi lỗi hoặc huỷ.
    /// </summary>
    public static async Task<FileJobResult> UnpackToConsoleAsync(
        ConsoleFiles files,
        string archivePath,
        string toFolder,
        ConflictChoice onConflict,
        ArchiveUnpackOptions? options = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ct.ThrowIfCancellationRequested();

        options ??= new ArchiveUnpackOptions();
        var destRoot = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        var volumes = ArchiveInspector.ResolveVolumes(archivePath);
        if (volumes.Format == ArchiveFormat.Unknown)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", Path.GetFileName(archivePath)));
        }

        if (volumes.MissingParts.Count > 0)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.MissingPart", string.Join(", ", volumes.MissingParts)));
        }

        await files.CreateFolderAsync(destRoot, ct).ConfigureAwait(false);

        if (ArchiveInspector.IsSingleFileCompressedFormat(volumes.Format))
        {
            return await UnpackSingleCompressedAsync(files, volumes, destRoot, onConflict, progress, ct).ConfigureAwait(false);
        }

        if (ArchiveInspector.IsCompressedTarFormat(volumes.Format))
        {
            return await UnpackCompressedTarAsync(files, volumes, destRoot, onConflict, options, progress, ct).ConfigureAwait(false);
        }

        return await UnpackContainerArchiveAsync(files, volumes, destRoot, onConflict, options, progress, ct).ConfigureAwait(false);
    }

    // ── Tệp nén đơn (.gz, .xz, .bz2, .zst) ──────────────────────────────────

    private static async Task<FileJobResult> UnpackSingleCompressedAsync(
        ConsoleFiles files,
        ArchiveVolumeSet volumes,
        string destRoot,
        ConflictChoice onConflict,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        var rawInner = ArchiveInspector.StripSingleCompressionExtension(volumes.PrimaryPath);
        var innerName = ArchiveInspector.SanitizeEntryPath(rawInner) ?? throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", rawInner));
        var remotePath = ConsoleFilesProtocol.CombineRemote(destRoot, innerName);
        var mtime = UnixSeconds(new FileInfo(volumes.PrimaryPath).LastWriteTimeUtc);
        var reporter = new FileProgressReporter(FileJobKind.Unpack, progress, startScanning: true);
        var problems = new List<BackupProblem>();

        // 1. Thử đọc vào bộ đệm nếu tệp nhỏ <= 4 MiB; nếu lớn hơn thì đếm nhanh tổng byte để PUT biết kích thước chính xác (không ghi ra đĩa).
        byte[]? buffered = null;
        long exactSize = 0;

        try
        {
            var (decoded, baseStream) = ArchiveInspector.OpenSingleCompressedStream(volumes);
            await using (baseStream.ConfigureAwait(false))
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

                    if (volumes.Format == ArchiveFormat.GZip)
                    {
                        await ArchiveInspector.CheckGzipSizeAsync(baseStream, exactSize, innerName, ct).ConfigureAwait(false);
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
            var (decoded, baseStream) = ArchiveInspector.OpenSingleCompressedStream(volumes);
            await using (baseStream.ConfigureAwait(false))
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

    // ── Kho TAR nén (.tar.gz, .tar.xz, .tar.bz2, .tar.zst) ──────────────────

    private static async Task<FileJobResult> UnpackCompressedTarAsync(
        ConsoleFiles files,
        ArchiveVolumeSet volumes,
        string destRoot,
        ConflictChoice onConflict,
        ArchiveUnpackOptions options,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        var reporter = new FileProgressReporter(FileJobKind.Unpack, progress, startScanning: true);
        var summary = ArchiveInspector.Inspect(volumes.PrimaryPath, options.Password, options.FallbackEncoding, ct);
        var (effectiveRoot, stripPrefix) = await ResolveTargetLayoutAsync(files, destRoot, volumes.PrimaryPath, summary.SingleTopFolder, options, ct).ConfigureAwait(false);

        reporter.SetScanning(false, summary.EntryCount ?? 0, summary.UnpackedSize ?? 0, force: true);

        var problems = new List<BackupProblem>();
        var knownRemoteDirs = new HashSet<string>(StringComparer.Ordinal) { effectiveRoot };
        long doneFiles = 0, doneBytes = 0, skipped = 0;

        var opts = ArchiveInspector.CreateReaderOptions(options.Password, options.FallbackEncoding, leaveStreamOpen: false);
        await using (var batch = new StreamingBatchSender(files, effectiveRoot, onConflict, reporter, problems))
        {
            try
            {
                var (reader, baseStream) = ArchiveInspector.OpenCompressedTarReader(volumes, opts);
                using (baseStream)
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

    // ── Kho có mục lục (.zip, .7z, .rar, .tar) ──────────────────────────────

    private static async Task<FileJobResult> UnpackContainerArchiveAsync(
        ConsoleFiles files,
        ArchiveVolumeSet volumes,
        string destRoot,
        ConflictChoice onConflict,
        ArchiveUnpackOptions options,
        IProgress<FileJobProgress>? progress,
        CancellationToken ct)
    {
        var reporter = new FileProgressReporter(FileJobKind.Unpack, progress, startScanning: true);
        var passwordProvided = !string.IsNullOrEmpty(options.Password);

        IArchive archive;
        Stream? ownedStream;
        try
        {
            (archive, ownedStream) = ArchiveInspector.OpenContainerArchive(volumes, options.Password, options.FallbackEncoding);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided);
        }

        using (ownedStream)
        using (archive)
        {
            List<IArchiveEntry> entries;
            try
            {
                if (!archive.IsComplete)
                {
                    throw new ArchiveCorruptException(Loc.F("Archive.Error.Truncated", Path.GetFileName(volumes.PrimaryPath)));
                }

                entries = archive.Entries.ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided);
            }

            // 1. Quét trước toàn bộ danh sách mục: kiểm tra bảo mật đường dẫn, phát hiện mật khẩu, tính tổng dung lượng & thư mục gốc duy nhất.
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

                // Kiểm tra an toàn trước khi ghi bất kỳ byte nào lên PS5.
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
            var (effectiveRoot, stripPrefix) = await ResolveTargetLayoutAsync(files, destRoot, volumes.PrimaryPath, singleTop, options, ct).ConfigureAwait(false);
            reporter.SetScanning(false, totalFiles, totalBytes, force: true);

            var problems = new List<BackupProblem>();
            var knownRemoteDirs = new HashSet<string>(StringComparer.Ordinal) { effectiveRoot };
            long doneFiles = 0, doneBytes = 0, skipped = 0;

            await using var batch = new StreamingBatchSender(files, effectiveRoot, onConflict, reporter, problems);
            try
            {
                if (archive.IsSolid)
                {
                    // Kho đặc (solid 7z / solid RAR) phải giải nén tuần tự bằng ExtractAllEntries().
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

    private static async Task<(long Files, long Bytes, long Skipped)> ProcessOneEntryAsync(
        ConsoleFiles files,
        StreamingBatchSender batch,
        IEntry entry,
        Func<Stream> openStream,
        string effectiveRoot,
        string? stripPrefix,
        ConflictChoice onConflict,
        bool isEncrypted,
        bool passwordProvided,
        string archivePath,
        HashSet<string> knownRemoteDirs,
        FileProgressReporter reporter,
        List<BackupProblem> problems,
        CancellationToken ct)
    {
        if (ArchiveInspector.IsLinkEntry(entry))
        {
            return (0, 0, 1);
        }

        var rel = ArchiveInspector.SanitizeEntryPath(entry.Key ?? string.Empty);
        if (rel is null)
        {
            return (0, 0, 0);
        }

        rel = ApplyStripPrefix(rel, stripPrefix);
        if (string.IsNullOrEmpty(rel))
        {
            return (0, 0, 0);
        }

        if (entry.IsDirectory)
        {
            await batch.AddDirectoryAsync(rel, ExtractUnixMode(entry, isDir: true), ct).ConfigureAwait(false);
            return (0, 0, 0);
        }

        var size = entry.Size;
        if (size < 0)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.Corrupt", rel));
        }

        var mtime = UnixSeconds(entry.LastModifiedTime?.ToUniversalTime() ?? DateTime.UtcNow);
        var mode = ExtractUnixMode(entry, isDir: false);

        Stream entryStream;
        try
        {
            entryStream = openStream();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ArchiveInspector.TranslateArchiveException(ex, archivePath, isEncrypted, passwordProvided);
        }

        await using (entryStream.ConfigureAwait(false))
        {
            if (size < SmallFileThreshold)
            {
                await StreamSmallEntryToBatchAsync(batch, entryStream, rel, (int)size, mtime, mode, isEncrypted, passwordProvided, archivePath, ct).ConfigureAwait(false);
                return (0, 0, 0); // cộng khi batch hoàn tất
            }

            var (bf, bb, bs) = await batch.FlushAndCloseAsync(ct).ConfigureAwait(false);
            var remotePath = ConsoleFilesProtocol.CombineRemote(effectiveRoot, rel);
            await EnsureRemoteParentAsync(files, remotePath, knownRemoteDirs, ct).ConfigureAwait(false);
            var (lf, lb, ls) = await UploadLargeEntryStreamAsync(
                files, entryStream, remotePath, rel, size, mtime, mode, onConflict,
                isEncrypted, passwordProvided, archivePath,
                reporter, problems, ct).ConfigureAwait(false);
            return (bf + lf, bb + lb, bs + ls);
        }
    }

    // ── Bố cục thư mục đích (không tạo lồng hai lần thư mục gốc duy nhất) ───

    private static async Task<(string EffectiveRoot, string? StripPrefix)> ResolveTargetLayoutAsync(
        ConsoleFiles files,
        string destRoot,
        string primaryArchivePath,
        string? singleTopFolder,
        ArchiveUnpackOptions options,
        CancellationToken ct)
    {
        var destLeaf = destRoot == "/" ? string.Empty : destRoot[(destRoot.LastIndexOf('/') + 1)..];

        if (singleTopFolder is not null)
        {
            if (options.DeduplicateTopFolder && destLeaf.Equals(singleTopFolder, StringComparison.OrdinalIgnoreCase))
            {
                return (destRoot, singleTopFolder + "/");
            }

            return (destRoot, null);
        }

        if (options.WrapLooseFiles)
        {
            var stem = GameFolderName.Safe(ArchiveInspector.StripArchiveExtension(primaryArchivePath));
            if (string.IsNullOrEmpty(stem))
            {
                stem = "archive";
            }

            if (options.DeduplicateTopFolder && destLeaf.Equals(stem, StringComparison.OrdinalIgnoreCase))
            {
                return (destRoot, null);
            }

            var sub = ConsoleFilesProtocol.CombineRemote(destRoot, stem);
            await files.CreateFolderAsync(sub, ct).ConfigureAwait(false);
            return (sub, null);
        }

        return (destRoot, null);
    }

    private static string ApplyStripPrefix(string rel, string? stripPrefix)
    {
        if (stripPrefix is null)
        {
            return rel;
        }

        if (rel.StartsWith(stripPrefix, StringComparison.Ordinal))
        {
            return rel[stripPrefix.Length..];
        }

        if (rel.Equals(stripPrefix.TrimEnd('/'), StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return rel;
    }

    // ── Đọc & kiểm tra chính xác kích thước tệp nhỏ (< 1 MiB) cho PUT_BATCH ──

    private static async Task StreamSmallEntryToBatchAsync(
        StreamingBatchSender batch,
        Stream entryStream,
        string rel,
        int expectedSize,
        long mtime,
        string mode,
        bool isEncrypted,
        bool passwordProvided,
        string archivePath,
        CancellationToken ct)
    {
        var buf = expectedSize > 0 ? ArrayPool<byte>.Shared.Rent(expectedSize) : [];
        try
        {
            var totalRead = 0;
            try
            {
                while (totalRead < expectedSize)
                {
                    var n = await entryStream.ReadAsync(buf.AsMemory(totalRead, expectedSize - totalRead), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (isEncrypted)
                        {
                            throw new ArchivePasswordException(Loc.T(passwordProvided ? "Archive.Error.PasswordWrong" : "Archive.Error.PasswordRequired"), passwordProvided);
                        }

                        throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", rel, expectedSize, totalRead));
                    }

                    totalRead += n;
                }

                // Kiểm tra không dư byte vượt quá kích thước công bố, đồng thời kích hoạt kiểm tra CRC ở cuối luồng giải nén.
                var extra = new byte[1];
                var overflow = await entryStream.ReadAsync(extra.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (overflow > 0)
                {
                    throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", rel, expectedSize, expectedSize + overflow));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ArchiveInspector.TranslateArchiveException(ex, archivePath, isEncrypted, passwordProvided);
            }

            await batch.AddFileAsync(rel, buf.AsMemory(0, expectedSize), mtime, mode, ct).ConfigureAwait(false);
        }
        finally
        {
            if (buf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    // ── Truyền thẳng luồng tệp lớn (>= 1 MiB) qua PUT, giữ lại khúc cuối tới khi xác nhận đủ kích thước + CRC ──

    private static async Task<(long Files, long Bytes, long Skipped)> UploadLargeEntryStreamAsync(
        ConsoleFiles files,
        Stream entryStream,
        string remotePath,
        string displayRel,
        long expectedSize,
        long mtime,
        string mode,
        ConflictChoice onConflict,
        bool isEncrypted,
        bool passwordProvided,
        string archivePath,
        FileProgressReporter reporter,
        List<BackupProblem> problems,
        CancellationToken ct)
    {
        var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(files.Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
        var sentPartToServer = false;
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                var req = string.Join('\t', new[]
                {
                    "PUT", remotePath,
                    expectedSize.ToString(CultureInfo.InvariantCulture),
                    mtime.ToString(CultureInfo.InvariantCulture),
                    mode,
                    ConsoleFilesProtocol.ConflictWire(onConflict),
                }.Select(HelperReply.Encode)) + "\n";

                await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 8192);
                var line1 = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                var (tag1, f1) = ConsoleFilesProtocol.ParseSingleLine(line1);
                if (tag1 == "ERR")
                {
                    var errCode = f1.GetValueOrDefault("error", "io");
                    long? missing = f1.TryGetValue("missing", out var ms) && long.TryParse(ms, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mv) ? mv : null;
                    if (errCode == "no_space")
                    {
                        throw ConsoleFilesProtocol.ToUserException(errCode, f1.GetValueOrDefault("detail", string.Empty), missing);
                    }

                    problems.Add(new BackupProblem(displayRel, ConsoleFilesProtocol.LocalizeError(errCode, f1.GetValueOrDefault("detail", string.Empty), missing)));
                    return (0, 0, 0);
                }

                if (tag1 != "OK")
                {
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                }

                if (f1.GetValueOrDefault("skipped") == "1")
                {
                    return (0, 0, 1);
                }

                sentPartToServer = true;
                if (!long.TryParse(f1.GetValueOrDefault("offset"), CultureInfo.InvariantCulture, out var offset) || offset < 0 || offset > expectedSize)
                {
                    throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                }
                var buffer = ArrayPool<byte>.Shared.Rent(ConsoleFilesProtocol.StreamChunkBytes);
                var holdBuf = ArrayPool<byte>.Shared.Rent(LargeHoldBackBytes);
                var holdLen = 0;

                try
                {
                    // Nếu nối lại từ phần dở, bỏ qua đúng offset byte đầu của luồng giải nén.
                    long skippedInStream = 0;
                    while (skippedInStream < offset)
                    {
                        var want = (int)Math.Min(buffer.Length, offset - skippedInStream);
                        var n = await ReadArchiveChunkAsync(entryStream, buffer.AsMemory(0, want), archivePath, isEncrypted, passwordProvided, ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", displayRel, expectedSize, skippedInStream));
                        }

                        skippedInStream += n;
                    }

                    if (offset > 0)
                    {
                        reporter.AddDelta(displayRel, offset);
                    }

                    // Giữ lại tối đa 64 KiB cuối cùng cho tới khi xác nhận luồng giải nén kết thúc đúng kích thước & CRC hợp lệ,
                    // đảm bảo helper KHÔNG BAO GIỜ đổi tên tệp .part thành tệp thật khi kho bị cụt hoặc lệch kích thước.
                    var holdThreshold = Math.Min(LargeHoldBackBytes, expectedSize - offset);
                    var streamLimitBeforeHold = expectedSize - holdThreshold;
                    var totalRead = offset;

                    while (totalRead < streamLimitBeforeHold)
                    {
                        var want = (int)Math.Min(buffer.Length, streamLimitBeforeHold - totalRead);
                        var n = await ReadArchiveChunkAsync(entryStream, buffer.AsMemory(0, want), archivePath, isEncrypted, passwordProvided, ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", displayRel, expectedSize, totalRead));
                        }

                        await stream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        totalRead += n;
                        reporter.AddDelta(displayRel, n);
                    }

                    while (totalRead < expectedSize)
                    {
                        var want = (int)(expectedSize - totalRead);
                        var n = await ReadArchiveChunkAsync(entryStream, holdBuf.AsMemory(holdLen, want), archivePath, isEncrypted, passwordProvided, ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", displayRel, expectedSize, totalRead));
                        }

                        holdLen += n;
                        totalRead += n;
                    }

                    // Kiểm tra không dư byte và hoàn tất kiểm tra CRC ở EOF trước khi đẩy khúc cuối.
                    var extra = await ReadArchiveChunkAsync(entryStream, buffer.AsMemory(0, 1), archivePath, isEncrypted, passwordProvided, ct).ConfigureAwait(false);
                    if (extra > 0)
                    {
                        throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", displayRel, expectedSize, expectedSize + extra));
                    }

                    if (holdLen > 0)
                    {
                        await stream.WriteAsync(holdBuf.AsMemory(0, holdLen), ct).ConfigureAwait(false);
                        reporter.AddDelta(displayRel, holdLen);
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    ArrayPool<byte>.Shared.Return(holdBuf);
                }

                var line2 = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                var (tag2, f2) = ConsoleFilesProtocol.ParseSingleLine(line2);
                if (tag2 == "ERR")
                {
                    var errCode = f2.GetValueOrDefault("error", "io");
                    if (errCode == "no_space")
                    {
                        throw ConsoleFilesProtocol.ToUserException(errCode, f2.GetValueOrDefault("detail", string.Empty));
                    }

                    problems.Add(new BackupProblem(displayRel, ConsoleFilesProtocol.LocalizeError(errCode, f2.GetValueOrDefault("detail", string.Empty))));
                    return (0, 0, 0);
                }

                if (tag2 != "OK" || !long.TryParse(f2.GetValueOrDefault("bytes"), CultureInfo.InvariantCulture, out var received) || received != expectedSize)
                {
                    throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                }

                sentPartToServer = false;
                reporter.AddDelta(displayRel, 0, deltaFiles: 1);
                return (1, expectedSize, 0);
            }
        }
        catch
        {
            if (sentPartToServer)
            {
                await CleanPartialBestEffortAsync(files, remotePath, expectedSize, mtime).ConfigureAwait(false);
            }

            throw;
        }
    }

    private static async ValueTask<int> ReadArchiveChunkAsync(
        Stream entryStream,
        Memory<byte> target,
        string archivePath,
        bool isEncrypted,
        bool passwordProvided,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var n = await entryStream.ReadAsync(target, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return n;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ArchiveInspector.TranslateArchiveException(ex, archivePath, isEncrypted, passwordProvided);
        }
    }

    private static async Task EnsureRemoteParentAsync(ConsoleFiles files, string remotePath, HashSet<string> knownRemoteDirs, CancellationToken ct)
    {
        var parent = ConsoleFilesProtocol.RemoteParent(remotePath);
        if (knownRemoteDirs.Add(parent))
        {
            await files.Link.Client.SendAsync(CommandTimeout, ct, "MKDIR", parent, "parents").ConfigureAwait(false);
        }
    }

    private static async Task CleanPartialBestEffortAsync(ConsoleFiles files, string remotePath, long size, long mtime)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await files.Link.Client.SendAsync(
                TimeSpan.FromSeconds(2),
                cts.Token,
                "PUT_CLEAN",
                remotePath,
                size.ToString(CultureInfo.InvariantCulture),
                mtime.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static long UnixSeconds(DateTime utc) =>
        Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds());

    private static string ExtractUnixMode(IEntry entry, bool isDir)
    {
        if (ArchiveInspector.TryGetAttrib(entry) is { } attr)
        {
            // ZIP / 7z / RAR lưu st_mode kiểu Unix ở 16 bit cao (kèm bit loại tệp 0xF000); 16 bit thấp là cờ DOS (0x10, 0x20…) không phải quyền Unix.
            var highWord = (attr >> 16) & 0xFFFF;
            if ((highWord & 0xF000) != 0)
            {
                var mode = highWord & 0xFFF;
                if (mode != 0)
                {
                    // Luôn giữ quyền rwx cho chủ sở hữu với thư mục (tránh thư mục chỉ đọc chặn ghi tệp con bên trong) và rw với tệp.
                    mode |= isDir ? 0x1C0 : 0x180; // 0700 / 0600
                    return Convert.ToString(mode, 8).PadLeft(3, '0');
                }
            }
        }

        return isDir ? "777" : "644";
    }

    // ── Nội bộ: phiên PUT_BATCH giữ kết nối mở để đẩy liên tiếp các tệp nhỏ ──

    private sealed class StreamingBatchSender(
        ConsoleFiles files,
        string destRoot,
        ConflictChoice onConflict,
        FileProgressReporter reporter,
        List<BackupProblem> problems) : IAsyncDisposable
    {
        private Stream? _stream;
        private ConsoleFilesProtocol.BufferedStreamReader? _reader;
        private int _filesInBatch;
        private long _bytesInBatch;
        private bool _hasContent;
        private long _accumFiles;
        private long _accumBytes;
        private long _accumSkipped;

        public async Task AddDirectoryAsync(string relPath, string modeOctal, CancellationToken ct)
        {
            await EnsureOpenAsync(ct).ConfigureAwait(false);
            var line = $"D\t{HelperReply.Encode(relPath)}\t{modeOctal}\n";
            await _stream!.WriteAsync(Encoding.UTF8.GetBytes(line), ct).ConfigureAwait(false);
            _hasContent = true;
        }

        public async Task AddFileAsync(string relPath, ReadOnlyMemory<byte> data, long mtimeUnix, string modeOctal, CancellationToken ct)
        {
            if (_hasContent && (_filesInBatch >= MaxBatchFiles || (_filesInBatch > 0 && _bytesInBatch + data.Length > MaxBatchBytes)))
            {
                await FlushBatchInternalAsync(ct).ConfigureAwait(false);
            }

            await EnsureOpenAsync(ct).ConfigureAwait(false);
            var header = $"F\t{HelperReply.Encode(relPath)}\t{data.Length.ToString(CultureInfo.InvariantCulture)}\t{mtimeUnix.ToString(CultureInfo.InvariantCulture)}\t{modeOctal}\n";
            await _stream!.WriteAsync(Encoding.UTF8.GetBytes(header), ct).ConfigureAwait(false);
            if (data.Length > 0)
            {
                await _stream.WriteAsync(data, ct).ConfigureAwait(false);
            }

            _filesInBatch++;
            _bytesInBatch += data.Length;
            _hasContent = true;
            reporter.AddDelta(relPath, data.Length, deltaFiles: 1);
        }

        public async Task<(long Files, long Bytes, long Skipped)> FlushAndCloseAsync(CancellationToken ct)
        {
            if (_stream is not null)
            {
                await FlushBatchInternalAsync(ct).ConfigureAwait(false);
            }

            var result = (_accumFiles, _accumBytes, _accumSkipped);
            _accumFiles = 0;
            _accumBytes = 0;
            _accumSkipped = 0;
            return result;
        }

        private async Task FlushBatchInternalAsync(CancellationToken ct)
        {
            if (_stream is null)
            {
                return;
            }

            var stream = _stream;
            var reader = _reader!;
            _stream = null;
            _reader = null;
            _filesInBatch = 0;
            _bytesInBatch = 0;
            _hasContent = false;

            try
            {
                await stream.WriteAsync("END\n"u8.ToArray(), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                var reply = await reader.ReadUploadSummaryAsync(ct).ConfigureAwait(false);
                foreach (var row in reply.Rows)
                {
                    problems.Add(new BackupProblem(row.Text("path"), ConsoleFilesProtocol.LocalizeError(row.Text("error"), row.Text("detail"))));
                }

                _accumFiles += reply.Number("files");
                _accumBytes += reply.Number("bytes");
                _accumSkipped += reply.Number("skipped");
            }
            finally
            {
                reader.Dispose();
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async Task AbortAsync()
        {
            var stream = _stream;
            var reader = _reader;
            _stream = null;
            _reader = null;
            _filesInBatch = 0;
            _bytesInBatch = 0;
            _hasContent = false;

            reader?.Dispose();
            if (stream is not null)
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async Task EnsureOpenAsync(CancellationToken ct)
        {
            if (_stream is not null)
            {
                return;
            }

            var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(files.Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
            try
            {
                var req = string.Join('\t', new[] { "PUT_BATCH", destRoot, ConsoleFilesProtocol.ConflictWire(onConflict) }.Select(HelperReply.Encode)) + "\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 16 * 1024);
                var ackLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                var (ackTag, ackFields) = ConsoleFilesProtocol.ParseSingleLine(ackLine);
                if (ackTag == "ERR")
                {
                    reader.Dispose();
                    throw ConsoleFilesProtocol.ToUserException(ackFields.GetValueOrDefault("error", "io"), ackFields.GetValueOrDefault("detail", string.Empty));
                }

                if (ackTag != "OK")
                {
                    reader.Dispose();
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                }

                _stream = stream;
                _reader = reader;
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask DisposeAsync() => new(AbortAsync());
    }
}
