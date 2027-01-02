using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public enum EntryKind
{
    Folder,
    File,

    /// <summary>Liên kết tượng trưng. Xoá một liên kết chỉ xoá chính nó, không bao giờ xoá thứ nó trỏ tới.</summary>
    Link,

    Other,
}

/// <summary>Một mục trong thư mục của PS5.</summary>
/// <param name="Path">Đường dẫn đầy đủ trên PS5.</param>
/// <param name="Mode">Quyền kiểu Unix, 12 bit thấp (ví dụ 0o755 = 493).</param>
/// <param name="LinkTarget">Nơi liên kết trỏ tới; null khi không phải liên kết.</param>
/// <param name="LinksToFolder">Liên kết trỏ tới một thư mục (mở được như thư mục).</param>
public sealed record ConsoleEntry(string Name, string Path, EntryKind Kind, long Size, DateTime? ModifiedUtc, int Mode, string? LinkTarget, bool LinksToFolder)
{
    public bool IsFolder => Kind == EntryKind.Folder || LinksToFolder;
}

/// <summary>Làm gì khi nơi đến đã có mục cùng tên.</summary>
public enum ConflictChoice
{
    /// <summary>Giữ mục đang có, bỏ qua mục mới. Thư mục trùng tên thì trộn, chỉ bỏ qua từng tệp trùng.</summary>
    Skip,

    /// <summary>Thay tệp trùng tên; thư mục trùng tên thì trộn. Tệp cũ còn nguyên tới khi tệp mới chép xong.</summary>
    Replace,

    /// <summary>Giữ cả hai: mục mới mang tên "tên (2)".</summary>
    KeepBoth,
}

public enum FileJobKind
{
    Copy,
    Move,
    Delete,
    Permissions,
    Upload,
    Download,
    Unpack,
}

/// <param name="Current">Tệp đang làm, để hiện cho người dùng.</param>
/// <param name="Scanning">Đang đếm xem có bao nhiêu thứ phải làm; Total còn tăng.</param>
/// <param name="BytesPerSecond">Đã làm mượt; 0 khi chưa biết.</param>
public sealed record FileJobProgress(FileJobKind Kind, string Current, long Bytes, long TotalBytes, long Files, long TotalFiles, double BytesPerSecond, TimeSpan? Remaining, bool Scanning);

/// <summary>Kết quả một việc. Mục nào hỏng thì nằm trong <see cref="Failed"/>, các mục khác vẫn được làm.</summary>
public sealed record FileJobResult(long Files, long Bytes, long Skipped, IReadOnlyList<BackupProblem> Failed);

public sealed record FileHashes(string Crc32, string Sha256);

/// <summary>
/// Quản lý tệp trên PS5. Sao chép, di chuyển, xoá, tìm và đo chạy ngay trên máy (helper), không kéo dữ liệu về máy tính; tải lên / tải xuống đi qua luồng
/// tốc độ cao trên cổng điều khiển của helper bằng nhiều kết nối song song, chạy tiếp được từ chỗ dừng. Huỷ bằng CancellationToken: việc trên máy cũng dừng
/// và tệp dở bị dọn. Đường dẫn gốc của ổ và thư mục hệ thống không bao giờ bị xoá, di chuyển hay ghi đè, kể cả khi được yêu cầu.
/// </summary>
public sealed partial class ConsoleFiles(ConsoleLink link)
{
    /// <summary>Số kết nối song song khi tải lên. Đo trên PS5 thật: 1 kết nối 61 MB/s, 3–4 kết nối 89 MB/s, nhiều hơn không nhanh thêm.</summary>
    public const int ParallelConnections = 4;

    private const long SmallFileThreshold = 1024 * 1024; // < 1 MiB: gom vào PUT_BATCH / GET_BATCH
    private const int MaxBatchFiles = 256;
    private const long MaxBatchBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan NetworkRetryWindow = TimeSpan.FromSeconds(60);

    public ConsoleLink Link { get; } = link;

