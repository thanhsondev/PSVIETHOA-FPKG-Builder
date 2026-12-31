using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Quy ước đường dẫn đích trên PS5 cho game (homebrew/&lt;tên thư mục&gt;) và tệp khác.</summary>
public static class IntakeDestinations
{
    /// <summary>Thư mục homebrew mặc định trên bộ nhớ trong PS5.</summary>
    public const string DefaultHomebrewRoot = "/data/homebrew";

    /// <summary>Thư mục homebrew gốc trên ổ người dùng chọn (null hoặc ổ trong → <see cref="DefaultHomebrewRoot"/>).</summary>
    public static string GameHomebrewRoot(ConsoleVolume? volume)
    {
        if (volume is null || volume.Kind == VolumeKind.Internal)
        {
            return DefaultHomebrewRoot;
        }

        var norm = ConsoleFilesProtocol.NormalizeRemotePath(volume.Path);
        if (norm is "/" or "/user" or "/data")
        {
            return DefaultHomebrewRoot;
        }

        return ConsoleFilesProtocol.CombineRemote(norm, "homebrew");
    }

    /// <summary>Đường dẫn đích đầy đủ cho một bản game trên ổ đã chọn: &lt;ổ&gt;/homebrew/&lt;tên thư mục&gt;.</summary>
    public static string GameDestination(ConsoleVolume? volume, IntakeItem item, string? folderName = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var root = GameHomebrewRoot(volume);
        var chosen = string.IsNullOrWhiteSpace(folderName) ? item.SuggestedFolderName : folderName;
        var clean = SanitizeFolderSegment(chosen);
        return ConsoleFilesProtocol.CombineRemote(root, clean);
    }

    internal static string SanitizeFolderSegment(string? name)
    {
        var safe = GameFolderName.Safe(name);
        if (string.IsNullOrWhiteSpace(safe) || safe is "." or "..")
        {
            return "game";
        }

        return safe.Replace('/', '_').Replace('\\', '_');
    }
}

/// <summary>Kiểm tra dung lượng cần và dung lượng trống trên PS5 hoặc ổ tạm trước khi bắt đầu thao tác.</summary>
public static class IntakeSpace
{
    /// <summary>Kiểm tra dung lượng trống trên PS5 tại thư mục đích (dùng FS_STAT, dự phòng VOLUMES).</summary>
    public static async Task<IntakeSpaceCheck> CheckConsoleAsync(ConsoleLink link, string remoteFolder, long neededBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(remoteFolder);
        neededBytes = Math.Max(0, neededBytes);

        await link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var files = new ConsoleFiles(link);
        long free = -1;

        try
        {
            var stat = await files.StatFileSystemAsync(norm, ct).ConfigureAwait(false);
            free = stat.FreeBytes;
        }
        catch (Exception ex) when (ex is HelperException or IOException)
        {
            try
            {
                var volumes = await link.Client.VolumesAsync(ct).ConfigureAwait(false);
                var matched = MatchVolume(volumes, norm);
                if (matched is not null)
                {
                    free = matched.Free;
                }
            }
            catch (Exception vex) when (vex is HelperException or IOException)
            {
            }
        }

        return BuildCheck(norm, neededBytes, free, isTemp: false);
    }

    /// <summary>Kiểm tra dung lượng trống trên PS5 cho việc cài một gói (cỡ gói × 1.2 + 2 GiB).</summary>
    public static async Task<IntakeSpaceCheck> CheckConsoleForPackageAsync(ConsoleLink link, InstallPackage package, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(package);

        await link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var needed = (long)(package.Size * 1.2) + (2L << 30);
        long free = -1;
        var target = "/user";

        try
        {
            var volumes = await link.Client.VolumesAsync(ct).ConfigureAwait(false);
            var disks = volumes
                .Where(v => v.Total > 0 && (v.Kind is VolumeKind.Internal or VolumeKind.M2
                    || (package.Platform == SavePlatform.Ps4 && v.Kind == VolumeKind.Extended)))
                .ToList();
            var best = disks.OrderByDescending(v => v.Free).FirstOrDefault();
            if (best is not null)
            {
                free = best.Free;
                target = best.Path;
            }
        }
        catch (Exception ex) when (ex is HelperException or IOException)
        {
        }

        return BuildCheck(target, needed, free, isTemp: false);
    }

    /// <summary>Kiểm tra dung lượng trống trên ổ tạm của máy tính trước khi giải nén tạm gói bị nén.</summary>
    public static IntakeSpaceCheck CheckLocalTemp(long neededBytes, string? tempFolder = null)
    {
        neededBytes = Math.Max(0, neededBytes);
        var dir = ArchivePackageSession.ResolveTempBase(tempFolder);
        var probe = DiskSpaceAdvisor.Probe(dir);
        if (probe is null)
        {
            return BuildCheck(dir, neededBytes, free: -1, isTemp: true);
        }

        return BuildCheck(probe.MountPoint, neededBytes, probe.FreeBytes, isTemp: true);
    }

