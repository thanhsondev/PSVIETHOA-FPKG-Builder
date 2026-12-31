using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Đọc nhanh mọi đường dẫn người dùng thả vào trang Cài đặt mà không sửa đổi hay khoá nguồn.</summary>
public static class IntakeScanner
{
    private const int MaxFolderScanDepth = 2;
    private const int MaxEntriesPerShallowLevel = 512;
    private const long MaxIconBytes = 16L * 1024 * 1024;

    private static readonly IntakeAction[] PackageActions = [IntakeAction.Install];
    private static readonly IntakeAction[] GameActions = [IntakeAction.BuildAndInstall, IntakeAction.CopyGame];
    private static readonly IntakeAction[] ArchiveWithPackagesActions = [IntakeAction.Install, IntakeAction.UnpackToConsole, IntakeAction.CopyFile];
    private static readonly IntakeAction[] ArchiveNoPackagesActions = [IntakeAction.UnpackToConsole, IntakeAction.CopyFile];
    private static readonly IntakeAction[] CopyOnlyActions = [IntakeAction.CopyFile];

    /// <summary>
    /// Phân loại danh sách đường dẫn thành các <see cref="IntakeItem"/> kèm hành động hợp lệ (đề xuất đầu tiên).
    /// Thư mục lớn trả về ngay với <see cref="IntakeItem.Size"/> = null để đếm dung lượng trong nền.
    /// </summary>
    public static Task<IReadOnlyList<IntakeItem>> InspectAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Task.Run<IReadOnlyList<IntakeItem>>(() => InspectCore(paths, ct), ct);
    }

    /// <summary>Đọc lại một mục kho lưu trữ sau khi người dùng cung cấp mật khẩu (hoặc bảng mã dự phòng).</summary>
    public static Task<IntakeItem> ReinspectArchiveAsync(IntakeItem item, string password, Encoding? fallbackEncoding = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Task.Run(() => InspectArchiveFile(item.Path, password, fallbackEncoding, ct), ct);
    }

    /// <summary>Đếm tổng dung lượng và số tệp của một mục thư mục (hoặc ảnh/tệp) trong nền, hỗ trợ huỷ giữa chừng.</summary>
    public static Task<IntakeSizeResult> MeasureSizeAsync(IntakeItem item, IProgress<IntakeSizeProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Task.Run(() => MeasureSizeCore(item, progress, ct), ct);
    }

    private static IReadOnlyList<IntakeItem> InspectCore(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var grouped = ArchiveInspector.GroupDroppedPaths(paths);
        var items = new List<IntakeItem>(grouped.Count);

        foreach (var (path, volumes) in grouped)
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(path))
            {
                items.Add(InspectFile(path, volumes, ct));
            }
            else if (Directory.Exists(path))
            {
                items.AddRange(InspectDirectory(path, ct));
            }
            else
            {
                items.Add(new IntakeItem(
                    IntakeKind.File,
                    path,
                    path,
                    Path.GetFileName(path),
                    string.Empty,
                    string.Empty,
                    Platform: null,
                    Icon: null,
                    Size: null,
                    UnpackedSize: null,
                    Actions: [],
                    SuggestedFolderName: string.Empty,
                    Package: null,
                    Archive: null,
                    Error: Loc.F("Intake.Error.PathMissing", path)));
            }
        }

        return items;
    }

    private static IntakeItem InspectFile(string path, ArchiveVolumeSet? volumes, CancellationToken ct)
    {
        // 1. Gói PS4 / PS5 (.pkg / .fpkg)
        if (ArchiveInspector.IsPackageFileName(path))
        {
            return InspectPackageFile(path, ct);
        }

        // 2. Ảnh đĩa game (.exfat, .ffpkg, .ffpfs, .ffpfsc)
        if (SourceLocator.HasImageExtension(path) || SourceLocator.Detect(path) is SourceKind.ExFatImage or SourceKind.UfsImage)
        {
            return InspectDiskImage(path, ct);
        }

        // 3. Kho lưu trữ (.zip, .7z, .rar, .tar.*, .gz, .xz, .bz2, .zst và tập chia phần)
        if (volumes is not null || ArchiveInspector.IsArchivePath(path))
        {
            return InspectArchiveFile(path, password: null, fallbackEncoding: null, ct);
        }

        // 4. Mọi tệp thông thường khác
        long? size = null;
        string? error = null;
        try
        {
            size = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = Loc.F("Intake.Error.Unreadable", path, ex.Message);
        }

        var name = Path.GetFileName(path);
        return new IntakeItem(
            IntakeKind.File,
            path,
            path,
            name,
            string.Empty,
            string.Empty,
            Platform: null,
            Icon: null,
            Size: size,
            UnpackedSize: null,
            Actions: error is null ? CopyOnlyActions : [],
            SuggestedFolderName: Path.GetFileNameWithoutExtension(name),
            Package: null,
            Archive: null,
            Error: error);
    }

    private static IntakeItem InspectPackageFile(string path, CancellationToken ct)
    {
        try
        {
            var pkg = PkgProbe.Read(path, ct);
            return new IntakeItem(
                IntakeKind.Package,
                pkg.Path,
                pkg.Path,
                pkg.DisplayName,
                pkg.TitleId,
                pkg.Version,
                pkg.Platform,
                pkg.Icon,
                pkg.Size,
                UnpackedSize: null,
                Actions: PackageActions,
                SuggestedFolderName: GameFolderName.For(pkg.Title, pkg.TitleId),
                Package: pkg,
                Archive: null,
                Error: null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            long? size = null;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch
            {
            }

            return new IntakeItem(
                IntakeKind.Package,
                path,
                path,
                Path.GetFileName(path),
                string.Empty,
                string.Empty,
                Platform: null,
                Icon: null,
                Size: size,
                UnpackedSize: null,
                Actions: [],
                SuggestedFolderName: string.Empty,
                Package: null,
                Archive: null,
                Error: ex.Message);
        }
    }

    private static IntakeItem InspectDiskImage(string path, CancellationToken ct)
    {
        long? size = null;
        try
        {
            size = new FileInfo(path).Length;
        }
        catch
        {
        }

        try
        {
            var meta = MetadataReader.Read(path, ct);
            var title = !string.IsNullOrWhiteSpace(meta.Title) ? meta.Title.Trim() : Path.GetFileNameWithoutExtension(path);
            var titleId = meta.TitleId?.Trim() ?? string.Empty;
            var version = meta.Version?.Trim() ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(path);
            var folderName = PickGameFolderName(stem, title, titleId);

            return new IntakeItem(
                IntakeKind.DiskImage,
                path,
                path,
                title,
                titleId,
                version,
                SavePlatform.Ps5,
                meta.IconBytes,
                size,
                UnpackedSize: null,
                Actions: GameActions,
                SuggestedFolderName: folderName,
                Package: null,
                Archive: null,
                Error: null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new IntakeItem(
                IntakeKind.DiskImage,
                path,
                path,
                Path.GetFileName(path),
                string.Empty,
                string.Empty,
                SavePlatform.Ps5,
                Icon: null,
                Size: size,
                UnpackedSize: null,
                Actions: GameActions,
                SuggestedFolderName: GameFolderName.Safe(Path.GetFileNameWithoutExtension(path)),
                Package: null,
                Archive: null,
                Error: ex.Message);
        }
    }

    private static IntakeItem InspectArchiveFile(string path, string? password, Encoding? fallbackEncoding, CancellationToken ct)
    {
        try
        {
            var summary = ArchiveInspector.Inspect(path, password, fallbackEncoding, ct);
            var actions = summary.HasPackages ? ArchiveWithPackagesActions : ArchiveNoPackagesActions;

            var title = Path.GetFileName(summary.Path);
            var titleId = string.Empty;
            var version = string.Empty;
            SavePlatform? platform = null;
            byte[]? icon = null;

            if (summary.Packages.Count == 1 && summary.Packages[0].ProbedPackage is { } singlePkg)
            {
                title = singlePkg.DisplayName;
                titleId = singlePkg.TitleId;
                version = singlePkg.Version;
                platform = singlePkg.Platform;
                icon = singlePkg.Icon;
            }

            var folderName = !string.IsNullOrWhiteSpace(summary.SingleTopFolder)
                ? summary.SingleTopFolder
                : GameFolderName.Safe(ArchiveInspector.StripArchiveExtension(summary.Path));

            return new IntakeItem(
                IntakeKind.Archive,
                summary.Path,
                summary.Path,
                title,
                titleId,
                version,
                platform,
                icon,
                summary.ArchiveSize,
                summary.UnpackedSize,
                actions,
                folderName,
                Package: null,
                Archive: summary,
                Error: summary.MissingPartMessage);
        }
        catch (ArchivePasswordException)
        {
            // Khi gọi ReinspectArchiveAsync với mật khẩu sai, để ngoại lệ nổi ra cho UI báo đúng lỗi mật khẩu.
            if (password is not null)
            {
                throw;
            }

            var volumes = ArchiveInspector.ResolveVolumes(path);
            var size = volumes.VolumePaths.Where(File.Exists).Sum(v => new FileInfo(v).Length);
            var summary = new ArchiveSummary(
                volumes.PrimaryPath, volumes.Format, volumes.VolumePaths, size,
                UnpackedSize: null, EntryCount: null, NeedsPassword: true, IsEncrypted: true, IsSolid: false,
                SingleTopFolder: null, LooksLikeGameDump: false, Packages: [], MissingPartMessage: null);
            return new IntakeItem(
                IntakeKind.Archive,
                volumes.PrimaryPath,
                volumes.PrimaryPath,
                Path.GetFileName(volumes.PrimaryPath),
                string.Empty,
                string.Empty,
                Platform: null,
                Icon: null,
                size,
                UnpackedSize: null,
                ArchiveNoPackagesActions,
                GameFolderName.Safe(ArchiveInspector.StripArchiveExtension(volumes.PrimaryPath)),
                Package: null,
                Archive: summary,
                Error: null);
        }
        catch (Exception ex) when (ex is ArchiveCorruptException or ArchiveUnsafePathException or IOException or UnauthorizedAccessException)
        {
            long? size = null;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch
            {
            }

            return new IntakeItem(
                IntakeKind.Archive,
                path,
                path,
                Path.GetFileName(path),
                string.Empty,
                string.Empty,
                Platform: null,
                Icon: null,
                size,
                UnpackedSize: null,
                Actions: CopyOnlyActions,
                SuggestedFolderName: GameFolderName.Safe(ArchiveInspector.StripArchiveExtension(path)),
                Package: null,
                Archive: null,
                Error: ex.Message);
        }
    }

    private static List<IntakeItem> InspectDirectory(string dirPath, CancellationToken ct)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(dirPath);

        // 1. Kiểm tra xem bản thân thư mục (hoặc sâu 1–2 cấp) có phải thư mục game / bản dump không.
        var gameFolders = FindGameFolders(trimmed, MaxFolderScanDepth, ct);
        if (gameFolders.Count > 0)
        {
            var result = new List<IntakeItem>(gameFolders.Count);
            foreach (var gameDir in gameFolders)
            {
                ct.ThrowIfCancellationRequested();
                var displaySource = gameFolders.Count == 1 ? trimmed : gameDir;
                result.Add(InspectGameFolder(displaySource, gameDir, ct));
            }

            return result;
        }

        // 2. Kiểm tra xem thư mục có chứa các gói .pkg / .fpkg không (tối đa sâu 2 cấp, nhanh, không duyệt 100.000 tệp).
        var pkgFiles = FindPackageFilesShallow(trimmed, MaxFolderScanDepth, ct);
        if (pkgFiles.Count > 0)
        {
            var probed = new List<IntakeItem>(pkgFiles.Count);
            var validPackages = new List<InstallPackage>();
            var invalidItems = new List<IntakeItem>();

            foreach (var pkgPath in pkgFiles)
            {
                ct.ThrowIfCancellationRequested();
                var item = InspectPackageFile(pkgPath, ct);
                if (item.Package is not null)
                {
                    validPackages.Add(item.Package);
                }
                else
                {
                    invalidItems.Add(item);
                }
            }

            foreach (var pkg in PkgProbe.Order(validPackages))
            {
                probed.Add(new IntakeItem(
                    IntakeKind.Package,
                    pkg.Path,
                    pkg.Path,
                    pkg.DisplayName,
                    pkg.TitleId,
                    pkg.Version,
                    pkg.Platform,
                    pkg.Icon,
                    pkg.Size,
                    UnpackedSize: null,
                    Actions: PackageActions,
                    SuggestedFolderName: GameFolderName.For(pkg.Title, pkg.TitleId),
                    Package: pkg,
                    Archive: null,
                    Error: null));
            }

            probed.AddRange(invalidItems);
            return probed;
        }

        // 3. Thư mục thông thường khác -> chép lên PS5 (dung lượng đếm trong nền).
        var leaf = Path.GetFileName(trimmed);
        return
        [
            new IntakeItem(
                IntakeKind.Folder,
                trimmed,
                trimmed,
                leaf,
                string.Empty,
                string.Empty,
                Platform: null,
                Icon: null,
                Size: null,
                UnpackedSize: null,
                Actions: CopyOnlyActions,
                SuggestedFolderName: leaf,
                Package: null,
                Archive: null,
                Error: null),
        ];
    }

    private static IntakeItem InspectGameFolder(string droppedPath, string gameRoot, CancellationToken ct)
    {
        var sceSys = Path.Combine(gameRoot, "sce_sys");
        var paramJson = Path.Combine(sceSys, "param.json");
        var paramSfo = Path.Combine(sceSys, "param.sfo");

        string title = string.Empty;
        string titleId = string.Empty;
        string version = string.Empty;
        SavePlatform platform = SavePlatform.Ps5;
        byte[]? icon = null;

        if (File.Exists(paramJson))
        {
            platform = SavePlatform.Ps5;
            try
            {
                var meta = MetadataReader.Read(gameRoot, ct);
                title = meta.Title?.Trim() ?? string.Empty;
                titleId = meta.TitleId?.Trim() ?? string.Empty;
                version = meta.Version?.Trim() ?? string.Empty;
                icon = ReadIconFileSafe(meta.IconPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
        else if (File.Exists(paramSfo))
        {
            platform = SavePlatform.Ps4;
            try
            {
                var sfo = Ps4SfoDocument.Parse(File.ReadAllBytes(paramSfo));
                title = sfo["TITLE"]?.Display.Trim() ?? string.Empty;
                titleId = sfo["TITLE_ID"]?.Display.Trim() ?? string.Empty;
                version = (sfo["APP_VER"] ?? sfo["VERSION"])?.Display.Trim() ?? string.Empty;
                icon = ReadIconFileSafe(Path.Combine(sceSys, "icon0.png"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var leaf = Path.GetFileName(gameRoot);
        if (string.IsNullOrEmpty(title))
        {
            title = leaf;
        }

        var suggestedFolder = PickGameFolderName(leaf, title, titleId);
        return new IntakeItem(
            IntakeKind.GameFolder,
            droppedPath,
            gameRoot,
            title,
            titleId,
            version,
            platform,
            icon,
            Size: null,
            UnpackedSize: null,
            Actions: GameActions,
            SuggestedFolderName: suggestedFolder,
            Package: null,
            Archive: null,
            Error: null);
    }

    private static List<string> FindGameFolders(string root, int maxDepth, CancellationToken ct)
    {
        if (IsGameRootDirectory(root))
        {
            return [root];
        }

        var found = new List<string>();
        var currentLevel = new List<string> { root };

        for (var depth = 1; depth <= maxDepth && currentLevel.Count > 0; depth++)
        {
            var nextLevel = new List<string>();
            foreach (var dir in currentLevel)
            {
                ct.ThrowIfCancellationRequested();
                var count = 0;
                IEnumerable<string> subdirs;
                try
                {
                    subdirs = Directory.EnumerateDirectories(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var sub in subdirs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (++count > MaxEntriesPerShallowLevel)
                    {
                        break;
                    }

                    var name = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(name) || JunkFileFinder.IsJunkDirectoryName(name) || ArchiveInspector.IsJunkFileName(name))
                    {
                        continue;
                    }

                    if (IsReparsePointSafe(sub))
                    {
                        continue;
                    }

                    if (IsGameRootDirectory(sub))
                    {
                        found.Add(sub);
                    }
                    else if (depth < maxDepth)
                    {
                        nextLevel.Add(sub);
                    }
                }
            }

            if (found.Count > 0)
            {
                return found;
            }

            currentLevel = nextLevel;
        }

        return found;
    }

    private static bool IsGameRootDirectory(string dir)
    {
        var sceSys = Path.Combine(dir, "sce_sys");
        if (!Directory.Exists(sceSys))
        {
            return false;
        }

        return File.Exists(Path.Combine(sceSys, "param.json"))
            || File.Exists(Path.Combine(sceSys, "param.sfo"));
    }

    private static List<string> FindPackageFilesShallow(string root, int maxDepth, CancellationToken ct)
    {
        var packages = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();
            var scanned = 0;

            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (++scanned > MaxEntriesPerShallowLevel)
                {
                    break;
                }

                var name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name) || ArchiveInspector.IsJunkFileName(name) || JunkFileFinder.IsJunkDirectoryName(name))
                {
                    continue;
                }

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                if (attrs.HasFlag(FileAttributes.Directory))
                {
                    if (depth < maxDepth)
                    {
                        queue.Enqueue((entry, depth + 1));
                    }
                }
                else if (ArchiveInspector.IsPackageFileName(name))
                {
                    packages.Add(entry);
                }
            }
        }

        return packages;
    }

    private static IntakeSizeResult MeasureSizeCore(IntakeItem item, IProgress<IntakeSizeProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (item.Kind == IntakeKind.Archive && item.Archive is { VolumePaths.Count: > 0 } archive)
        {
            long bytes = 0;
            foreach (var vol in archive.VolumePaths)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(vol))
                {
                    bytes += new FileInfo(vol).Length;
                }
            }

            progress?.Report(new IntakeSizeProgress(bytes, archive.VolumePaths.Count, 0));
            return new IntakeSizeResult(bytes, archive.VolumePaths.Count, 0, sw.Elapsed);
        }

        if (item.Kind is IntakeKind.Package or IntakeKind.DiskImage or IntakeKind.File)
        {
            var bytes = File.Exists(item.Path) ? new FileInfo(item.Path).Length : 0;
            progress?.Report(new IntakeSizeProgress(bytes, 1, 0));
            return new IntakeSizeResult(bytes, 1, 0, sw.Elapsed);
        }

        // Thư mục / bản dump (có thể tới 100.000 tệp): dùng FolderScanner.Scan khi không cần báo tiến độ liên tục,
        // hoặc duyệt song song với tiết lưu báo cáo tiến độ ~10 lần/giây và hỗ trợ huỷ tức thì.
        var targetDir = item.ResolvedPath;
        if (!Directory.Exists(targetDir))
        {
            return new IntakeSizeResult(0, 0, 0, sw.Elapsed);
        }

        if (progress is null)
        {
            var stats = FolderScanner.Scan(targetDir, ct);
            return new IntakeSizeResult(stats.TotalBytes, stats.FileCount, stats.DirectoryCount, sw.Elapsed);
        }

        long files = 0, dirs = 0, totalBytes = 0;
        long lastReportTicks = 0;
        var minInterval = Stopwatch.Frequency / 10;

        void Report(bool force)
        {
            var now = Stopwatch.GetTimestamp();
            if (!force && now - Volatile.Read(ref lastReportTicks) < minInterval)
            {
                return;
            }

            Volatile.Write(ref lastReportTicks, now);
            progress.Report(new IntakeSizeProgress(
                Interlocked.Read(ref totalBytes),
                Interlocked.Read(ref files),
                Interlocked.Read(ref dirs)));
        }

        var shallow = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };
        var recursive = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        var subdirs = new List<string>();
        foreach (var entry in new FileSystemEnumerable<(bool IsDir, long Len, string? Path)>(
                     targetDir,
                     (ref FileSystemEntry e) => (e.IsDirectory, e.IsDirectory ? 0 : e.Length, e.IsDirectory ? e.ToFullPath() : null),
                     shallow))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.IsDir)
            {
                Interlocked.Increment(ref dirs);
                if (entry.Path is not null)
                {
                    subdirs.Add(entry.Path);
                }
            }
            else
            {
                Interlocked.Increment(ref files);
                Interlocked.Add(ref totalBytes, entry.Len);
            }
        }

        Report(force: false);

        if (subdirs.Count > 0)
        {
            var po = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                CancellationToken = ct,
            };

            Parallel.ForEach(subdirs, po, sub =>
            {
                long lf = 0, ld = 0, lb = 0;
                foreach (var entry in new FileSystemEnumerable<(bool IsDir, long Len)>(
                             sub,
                             (ref FileSystemEntry e) => (e.IsDirectory, e.IsDirectory ? 0 : e.Length),
                             recursive))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsDir)
                    {
                        ld++;
                    }
                    else
                    {
                        lf++;
                        lb += entry.Len;
                    }

                    if ((lf + ld) % 512 == 0)
                    {
                        Interlocked.Add(ref files, lf);
                        Interlocked.Add(ref dirs, ld);
                        Interlocked.Add(ref totalBytes, lb);
                        lf = ld = lb = 0;
                        Report(force: false);
                    }
                }

                if (lf > 0 || ld > 0 || lb > 0)
                {
                    Interlocked.Add(ref files, lf);
                    Interlocked.Add(ref dirs, ld);
                    Interlocked.Add(ref totalBytes, lb);
                    Report(force: false);
                }
            });
        }

        Report(force: true);
        return new IntakeSizeResult(totalBytes, files, dirs, sw.Elapsed);
    }

    private static byte[]? ReadIconFileSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var fi = new FileInfo(path);
            if (fi.Length <= 0 || fi.Length > MaxIconBytes)
            {
                return null;
            }

            return File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsReparsePointSafe(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }

    private static string PickGameFolderName(string fallbackLeaf, string? title, string? titleId)
    {
        var cleanLeaf = GameFolderName.Safe(fallbackLeaf);
        if (!string.IsNullOrEmpty(cleanLeaf))
        {
            return cleanLeaf;
        }

        var fromMeta = GameFolderName.For(title, titleId);
        return string.IsNullOrEmpty(fromMeta) ? "game" : fromMeta;
    }
}