    public async Task<IReadOnlyList<ConsoleEntry>> ListAsync(string folder, CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(folder);
        var reply = await Link.Client.SendAsync(ListTimeout, ct, "LIST", norm).ConfigureAwait(false);
        var list = new List<ConsoleEntry>(reply.Rows.Count);
        foreach (var row in reply.Rows)
        {
            list.Add(ConsoleFilesProtocol.ParseEntry(row, norm));
        }

        return list;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^/(data|user|mnt/(usb|ext)\d+)$")]
    private static partial System.Text.RegularExpressions.Regex DriveRoot();

    /// <summary>null khi không có gì ở đường dẫn đó.</summary>
    public async Task<ConsoleEntry?> StatAsync(string path, CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(path);
        try
        {
            var reply = await Link.Client.SendAsync(CommandTimeout, ct, "STAT", norm).ConfigureAwait(false);
            return ConsoleFilesProtocol.ParseEntry(reply, ConsoleFilesProtocol.RemoteParent(norm));
        }
        catch (HelperException ex) when (ex.Code == "missing")
        {
            return null;
        }
    }

    public async Task CreateFolderAsync(string path, CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(path);
        try
        {
            await Link.Client.SendAsync(CommandTimeout, ct, "MKDIR", norm, "parents").ConfigureAwait(false);
        }
        catch (HelperException ex) when (ex.Code == "protected" && DriveRoot().IsMatch(norm))
        {
            // Gốc của một ổ (/data, /mnt/usb0) luôn có sẵn và helper không cho đụng vào chính nó; ghi tệp vào trong thì được.
        }
    }

    /// <summary>Đổi tên trong cùng thư mục. Không bao giờ ghi đè: đã có tên đó thì ném lỗi.</summary>
    public async Task RenameAsync(string path, string newName, CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(path);
        if (string.IsNullOrEmpty(newName) || newName is "." or ".." || newName.Contains('/') || newName.Contains('\0'))
        {
            throw new ArgumentException(Loc.T("Files.Error.InvalidName"), nameof(newName));
        }

        var parent = ConsoleFilesProtocol.RemoteParent(norm);
        var target = ConsoleFilesProtocol.CombineRemote(parent, newName);
        await Link.Client.SendAsync(CommandTimeout, ct, "RENAME", norm, target).ConfigureAwait(false);
    }

    public async Task<FileJobResult> SetPermissionsAsync(IReadOnlyList<string> paths, int mode, bool recursive, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        var normalized = NormalizePathList(paths);
        var octal = Convert.ToString(mode & 0xFFF, 8).PadLeft(3, '0');
        var jobId = await StartMultiPathJobAsync(["JOB_NEW", "chmod", octal, recursive ? "1" : "0"], normalized, ct).ConfigureAwait(false);
        return await PollConsoleJobAsync(jobId, FileJobKind.Permissions, progress, ct).ConfigureAwait(false);
    }

    public async Task<FileJobResult> DeleteAsync(IReadOnlyList<string> paths, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        var normalized = NormalizePathList(paths);
        var jobId = await StartMultiPathJobAsync(["JOB_NEW", "delete"], normalized, ct).ConfigureAwait(false);
        return await PollConsoleJobAsync(jobId, FileJobKind.Delete, progress, ct).ConfigureAwait(false);
    }

    public async Task<FileJobResult> CopyAsync(IReadOnlyList<string> paths, string toFolder, ConflictChoice onConflict, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var dest = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        if (paths.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        var normalized = NormalizePathList(paths);
        var jobId = await StartMultiPathJobAsync(["JOB_NEW", "copy", dest, ConsoleFilesProtocol.ConflictWire(onConflict)], normalized, ct).ConfigureAwait(false);
        return await PollConsoleJobAsync(jobId, FileJobKind.Copy, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Cùng ổ thì đổi tên tức thì, khác ổ thì chép rồi xoá bản cũ của từng tệp đã chép xong.</summary>
    public async Task<FileJobResult> MoveAsync(IReadOnlyList<string> paths, string toFolder, ConflictChoice onConflict, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var dest = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        if (paths.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        var normalized = NormalizePathList(paths);
        var jobId = await StartMultiPathJobAsync(["JOB_NEW", "move", dest, ConsoleFilesProtocol.ConflictWire(onConflict)], normalized, ct).ConfigureAwait(false);
        return await PollConsoleJobAsync(jobId, FileJobKind.Move, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Tìm theo tên ("*.pkg", "hades"), không phân biệt hoa thường. <paramref name="root"/> null = mọi ổ. Kết quả trả về dần.</summary>
    public async IAsyncEnumerable<ConsoleEntry> SearchAsync(string? root, string pattern, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var searchRoot = string.IsNullOrWhiteSpace(root) ? "*" : ConsoleFilesProtocol.NormalizeRemotePath(root);
        var startReply = await Link.Client.SendAsync(CommandTimeout, ct, "JOB_START", "find", searchRoot, pattern ?? string.Empty).ConfigureAwait(false);
        var jobId = startReply.Text("id");

        try
        {
            long offset = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await RetryTransientAsync(
                    token => Link.Client.SendAsync(CommandTimeout, token, "JOB_RESULTS", jobId, offset.ToString(CultureInfo.InvariantCulture), "200"),
                    ct).ConfigureAwait(false);

                foreach (var row in page.Rows)
                {
                    yield return ConsoleFilesProtocol.ParseEntry(row, null);
                }

                offset = page.Number("next");
                var state = page.Text("state");
                var more = page.Number("more") != 0;

                if (!more)
                {
                    if (state == "failed")
                    {
                        var st = await Link.Client.SendAsync(CommandTimeout, ct, "JOB_STATUS", jobId).ConfigureAwait(false);
                        throw ConsoleFilesProtocol.ToUserException(st.Text("error"), st.Text("detail"));
                    }

                    yield break;
                }

                if (page.Rows.Count == 0)
                {
                    await Task.Delay(80, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // Dừng và giải phóng tác vụ tìm kiếm trên PS5 kể cả khi người dùng huỷ hoặc thoát vòng foreach sớm.
            await CancelAndDropJobBestEffortAsync(jobId).ConfigureAwait(false);
        }
    }

    public async Task<FileHashes> HashAsync(string path, IProgress<double>? progress, CancellationToken ct)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(path);
        var startReply = await Link.Client.SendAsync(CommandTimeout, ct, "JOB_START", "hash", norm).ConfigureAwait(false);
        var jobId = startReply.Text("id");
        var lastReportTicks = 0L;
        var minInterval = Stopwatch.Frequency / 10;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var st = await RetryTransientAsync(
                    token => Link.Client.SendAsync(CommandTimeout, token, "JOB_STATUS", jobId),
                    ct).ConfigureAwait(false);

                var state = st.Text("state");
                var bytes = st.Number("bytes");
                var total = st.Number("total_bytes");

                if (progress is not null)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (state == "done" || now - lastReportTicks >= minInterval)
                    {
                        lastReportTicks = now;
                        var ratio = state == "done" ? 1.0 : total > 0 ? Math.Clamp((double)bytes / total, 0.0, 1.0) : 0.0;
                        progress.Report(ratio);
                    }
                }

                if (state == "done")
                {
                    return new FileHashes(st.Text("crc32"), st.Text("sha256"));
                }

                if (state == "cancelled")
                {
                    throw new OperationCanceledException(ct);
                }

                if (state == "failed")
                {
                    throw ConsoleFilesProtocol.ToUserException(st.Text("error"), st.Text("detail"));
                }

                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await CancelAndDropJobBestEffortAsync(jobId).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await DropJobBestEffortAsync(jobId).ConfigureAwait(false);
        }
    }

    /// <summary>Tên các mục trong <paramref name="names"/> đã có ở <paramref name="folder"/>: hỏi trước khi chép để biết có phải hỏi người dùng không.</summary>
    public async Task<IReadOnlyList<string>> ExistingAsync(string folder, IReadOnlyCollection<string> names, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(folder);
        if (names.Count == 0)
        {
            return [];
        }

        var filtered = names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToList();
        if (filtered.Count == 0)
        {
            return [];
        }

        var reply = await ConsoleFilesProtocol.SendMultiLineAsync(
            Link.Client,
            ["EXISTING", norm, filtered.Count.ToString(CultureInfo.InvariantCulture)],
            filtered,
            CommandTimeout,
            ct).ConfigureAwait(false);

        var existing = new List<string>(reply.Rows.Count);
        foreach (var row in reply.Rows)
        {
            existing.Add(row.Text("name"));
        }

        return existing;
    }

    /// <summary>Tệp và thư mục từ máy tính lên PS5. Mỗi tệp chép vào tên tạm rồi mới thay tệp thật.</summary>
    public async Task<FileJobResult> UploadAsync(IReadOnlyList<string> localPaths, string toFolder, ConflictChoice onConflict, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        var destRoot = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        if (localPaths.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        var reporter = new FileProgressReporter(FileJobKind.Upload, progress, startScanning: true);
        var problems = new ConcurrentBag<BackupProblem>();
        var largeFiles = new List<UploadFileItem>();
        var smallFiles = new List<UploadFileItem>();
        var emptyDirs = new List<string>(); // đường dẫn tương đối dưới destRoot

        // 1. Quét toàn bộ tệp và thư mục cục bộ (tuyệt đối không sửa tệp gốc, bỏ qua ._* và .DS_Store của macOS).
        long totalFiles = 0;
        long totalBytes = 0;

        // Nếu KeepBoth cho thư mục ở mức ngoài cùng, hỏi tên trùng trên PS5 trước để đặt "Tên (2)" ngay từ gốc thư mục.
        HashSet<string>? existingTopNames = null;
        if (onConflict == ConflictChoice.KeepBoth)
        {
            var topNames = localPaths
                .Select(p => Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (topNames.Count > 0)
            {
                var found = await ExistingAsync(destRoot, topNames, ct).ConfigureAwait(false);
                existingTopNames = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
            }
        }

        foreach (var rawLocal in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawLocal))
            {
                continue;
            }

            var trimmed = rawLocal.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var leaf = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(leaf) || IsMacOsJunkName(leaf))
            {
                continue;
            }

            if (File.Exists(trimmed))
            {
                try
                {
                    var fi = new FileInfo(trimmed);
                    if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    var item = new UploadFileItem(trimmed, leaf, ConsoleFilesProtocol.CombineRemote(destRoot, leaf), fi.Length, UnixSeconds(fi.LastWriteTimeUtc), ReadLocalUnixMode(trimmed));
                    AddUploadItem(item, smallFiles, largeFiles);
                    totalFiles++;
                    totalBytes += fi.Length;
                    reporter.SetScanning(true, totalFiles, totalBytes, leaf, force: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add(new BackupProblem(trimmed, Loc.F("Files.Error.LocalUnreadable", trimmed, ex.Message)));
                }
            }
            else if (Directory.Exists(trimmed))
            {
                var targetFolderName = leaf;
                if (onConflict == ConflictChoice.KeepBoth && existingTopNames is not null && existingTopNames.Contains(targetFolderName))
                {
                    targetFolderName = await PickUniqueRemoteNameAsync(destRoot, leaf, isDir: true, existingTopNames, ct).ConfigureAwait(false);
                    existingTopNames.Add(targetFolderName);
                }

                var dirQueue = new Queue<(string LocalDir, string RelDir)>();
                dirQueue.Enqueue((trimmed, targetFolderName));
                emptyDirs.Add(targetFolderName);

                while (dirQueue.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var (curLocal, curRel) = dirQueue.Dequeue();

                    IEnumerable<string> entries;
                    try
                    {
                        entries = Directory.EnumerateFileSystemEntries(curLocal);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        problems.Add(new BackupProblem(curLocal, Loc.F("Files.Error.LocalUnreadable", curLocal, ex.Message)));
                        continue;
                    }

                    foreach (var entryPath in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(entryPath);
                        if (string.IsNullOrEmpty(name) || IsMacOsJunkName(name))
                        {
                            continue;
                        }

                        FileAttributes attrs;
                        try
                        {
                            attrs = File.GetAttributes(entryPath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            problems.Add(new BackupProblem(entryPath, Loc.F("Files.Error.LocalUnreadable", entryPath, ex.Message)));
                            continue;
                        }

                        // Không đi theo liên kết tượng trưng cục bộ.
                        if (attrs.HasFlag(FileAttributes.ReparsePoint))
                        {
                            continue;
                        }

                        var childRel = curRel + "/" + name;
                        if (attrs.HasFlag(FileAttributes.Directory))
                        {
                            emptyDirs.Add(childRel);
                            dirQueue.Enqueue((entryPath, childRel));
                        }
                        else
                        {
                            try
                            {
                                var fi = new FileInfo(entryPath);
                                var item = new UploadFileItem(entryPath, childRel, ConsoleFilesProtocol.CombineRemote(destRoot, childRel), fi.Length, UnixSeconds(fi.LastWriteTimeUtc), ReadLocalUnixMode(entryPath));
                                AddUploadItem(item, smallFiles, largeFiles);
                                totalFiles++;
                                totalBytes += fi.Length;
                                reporter.SetScanning(true, totalFiles, totalBytes, childRel, force: false);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                problems.Add(new BackupProblem(entryPath, Loc.F("Files.Error.LocalUnreadable", entryPath, ex.Message)));
                            }
                        }
                    }
                }
            }
            else
            {
                problems.Add(new BackupProblem(rawLocal, Loc.F("Files.Error.LocalMissing", rawLocal)));
            }
        }

        reporter.SetScanning(false, totalFiles, totalBytes, force: true);

        long doneFiles = 0;
        long doneBytes = 0;
        long skipped = 0;

        // 2. Gom các thư mục trống và tệp nhỏ (< 1 MiB) thành lô PUT_BATCH (không mất vòng lặp RTT cho từng tệp).
        var batches = BuildUploadBatches(emptyDirs, smallFiles);
        var activePartials = new ConcurrentDictionary<string, UploadFileItem>(StringComparer.Ordinal);
        var knownRemoteDirs = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        knownRemoteDirs[destRoot] = 0;

        // Tạo hàng đợi chung gồm các lô tệp nhỏ và từng tệp lớn để tối đa ParallelConnections kết nối chạy song song.
        var workQueue = new ConcurrentQueue<object>();
        foreach (var b in batches)
        {
            workQueue.Enqueue(b);
        }

        foreach (var lf in largeFiles)
        {
            workQueue.Enqueue(lf);
        }

        var workerCount = Math.Clamp(workQueue.Count, 1, ParallelConnections);
        try
        {
            if (!workQueue.IsEmpty)
            {
                var workers = new Task[workerCount];
                for (var w = 0; w < workerCount; w++)
                {
                    workers[w] = Task.Run(async () =>
                    {
                        while (workQueue.TryDequeue(out var work))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (work is UploadBatch batch)
                            {
                                var (bf, bb, bs) = await ExecuteUploadBatchWithRetryAsync(destRoot, batch, onConflict, reporter, problems, ct).ConfigureAwait(false);
                                Interlocked.Add(ref doneFiles, bf);
                                Interlocked.Add(ref doneBytes, bb);
                                Interlocked.Add(ref skipped, bs);
                            }
                            else if (work is UploadFileItem large)
                            {
                                var parentDir = ConsoleFilesProtocol.RemoteParent(large.RemotePath);
                                if (knownRemoteDirs.TryAdd(parentDir, 0))
                                {
                                    await RetryTransientAsync(
                                        token => Link.Client.SendAsync(CommandTimeout, token, "MKDIR", parentDir, "parents"),
                                        ct).ConfigureAwait(false);
                                }

                                activePartials[large.RemotePath] = large;
                                var (lfFiles, lfBytes, lfSkip) = await ExecuteUploadLargeFileWithRetryAsync(large, onConflict, reporter, problems, ct).ConfigureAwait(false);
                                activePartials.TryRemove(large.RemotePath, out _);
                                Interlocked.Add(ref doneFiles, lfFiles);
                                Interlocked.Add(ref doneBytes, lfBytes);
                                Interlocked.Add(ref skipped, lfSkip);
                            }
                        }
                    }, ct);
                }

                await Task.WhenAll(workers).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Người dùng huỷ: dọn các tệp dở trên PS5 để không để rác lại.
            foreach (var pair in activePartials)
            {
                await CleanPartialBestEffortAsync(pair.Value).ConfigureAwait(false);
            }

            throw;
        }

        reporter.Complete();
        return new FileJobResult(doneFiles, doneBytes, skipped, problems.OrderBy(p => p.Item, StringComparer.Ordinal).ToList());
    }

    public async Task<FileJobResult> DownloadAsync(IReadOnlyList<ConsoleEntry> items, string toLocalFolder, ConflictChoice onConflict, IProgress<FileJobProgress>? progress, CancellationToken ct, Func<string, bool>? skip = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrWhiteSpace(toLocalFolder))
        {
            throw new ArgumentException(Loc.T("Files.Error.InvalidName"), nameof(toLocalFolder));
        }

        if (items.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        Directory.CreateDirectory(toLocalFolder);
        var reporter = new FileProgressReporter(FileJobKind.Download, progress, startScanning: true);
        var problems = new ConcurrentBag<BackupProblem>();
        var smallDownloads = new List<DownloadFileItem>();
        var largeDownloads = new List<DownloadFileItem>();
        var localDirsToCreate = new List<string>();

        long totalFiles = 0;
        long totalBytes = 0;
        long skipped = 0;

        // 1. Quét danh sách tệp cần tải từ PS5, đổi tên an toàn cho Windows, không đi theo liên kết tượng trưng.
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (skip is not null && skip(item.Path))
            {
                skipped++;
                continue;
            }

            if (item.Kind is EntryKind.Link or EntryKind.Other)
            {
                skipped++;
                continue;
            }

            var safeLeaf = SanitizeLocalName(item.Name);
            if (item.Kind == EntryKind.File)
            {
                var localTarget = Path.Combine(toLocalFolder, safeLeaf);
                var dl = new DownloadFileItem(item.Path, localTarget, Math.Max(0, item.Size), item.ModifiedUtc);
                AddDownloadItem(dl, smallDownloads, largeDownloads);
                totalFiles++;
                totalBytes += dl.Size;
                reporter.SetScanning(true, totalFiles, totalBytes, item.Name, force: false);
            }
            else if (item.Kind == EntryKind.Folder)
            {
                var localFolder = onConflict == ConflictChoice.KeepBoth
                    ? HelperFtp.UniqueDirectoryPath(toLocalFolder, safeLeaf)
                    : Path.Combine(toLocalFolder, safeLeaf);
                localDirsToCreate.Add(localFolder);

                var dirQueue = new Queue<(string RemoteDir, string LocalDir, int Depth)>();
                dirQueue.Enqueue((ConsoleFilesProtocol.NormalizeRemotePath(item.Path), localFolder, 0));

                while (dirQueue.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var (remoteDir, curLocalDir, depth) = dirQueue.Dequeue();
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

                    foreach (var child in children)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (skip is not null && skip(child.Path))
                        {
                            skipped++;
                            continue;
                        }

                        if (child.Kind is EntryKind.Link or EntryKind.Other)
                        {
                            skipped++;
                            continue;
                        }

                        var childSafe = SanitizeLocalName(child.Name);
                        var childLocal = Path.Combine(curLocalDir, childSafe);
                        if (child.Kind == EntryKind.Folder)
                        {
                            localDirsToCreate.Add(childLocal);
                            dirQueue.Enqueue((child.Path, childLocal, depth + 1));
                        }
                        else if (child.Kind == EntryKind.File)
                        {
                            var dl = new DownloadFileItem(child.Path, childLocal, Math.Max(0, child.Size), child.ModifiedUtc);
                            AddDownloadItem(dl, smallDownloads, largeDownloads);
                            totalFiles++;
                            totalBytes += dl.Size;
                            reporter.SetScanning(true, totalFiles, totalBytes, child.Path, force: false);
                        }
                    }
                }
            }
        }

        foreach (var dir in localDirsToCreate)
        {
            Directory.CreateDirectory(dir);
        }

        reporter.SetScanning(false, totalFiles, totalBytes, force: true);

        long doneFiles = 0;
        long doneBytes = 0;

        // 2. Giải quyết xung đột tệp cục bộ trước khi tải (để Skip không kéo dữ liệu thừa qua mạng).
        var readySmall = new List<DownloadFileItem>(smallDownloads.Count);
        var readyLarge = new List<DownloadFileItem>(largeDownloads.Count);
        var reservedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in smallDownloads)
        {
            if (TryResolveLocalTarget(item, onConflict, reservedLocal, out var resolved))
            {
                readySmall.Add(resolved);
            }
            else
            {
                skipped++;
            }
        }

        foreach (var item in largeDownloads)
        {
            if (TryResolveLocalTarget(item, onConflict, reservedLocal, out var resolved))
            {
                readyLarge.Add(resolved);
            }
            else
            {
                skipped++;
            }
        }

        var workQueue = new ConcurrentQueue<object>();
        foreach (var batch in BuildDownloadBatches(readySmall))
        {
            workQueue.Enqueue(batch);
        }

        var activeTemps = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var again = new ConcurrentBag<DownloadFileItem>();
        foreach (var large in readyLarge)
        {
            foreach (var work in large.Size >= SegmentedFrom ? SplitIntoSegments(large, activeTemps) : Enumerable.Repeat<object>(large, 1))
            {
                workQueue.Enqueue(work);
            }
        }

        var workerCount = Math.Clamp(workQueue.Count, 1, DownloadConnections);

        try
        {
            if (!workQueue.IsEmpty)
            {
                var workers = new Task[workerCount];
                for (var w = 0; w < workerCount; w++)
                {
                    workers[w] = Task.Run(async () =>
                    {
                        while (workQueue.TryDequeue(out var work))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (work is List<DownloadFileItem> batch)
                            {
                                var (bf, bb) = await ExecuteDownloadBatchWithRetryAsync(batch, reporter, problems, activeTemps, ct).ConfigureAwait(false);
                                Interlocked.Add(ref doneFiles, bf);
                                Interlocked.Add(ref doneBytes, bb);
                            }
                            else if (work is DownloadFileItem large)
                            {
                                var (lf, lb) = await ExecuteDownloadLargeWithRetryAsync(large, reporter, problems, activeTemps, ct).ConfigureAwait(false);
                                Interlocked.Add(ref doneFiles, lf);
                                Interlocked.Add(ref doneBytes, lb);
                            }
                            else if (work is SegmentWork segment)
                            {
                                var (sf, sb) = await DownloadSegmentAsync(segment, reporter, problems, again, activeTemps, ct).ConfigureAwait(false);
                                Interlocked.Add(ref doneFiles, sf);
                                Interlocked.Add(ref doneBytes, sb);
                            }
                        }
                    }, ct);
                }

                await Task.WhenAll(workers).ConfigureAwait(false);

                foreach (var changed in again)
                {
                    var (cf, cb) = await ExecuteDownloadLargeWithRetryAsync(changed, reporter, problems, activeTemps, ct).ConfigureAwait(false);
                    doneFiles += cf;
                    doneBytes += cb;
                }
            }
        }
        catch
        {
            foreach (var temp in activeTemps.Keys)
            {
                HelperFtp.TryDeleteFile(temp);
            }

            throw;
        }

        skipped += readySmall.LongCount(i => i.Skipped) + readyLarge.LongCount(i => i.Skipped);
        reporter.Complete();
        return new FileJobResult(doneFiles, doneBytes, skipped, problems.OrderBy(p => p.Item, StringComparer.Ordinal).ToList());
    }

    /// <summary>Thông tin hệ thống tệp chứa <paramref name="remotePath"/> (hoặc thư mục cha gần nhất): tổng dung lượng, dung lượng trống, kiểu FS.</summary>
    public async Task<ConsoleFsStat> StatFileSystemAsync(string remotePath, CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(remotePath);
        var reply = await Link.Client.SendAsync(CommandTimeout, ct, "FS_STAT", norm).ConfigureAwait(false);
        return new ConsoleFsStat(
            norm,
            reply.Number("total"),
            reply.Number("free"),
            reply.Text("fs"),
            reply.Number("exfat") != 0);
    }

    /// <summary>Tải toàn bộ nội dung bên trong <paramref name="localFolder"/> vào thẳng <paramref name="toFolder"/> (tự tạo <paramref name="toFolder"/> nếu chưa có).</summary>
    public async Task<FileJobResult> UploadDirectoryContentsAsync(string localFolder, string toFolder, ConflictChoice onConflict, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(localFolder) || !Directory.Exists(localFolder))
        {
            throw new DirectoryNotFoundException(Loc.F("Files.Error.LocalMissing", localFolder ?? string.Empty));
        }

        var dest = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        await CreateFolderAsync(dest, ct).ConfigureAwait(false);
        var children = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(localFolder))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (string.IsNullOrEmpty(name) || IsMacOsJunkName(name))
            {
                continue;
            }

            try
            {
                if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            children.Add(entry);
        }

        if (children.Count == 0)
        {
            return new FileJobResult(0, 0, 0, []);
        }

        return await UploadAsync(children, dest, onConflict, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Đầu tệp, tối đa <paramref name="maxBytes"/> byte, để xem trước ảnh hoặc văn bản.</summary>
    public async Task<byte[]> ReadHeadAsync(string path, int maxBytes, CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(path);
        if (maxBytes <= 0)
        {
            return [];
        }

        var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: false, ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var req = string.Join('\t', new[] { "GET", norm, "0", maxBytes.ToString(CultureInfo.InvariantCulture) }.Select(HelperReply.Encode)) + "\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, Math.Min(Math.Max(maxBytes, 4096), 256 * 1024));
            var headerLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(headerLine);
            if (tag == "ERR")
            {
                throw ConsoleFilesProtocol.ToUserException(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty));
            }

            if (tag != "OK")
            {
                throw new IOException(Loc.T("Ps5.Error.Cut"));
            }

            if (!long.TryParse(fields.GetValueOrDefault("send"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sendLong)
                || sendLong < 0 || sendLong > maxBytes)
            {
                throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
            }

            var sendLen = (int)sendLong;
            return await reader.ReadExactBytesAsync(sendLen, ct).ConfigureAwait(false);
        }
    }

    // ── Nội bộ: tác vụ chạy trên PS5 ────────────────────────────────────────

    private static List<string> NormalizePathList(IReadOnlyList<string> paths)
    {
        var list = new List<string>(paths.Count);
        foreach (var p in paths)
        {
            list.Add(ConsoleFilesProtocol.NormalizeRemotePath(p));
        }

        return list;
    }

    private async Task<string> StartMultiPathJobAsync(string[] newCommand, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var created = await Link.Client.SendAsync(CommandTimeout, ct, newCommand).ConfigureAwait(false);
        var jobId = created.Text("id");
        try
        {
            await ConsoleFilesProtocol.SendMultiLineAsync(
                Link.Client,
                ["JOB_PATHS", jobId, paths.Count.ToString(CultureInfo.InvariantCulture)],
                paths,
                TimeSpan.FromSeconds(60),
                ct).ConfigureAwait(false);

            await Link.Client.SendAsync(CommandTimeout, ct, "JOB_GO", jobId).ConfigureAwait(false);
            return jobId;
        }
        catch
        {
            await DropJobBestEffortAsync(jobId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<FileJobResult> PollConsoleJobAsync(string jobId, FileJobKind kind, IProgress<FileJobProgress>? progress, CancellationToken ct)
    {
        var reporter = new FileProgressReporter(kind, progress, startScanning: true);
        var problems = new List<BackupProblem>();
        long fetchedFails = 0;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                HelperReply st;
                try
                {
                    st = await RetryTransientAsync(
                        token => Link.Client.SendAsync(CommandTimeout, token, "JOB_STATUS", jobId, fetchedFails.ToString(CultureInfo.InvariantCulture)),
                        ct).ConfigureAwait(false);
                }
                catch (HelperException ex) when (ex.Code == "no_job")
                {
                    throw new IOException(Loc.T("Files.Error.HelperRestarted"), ex);
                }

                foreach (var row in st.Rows)
                {
                    var itemPath = row.Text("path");
                    var reason = ConsoleFilesProtocol.LocalizeError(row.Text("error"), row.Text("detail"));
                    problems.Add(new BackupProblem(itemPath, reason));
                    fetchedFails++;
                }

                var state = st.Text("state");
                var bytes = st.Number("bytes");
                var totalBytes = st.Number("total_bytes");
                var files = st.Number("files");
                var totalFiles = st.Number("total_files");
                var skipped = st.Number("skipped");
                var current = st.Text("current");
                var isScanning = state == "scanning";

                reporter.UpdateAbsolute(current, bytes, totalBytes, files, totalFiles, isScanning, force: state is "done" or "failed" or "cancelled");

                if (state == "done")
                {
                    // Kéo hết danh sách lỗi còn lại nếu có hơn 200 lỗi.
                    var storedFails = st.Number("failed_stored");
                    while (fetchedFails < storedFails)
                    {
                        var more = await Link.Client.SendAsync(CommandTimeout, ct, "JOB_STATUS", jobId, fetchedFails.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                        if (more.Rows.Count == 0)
                        {
                            break;
                        }

                        foreach (var row in more.Rows)
                        {
                            problems.Add(new BackupProblem(row.Text("path"), ConsoleFilesProtocol.LocalizeError(row.Text("error"), row.Text("detail"))));
                            fetchedFails++;
                        }
                    }

                    reporter.Complete(current);
                    return new FileJobResult(files, bytes, skipped, problems);
                }

                if (state == "cancelled")
                {
                    throw new OperationCanceledException(ct);
                }

                if (state == "failed")
                {
                    var errCode = st.Text("error");
                    var errDetail = st.Text("detail");
                    long? missing = st.Has("missing") ? st.Number("missing") : null;
                    throw ConsoleFilesProtocol.ToUserException(errCode, errDetail, missing);
                }

                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await CancelAndDropJobBestEffortAsync(jobId).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await DropJobBestEffortAsync(jobId).ConfigureAwait(false);
        }
    }

    private async Task CancelAndDropJobBestEffortAsync(string jobId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Link.Client.SendAsync(TimeSpan.FromSeconds(3), cts.Token, "JOB_CANCEL", jobId).ConfigureAwait(false);
        }
        catch
        {
        }

        await DropJobBestEffortAsync(jobId).ConfigureAwait(false);
    }

    private async Task DropJobBestEffortAsync(string jobId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Link.Client.SendAsync(TimeSpan.FromSeconds(2), cts.Token, "JOB_DROP", jobId).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // ── Nội bộ: tải lên (PUT & PUT_BATCH) ────────────────────────────────────

    private static bool IsMacOsJunkName(string name) =>
        name.StartsWith("._", StringComparison.Ordinal) || name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase);

    private static long UnixSeconds(DateTime utc) =>
        Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds());

    private static string ReadLocalUnixMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return "644";
        }

        try
        {
            var mode = (int)File.GetUnixFileMode(path) & 0xFFF;
            return mode == 0 ? "644" : Convert.ToString(mode, 8).PadLeft(3, '0');
        }
        catch
        {
            return "644";
        }
    }

    private static void AddUploadItem(UploadFileItem item, List<UploadFileItem> small, List<UploadFileItem> large)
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

    private static List<UploadBatch> BuildUploadBatches(List<string> dirs, List<UploadFileItem> files)
    {
        var batches = new List<UploadBatch>();
        if (dirs.Count == 0 && files.Count == 0)
        {
            return batches;
        }

        var currentDirs = new List<string>(dirs);
        var currentFiles = new List<UploadFileItem>();
        long currentBytes = 0;

        foreach (var file in files)
        {
            if (currentFiles.Count >= MaxBatchFiles || (currentFiles.Count > 0 && currentBytes + file.Size > MaxBatchBytes))
            {
                batches.Add(new UploadBatch(currentDirs, currentFiles));
                currentDirs = [];
                currentFiles = [];
                currentBytes = 0;
            }

            currentFiles.Add(file);
            currentBytes += file.Size;
        }

        if (currentDirs.Count > 0 || currentFiles.Count > 0)
        {
            batches.Add(new UploadBatch(currentDirs, currentFiles));
        }

        return batches;
    }

    private async Task<string> PickUniqueRemoteNameAsync(string folder, string baseName, bool isDir, HashSet<string> knownTaken, CancellationToken ct)
    {
        var ext = !isDir && baseName.LastIndexOf('.') is > 0 and var dot ? baseName[dot..] : string.Empty;
        var stem = ext.Length > 0 ? baseName[..^ext.Length] : baseName;
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (knownTaken.Contains(candidate))
            {
                continue;
            }

            var exists = await StatAsync(ConsoleFilesProtocol.CombineRemote(folder, candidate), ct).ConfigureAwait(false);
            if (exists is null)
            {
                return candidate;
            }

            knownTaken.Add(candidate);
        }

        return $"{stem} ({Guid.NewGuid():N}){ext}";
    }

