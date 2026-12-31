using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Nhóm dữ liệu sao lưu được. Không bao giờ gồm game đã cài hay dữ liệu hệ thống của máy.</summary>
public enum BackupGroup
{
    /// <summary>Save của mọi người dùng (mỗi game một .zip như <see cref="SaveVault"/>).</summary>
    Saves,

    /// <summary>Ảnh chụp và clip: /user/av_contents.</summary>
    Captures,

    /// <summary>Cài đặt của homebrew: /data/{etaHEN, shadowmount, ps5_autoloader, pldmgr, GoldHEN}.</summary>
    HomebrewSettings,

    /// <summary>/data/homebrew.</summary>
    Homebrew,
}

/// <summary>Một lần sao lưu máy: thư mục trên máy tính có console-backup.json.</summary>
public sealed record ConsoleSnapshot(string Folder, DateTime CreatedUtc, string ConsoleHost, string Firmware, IReadOnlyList<BackupGroup> Groups, long Size, long Files)
{
    /// <summary>Những mục không đọc được nên không có trong bản sao lưu.</summary>
    public IReadOnlyList<BackupProblem> Skipped { get; init; } = [];
}

/// <summary>Một mục không sao lưu hoặc không khôi phục được, và vì sao.</summary>
public sealed record BackupProblem(string Item, string Reason);

/// <summary>Sao lưu và khôi phục dữ liệu của máy qua FTP của helper.</summary>
public sealed class ConsoleBackup(string root)
{
    private const int SnapshotFormatVersion = 1;
    private const string ManifestFileName = "console-backup.json";
    private const int ParallelConnections = 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly IReadOnlyDictionary<BackupGroup, string[]> GroupRoots = new Dictionary<BackupGroup, string[]>
    {
        [BackupGroup.Captures] = ["/user/av_contents"],
        [BackupGroup.HomebrewSettings] =
        [
            "/data/etaHEN",
            "/data/shadowmount",
            "/data/ps5_autoloader",
            "/data/pldmgr",
            "/data/GoldHEN",
        ],
        [BackupGroup.Homebrew] = ["/data/homebrew"],
    };

    public string Root { get; } = root;

    /// <summary>Cỡ từng nhóm đang có trên máy; nhóm không có gì thì vắng mặt.</summary>
    public async Task<IReadOnlyDictionary<BackupGroup, FolderUsage>> MeasureAsync(ConsoleLink link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);

        var result = new Dictionary<BackupGroup, FolderUsage>();

        // Nhóm Saves đo từ danh sách save của helper (đã loại trừ sdimg_sce_bu_*).
        var saves = await link.Client.SavesAsync(null, ct).ConfigureAwait(false);
        if (saves.Count > 0)
        {
            long bytes = 0;
            long files = 0;
            foreach (var save in saves)
            {
                bytes += Math.Max(0, save.Size);
                files += save.Platform == SavePlatform.Ps4 ? save.Parts.Count * 2L : save.Parts.Count;
            }

            if (bytes > 0 || files > 0)
            {
                result[BackupGroup.Saves] = new FolderUsage(bytes, files, saves.Count, Partial: false);
            }
        }