    private static ConsoleVolume? MatchVolume(IReadOnlyList<ConsoleVolume> volumes, string remotePath)
    {
        ConsoleVolume? best = null;
        foreach (var v in volumes)
        {
            if (v.Total <= 0)
            {
                continue;
            }

            if (remotePath.Equals(v.Path, StringComparison.Ordinal)
                || remotePath.StartsWith(v.Path.TrimEnd('/') + "/", StringComparison.Ordinal))
            {
                if (best is null || v.Path.Length > best.Path.Length)
                {
                    best = v;
                }
            }
        }

        if (best is not null)
        {
            return best;
        }

        // /data chia sẻ phân vùng bộ nhớ trong với /user.
        if (remotePath.Equals("/data", StringComparison.Ordinal) || remotePath.StartsWith("/data/", StringComparison.Ordinal))
        {
            return volumes.FirstOrDefault(v => v.Kind == VolumeKind.Internal);
        }

        return null;
    }

    private static IntakeSpaceCheck BuildCheck(string target, long needed, long free, bool isTemp)
    {
        if (free < 0)
        {
            return new IntakeSpaceCheck(
                target,
                needed,
                free,
                Sufficient: true,
                Loc.F("Intake.Space.Unknown", target, Formatters.Size(needed)));
        }

        var sufficient = free >= needed;
        string summary;
        if (isTemp)
        {
            summary = sufficient
                ? Loc.F("Intake.Space.TempOk", target, Formatters.Size(needed), Formatters.Size(free))
                : Loc.F("Intake.Space.TempLow", target, Formatters.Size(needed), Formatters.Size(free), Formatters.Size(needed - free));
        }
        else
        {
            summary = sufficient
                ? Loc.F("Intake.Space.Ok", target, Formatters.Size(needed), Formatters.Size(free))
                : Loc.F("Intake.Space.Low", target, Formatters.Size(needed), Formatters.Size(free), Formatters.Size(needed - free));
        }

        return new IntakeSpaceCheck(target, needed, free, sufficient, summary);
    }
}