    // Khôi phục đúng tên gốc (có thể khác tên đã đổi trên Windows). PUT chỉ thay tệp đích sau khi nhận đủ.
    internal async Task RestoreFileAsync(string local, string remote, long size, IProgress<FileJobProgress> progress, CancellationToken ct)
    {
        var current = await StatAsync(remote, ct).ConfigureAwait(false);
        var mode = current is null ? "644" : Convert.ToString(current.Mode & 0x1FF, 8).PadLeft(3, '0');
        var item = new UploadFileItem(local, remote, remote, size, UnixSeconds(File.GetLastWriteTimeUtc(local)), mode);
        var reporter = new FileProgressReporter(FileJobKind.Upload, progress);
        var errors = new ConcurrentBag<BackupProblem>();
        try
        {
            var result = await ExecuteUploadLargeFileWithRetryAsync(item, ConflictChoice.Replace, reporter, errors, ct).ConfigureAwait(false);
            if (result.Files != 1)
            {
                throw new IOException(errors.FirstOrDefault()?.Reason ?? Loc.T("Files.Error.TransferIncomplete"));
            }

            reporter.Complete();
        }
        catch
        {
            await CleanPartialBestEffortAsync(item).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(long Files, long Bytes, long Skipped)> ExecuteUploadLargeFileWithRetryAsync(
        UploadFileItem item,
        ConflictChoice onConflict,
        FileProgressReporter reporter,
        ConcurrentBag<BackupProblem> problems,
        CancellationToken ct)
    {
        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        long reportedForThisFile = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var fs = new FileStream(item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
                if (fs.Length != item.Size || UnixSeconds(File.GetLastWriteTimeUtc(item.LocalPath)) != item.MtimeUnix)
                {
                    throw new InvalidDataException(Loc.T("Ps5.Error.changed"));
                }

                var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    var req = string.Join('\t', new[]
                    {
                        "PUT", item.RemotePath,
                        item.Size.ToString(CultureInfo.InvariantCulture),
                        item.MtimeUnix.ToString(CultureInfo.InvariantCulture),
                        item.ModeOctal,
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

                        problems.Add(new BackupProblem(item.LocalPath, ConsoleFilesProtocol.LocalizeError(errCode, f1.GetValueOrDefault("detail", string.Empty), missing)));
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

                    if (!long.TryParse(f1.GetValueOrDefault("offset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset)
                        || offset < 0 || offset > item.Size)
                    {
                        throw new InvalidDataException(Loc.T("Ps5.Error.Cut"));
                    }

                    if (offset > reportedForThisFile)
                    {
                        reporter.AddDelta(item.RelativePath, offset - reportedForThisFile);
                        reportedForThisFile = offset;
                    }

                    var buffer = ArrayPool<byte>.Shared.Rent(ConsoleFilesProtocol.StreamChunkBytes);
                    try
                    {
                        if (offset > 0)
                        {
                            fs.Seek(offset, SeekOrigin.Begin);
                        }

                        var left = item.Size - offset;
                        while (left > 0)
                        {
                            var want = (int)Math.Min(buffer.Length, left);
                            var read = await fs.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                            if (read == 0)
                            {
                                throw new IOException(Loc.F("Files.Error.LocalUnreadable", item.LocalPath, Loc.T("Files.Error.TransferIncomplete")));
                            }

                            await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            left -= read;
                            var sentNow = item.Size - left;
                            if (sentNow > reportedForThisFile)
                            {
                                stallClock.Restart();
                                attempt = 0;
                                reporter.AddDelta(item.RelativePath, sentNow - reportedForThisFile);
                                reportedForThisFile = sentNow;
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
                        var errCode = f2.GetValueOrDefault("error", "io");
                        if (errCode == "no_space")
                        {
                            throw ConsoleFilesProtocol.ToUserException(errCode, f2.GetValueOrDefault("detail", string.Empty));
                        }

                        problems.Add(new BackupProblem(item.LocalPath, ConsoleFilesProtocol.LocalizeError(errCode, f2.GetValueOrDefault("detail", string.Empty))));
                        return (0, 0, 0);
                    }

                    if (tag2 != "OK" || !long.TryParse(f2.GetValueOrDefault("bytes"), CultureInfo.InvariantCulture, out var received) || received != item.Size)
                    {
                        throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                    }

                    reporter.AddDelta(item.RelativePath, 0, deltaFiles: 1);
                    return (1, item.Size, 0);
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
            catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
            {
                problems.Add(new BackupProblem(item.LocalPath, Loc.F("Files.Error.LocalUnreadable", item.LocalPath, ex.Message)));
                return (0, 0, 0);
            }
        }
    }

    private async Task<(long Files, long Bytes, long Skipped)> ExecuteUploadBatchWithRetryAsync(
        string destRoot,
        UploadBatch batch,
        ConflictChoice onConflict,
        FileProgressReporter reporter,
        ConcurrentBag<BackupProblem> problems,
        CancellationToken ct)
    {
        var stallClock = Stopwatch.StartNew();
        var attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Nếu KeepBoth phải thử lại sau khi đứt mạng giữa lô, chuyển sang Skip cho các tệp đã kịp lên trước đó để tránh nhân đôi "(2)".
                var effectiveConflict = attempt > 0 && onConflict == ConflictChoice.KeepBoth ? ConflictChoice.Skip : onConflict;
                var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    var req = string.Join('\t', new[] { "PUT_BATCH", destRoot, ConsoleFilesProtocol.ConflictWire(effectiveConflict) }.Select(HelperReply.Encode)) + "\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);

                    using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, 16 * 1024);
                    var ackLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    var (ackTag, ackFields) = ConsoleFilesProtocol.ParseSingleLine(ackLine);
                    if (ackTag == "ERR")
                    {
                        throw ConsoleFilesProtocol.ToUserException(ackFields.GetValueOrDefault("error", "io"), ackFields.GetValueOrDefault("detail", string.Empty));
                    }

                    if (ackTag != "OK")
                    {
                        throw new IOException(Loc.T("Ps5.Error.Cut"));
                    }

                    foreach (var dirRel in batch.Dirs)
                    {
                        var dline = $"D\t{HelperReply.Encode(dirRel)}\t777\n";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(dline), ct).ConfigureAwait(false);
                    }

                    var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                    try
                    {
                        foreach (var file in batch.Files)
                        {
                            ct.ThrowIfCancellationRequested();
                            FileStream fs;
                            try
                            {
                                fs = new FileStream(file.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                problems.Add(new BackupProblem(file.LocalPath, Loc.F("Files.Error.LocalUnreadable", file.LocalPath, ex.Message)));
                                continue;
                            }

                            await using (fs.ConfigureAwait(false))
                            {
                                var actualSize = fs.Length;
                                var fline = $"F\t{HelperReply.Encode(file.RelativePath)}\t{actualSize.ToString(CultureInfo.InvariantCulture)}\t{file.MtimeUnix.ToString(CultureInfo.InvariantCulture)}\t{file.ModeOctal}\n";
                                await stream.WriteAsync(Encoding.UTF8.GetBytes(fline), ct).ConfigureAwait(false);

                                var left = actualSize;
                                while (left > 0)
                                {
                                    var want = (int)Math.Min(buffer.Length, left);
                                    var read = await fs.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                                    if (read == 0)
                                    {
                                        throw new IOException(Loc.T("Files.Error.TransferIncomplete"));
                                    }

                                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                                    left -= read;
                                    if (attempt == 0)
                                    {
                                        reporter.AddDelta(file.RelativePath, read);
                                    }
                                }

                                if (attempt == 0)
                                {
                                    reporter.AddDelta(file.RelativePath, 0, deltaFiles: 1);
                                }
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    await stream.WriteAsync("END\n"u8.ToArray(), ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);

                    // Đọc trọn câu trả lời tổng kết + các dòng FAIL (nếu có).
                    var reply = await reader.ReadUploadSummaryAsync(ct).ConfigureAwait(false);
                    foreach (var row in reply.Rows)
                    {
                        problems.Add(new BackupProblem(row.Text("path"), ConsoleFilesProtocol.LocalizeError(row.Text("error"), row.Text("detail"))));
                    }

                    return (reply.Number("files"), reply.Number("bytes"), reply.Number("skipped"));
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

    private async Task CleanPartialBestEffortAsync(UploadFileItem item)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Link.Client.SendAsync(
                TimeSpan.FromSeconds(2),
                cts.Token,
                "PUT_CLEAN",
                item.RemotePath,
                item.Size.ToString(CultureInfo.InvariantCulture),
                item.MtimeUnix.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // ── Nội bộ: tải xuống (GET & GET_BATCH) ──────────────────────────────────

    private static string SanitizeLocalName(string remoteName) =>
        HelperFtp.SanitizeWindowsSegment(remoteName, "item", maxLength: 180);

    private static void AddDownloadItem(DownloadFileItem item, List<DownloadFileItem> small, List<DownloadFileItem> large)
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

    private static bool TryResolveLocalTarget(
        DownloadFileItem item,
        ConflictChoice onConflict,
        HashSet<string> reserved,
        out DownloadFileItem resolved)
    {
        var dir = Path.GetDirectoryName(item.LocalPath) ?? ".";
        var name = Path.GetFileName(item.LocalPath);
        var candidate = item.LocalPath;

        // Hai tên từ PS5 có thể trùng sau khi thay ký tự cấm, đổi dạng Unicode hoặc bỏ qua hoa thường.
        var collision = reserved.Contains(candidate.Normalize());
        var exists = File.Exists(candidate) || Directory.Exists(candidate) || collision;
        if (exists)
        {
            if (onConflict == ConflictChoice.Skip)
            {
                resolved = item;
                return false;
            }

            if (onConflict == ConflictChoice.KeepBoth || collision || Directory.Exists(candidate))
            {
                var ext = Path.GetExtension(name);
                var stem = ext.Length > 0 ? name[..^ext.Length] : name;
                for (var i = 2; ; i++)
                {
                    var next = Path.Combine(dir, $"{stem} ({i.ToString(CultureInfo.InvariantCulture)}){ext}");
                    if (!File.Exists(next) && !Directory.Exists(next) && !reserved.Contains(next.Normalize()))
                    {
                        candidate = next;
                        break;
                    }
                }
            }
        }

        reserved.Add(candidate.Normalize());
        resolved = item with { LocalPath = candidate, Conflict = candidate == item.LocalPath ? onConflict : ConflictChoice.KeepBoth };
        return true;
    }

    private static List<List<DownloadFileItem>> BuildDownloadBatches(List<DownloadFileItem> items)
    {
        var batches = new List<List<DownloadFileItem>>();
        var cur = new List<DownloadFileItem>();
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

    private async Task<(long Files, long Bytes)> ExecuteDownloadLargeWithRetryAsync(
        DownloadFileItem item,
        FileProgressReporter reporter,
        ConcurrentBag<BackupProblem> problems,
        ConcurrentDictionary<string, byte> activeTemps,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(item.LocalPath) ?? ".";
        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $".psvh-dl-{Guid.NewGuid():N}.part");
        activeTemps[tempPath] = 0;

        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        long? expectedSize = null;
        long? expectedMtime = null;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var offset = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0L;
                    var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        var req = string.Join('\t', new[] { "GET", item.RemotePath, offset.ToString(CultureInfo.InvariantCulture) }.Select(HelperReply.Encode)) + "\n";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(req), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);

                        using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, ConsoleFilesProtocol.StreamChunkBytes);
                        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(line);
                        if (tag == "ERR")
                        {
                            problems.Add(new BackupProblem(item.RemotePath, ConsoleFilesProtocol.LocalizeError(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty))));
                            HelperFtp.TryDeleteFile(tempPath);
                            return (0, 0);
                        }

                        if (tag != "OK")
                        {
                            throw new IOException(Loc.T("Ps5.Error.Cut"));
                        }

                        if (!long.TryParse(fields.GetValueOrDefault("size"), CultureInfo.InvariantCulture, out var remoteSize)
                            || !long.TryParse(fields.GetValueOrDefault("mtime"), CultureInfo.InvariantCulture, out var remoteMtime)
                            || !long.TryParse(fields.GetValueOrDefault("send"), CultureInfo.InvariantCulture, out var sendLen)
                            || sendLen < 0 || sendLen != remoteSize - offset)
                        {
                            throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                        }

                        if (expectedSize is not null && (expectedSize != remoteSize || expectedMtime != remoteMtime))
                        {
                            // Tệp trên PS5 đã thay đổi giữa lúc nối tiếp: xoá tệp tạm và tải lại từ đầu.
                            HelperFtp.TryDeleteFile(tempPath);
                            expectedSize = null;
                            expectedMtime = null;
                            continue;
                        }

                        expectedSize = remoteSize;
                        expectedMtime = remoteMtime;

                        await using (var fs = new FileStream(tempPath, offset > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                        {
                            if (offset > 0)
                            {
                                fs.Seek(offset, SeekOrigin.Begin);
                            }

                            await reader.CopyExactToAsync(
                                fs,
                                sendLen,
                                delta =>
                                {
                                    stallClock.Restart();
                                    attempt = 0;
                                    reporter.AddDelta(item.RemotePath, delta);
                                },
                                ct).ConfigureAwait(false);
                        }

                        if (remoteMtime > 0)
                        {
                            try
                            {
                                File.SetLastWriteTimeUtc(tempPath, DateTimeOffset.FromUnixTimeSeconds(remoteMtime).UtcDateTime);
                            }
                            catch
                            {
                            }
                        }

                        ct.ThrowIfCancellationRequested();
                        if (!item.Publish(tempPath, problems))
                        {
                            return (0, 0);
                        }
                        reporter.AddDelta(item.RemotePath, 0, deltaFiles: 1);
                        return (1, remoteSize);
                    }
                }
                catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
                {
                    if (stallClock.Elapsed >= NetworkRetryWindow)
                    {
                        HelperFtp.TryDeleteFile(tempPath);
                        throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                    }

                    await DelayForRetryAsync(++attempt, stallClock, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or PathTooLongException)
                {
                    HelperFtp.TryDeleteFile(tempPath);
                    problems.Add(new BackupProblem(item.RemotePath, Loc.F("Files.Error.LocalWriteFailed", item.LocalPath, ex.Message)));
                    return (0, 0);
                }
            }
        }
        finally
        {
            HelperFtp.TryDeleteFile(tempPath);
            activeTemps.TryRemove(tempPath, out _);
        }
    }

    private async Task<(long Files, long Bytes)> ExecuteDownloadBatchWithRetryAsync(
        List<DownloadFileItem> batch,
        FileProgressReporter reporter,
        ConcurrentBag<BackupProblem> problems,
        ConcurrentDictionary<string, byte> activeTemps,
        CancellationToken ct)
    {
        var remaining = new List<DownloadFileItem>(batch);
        var stallClock = Stopwatch.StartNew();
        var attempt = 0;
        long totalDoneFiles = 0;
        long totalDoneBytes = 0;

        while (remaining.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var completed = new HashSet<string>(StringComparer.Ordinal);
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
                            if (index != remaining.Count)
                            {
                                throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                            }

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

                        if (!long.TryParse(fields.GetValueOrDefault("size"), CultureInfo.InvariantCulture, out var fsize) || fsize < 0
                            || !long.TryParse(fields.GetValueOrDefault("mtime"), CultureInfo.InvariantCulture, out var fmtime)
                            || fields.GetValueOrDefault("path") != targetItem.RemotePath)
                        {
                            throw new InvalidDataException(Loc.T("Files.Error.TransferIncomplete"));
                        }
                        var dir = Path.GetDirectoryName(targetItem.LocalPath) ?? ".";
                        Directory.CreateDirectory(dir);
                        var tempPath = Path.Combine(dir, $".psvh-dl-{Guid.NewGuid():N}.part");
                        activeTemps[tempPath] = 0;

                        try
                        {
                            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                            {
                                await reader.CopyExactToAsync(
                                    fs,
                                    fsize,
                                    delta => reporter.AddDelta(targetItem.RemotePath, delta),
                                    ct).ConfigureAwait(false);
                            }

                            if (fmtime > 0)
                            {
                                try
                                {
                                    File.SetLastWriteTimeUtc(tempPath, DateTimeOffset.FromUnixTimeSeconds(fmtime).UtcDateTime);
                                }
                                catch
                                {
                                }
                            }

                            ct.ThrowIfCancellationRequested();
                            completed.Add(targetItem.RemotePath);
                            if (!targetItem.Publish(tempPath, problems))
                            {
                                continue;
                            }
                            totalDoneFiles++;
                            totalDoneBytes += fsize;
                            reporter.AddDelta(targetItem.RemotePath, 0, deltaFiles: 1);
                        }
                        catch
                        {
                            HelperFtp.TryDeleteFile(tempPath);
                            throw;
                        }
                        finally
                        {
                            activeTemps.TryRemove(tempPath, out _);
                        }
                    }

                    break;
                }
            }
            catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
            {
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

                await DelayForRetryAsync(++attempt, stallClock, ct).ConfigureAwait(false);
            }
        }

        return (totalDoneFiles, totalDoneBytes);
    }

    // ── Nội bộ: thử lại khi rớt mạng ngắn (tối đa 60 giây) ───────────────────

    private static async Task<T> RetryTransientAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
            {
                if (clock.Elapsed >= NetworkRetryWindow)
                {
                    throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                }

                await DelayForRetryAsync(++attempt, clock, ct).ConfigureAwait(false);
            }
        }
    }

    private static Task DelayForRetryAsync(int attempt, Stopwatch clock, CancellationToken ct)
    {
        var delayMs = Math.Min(5000, 400 * (1 << Math.Min(attempt - 1, 4)));
        var remainingMs = (int)Math.Max(50, (NetworkRetryWindow - clock.Elapsed).TotalMilliseconds);
        return Task.Delay(Math.Min(delayMs, remainingMs), ct);
    }

    private sealed record UploadFileItem(string LocalPath, string RelativePath, string RemotePath, long Size, long MtimeUnix, string ModeOctal);

    private sealed record UploadBatch(List<string> Dirs, List<UploadFileItem> Files);

    private sealed record DownloadFileItem(string RemotePath, string LocalPath, long Size, DateTime? ModifiedUtc)
    {
        public ConflictChoice Conflict { get; init; }
        public bool Skipped { get; private set; }

        // Sau lúc quét, cửa sổ khác có thể vừa ghi xong một tệp trùng tên.
        public bool Publish(string temp, ConcurrentBag<BackupProblem> problems)
        {
            try
            {
                try
                {
                    File.Move(temp, LocalPath, overwrite: Conflict == ConflictChoice.Replace);
                }
                catch (IOException) when (Conflict != ConflictChoice.Replace && File.Exists(LocalPath))
                {
                    if (Conflict == ConflictChoice.Skip)
                    {
                        Skipped = true;
                        HelperFtp.TryDeleteFile(temp);
                        return false;
                    }

                    var next = HelperFtp.UniqueFilePath(Path.GetDirectoryName(LocalPath) ?? ".",
                        Path.GetFileNameWithoutExtension(LocalPath), Path.GetExtension(LocalPath));
                    File.Move(temp, next);
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HelperFtp.TryDeleteFile(temp);
                problems.Add(new BackupProblem(RemotePath, Loc.F("Files.Error.LocalWriteFailed", LocalPath, ex.Message)));
                return false;
            }
        }
    }
}