        // Các nhóm thư mục đo bằng DU của helper.
        foreach (var (group, roots) in GroupRoots)
        {
            long bytes = 0;
            long files = 0;
            long folders = 0;
            var partial = false;

            foreach (var path in roots)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var usage = await link.Client.MeasureAsync(path, ct).ConfigureAwait(false);
                    bytes += usage.Bytes;
                    files += usage.Files;
                    folders += usage.Folders;
                    partial |= usage.Partial;
                }
                catch (HelperException ex) when (ex.Code == "bad_path")
                {
                    // Thư mục chưa có trên máy thì bỏ qua.
                }
            }

            if (bytes > 0 || files > 0)
            {
                result[group] = new FolderUsage(bytes, files, folders, partial);
            }
        }

        return result;
    }

    public IReadOnlyList<ConsoleSnapshot> List(CancellationToken ct = default)
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        var list = new List<ConsoleSnapshot>();
        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (var dir in Directory.EnumerateDirectories(Root, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            if (HelperFtp.IsAppleDouble(dir))
            {
                continue;
            }

            var manifestPath = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                var manifest = JsonSerializer.Deserialize<ConsoleBackupManifest>(File.ReadAllText(manifestPath), JsonOptions);
                // Bản bị huỷ giữa chừng (complete == false) hoặc manifest hỏng bị bỏ qua.
                if (manifest is null || manifest.Format != SnapshotFormatVersion || !manifest.Complete || manifest.Groups is null)
                {
                    continue;
                }

                list.Add(new ConsoleSnapshot(
                    dir,
                    manifest.CreatedUtc,
                    manifest.ConsoleHost ?? string.Empty,
                    manifest.Firmware ?? string.Empty,
                    manifest.Groups,
                    manifest.Size,
                    manifest.Files) { Skipped = ToProblems(manifest.Skipped ?? []) });
            }
            catch
            {
                // Bỏ qua thư mục lạ hoặc bản sao lưu hỏng.
            }
        }

        list.Sort(static (a, b) =>
        {
            var cmp = b.CreatedUtc.CompareTo(a.CreatedUtc);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.Folder, a.Folder);
        });
        return list;
    }

    public async Task<ConsoleSnapshot> BackupAsync(ConsoleLink link, IReadOnlyCollection<BackupGroup> groups, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(groups);

        var orderedGroups = groups.Distinct().Order().ToList();
        if (orderedGroups.Count == 0)
        {
            throw new ArgumentException(Loc.T("ConsoleBackup.Error.NoGroups"), nameof(groups));
        }

        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);
        var info = await link.Client.InfoAsync(ct).ConfigureAwait(false);
        var firmware = !string.IsNullOrEmpty(info.Firmware) ? info.Firmware : link.Hello?.Firmware ?? string.Empty;

        var createdUtc = DateTime.UtcNow;
        Directory.CreateDirectory(Root);
        var safeHost = HelperFtp.SanitizeWindowsSegment(link.Host, "ps5", maxLength: 48);
        var baseName = $"{createdUtc.ToLocalTime().ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)} {safeHost}";
        var snapshotDir = HelperFtp.UniqueDirectoryPath(Root, baseName);
        Directory.CreateDirectory(snapshotDir);

        // Ghi trước manifest ở trạng thái chưa hoàn tất: nếu bị huỷ hoặc lỗi giữa chừng, thư mục vẫn còn dấu chưa xong để List() bỏ qua.
        WriteManifestAtomic(
            snapshotDir,
            new ConsoleBackupManifest(
                SnapshotFormatVersion,
                Complete: false,
                Status: "incomplete",
                createdUtc,
                link.Host,
                firmware,
                orderedGroups,
                Size: 0,
                Files: 0,
                Entries: [],
                Skipped: []));

        var skipped = new ConcurrentBag<SkippedManifestItem>();
        var backedUpEntries = new ConcurrentBag<BackupFileManifestItem>();
        var workItems = new List<DownloadWorkItem>();

        // 1. Quét toàn bộ danh sách save và cây thư mục trước để biết tổng số byte cho tiến độ.
        IReadOnlyList<ConsoleUser> users = [];
        IReadOnlyList<ConsoleSave> saves = [];
        if (orderedGroups.Contains(BackupGroup.Saves))
        {
            users = await link.Client.UsersAsync(ct).ConfigureAwait(false);
            saves = await link.Client.SavesAsync(null, ct).ConfigureAwait(false);
        }

        var usedLocalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (orderedGroups.Any(g => g != BackupGroup.Saves))
        {
            // Tắt SELF ngay từ bước liệt kê để cỡ tệp trên MLSD/LIST khớp cỡ nguyên bản trên đĩa.
            using var scanFtp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
            foreach (var group in orderedGroups)
            {
                if (group == BackupGroup.Saves || !GroupRoots.TryGetValue(group, out var roots))
                {
                    continue;
                }

                var includeRootSegment = roots.Length > 1;
                foreach (var rootPath in roots)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await scanFtp.DirectoryExistsAsync(rootPath, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    var walkSkipped = new List<HelperFtp.SkippedRemoteItem>();
                    var (files, _) = await HelperFtp.WalkTreeAsync(scanFtp, rootPath, skipUnreadable: true, walkSkipped, ct).ConfigureAwait(false);
                    foreach (var s in walkSkipped)
                    {
                        skipped.Add(new SkippedManifestItem(group, s.Path, s.Reason));
                    }

                    var rootLeaf = Ps5Ftp.FileName(rootPath);
                    foreach (var file in files)
                    {
                        var relUnderGroup = includeRootSegment ? rootLeaf + "/" + file.RelativePath : file.RelativePath;
                        var localRel = BuildUniqueLocalRelativePath(group.ToString(), relUnderGroup, usedLocalPaths);
                        workItems.Add(new DownloadWorkItem(group, file.FullPath, localRel, file.Size));
                    }
                }
            }
        }

        var totalBytes = saves.Sum(s => Math.Max(0, s.Size)) + workItems.Sum(w => Math.Max(0, w.Size));
        var tracker = new CopyProgressTracker(totalBytes, progress);
        long savedSize = 0;
        long savedFiles = 0;

        // 2. Sao lưu nhóm Saves bằng SaveVault vào thư mục con Saves/.
        if (orderedGroups.Contains(BackupGroup.Saves))
        {
            var savesDir = Path.Combine(snapshotDir, nameof(BackupGroup.Saves));
            Directory.CreateDirectory(savesDir);
            var vault = new SaveVault(savesDir);
            var userMap = users.ToDictionary(u => u.Id);

            foreach (var save in saves)
            {
                ct.ThrowIfCancellationRequested();
                if (!userMap.TryGetValue(save.UserId, out var user))
                {
                    user = new ConsoleUser(save.UserId, save.UserId.ToString("x8", CultureInfo.InvariantCulture), 0, false);
                }

                long prevBytes = 0;
                var subProgress = new SynchronousProgress<CopyProgress>(p =>
                {
                    var delta = p.Bytes - prevBytes;
                    if (delta > 0)
                    {
                        prevBytes = p.Bytes;
                        tracker.Advance(p.File, delta);
                    }
                });

                try
                {
                    var backup = await vault.BackupAsync(link, save, user, BackupReason.Manual, subProgress, ct).ConfigureAwait(false);
                    savedSize += backup.Size;
                    savedFiles += save.Platform == SavePlatform.Ps4 ? backup.Parts.Count * 2L : backup.Parts.Count;
                }
                catch (Exception ex) when (ex is FtpException or IOException or HelperException && !ct.IsCancellationRequested)
                {
                    // Một save hỏng hoặc đang bị game ghi không được làm mất cả lần sao lưu. Mất hẳn kết nối thì lệnh hỏi thăm dưới đây ném lỗi và dừng.
                    await link.Client.HelloAsync(ct).ConfigureAwait(false);
                    skipped.Add(new SkippedManifestItem(BackupGroup.Saves, save.Path, ex.Message));
                }
            }
        }

        // 3. Tải các nhóm tệp song song trên tối đa 4 kết nối FTP riêng biệt (mỗi kết nối đã tắt SELF).
        if (workItems.Count > 0)
        {
            foreach (var group in orderedGroups.Where(g => g != BackupGroup.Saves))
            {
                Directory.CreateDirectory(Path.Combine(snapshotDir, group.ToString()));
            }

            var queue = new ConcurrentQueue<DownloadWorkItem>(workItems);
            var workerCount = Math.Min(ParallelConnections, workItems.Count);
            var workers = new Task[workerCount];

            for (var i = 0; i < workerCount; i++)
            {
                workers[i] = Task.Run(async () =>
                {
                    Ps5Ftp? ftp = null;
                    try
                    {
                        ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
                        while (queue.TryDequeue(out var item))
                        {
                            ct.ThrowIfCancellationRequested();
                            tracker.BeginFile(item.RemotePath);
                            var localFull = Path.Combine(snapshotDir, item.LocalRelativePath.Replace('/', Path.DirectorySeparatorChar));
                            var localDir = Path.GetDirectoryName(localFull);
                            if (!string.IsNullOrEmpty(localDir))
                            {
                                Directory.CreateDirectory(localDir);
                            }

                            var downloaded = false;
                            for (var attempt = 0; attempt < 2 && !downloaded; attempt++)
                            {
                                try
                                {
                                    long fileBytes;
                                    await using (var fs = new FileStream(localFull, FileMode.Create, FileAccess.Write, FileShare.None))
                                    {
                                        await HelperFtp.DownloadCheckedAsync(ftp, item.RemotePath, item.Size, fs, tracker.CreateFileCallback(item.RemotePath), ct).ConfigureAwait(false);
                                        fileBytes = fs.Length;
                                    }

                                    backedUpEntries.Add(new BackupFileManifestItem(item.Group, item.RemotePath, item.LocalRelativePath, fileBytes));
                                    Interlocked.Add(ref savedSize, fileBytes);
                                    Interlocked.Increment(ref savedFiles);
                                    downloaded = true;
                                }
                                catch (OperationCanceledException)
                                {
                                    HelperFtp.TryDeleteFile(localFull);
                                    throw;
                                }
                                catch (FtpException ex) when (ex.Code != 0)
                                {
                                    // Tệp không đọc được (550 Permission denied / không tồn tại): bỏ qua và ghi vào manifest.
                                    HelperFtp.TryDeleteFile(localFull);
                                    skipped.Add(new SkippedManifestItem(item.Group, item.RemotePath, ex.Message));
                                    downloaded = true;
                                }
                                catch (Exception ex) when (ex is IOException or SocketException or FtpException)
                                {
                                    HelperFtp.TryDeleteFile(localFull);
                                    if (attempt == 0 && !ct.IsCancellationRequested)
                                    {
                                        ftp.Dispose();
                                        ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        skipped.Add(new SkippedManifestItem(item.Group, item.RemotePath, ex.Message));
                                        downloaded = true;
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        ftp?.Dispose();
                    }
                }, ct);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();

        var orderedEntries = backedUpEntries.OrderBy(e => e.RemotePath, StringComparer.Ordinal).ToList();
        var orderedSkipped = skipped.OrderBy(s => s.RemotePath, StringComparer.Ordinal).ToList();

        WriteManifestAtomic(
            snapshotDir,
            new ConsoleBackupManifest(
                SnapshotFormatVersion,
                Complete: true,
                Status: "complete",
                createdUtc,
                link.Host,
                firmware,
                orderedGroups,
                savedSize,
                savedFiles,
                orderedEntries,
                orderedSkipped));

        tracker.Complete(Path.GetFileName(snapshotDir));
        return new ConsoleSnapshot(snapshotDir, createdUtc, link.Host, firmware, orderedGroups, savedSize, savedFiles) { Skipped = ToProblems(orderedSkipped) };
    }

    /// <summary>
    /// Đưa các nhóm đã chọn về máy. Tệp trên máy bị ghi đè; tệp máy có mà bản sao lưu không có thì giữ nguyên. Save thì về đúng người dùng cũ. Một save không
    /// khôi phục được (người dùng không còn, game đang chạy…) không làm dừng các mục khác; danh sách những mục đó được trả về.
    /// </summary>
    public async Task<IReadOnlyList<BackupProblem>> RestoreAsync(ConsoleLink link, ConsoleSnapshot snapshot, IReadOnlyCollection<BackupGroup> groups, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(groups);

        var selected = groups.Distinct().Order().ToHashSet();
        if (selected.Count == 0)
        {
            throw new ArgumentException(Loc.T("ConsoleBackup.Error.NoGroups"), nameof(groups));
        }

        var manifestPath = Path.Combine(snapshot.Folder, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.InvalidSnapshot", snapshot.Folder));
        }

        ConsoleBackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ConsoleBackupManifest>(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false), JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.InvalidSnapshot", snapshot.Folder), ex);
        }

        if (manifest is null || manifest.Format != SnapshotFormatVersion || !manifest.Complete)
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.InvalidSnapshot", snapshot.Folder));
        }

        // Kiểm tra trước toàn bộ đường dẫn khôi phục: mọi tệp phải nằm chặt dưới thư mục gốc của nhóm và nguồn nằm trong thư mục sao lưu.
        var snapshotRootFull = Path.GetFullPath(snapshot.Folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var entriesToRestore = new List<(BackupFileManifestItem Item, string LocalFullPath)>();
        foreach (var entry in manifest.Entries ?? [])
        {
            if (!selected.Contains(entry.Group) || entry.Group == BackupGroup.Saves)
            {
                continue;
            }

            ValidateRemoteRestorePath(entry.Group, entry.RemotePath);
            var localFull = ResolveSafeLocalPath(snapshot.Folder, snapshotRootFull, entry.LocalPath);
            if (!File.Exists(localFull))
            {
                throw new FileNotFoundException(Loc.F("ConsoleBackup.Error.MissingLocalFile", entry.LocalPath), localFull);
            }

            if (new FileInfo(localFull).Length != entry.Size)
            {
                throw new InvalidDataException(Loc.F("ConsoleBackup.Error.InvalidSnapshot", entry.LocalPath));
            }

            entriesToRestore.Add((entry, localFull));
        }

        IReadOnlyList<SaveBackup> savesToRestore = [];
        var savesFolder = Path.Combine(snapshot.Folder, nameof(BackupGroup.Saves));
        if (selected.Contains(BackupGroup.Saves) && Directory.Exists(savesFolder))
        {
            savesToRestore = new SaveVault(savesFolder).List(ct);
        }

        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);

        var totalBytes = savesToRestore.Sum(s => Math.Max(0, s.Size))
                         + entriesToRestore.Sum(e => new FileInfo(e.LocalFullPath).Length);
        var tracker = new CopyProgressTracker(totalBytes, progress);
        var problems = new List<BackupProblem>();

        // List bỏ qua các ZIP bị hỏng hoặc đã mất. Đối chiếu số tệp để không báo thành công khi thiếu save.
        if (selected.Contains(BackupGroup.Saves))
        {
            var saveFiles = savesToRestore.Sum(s => s.Parts.Count * (s.Platform == SavePlatform.Ps4 ? 2L : 1L));
            if (saveFiles + (manifest.Entries?.Count ?? 0) != manifest.Files)
            {
                problems.Add(new BackupProblem(nameof(BackupGroup.Saves), Loc.F("ConsoleBackup.Error.InvalidSnapshot", savesFolder)));
            }
        }

        // 1. Khôi phục nhóm Saves về đúng người dùng cũ (dùng kho an toàn riêng để không sửa thư mục snapshot).
        if (savesToRestore.Count > 0)
        {
            var users = await link.Client.UsersAsync(ct).ConfigureAwait(false);
            var userMap = users.ToDictionary(u => u.Id);
            var safetyVault = new SaveVault(Path.Combine(Root, ".safety-backups"));

            foreach (var backup in savesToRestore)
            {
                ct.ThrowIfCancellationRequested();
                if (!userMap.TryGetValue(backup.UserId, out var targetUser))
                {
                    targetUser = new ConsoleUser(backup.UserId, backup.UserName, backup.AccountId, false);
                }

                long prevBytes = 0;
                var subProgress = new SynchronousProgress<CopyProgress>(p =>
                {
                    var delta = p.Bytes - prevBytes;
                    if (delta > 0)
                    {
                        prevBytes = p.Bytes;
                        tracker.Advance(p.File, delta);
                    }
                });

                try
                {
                    await safetyVault.RestoreAsync(link, backup, targetUser, subProgress, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is FtpException or IOException or HelperException or InvalidOperationException or InvalidDataException && !ct.IsCancellationRequested)
                {
                    await link.Client.HelloAsync(ct).ConfigureAwait(false);
                    problems.Add(new BackupProblem((backup.Name.Length > 0 ? backup.Name : backup.TitleId) + " · " + backup.UserName, ex.Message));
                }
            }
        }

        // 2. Dùng PUT để tệp cũ vẫn nguyên vẹn khi mất kết nối hoặc huỷ giữa chừng.
        if (entriesToRestore.Count > 0)
        {
            var queue = new ConcurrentQueue<(BackupFileManifestItem Item, string LocalFullPath)>(entriesToRestore);
            var workerCount = Math.Min(ParallelConnections, entriesToRestore.Count);
            var workers = new Task[workerCount];

            for (var i = 0; i < workerCount; i++)
            {
                workers[i] = Task.Run(async () =>
                {
                    var files = new ConsoleFiles(link);
                    var knownDirs = new HashSet<string>(StringComparer.Ordinal);
                    while (queue.TryDequeue(out var work))
                    {
                        ct.ThrowIfCancellationRequested();
                        tracker.BeginFile(work.Item.RemotePath);
                        var parent = ConsoleFilesProtocol.RemoteParent(work.Item.RemotePath);
                        if (knownDirs.Add(parent))
                        {
                            await files.CreateFolderAsync(parent, ct).ConfigureAwait(false);
                        }

                        var reportBytes = tracker.CreateFileCallback(work.Item.RemotePath);
                        await files.RestoreFileAsync(work.LocalFullPath, work.Item.RemotePath, work.Item.Size,
                            new SynchronousProgress<FileJobProgress>(p => reportBytes(p.Bytes)), ct).ConfigureAwait(false);
                    }
                }, ct);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        tracker.Complete(Path.GetFileName(snapshot.Folder));
        return problems;
    }

    // ── Nội bộ ─────────────────────────────────────────────────────────────

    private static List<BackupProblem> ToProblems(IReadOnlyList<SkippedManifestItem> items) => items.Select(i => new BackupProblem(i.RemotePath, i.Reason)).ToList();

    private static void WriteManifestAtomic(string snapshotDir, ConsoleBackupManifest manifest)
    {
        var finalPath = Path.Combine(snapshotDir, ManifestFileName);
        var tempPath = Path.Combine(snapshotDir, $".{ManifestFileName}.tmp-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, JsonOptions));
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            HelperFtp.TryDeleteFile(tempPath);
            throw;
        }
    }

    private static string BuildUniqueLocalRelativePath(string groupFolder, string remoteRelative, HashSet<string> usedPaths)
    {
        var segments = remoteRelative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safeSegments = new string[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            safeSegments[i] = HelperFtp.SanitizeWindowsSegment(segments[i], "item", maxLength: 120);
        }

        var candidate = groupFolder + "/" + string.Join('/', safeSegments);
        if (usedPaths.Add(candidate.Normalize()))
        {
            return candidate;
        }

        var last = safeSegments[^1];
        var ext = Path.GetExtension(last);
        var stem = ext.Length > 0 ? last[..^ext.Length] : last;
        for (var n = 2; n < 10_000; n++)
        {
            safeSegments[^1] = $"{stem} ({n}){ext}";
            candidate = groupFolder + "/" + string.Join('/', safeSegments);
            if (usedPaths.Add(candidate.Normalize()))
            {
                return candidate;
            }
        }

        safeSegments[^1] = $"{stem} ({Guid.NewGuid():N}){ext}";
        candidate = groupFolder + "/" + string.Join('/', safeSegments);
        usedPaths.Add(candidate.Normalize());
        return candidate;
    }

    private static void ValidateRemoteRestorePath(BackupGroup group, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)
            || !remotePath.StartsWith('/')
            || remotePath.Contains('\\')
            || remotePath.Contains('\0')
            || remotePath.Any(c => c < 0x20))
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.UnsafeRestorePath", remotePath ?? string.Empty));
        }

        var segments = remotePath.Split('/');
        // Phần tử đầu là rỗng vì bắt đầu bằng '/'; mọi phần tử sau không được là "", "." hay "..".
        for (var i = 1; i < segments.Length; i++)
        {
            if (string.IsNullOrEmpty(segments[i]) || segments[i] is "." or "..")
            {
                throw new InvalidDataException(Loc.F("ConsoleBackup.Error.UnsafeRestorePath", remotePath));
            }
        }

        if (!GroupRoots.TryGetValue(group, out var allowedRoots))
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.UnsafeRestorePath", remotePath));
        }

        var underAllowedRoot = allowedRoots.Any(r => remotePath.StartsWith(r + "/", StringComparison.Ordinal));
        if (!underAllowedRoot)
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.UnsafeRestorePath", remotePath));
        }
    }

    private static string ResolveSafeLocalPath(string snapshotFolder, string snapshotRootWithSeparator, string localRelative)
    {
        if (string.IsNullOrWhiteSpace(localRelative)
            || localRelative.StartsWith('/')
            || localRelative.StartsWith('\\')
            || localRelative.Contains('\0'))
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.UnsafeRestorePath", localRelative ?? string.Empty));
        }

        var combined = Path.GetFullPath(Path.Combine(snapshotFolder, localRelative.Replace('/', Path.DirectorySeparatorChar)));
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(snapshotRootWithSeparator, cmp))
        {
            throw new InvalidDataException(Loc.F("ConsoleBackup.Error.UnsafeRestorePath", localRelative));
        }

        return combined;
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed record DownloadWorkItem(BackupGroup Group, string RemotePath, string LocalRelativePath, long Size);

    private sealed record BackupFileManifestItem(BackupGroup Group, string RemotePath, string LocalPath, long Size);

    private sealed record SkippedManifestItem(BackupGroup Group, string RemotePath, string Reason);

    private sealed record ConsoleBackupManifest(
        int Format,
        bool Complete,
        string Status,
        DateTime CreatedUtc,
        string ConsoleHost,
        string Firmware,
        IReadOnlyList<BackupGroup> Groups,
        long Size,
        long Files,
        IReadOnlyList<BackupFileManifestItem> Entries,
        IReadOnlyList<SkippedManifestItem> Skipped);
}