/// <summary>Thực thi các hành động của trang Cài đặt hợp nhất: chép game, chép tệp/thư mục, giải nén kho lên PS5, cài gói từ kho.</summary>
public static class IntakeExecutor
{
    /// <summary>Chép thư mục game hoặc ảnh đĩa game (.exfat/.ffpkg/.ffpfs/.ffpfsc) vào &lt;ổ&gt;/homebrew/&lt;tên thư mục&gt; trên PS5.</summary>
    public static async Task<FileJobResult> CopyGameAsync(
        ConsoleFiles files,
        IntakeItem item,
        ConsoleVolume? volume,
        ConflictChoice onConflict,
        string? folderName = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(item);

        if (item.Kind is not (IntakeKind.GameFolder or IntakeKind.DiskImage))
        {
            throw new InvalidOperationException(Loc.F("Intake.Error.UnsupportedAction", item.DisplayName));
        }

        var homebrewRoot = IntakeDestinations.GameHomebrewRoot(volume);
        await files.CreateFolderAsync(homebrewRoot, ct).ConfigureAwait(false);

        var targetDir = IntakeDestinations.GameDestination(volume, item, folderName);
        if (onConflict == ConflictChoice.KeepBoth && await files.StatAsync(targetDir, ct).ConfigureAwait(false) is not null)
        {
            targetDir = await PickUniqueGameFolderAsync(files, homebrewRoot, Path.GetFileName(targetDir), ct).ConfigureAwait(false);
        }

        if (item.Kind == IntakeKind.GameFolder)
        {
            return await files.UploadDirectoryContentsAsync(item.ResolvedPath, targetDir, onConflict, progress, ct).ConfigureAwait(false);
        }

        // Ảnh đĩa game (.exfat / .ffpkg / .ffpfs / .ffpfsc)
        await files.CreateFolderAsync(targetDir, ct).ConfigureAwait(false);
        return await files.UploadAsync([item.Path], targetDir, onConflict, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Chép tệp, thư mục hoặc nguyên bản kho lưu trữ (gồm mọi phần chia nhỏ) vào thư mục người dùng chọn trên PS5.</summary>
    public static async Task<FileJobResult> CopyToConsoleAsync(
        ConsoleFiles files,
        IntakeItem item,
        string toFolder,
        ConflictChoice onConflict,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(item);

        var dest = ConsoleFilesProtocol.NormalizeRemotePath(toFolder);
        await files.CreateFolderAsync(dest, ct).ConfigureAwait(false);

        IReadOnlyList<string> localPaths = item.Kind == IntakeKind.Archive && item.Archive is { VolumePaths.Count: > 0 }
            ? item.Archive.VolumePaths
            : [item.Path];

        return await files.UploadAsync(localPaths, dest, onConflict, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Giải nén trực tiếp một mục kho lưu trữ lên thư mục đích trên PS5.</summary>
    public static Task<FileJobResult> UnpackArchiveAsync(
        ConsoleFiles files,
        IntakeItem item,
        string toFolder,
        ConflictChoice onConflict,
        ArchiveUnpackOptions? options = null,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(item);

        if (item.Kind != IntakeKind.Archive)
        {
            throw new InvalidOperationException(Loc.F("Intake.Error.UnsupportedAction", item.DisplayName));
        }

        return ArchiveUnpacker.UnpackToConsoleAsync(files, item.Path, toFolder, onConflict, options, progress, ct);
    }

    /// <summary>
    /// Cài toàn bộ gói bên trong kho lưu trữ lên PS5 theo đúng thứ tự; gói bị nén được giải nén từng gói một và xoá ngay sau khi xong hoặc huỷ.
    /// </summary>
    public static async Task<IReadOnlyList<InstallOutcome>> InstallArchiveAsync(
        ConsoleLink link,
        PkgInstaller installer,
        string archivePath,
        ArchiveInstallOptions? options = null,
        IProgress<ArchiveInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ct.ThrowIfCancellationRequested();

        options ??= new ArchiveInstallOptions();
        ArchivePackageSession.CleanupOrphanedTemp(options.TempFolder);

        var summary = await ArchiveInspector.InspectAllAsync(archivePath, options.Password, options.FallbackEncoding, ct).ConfigureAwait(false);
        if (summary.MissingPartMessage is not null)
        {
            throw new ArchiveCorruptException(summary.MissingPartMessage);
        }

        if (summary.NeedsPassword)
        {
            throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordRequired"), passwordWasProvided: false);
        }

        if (summary.Packages.Count == 0)
        {
            throw new ArchiveCorruptException(Loc.T("Archive.Error.NoPackages"));
        }

        // Sắp xếp gói đã đọc sẵn metadata theo PkgProbe.Order; các gói nén giữ nguyên thứ tự gốc.
        var orderedEntries = OrderArchivePackageEntries(summary.Packages);
        var outcomes = new List<InstallOutcome>(orderedEntries.Count);

        for (var i = 0; i < orderedEntries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = orderedEntries[i];
            var idx = i;

            IProgress<ArchiveExtractProgress>? extractProgress = progress is null
                ? null
                : new Progress<ArchiveExtractProgress>(ep =>
                    progress.Report(new ArchiveInstallProgress(idx, orderedEntries.Count, entry.EntryPath, ArchiveInstallStage.Staging, ep, null)));

            using var prepared = await ArchivePackageSession.PrepareAsync(
                archivePath, entry, options.Password, options.TempFolder, options.FallbackEncoding, extractProgress, ct).ConfigureAwait(false);

            IProgress<InstallProgress>? installProgress = progress is null
                ? null
                : new Progress<InstallProgress>(ip =>
                    progress.Report(new ArchiveInstallProgress(idx, orderedEntries.Count, entry.EntryPath, ArchiveInstallStage.Installing, null, ip)));

            var outcome = await installer.InstallAsync(link, prepared.Package, installProgress, ct).ConfigureAwait(false);
            outcomes.Add(outcome);
        }

        return outcomes;
    }

    private static List<ArchivePackageEntry> OrderArchivePackageEntries(IReadOnlyList<ArchivePackageEntry> entries)
    {
        var probed = entries.Where(e => e.ProbedPackage is not null).ToList();
        if (probed.Count <= 1)
        {
            return [.. entries];
        }

        var orderedPkgs = PkgProbe.Order(probed.Select(e => e.ProbedPackage!));
        var byPkg = probed.ToDictionary(e => e.ProbedPackage!);
        var result = orderedPkgs.Select(p => byPkg[p]).ToList();
        result.AddRange(entries.Where(e => e.ProbedPackage is null));
        return result;
    }

    private static async Task<string> PickUniqueGameFolderAsync(ConsoleFiles files, string homebrewRoot, string baseName, CancellationToken ct)
    {
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = ConsoleFilesProtocol.CombineRemote(homebrewRoot, $"{baseName} ({i})");
            if (await files.StatAsync(candidate, ct).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }

        return ConsoleFilesProtocol.CombineRemote(homebrewRoot, $"{baseName} ({Guid.NewGuid():N})");
    }
}
