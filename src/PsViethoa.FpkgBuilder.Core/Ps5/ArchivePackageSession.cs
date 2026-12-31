using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using SharpCompress.Archives;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Chuẩn bị các gói <see cref="InstallPackage"/> nằm trong kho lưu trữ để cài bằng <see cref="PkgInstaller"/>:
/// gói lưu không nén được đọc tại chỗ theo offset (không ghi ra đĩa); gói bị nén được giải nén tạm có kiểm tra dung lượng trống và tự dọn sạch.
/// </summary>
public static class ArchivePackageSession
{
    private const string TempSubfolderName = "psvh-intake-pkg";
    private const string LockFileName = ".lock";
    private static readonly ConcurrentDictionary<string, byte> ActiveSessionDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chuẩn bị một gói cụ thể trong kho lưu trữ. Trả về đối tượng dùng xong phải Dispose để xoá tệp tạm (nếu có).</summary>
    public static async Task<PreparedArchivePackage> PrepareAsync(
        string archivePath,
        ArchivePackageEntry entry,
        string? password = null,
        string? tempFolder = null,
        Encoding? fallbackEncoding = null,
        IProgress<ArchiveExtractProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();

        CleanupOrphanedTemp(tempFolder);

        var volumes = ArchiveInspector.ResolveVolumes(archivePath);
        if (volumes.Format == ArchiveFormat.Unknown)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", Path.GetFileName(archivePath)));
        }

        if (volumes.MissingParts.Count > 0)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.MissingPart", string.Join(", ", volumes.MissingParts)));
        }

        // 1. Gói lưu không nén & không mã hoá: đọc trực tiếp tại chỗ theo offset (không ghi gì ra đĩa).
        if (entry.IsStored && !entry.IsEncrypted)
        {
            if (entry.ProbedPackage is { ArchiveSource.Slices.Count: > 0 } cached)
            {
                return new PreparedArchivePackage(cached, entry, extractedToTemp: false, tempFilePath: null, cleanup: null);
            }

            var slicesMap = ArchiveInspector.TryLocateAllStoredSlices(volumes, fallbackEncoding);
            if (slicesMap is not null && slicesMap.TryGetValue(entry.EntryPath, out var slices))
            {
                var source = new ArchivePackageSource(volumes.PrimaryPath, entry.EntryPath, slices, tempFilePath: null, tempCleanup: null);
                using var sliceStream = new ArchiveSliceStream(slices);
                var mtime = new FileInfo(volumes.PrimaryPath).LastWriteTimeUtc;
                var pkg = PkgProbe.ReadFromSlice(entry.FileName, sliceStream, mtime, source, ct);
                return new PreparedArchivePackage(pkg, entry, extractedToTemp: false, tempFilePath: null, cleanup: null);
            }
        }

        // 2. Gói bị nén hoặc có mã hoá: kiểm tra chỗ trống ở thư mục tạm trước khi giải nén.
        var baseTemp = ResolveTempBase(tempFolder);
        if (entry.Size > 0)
        {
            var space = IntakeSpace.CheckLocalTemp(entry.Size, baseTemp);
            if (!space.Sufficient)
            {
                throw new ArchiveSpaceException(space.Target, space.NeededBytes, space.FreeBytes, space.Summary);
            }
        }

        return await ExtractEntryToTempAsync(volumes, entry, password, baseTemp, fallbackEncoding, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Chuẩn bị toàn bộ gói trong kho lưu trữ, đã sắp theo thứ tự cài của <see cref="PkgProbe.Order"/>.</summary>
    public static async Task<PreparedArchivePackageSet> PrepareAllAsync(
        string archivePath,
        string? password = null,
        string? tempFolder = null,
        Encoding? fallbackEncoding = null,
        IProgress<ArchiveExtractProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ct.ThrowIfCancellationRequested();

        CleanupOrphanedTemp(tempFolder);

        var summary = await ArchiveInspector.InspectAllAsync(archivePath, password, fallbackEncoding, ct).ConfigureAwait(false);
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

        // Kiểm tra tổng dung lượng ổ tạm trước nếu có nhiều gói bị nén cần giữ cùng lúc.
        var totalCompressedBytes = summary.Packages.Where(p => !p.IsStored || p.IsEncrypted).Sum(p => Math.Max(0, p.Size));
        if (totalCompressedBytes > 0)
        {
            var space = IntakeSpace.CheckLocalTemp(totalCompressedBytes, tempFolder);
            if (!space.Sufficient)
            {
                throw new ArchiveSpaceException(space.Target, space.NeededBytes, space.FreeBytes, space.Summary);
            }
        }

        var prepared = new List<PreparedArchivePackage>(summary.Packages.Count);
        try
        {
            foreach (var entry in summary.Packages)
            {
                ct.ThrowIfCancellationRequested();
                prepared.Add(await PrepareAsync(archivePath, entry, password, tempFolder, fallbackEncoding, progress, ct).ConfigureAwait(false));
            }

            // Sắp xếp lại theo thứ tự cài chuẩn của PkgProbe.Order (base → patch → addon).
            var orderedPkgs = PkgProbe.Order(prepared.Select(p => p.Package));
            var byPkg = prepared.ToDictionary(p => p.Package);
            var orderedPrepared = orderedPkgs.Select(pkg => byPkg[pkg]).ToList();
            return new PreparedArchivePackageSet(orderedPrepared);
        }
        catch
        {
            foreach (var item in prepared)
            {
                item.Dispose();
            }

            throw;
        }
    }

    /// <summary>Dọn các tệp gói tạm còn sót lại trong thư mục tạm do lần chạy trước bị tắt đột ngột. Trả về số mục đã xoá.</summary>
    public static int CleanupOrphanedTemp(string? tempFolder = null)
    {
        var stagingRoot = Path.Combine(ResolveTempBase(tempFolder), TempSubfolderName);
        if (!Directory.Exists(stagingRoot))
        {
            return 0;
        }

        var removed = 0;
        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(stagingRoot).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        foreach (var dir in dirs)
        {
            if (ActiveSessionDirs.ContainsKey(dir))
            {
                continue;
            }

            if (IsSessionStillAlive(dir))
            {
                continue;
            }

            if (TryDeleteDirectory(dir))
            {
                removed++;
            }
        }

        return removed;
    }

    internal static string ResolveTempBase(string? tempFolder) =>
        string.IsNullOrWhiteSpace(tempFolder) ? Path.GetTempPath() : Path.GetFullPath(tempFolder);

    internal static string StagingRootFor(string? tempFolder) =>
        Path.Combine(ResolveTempBase(tempFolder), TempSubfolderName);

    private static async Task<PreparedArchivePackage> ExtractEntryToTempAsync(
        ArchiveVolumeSet volumes,
        ArchivePackageEntry entry,
        string? password,
        string baseTemp,
        Encoding? fallbackEncoding,
        IProgress<ArchiveExtractProgress>? progress,
        CancellationToken ct)
    {
        var stagingRoot = Path.Combine(baseTemp, TempSubfolderName);
        Directory.CreateDirectory(stagingRoot);
        var sessionDir = Path.Combine(stagingRoot, $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sessionDir);
        ActiveSessionDirs[sessionDir] = 0;

        FileStream? lockStream = null;
        var safeFileName = MakeSafeTempFileName(entry.FileName);
        var tempFilePath = Path.Combine(sessionDir, safeFileName);
        var cleaned = 0;

        void Cleanup()
        {
            if (Interlocked.Exchange(ref cleaned, 1) != 0)
            {
                return;
            }

            try
            {
                lockStream?.Dispose();
                lockStream = null;
            }
            catch
            {
            }

            ActiveSessionDirs.TryRemove(sessionDir, out _);
            TryDeleteDirectory(sessionDir);
        }

        try
        {
            var lockPath = Path.Combine(sessionDir, LockFileName);
            lockStream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var pidBytes = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            await lockStream.WriteAsync(pidBytes, ct).ConfigureAwait(false);
            await lockStream.FlushAsync(ct).ConfigureAwait(false);

            await ExtractSingleEntryStreamToFileAsync(volumes, entry, password, fallbackEncoding, tempFilePath, progress, ct).ConfigureAwait(false);

            var probed = PkgProbe.Read(tempFilePath, ct);
            var source = new ArchivePackageSource(volumes.PrimaryPath, entry.EntryPath, slices: null, tempFilePath, Cleanup);
            var package = probed with
            {
                ArchivePath = volumes.PrimaryPath,
                ArchiveEntry = entry.EntryPath,
                ArchiveSource = source,
            };

            return new PreparedArchivePackage(package, entry, extractedToTemp: true, tempFilePath, Cleanup);
        }
        catch
        {
            Cleanup();
            throw;
        }
    }

    private static async Task ExtractSingleEntryStreamToFileAsync(
        ArchiveVolumeSet volumes,
        ArchivePackageEntry targetEntry,
        string? password,
        Encoding? fallbackEncoding,
        string destFile,
        IProgress<ArchiveExtractProgress>? progress,
        CancellationToken ct)
    {
        var passwordProvided = !string.IsNullOrEmpty(password);

        if (ArchiveInspector.IsSingleFileCompressedFormat(volumes.Format))
        {
            var (decoded, baseStream) = ArchiveInspector.OpenSingleCompressedStream(volumes);
            await using (baseStream.ConfigureAwait(false))
            await using (decoded.ConfigureAwait(false))
            {
                await CopyExactToTempFileAsync(
                    decoded, destFile, targetEntry.EntryPath, targetEntry.Size,
                    isEncrypted: false, passwordProvided: false, volumes.PrimaryPath, progress, ct).ConfigureAwait(false);
                if (volumes.Format == ArchiveFormat.GZip)
                {
                    await ArchiveInspector.CheckGzipSizeAsync(baseStream, new FileInfo(destFile).Length, targetEntry.EntryPath, ct).ConfigureAwait(false);
                }
            }

            return;
        }

        if (ArchiveInspector.IsCompressedTarFormat(volumes.Format))
        {
            var opts = ArchiveInspector.CreateReaderOptions(password, fallbackEncoding, leaveStreamOpen: false);
            try
            {
                var (reader, baseStream) = ArchiveInspector.OpenCompressedTarReader(volumes, opts);
                using (baseStream)
                using (reader)
                {
                    while (reader.MoveToNextEntry())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (reader.Entry.IsDirectory || ArchiveInspector.IsLinkEntry(reader.Entry))
                        {
                            continue;
                        }

                        var rel = ArchiveInspector.SanitizeEntryPath(reader.Entry.Key ?? string.Empty);
                        if (rel is not null && rel.Equals(targetEntry.EntryPath, StringComparison.Ordinal))
                        {
                            using var entryStream = reader.OpenEntryStream();
                            await CopyExactToTempFileAsync(
                                entryStream, destFile, rel, reader.Entry.Size,
                                isEncrypted: false, passwordProvided: false, volumes.PrimaryPath, progress, ct).ConfigureAwait(false);
                            return;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
            }

            throw new ArchiveCorruptException(Loc.F("Archive.Error.EntryNotFound", targetEntry.EntryPath));
        }

        IArchive archive;
        Stream? ownedStream;
        try
        {
            (archive, ownedStream) = ArchiveInspector.OpenContainerArchive(volumes, password, fallbackEncoding);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: targetEntry.IsEncrypted, passwordProvided);
        }

        using (ownedStream)
        using (archive)
        {
            bool isSolid;
            bool archiveEncrypted;
            try
            {
                isSolid = archive.IsSolid;
                archiveEncrypted = archive.IsEncrypted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, targetEntry.IsEncrypted, passwordProvided);
            }

            if (isSolid)
            {
                try
                {
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (reader.Entry.IsDirectory || ArchiveInspector.IsLinkEntry(reader.Entry))
                        {
                            continue;
                        }

                        var rel = ArchiveInspector.SanitizeEntryPath(reader.Entry.Key ?? string.Empty);
                        if (rel is not null && rel.Equals(targetEntry.EntryPath, StringComparison.Ordinal))
                        {
                            using var entryStream = reader.OpenEntryStream();
                            await CopyExactToTempFileAsync(
                                entryStream, destFile, rel, reader.Entry.Size,
                                reader.Entry.IsEncrypted || archiveEncrypted, passwordProvided, volumes.PrimaryPath, progress, ct).ConfigureAwait(false);
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, targetEntry.IsEncrypted || archiveEncrypted, passwordProvided);
                }

                throw new ArchiveCorruptException(Loc.F("Archive.Error.EntryNotFound", targetEntry.EntryPath));
            }

            IArchiveEntry? match = null;
            try
            {
                foreach (var candidate in archive.Entries)
                {
                    if (candidate.IsDirectory || ArchiveInspector.IsLinkEntry(candidate))
                    {
                        continue;
                    }

                    var rel = ArchiveInspector.SanitizeEntryPath(candidate.Key ?? string.Empty);
                    if (rel is not null && rel.Equals(targetEntry.EntryPath, StringComparison.Ordinal))
                    {
                        match = candidate;
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, targetEntry.IsEncrypted || archiveEncrypted, passwordProvided);
            }

            if (match is null)
            {
                throw new ArchiveCorruptException(Loc.F("Archive.Error.EntryNotFound", targetEntry.EntryPath));
            }

            var isEnc = match.IsEncrypted || archiveEncrypted;
            if (isEnc && !passwordProvided)
            {
                throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordRequired"), passwordWasProvided: false);
            }

            try
            {
                using var entryStream = match.OpenEntryStream();
                await CopyExactToTempFileAsync(
                    entryStream, destFile, targetEntry.EntryPath, match.Size,
                    isEnc, passwordProvided, volumes.PrimaryPath, progress, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ArchiveInspector.TranslateArchiveException(ex, volumes.PrimaryPath, isEnc, passwordProvided);
            }
        }
    }

    private static async Task CopyExactToTempFileAsync(
        Stream source,
        string destFile,
        string entryPath,
        long expectedSize,
        bool isEncrypted,
        bool passwordProvided,
        string archivePath,
        IProgress<ArchiveExtractProgress>? progress,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            await using var output = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true);
            long written = 0;
            var lastReport = Environment.TickCount64;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n;
                try
                {
                    n = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw ArchiveInspector.TranslateArchiveException(ex, archivePath, isEncrypted, passwordProvided);
                }

                if (n == 0)
                {
                    break;
                }

                written += n;
                if (expectedSize >= 0 && written > expectedSize)
                {
                    throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", entryPath, expectedSize, written));
                }

                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);

                var now = Environment.TickCount64;
                if (progress is not null && now - lastReport >= 100)
                {
                    lastReport = now;
                    progress.Report(new ArchiveExtractProgress(entryPath, written, expectedSize > 0 ? expectedSize : written));
                }
            }

            if (expectedSize >= 0 && written != expectedSize)
            {
                if (isEncrypted)
                {
                    throw new ArchivePasswordException(Loc.T(passwordProvided ? "Archive.Error.PasswordWrong" : "Archive.Error.PasswordRequired"), passwordProvided);
                }

                throw new ArchiveCorruptException(Loc.F("Archive.Error.SizeMismatch", entryPath, expectedSize, written));
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
            progress?.Report(new ArchiveExtractProgress(entryPath, written, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string MakeSafeTempFileName(string name)
    {
        var leaf = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(leaf))
        {
            return "package.pkg";
        }

        var clean = HelperFtp.SanitizeWindowsSegment(leaf, "package", maxLength: 80);
        if (!clean.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) && !clean.EndsWith(".fpkg", StringComparison.OrdinalIgnoreCase))
        {
            clean += ".pkg";
        }

        return clean;
    }

    private static bool IsSessionStillAlive(string dir)
    {
        var lockPath = Path.Combine(dir, LockFileName);
        if (!File.Exists(lockPath))
        {
            // Có thể tiến trình khác vừa tạo thư mục và chưa kịp ghi khoá.
            return true;
        }

        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (fs.Length is 0 or > 10)
            {
                return true;
            }
            using var sr = new StreamReader(fs, Encoding.ASCII);
            var text = sr.ReadToEnd().Trim();
            if (Path.GetFileName(dir).StartsWith(text + "-", StringComparison.Ordinal)
                && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                if (pid == Environment.ProcessId)
                {
                    return ActiveSessionDirs.ContainsKey(dir);
                }

                try
                {
                    using var proc = Process.GetProcessById(pid);
                    return !proc.HasExited;
                }
                catch (ArgumentException)
                {
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }

            return true;
        }
        catch (IOException)
        {
            // Tệp đang bị một tiến trình còn sống giữ khoá độc quyền.
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }
}
