using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Tiến độ sao chép tệp qua FTP của helper.</summary>
public sealed record CopyProgress(string File, long Bytes, long Total, double BytesPerSecond);

/// <summary>Vì sao có bản sao lưu này.</summary>
public enum BackupReason
{
    /// <summary>Người dùng bấm sao lưu.</summary>
    Manual,

    /// <summary>Tự động ngay trước khi một thao tác ghi đè save.</summary>
    BeforeChange,
}

/// <summary>Một bản sao lưu save trên máy tính (một tệp .zip có backup.json bên trong).</summary>
public sealed record SaveBackup(
    string File,
    DateTime CreatedUtc,
    BackupReason Reason,
    string TitleId,
    string Name,
    SavePlatform Platform,
    uint UserId,
    string UserName,
    ulong AccountId,
    string ConsoleHost,
    string Firmware,
    IReadOnlyList<string> Parts,
    long Size);

/// <summary>
/// Kho save trên máy tính và mọi thao tác với save của PS5: sao lưu, khôi phục, chép sang người dùng khác, xuất / nhập save đã giải mã. Trước mọi thao tác ghi đè,
/// save hiện có được sao lưu vào kho; hỏng giữa chừng thì được đặt lại như cũ. Từ chối khi game của save đang chạy.
/// </summary>
public sealed class SaveVault(string root)
{
    private const int BackupFormatVersion = 1;
    private const int ExportFormatVersion = 1;
    private const string BackupManifestName = "backup.json";
    private const string ExportManifestName = "export.json";
    private const int RollbackTimeoutSeconds = 120;
    private const long SlowestLinkBytesPerSecond = 2L << 20; // Wi-Fi yếu: hạn chót của việc đặt lại save cũ tính theo mức này
    private const int CloseTimeoutSeconds = 30;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly EnumerationOptions ListOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        MaxRecursionDepth = 2,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public string Root { get; } = root;

    /// <summary>Mọi bản sao lưu trong kho, mới nhất trước. Tệp hỏng hoặc không phải bản sao lưu thì bỏ qua.</summary>
    public IReadOnlyList<SaveBackup> List(CancellationToken ct = default)
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        var results = new List<SaveBackup>();
        foreach (var path in Directory.EnumerateFiles(Root, "*.zip", ListOptions))
        {
            ct.ThrowIfCancellationRequested();
            if (HelperFtp.IsAppleDouble(path))
            {
                continue;
            }

            if (TryReadBackupSummary(path) is { } backup)
            {
                results.Add(backup);
            }
        }

        results.Sort(static (a, b) =>
        {
            var cmp = b.CreatedUtc.CompareTo(a.CreatedUtc);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.File, a.File);
        });
        return results;
    }

    public async Task<SaveBackup> BackupAsync(ConsoleLink link, ConsoleSave save, ConsoleUser user, BackupReason reason, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(user);

        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);
        var firmware = link.Hello?.Firmware ?? string.Empty;
        if (string.IsNullOrEmpty(firmware))
        {
            try
            {
                firmware = (await link.Client.InfoAsync(ct).ConfigureAwait(false)).Firmware;
            }
            catch (Exception ex) when (ex is IOException or HelperException)
            {
                // Không lấy được firmware thì để rỗng, không chặn việc sao lưu.
            }
        }

        using var ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await BackupOnceAsync(ftp, link, save, user, reason, firmware, progress, ct).ConfigureAwait(false);
            }
            catch (SaveChangingException) when (attempt < 3)
            {
                // Game vừa lưu đúng lúc đang chép: chờ nó ghi xong rồi chép lại từ đầu.
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<SaveBackup> BackupOnceAsync(
        Ps5Ftp ftp, ConsoleLink link, ConsoleSave save, ConsoleUser user, BackupReason reason, string firmware, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        var (files, parts) = await ListLiveSaveFilesAsync(ftp, save.Path, save.Platform, ct).ConfigureAwait(false);
        if (files.Count == 0 || parts.Count == 0)
        {
            throw new IOException(Loc.F("Saves.Error.NoSaveFiles", save.TitleId));
        }

        var createdUtc = DateTime.UtcNow;
        var titleFolder = BuildTitleFolderName(save.TitleId, save.Name);
        var targetDir = Path.Combine(Root, titleFolder);
        var createdDir = !Directory.Exists(targetDir);
        Directory.CreateDirectory(targetDir);

        var userLabel = HelperFtp.SanitizeWindowsSegment(string.IsNullOrWhiteSpace(user.Name) ? user.IdHex : user.Name, user.IdHex, maxLength: 32);
        var baseName = $"{createdUtc.ToLocalTime().ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)} {userLabel}";
        var finalPath = HelperFtp.UniqueFilePath(targetDir, baseName, ".zip");
        var tempPath = Path.Combine(targetDir, $".{Path.GetFileName(finalPath)}.tmp-{Guid.NewGuid():N}");

        var totalBytes = files.Sum(f => Math.Max(0, f.Size));
        var tracker = new CopyProgressTracker(totalBytes, progress);

        try
        {
            var manifestFiles = new List<BackupFileEntry>(files.Count);
            long actualTotal = 0;

            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    tracker.BeginFile(file.Name);
                    var entry = zip.CreateEntry(file.Name, CompressionLevel.Fastest);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long written;
                    using (var entryStream = entry.Open())
                    using (var hashing = new HashingWriteStream(entryStream, hasher))
                    {
                        await ftp.DownloadAsync(file.FullPath, hashing, 0, tracker.CreateFileCallback(file.Name), ct).ConfigureAwait(false);
                        written = hashing.BytesWritten;
                    }

                    if (written != file.Size)
                    {
                        throw new SaveChangingException(Loc.F("Saves.Error.SaveChanging", save.DisplayName));
                    }

                    var sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
                    manifestFiles.Add(new BackupFileEntry(file.Name, written, sha256));
                    actualTotal += written;
                }

                var manifest = new BackupManifest(
                    BackupFormatVersion,
                    createdUtc,
                    reason,
                    save.TitleId,
                    save.Name,
                    save.Platform,
                    user.Id,
                    user.Name,
                    user.AccountId,
                    link.Host,
                    firmware,
                    parts,
                    actualTotal,
                    manifestFiles);

                var metaEntry = zip.CreateEntry(BackupManifestName, CompressionLevel.Fastest);
                await using (var metaStream = metaEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(metaStream, manifest, JsonOptions, ct).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            VerifyBackupArchive(tempPath, "Saves.Error.BackupVerifyFailed", ct);

            // Ảnh save bị ghi trong lúc chép thì bản sao là nửa cũ nửa mới, mà mã kiểm tra vẫn khớp: chỉ nhận khi thời gian và cỡ mọi tệp không đổi.
            var (after, _) = await ListLiveSaveFilesAsync(ftp, save.Path, save.Platform, ct).ConfigureAwait(false);
            if (!after.Select(f => (f.Name, f.Size, f.Modified)).SequenceEqual(files.Select(f => (f.Name, f.Size, f.Modified))))
            {
                throw new SaveChangingException(Loc.F("Saves.Error.SaveChanging", save.DisplayName));
            }

            // Tránh ghi đè nếu một luồng khác vừa tạo cùng tên trong cùng giây.
            if (File.Exists(finalPath))
            {
                finalPath = HelperFtp.UniqueFilePath(targetDir, baseName, ".zip");
            }

            File.Move(tempPath, finalPath);
            tracker.Complete(Path.GetFileName(finalPath));

            return new SaveBackup(
                finalPath,
                createdUtc,
                reason,
                save.TitleId,
                save.Name,
                save.Platform,
                user.Id,
                user.Name,
                user.AccountId,
                link.Host,
                firmware,
                parts,
                actualTotal);
        }
        catch
        {
            HelperFtp.TryDeleteFile(tempPath);
            if (createdDir)
            {
                TryDeleteEmptyDirectory(targetDir);
            }

            throw;
        }
    }

    /// <summary>Đưa một bản sao lưu về máy cho <paramref name="user"/>. Khác người dùng hoặc tài khoản với lúc sao lưu thì save PS5 được đổi chủ sang người đó.</summary>
    public async Task RestoreAsync(ConsoleLink link, SaveBackup backup, ConsoleUser user, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(user);

        // Kiểm tra trọn vẹn tệp sao lưu và mã SHA-256 trước khi đụng tới PS5.
        var manifest = await Task.Run(() => VerifyBackupArchive(backup.File, "Saves.Error.BackupCorrupt", ct), ct).ConfigureAwait(false);

        var differentOwner = manifest.UserId != user.Id || manifest.AccountId != user.AccountId;

        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);
        await AssertGameNotRunningAsync(link, manifest.TitleId, ct).ConfigureAwait(false);

        // Nếu người dùng đích đã có save của game này thì sao lưu tự động trước khi ghi đè.
        var targetDir = SaveFolderPath(user.Id, manifest.Platform, manifest.TitleId);
        SaveBackup? safetyBackup = null;
        var existingFiles = new List<string>();

        var userSaves = await link.Client.SavesAsync(user.Id, ct).ConfigureAwait(false);
        var existingSave = userSaves.FirstOrDefault(s =>
            s.Platform == manifest.Platform && string.Equals(s.TitleId, manifest.TitleId, StringComparison.OrdinalIgnoreCase));
        if (existingSave is not null && existingSave.Parts.Count > 0)
        {
            using (var listFtp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false))
            {
                var (liveFiles, _) = await ListLiveSaveFilesAsync(listFtp, existingSave.Path, existingSave.Platform, ct).ConfigureAwait(false);
                existingFiles.AddRange(liveFiles.Select(f => f.Name));
            }

            safetyBackup = await BackupAsync(link, existingSave, user, BackupReason.BeforeChange, progress: null, ct).ConfigureAwait(false);
        }

        // Game tìm save theo danh sách của máy (savedata.db), không theo tệp: phần nào máy chưa có thì phải được thêm vào danh sách đó.
        var knownParts = existingSave?.Parts.ToHashSet(StringComparer.Ordinal) ?? [];

        // Kiểm tra lại game vẫn không chạy ngay trước lượt ghi đầu tiên.
        await AssertGameNotRunningAsync(link, manifest.TitleId, ct).ConfigureAwait(false);

        var totalBytes = manifest.Files.Sum(f => Math.Max(0, f.Size));
        var tracker = new CopyProgressTracker(totalBytes, progress);
        var placedFiles = new HashSet<string>(StringComparer.Ordinal);
        var changedListings = new HashSet<string>(StringComparer.Ordinal);
        var touchedConsole = false;

        try
        {
            using var ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
            using var zip = ZipFile.OpenRead(backup.File);

            foreach (var (image, key) in PairFiles(manifest))
            {
                ct.ThrowIfCancellationRequested();
                await PlaceAsync(link, ftp, zip, image, key, targetDir, tracker, () =>
                {
                    touchedConsole = true;
                    placedFiles.Add(image.Name);
                    if (key is not null)
                    {
                        placedFiles.Add(key.Name);
                    }
                }, ct).ConfigureAwait(false);
            }

            // Xoá các phần thừa vốn có trên máy nhưng không nằm trong bản sao lưu (chỉ sau khi bản sao lưu tự động đã an toàn và các phần mới đã vào chỗ).
            // Không bao giờ đụng tới sdimg_sce_bu_*.
            foreach (var oldName in existingFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (placedFiles.Contains(oldName) || IsConsoleBackupImage(oldName))
                {
                    continue;
                }

                var oldPath = targetDir + "/" + oldName;
                await ftp.DeleteFileAsync(oldPath, ct).ConfigureAwait(false);
                if (IsSaveImage(oldName))
                {
                    // Nếu phải hoàn tác, khôi phục cả dòng trong savedata.db để game thấy lại save.
                    changedListings.Add(oldPath);
                    await link.Client.ForgetSaveAsync(oldPath, CancellationToken.None).ConfigureAwait(false);
                }
            }

            foreach (var part in manifest.Parts)
            {
                if (!differentOwner && knownParts.Contains(part))
                {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                var imagePath = targetDir + "/sdimg_" + part;
                // Người dùng chưa kích hoạt có mã 0, và save của chính họ cũng mang mã 0.
                await link.Client.SetSaveOwnerAsync(imagePath, user.AccountId, user.Id, CancellationToken.None).ConfigureAwait(false);
                changedListings.Add(imagePath);
            }

            tracker.Complete(manifest.TitleId);
        }
        catch (Exception ex) when (touchedConsole)
        {
            await RollbackAndThrowAsync(link, targetDir, safetyBackup, placedFiles, changedListings, ex).ConfigureAwait(false);
        }
    }

    /// <summary>Chép save sang người dùng khác trên cùng máy.</summary>
    public async Task CopyToUserAsync(ConsoleLink link, ConsoleSave save, ConsoleUser from, ConsoleUser to, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);

        // Gộp tiến độ 2 bước (sao lưu nguồn + khôi phục sang đích) trên một thanh tiến độ liền mạch.
        var tracker = new CopyProgressTracker(Math.Max(0, save.Size) * 2, progress);
        var backupProgress = CreateForwardingProgress(tracker);
        var backup = await BackupAsync(link, save, from, BackupReason.Manual, backupProgress, ct).ConfigureAwait(false);

        var restoreProgress = CreateForwardingProgress(tracker);
        await RestoreAsync(link, backup, to, restoreProgress, ct).ConfigureAwait(false);
        tracker.Complete(save.TitleId);
    }

    /// <summary>Xuất save đã giải mã ra .zip: mỗi phần một thư mục, không kèm thông tin tài khoản, để chia sẻ hoặc chỉnh sửa.</summary>
    public async Task ExportAsync(ConsoleLink link, ConsoleSave save, string zipPath, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);

        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);
        var parts = save.Parts.Where(p => !IsConsoleBackupPart(p)).Distinct(StringComparer.Ordinal).ToList();
        if (parts.Count == 0)
        {
            throw new IOException(Loc.F("Saves.Error.NoSaveFiles", save.TitleId));
        }

        var fullZipPath = Path.GetFullPath(zipPath);
        var parentDir = Path.GetDirectoryName(fullZipPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var tempPath = fullZipPath + $".tmp-{Guid.NewGuid():N}";
        var tracker = new CopyProgressTracker(0, progress);

        try
        {
            using var ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                foreach (var part in parts)
                {
                    ct.ThrowIfCancellationRequested();
                    var imagePath = save.ImagePath(part);
                    // Chờ nhận kết quả mở để luôn đóng được bản sao khi người dùng huỷ giữa chừng.
                    var opened = await link.Client.OpenSaveAsync(imagePath, readOnly: true, CancellationToken.None).ConfigureAwait(false);
                    var closed = false;
                    try
                    {
                        var (files, _) = await HelperFtp.WalkTreeAsync(ftp, opened.MountPath, skipUnreadable: false, skipped: null, ct).ConfigureAwait(false);
                        tracker.AddTotal(files.Sum(f => f.Size));

                        foreach (var file in files)
                        {
                            ct.ThrowIfCancellationRequested();
                            var entryName = part + "/" + file.RelativePath;
                            tracker.BeginFile(entryName);
                            var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);

                            if (IsParamSfo(file.RelativePath))
                            {
                                using var mem = new MemoryStream();
                                await HelperFtp.DownloadCheckedAsync(ftp, file.FullPath, file.Size, mem, tracker.CreateFileCallback(entryName), ct).ConfigureAwait(false);
                                var scrubbed = SaveSfoScrubber.Scrub(mem.ToArray());
                                await using var entryStream = entry.Open();
                                await entryStream.WriteAsync(scrubbed, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                await using var entryStream = entry.Open();
                                await HelperFtp.DownloadCheckedAsync(ftp, file.FullPath, file.Size, entryStream, tracker.CreateFileCallback(entryName), ct).ConfigureAwait(false);
                            }
                        }

                        await link.Client.CloseSaveAsync(CancellationToken.None).ConfigureAwait(false);
                        closed = true;
                    }
                    finally
                    {
                        if (!closed)
                        {
                            await CloseSaveSafeAsync(link).ConfigureAwait(false);
                        }
                    }
                }

                // export.json KHÔNG chứa mã tài khoản, mã người dùng hay địa chỉ máy.
                var manifest = new ExportManifest(
                    ExportFormatVersion,
                    save.TitleId,
                    save.Name,
                    save.Platform,
                    parts,
                    DateTime.UtcNow);

                var metaEntry = zip.CreateEntry(ExportManifestName, CompressionLevel.Fastest);
                await using (var metaStream = metaEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(metaStream, manifest, JsonOptions, ct).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, fullZipPath, overwrite: true);
            tracker.Complete(Path.GetFileName(fullZipPath));
        }
        catch
        {
            HelperFtp.TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>Nạp một thư mục save đã giải mã (có sce_sys/param.sfo bên trong) vào phần <paramref name="part"/> của save đang có.</summary>
    public async Task ImportFolderAsync(ConsoleLink link, string folder, ConsoleSave target, string part, ConsoleUser user, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var zipPath = Path.Combine(Path.GetTempPath(), $"psviethoa-import-{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    // Bản .bak cạnh param.sfo chỉ để hoàn tác trên máy tính; tệp ẩn của macOS không phải dữ liệu của game.
                    var relative = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (!relative.Equals("sce_sys/param.sfo.bak", StringComparison.OrdinalIgnoreCase) && !HelperFtp.IsAppleDouble(file) && Path.GetFileName(file) != ".DS_Store")
                    {
                        await zip.CreateEntryFromFileAsync(file, part + "/" + relative, CompressionLevel.Fastest, ct).ConfigureAwait(false);
                    }
                }

                await using var meta = zip.CreateEntry(ExportManifestName).Open();
                await JsonSerializer.SerializeAsync(meta, new ExportManifest(ExportFormatVersion, target.TitleId, target.Name, target.Platform, [part], DateTime.UtcNow), JsonOptions, ct).ConfigureAwait(false);
            }

            await ImportAsync(link, zipPath, target, user, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            HelperFtp.TryDeleteFile(zipPath);
        }
    }

    /// <summary>Nạp nội dung một .zip đã xuất vào save đang có của người dùng; máy mã hoá lại thành save của họ.</summary>
    public async Task ImportAsync(ConsoleLink link, string zipPath, ConsoleSave target, ConsoleUser user, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(user);

        // Kiểm tra cấu trúc .zip, chống leo đường dẫn và kiểm tra đủ mọi phần trong save đích trước khi chạm tới máy.
        var plan = ParseAndValidateExportZip(zipPath, target);

        await HelperFtp.EnsureHelloAsync(link, ct).ConfigureAwait(false);
        await AssertGameNotRunningAsync(link, target.TitleId, ct).ConfigureAwait(false);

        // Sao lưu tự động save đích trước khi sửa bất kỳ phần nào.
        var safetyBackup = await BackupAsync(link, target, user, BackupReason.BeforeChange, progress: null, ct).ConfigureAwait(false);

        // Kiểm tra lại game vẫn không chạy trước khi ghi.
        await AssertGameNotRunningAsync(link, target.TitleId, ct).ConfigureAwait(false);

        var tracker = new CopyProgressTracker(plan.TotalUploadBytes, progress);
        var touchedConsole = false;

        try
        {
            using var ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
            using var zip = ZipFile.OpenRead(zipPath);

            // Đo cỡ ảnh save gốc trên máy trước khi mở để phát hiện sớm nội dung vượt sức chứa.
            var imageSizes = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var part in plan.Parts)
            {
                ct.ThrowIfCancellationRequested();
                imageSizes[part] = await ftp.GetSizeAsync(target.ImagePath(part), ct).ConfigureAwait(false);
            }

            foreach (var part in plan.Parts)
            {
                ct.ThrowIfCancellationRequested();
                var imagePath = target.ImagePath(part);
                var incomingEntries = plan.EntriesByPart[part];
                var incomingRelSet = new HashSet<string>(incomingEntries.Select(e => e.RelativePath), StringComparer.Ordinal);

                var opened = await link.Client.OpenSaveAsync(imagePath, readOnly: false, CancellationToken.None).ConfigureAwait(false);
                var closed = false;
                try
                {
                    var (existingFiles, existingDirs) = await HelperFtp.WalkTreeAsync(ftp, opened.MountPath, skipUnreadable: false, skipped: null, ct).ConfigureAwait(false);

                    // Ước lượng dung lượng cần thiết gồm các tệp được giữ lại (param.sfo, keystone), dữ liệu mới và phần đầu của ảnh PFS.
                    long preservedBytes = 0;
                    long headerOverhead = 4096 + 12;
                    foreach (var existing in existingFiles)
                    {
                        if (IsPreservedSaveFile(existing.RelativePath))
                        {
                            preservedBytes += existing.Size;
                            headerOverhead += 8 + Encoding.UTF8.GetByteCount(existing.RelativePath);
                        }
                    }

                    long newBytes = 0;
                    foreach (var item in incomingEntries)
                    {
                        newBytes += item.Length;
                        headerOverhead += 8 + Encoding.UTF8.GetByteCount(item.RelativePath);
                    }

                    var containerSize = imageSizes.GetValueOrDefault(part, -1);
                    var requiredBytes = preservedBytes + newBytes + headerOverhead;
                    if (containerSize > 0 && requiredBytes > containerSize)
                    {
                        throw new IOException(Loc.F("Saves.Error.SaveTooSmall", part, requiredBytes, containerSize));
                    }

                    // Xoá các tệp có trong save cũ nhưng không có trong gói xuất (luôn giữ sce_sys/param.sfo và sce_sys/keystone).
                    foreach (var existing in existingFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsPreservedSaveFile(existing.RelativePath) || incomingRelSet.Contains(existing.RelativePath))
                        {
                            continue;
                        }

                        await ftp.DeleteFileAsync(existing.FullPath, ct).ConfigureAwait(false);
                    }

                    // Dọn các thư mục con rỗng không còn dùng nữa (từ sâu lên nông).
                    var neededDirs = CollectNeededDirectories(incomingEntries.Select(e => e.RelativePath), existingFiles);
                    foreach (var dirRel in existingDirs.OrderByDescending(d => d.Count(c => c == '/')))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (neededDirs.Contains(dirRel))
                        {
                            continue;
                        }

                        try
                        {
                            await ftp.RemoveDirectoryAsync(Ps5Ftp.Combine(opened.MountPath, dirRel), ct).ConfigureAwait(false);
                        }
                        catch (FtpException)
                        {
                            // Thư mục còn tệp hoặc không xoá được thì bỏ qua.
                        }
                    }

                    // Tải các tệp mới từ gói xuất vào thư mục đã gắn.
                    var knownDirs = new HashSet<string>(StringComparer.Ordinal) { Ps5Ftp.NormalizeDir(opened.MountPath) };
                    foreach (var item in incomingEntries)
                    {
                        ct.ThrowIfCancellationRequested();
                        tracker.BeginFile(item.ZipFullName);
                        var entry = zip.GetEntry(item.ZipFullName)
                                    ?? throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", item.ZipFullName));

                        var remoteFile = Ps5Ftp.Combine(opened.MountPath, item.RelativePath);
                        var remoteParent = Ps5Ftp.Parent(remoteFile);
                        await HelperFtp.EnsureDirectoryAsync(ftp, remoteParent, knownDirs, ct).ConfigureAwait(false);

                        try
                        {
                            using var entryStream = entry.Open();
                            await ftp.UploadAsync(entryStream, remoteFile, 0, tracker.CreateFileCallback(item.ZipFullName), ct).ConfigureAwait(false);
                        }
                        catch (FtpException fex) when (IsNoSpaceError(fex))
                        {
                            throw new IOException(Loc.F("Saves.Error.SaveTooSmallOnWrite", part, fex.Message), fex);
                        }
                    }

                    // Từ đây save thật có thể đã đổi; trước đó mọi thứ chỉ nằm trên bản sao đang mở. Lượt ghi lại không nhận lệnh huỷ để không dừng nửa chừng.
                    ct.ThrowIfCancellationRequested();
                    touchedConsole = true;
                    await link.Client.CloseSaveAsync(CancellationToken.None).ConfigureAwait(false);
                    closed = true;
                }
                finally
                {
                    if (!closed && !await DiscardSaveSafeAsync(link).ConfigureAwait(false))
                    {
                        touchedConsole = true;
                    }
                }
            }

            tracker.Complete(target.TitleId);
        }
        catch (Exception ex) when (touchedConsole)
        {
            await RollbackAndThrowAsync(link, target.Path, safetyBackup, placedFiles: null, changedListings: null, ex).ConfigureAwait(false);
        }
    }

    public void Delete(SaveBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (string.IsNullOrWhiteSpace(backup.File))
        {
            return;
        }

        if (File.Exists(backup.File))
        {
            File.Delete(backup.File);
        }

        var parent = Path.GetDirectoryName(backup.File);
        var rootFull = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrEmpty(parent))
        {
            var parentFull = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(parentFull, rootFull, StringComparison.OrdinalIgnoreCase)
                && parentFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteEmptyDirectory(parentFull);
            }
        }
    }

    // ── Nội bộ: kiểm tra, hoàn tác, mô hình JSON ───────────────────────────

    private static bool IsConsoleBackupImage(string fileName) =>
        fileName.StartsWith("sdimg_sce_bu_", StringComparison.Ordinal);

    private static bool IsConsoleBackupPart(string part) =>
        part.StartsWith("sce_bu_", StringComparison.Ordinal);

    private static bool IsSaveImage(string fileName) =>
        fileName.StartsWith("sdimg_", StringComparison.Ordinal) && !IsConsoleBackupImage(fileName);

    private static bool IsParamSfo(string relativePath) =>
        string.Equals(relativePath, "sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase);

    private static bool IsPreservedSaveFile(string relativePath) =>
        string.Equals(relativePath, "sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase)
        || string.Equals(relativePath, "sce_sys/keystone", StringComparison.OrdinalIgnoreCase);

    private static bool IsNoSpaceError(FtpException ex) =>
        ex.Code is 452 or 552
        || ex.Message.Contains("No space", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Disk full", StringComparison.OrdinalIgnoreCase);

    private static string SaveFolderPath(uint userId, SavePlatform platform, string titleId) =>
        $"/user/home/{userId:x8}/{(platform == SavePlatform.Ps4 ? "savedata" : "savedata_prospero")}/{titleId}";

    private static string BuildTitleFolderName(string titleId, string gameName)
    {
        var safeTitle = HelperFtp.SanitizeWindowsSegment(titleId, "SAVE", maxLength: 16);
        if (string.IsNullOrWhiteSpace(gameName))
        {
            return safeTitle;
        }

        var safeName = HelperFtp.SanitizeWindowsSegment(gameName, string.Empty, maxLength: 56);
        return string.IsNullOrEmpty(safeName) ? safeTitle : $"{safeTitle} {safeName}";
    }

    private static async Task AssertGameNotRunningAsync(ConsoleLink link, string titleId, CancellationToken ct)
    {
        var info = await link.Client.InfoAsync(ct).ConfigureAwait(false);
        if (string.Equals(info.RunningTitleId, titleId, StringComparison.OrdinalIgnoreCase))
        {
            var name = string.IsNullOrWhiteSpace(info.RunningName) ? titleId : info.RunningName;
            throw new InvalidOperationException(Loc.F("Saves.Error.GameRunning", titleId, name));
        }
    }

    private static async Task<(List<FtpEntry> Files, List<string> Parts)> ListLiveSaveFilesAsync(
        Ps5Ftp ftp,
        string saveDir,
        SavePlatform platform,
        CancellationToken ct)
    {
        IReadOnlyList<FtpEntry> entries;
        try
        {
            entries = await ftp.ListAsync(saveDir, ct).ConfigureAwait(false);
        }
        catch (FtpException ex) when (ex.Code == 550)
        {
            return ([], []);
        }

        var byName = new Dictionary<string, FtpEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Kind == FtpEntryKind.File)
            {
                byName[entry.Name] = entry;
            }
        }

        var files = new List<FtpEntry>();
        var parts = new List<string>();
        foreach (var name in byName.Keys.Order(StringComparer.Ordinal))
        {
            if (!IsSaveImage(name))
            {
                continue;
            }

            var part = name["sdimg_".Length..];
            if (part.Length == 0)
            {
                continue;
            }

            parts.Add(part);
            files.Add(byName[name]);

            if (platform == SavePlatform.Ps4)
            {
                if (!byName.TryGetValue(part + ".bin", out var keyEntry))
                {
                    throw new IOException(Loc.T("Ps5.Error.key_missing"));
                }

                files.Add(keyEntry);
            }
        }

        return (files, parts);
    }

    private static SaveBackup? TryReadBackupSummary(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var metaEntry = zip.GetEntry(BackupManifestName);
            if (metaEntry is null)
            {
                return null;
            }

            using var stream = metaEntry.Open();
            var manifest = JsonSerializer.Deserialize<BackupManifest>(stream, JsonOptions);
            if (manifest is null
                || manifest.Format != BackupFormatVersion
                || string.IsNullOrWhiteSpace(manifest.TitleId)
                || manifest.Parts is null
                || manifest.Parts.Count == 0
                || manifest.Files is null)
            {
                return null;
            }

            return new SaveBackup(
                zipPath,
                manifest.CreatedUtc,
                manifest.Reason,
                manifest.TitleId,
                manifest.Name ?? string.Empty,
                manifest.Platform,
                manifest.UserId,
                manifest.UserName ?? string.Empty,
                manifest.AccountId,
                manifest.ConsoleHost ?? string.Empty,
                manifest.Firmware ?? string.Empty,
                manifest.Parts,
                manifest.Size);
        }
        catch
        {
            // Bỏ qua tệp lạ hoặc tệp zip hỏng.
            return null;
        }
    }

    /// <param name="errorKey">Câu báo khi nội dung không khớp, có {0} là tên tệp: khác nhau giữa bản vừa tạo và bản đã có từ trước.</param>
    private static BackupManifest VerifyBackupArchive(string zipPath, string errorKey, CancellationToken ct)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var metaEntry = zip.GetEntry(BackupManifestName)
                            ?? throw new InvalidDataException(Loc.F("Saves.Error.InvalidBackup", Path.GetFileName(zipPath)));

            BackupManifest? manifest;
            using (var metaStream = metaEntry.Open())
            {
                manifest = JsonSerializer.Deserialize<BackupManifest>(metaStream, JsonOptions);
            }

            if (manifest is null
                || manifest.Format != BackupFormatVersion
                || string.IsNullOrWhiteSpace(manifest.TitleId)
                || manifest.Parts is null
                || manifest.Parts.Count == 0
                || manifest.Files is null
                || manifest.Files.Count == 0)
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidBackup", Path.GetFileName(zipPath)));
            }

            ValidateManifestFileNames(manifest);
            var buffer = new byte[64 * 1024];
            foreach (var expected in manifest.Files)
            {
                var entry = zip.GetEntry(expected.Name)
                            ?? throw new IOException(Loc.F(errorKey, expected.Name));

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long actualSize = 0;
                using (var entryStream = entry.Open())
                {
                    int read;
                    while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        hasher.AppendData(buffer, 0, read);
                        actualSize += read;
                    }
                }

                var actualHash = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (actualSize != expected.Size || !string.Equals(actualHash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException(Loc.F(errorKey, expected.Name));
                }
            }

            return manifest;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new IOException(Loc.F(errorKey, ex.Message), ex);
        }
    }

    private static void ValidateManifestFileNames(BackupManifest manifest)
    {
        ValidateSegmentSafe(manifest.TitleId, manifest.TitleId);
        var required = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in manifest.Parts)
        {
            ValidateSegmentSafe(part, part);
            if (IsConsoleBackupPart(part) || !required.Add("sdimg_" + part)
                || (manifest.Platform == SavePlatform.Ps4 && !required.Add(part + ".bin")))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidBackup", manifest.TitleId));
            }
        }

        foreach (var file in manifest.Files)
        {
            if (file == null)
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidBackup", manifest.TitleId));
            }
            if (string.IsNullOrWhiteSpace(file.Name)
                || file.Name.Contains('/')
                || file.Name.Contains('\\')
                || file.Name.Contains("..", StringComparison.Ordinal)
                || IsConsoleBackupImage(file.Name))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.UnsafeZipPath", file.Name));
            }

            if (!required.Remove(file.Name))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidBackup", file.Name));
            }
        }

        if (required.Count != 0 || !Enum.IsDefined(manifest.Platform) || manifest.Files.Sum(f => f.Size) != manifest.Size)
        {
            throw new InvalidDataException(Loc.F("Saves.Error.InvalidBackup", manifest.TitleId));
        }
    }

    /// <summary>Ghép mỗi ảnh save PS4 với khoá .bin của nó; save PS5 không có khoá riêng.</summary>
    private static IEnumerable<(BackupFileEntry Image, BackupFileEntry? Key)> PairFiles(BackupManifest manifest)
    {
        var files = manifest.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var part in manifest.Parts)
        {
            yield return (files["sdimg_" + part], manifest.Platform == SavePlatform.Ps4 ? files[part + ".bin"] : null);
        }
    }

    /// <summary>Tải một phần save trong tệp sao lưu lên inbox rồi để helper đưa vào chỗ.</summary>
    private static async Task PlaceAsync(
        ConsoleLink link, Ps5Ftp ftp, ZipArchive zip, BackupFileEntry image, BackupFileEntry? key, string targetDir, CopyProgressTracker? tracker, Action? onPlaced, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        async Task<InboxFile> UploadAsync(BackupFileEntry file)
        {
            tracker?.BeginFile(file.Name);
            var entry = zip.GetEntry(file.Name) ?? throw new InvalidDataException(Loc.F("Saves.Error.BackupCorrupt", file.Name));
            var inboxPath = $"{HelperFtp.InboxDir}/save-{id}-{file.Name}";
            await using var content = entry.Open();
            await ftp.UploadAsync(content, inboxPath, 0, tracker?.CreateFileCallback(file.Name), ct).ConfigureAwait(false);
            return new InboxFile(inboxPath, targetDir + "/" + file.Name, file.Size);
        }

        try
        {
            var first = await UploadAsync(image).ConfigureAwait(false);
            var second = key is null ? null : await UploadAsync(key).ConfigureAwait(false);
            // Sau khi gửi lệnh phải biết kết quả để hoàn tác đúng các phần đã thay.
            ct.ThrowIfCancellationRequested();
            await link.Client.PutSaveAsync(first, second, onPlaced is null ? ct : CancellationToken.None).ConfigureAwait(false);
            onPlaced?.Invoke();
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            await TryDeleteRemoteFileAsync(ftp, $"{HelperFtp.InboxDir}/save-{id}-{image.Name}").ConfigureAwait(false);
            if (key is not null)
            {
                await TryDeleteRemoteFileAsync(ftp, $"{HelperFtp.InboxDir}/save-{id}-{key.Name}").ConfigureAwait(false);
            }

            throw;
        }
    }

    private static async Task RollbackAndThrowAsync(
        ConsoleLink link,
        string targetDir,
        SaveBackup? safetyBackup,
        HashSet<string>? placedFiles,
        HashSet<string>? changedListings,
        Exception original)
    {
        try
        {
            using var rbCts = new CancellationTokenSource(TimeSpan.FromSeconds(RollbackTimeoutSeconds + (safetyBackup?.Size ?? 0) / SlowestLinkBytesPerSecond));
            using var ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, rbCts.Token).ConfigureAwait(false);

            if (safetyBackup is not null)
            {
                // Đảm bảo thư mục inbox tồn tại ngay cả khi lỗi gốc là do thiếu inbox.
                await HelperFtp.EnsureDirectoryAsync(ftp, HelperFtp.InboxDir, knownDirs: null, rbCts.Token).ConfigureAwait(false);
                var safetyManifest = VerifyBackupArchive(safetyBackup.File, "Saves.Error.BackupCorrupt", rbCts.Token);
                var restoredNames = new HashSet<string>(StringComparer.Ordinal);

                using var zip = ZipFile.OpenRead(safetyBackup.File);
                foreach (var (image, key) in PairFiles(safetyManifest))
                {
                    await PlaceAsync(link, ftp, zip, image, key, targetDir, tracker: null, onPlaced: null, rbCts.Token).ConfigureAwait(false);
                    restoredNames.Add(image.Name);
                    if (key is not null)
                    {
                        restoredNames.Add(key.Name);
                    }
                }

                foreach (var path in changedListings ?? [])
                {
                    if (restoredNames.Contains(Path.GetFileName(path)))
                    {
                        await link.Client.SetSaveOwnerAsync(path, safetyManifest.AccountId, safetyManifest.UserId, rbCts.Token).ConfigureAwait(false);
                    }
                }

                // Xoá các phần mới được đặt thêm nhưng không có trong bản sao lưu an toàn.
                if (placedFiles is not null)
                {
                    foreach (var added in placedFiles)
                    {
                        if (restoredNames.Contains(added) || IsConsoleBackupImage(added))
                        {
                            continue;
                        }

                        var path = targetDir + "/" + added;
                        await ftp.DeleteFileAsync(path, rbCts.Token).ConfigureAwait(false);
                        if (changedListings?.Contains(path) == true)
                        {
                            await link.Client.ForgetSaveAsync(path, rbCts.Token).ConfigureAwait(false);
                        }
                    }
                }
            }
            else
            {
                if (placedFiles is not null)
                {
                    foreach (var added in placedFiles)
                    {
                        if (!IsConsoleBackupImage(added))
                        {
                            await ftp.DeleteFileAsync(targetDir + "/" + added, rbCts.Token).ConfigureAwait(false);
                        }
                    }
                }

                if (changedListings is not null)
                {
                    foreach (var img in changedListings)
                    {
                        await link.Client.ForgetSaveAsync(img, rbCts.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception rbEx)
        {
            if (safetyBackup is not null)
            {
                throw new IOException(Loc.F("Saves.Error.RollbackFailed", original.Message, rbEx.Message, safetyBackup.File), original);
            }

            throw new IOException(Loc.F("Saves.Error.RollbackFailedNoBackup", original.Message, rbEx.Message), original);
        }

        throw new IOException(Loc.F("Saves.Error.RolledBack", original.Message), original);
    }

    /// <summary>Đóng save đang sửa và bỏ mọi thứ đã ghi vào đó. false khi không làm được (mất kết nối).</summary>
    private static async Task<bool> DiscardSaveSafeAsync(ConsoleLink link)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(CloseTimeoutSeconds));
            await link.Client.DiscardSaveAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task CloseSaveSafeAsync(ConsoleLink link)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(CloseTimeoutSeconds));
            await link.Client.CloseSaveAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Giữ nguyên lỗi hoặc lệnh huỷ ban đầu khi đóng dọn dẹp.
        }
    }

    private static async Task TryDeleteRemoteFileAsync(Ps5Ftp ftp, string remotePath)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ftp.DeleteFileAsync(remotePath, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Bỏ qua lỗi dọn tệp tạm trên máy.
        }
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch
        {
            // Bỏ qua nếu thư mục không rỗng hoặc bị giữ.
        }
    }

    private static ExportImportPlan ParseAndValidateExportZip(string zipPath, ConsoleSave target)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var metaEntry = zip.GetEntry(ExportManifestName)
                        ?? throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", Path.GetFileName(zipPath)));

        ExportManifest? manifest;
        using (var metaStream = metaEntry.Open())
        {
            manifest = JsonSerializer.Deserialize<ExportManifest>(metaStream, JsonOptions);
        }

        if (manifest is null || manifest.Format != ExportFormatVersion || manifest.Parts is null
            || manifest.Platform != target.Platform || !string.Equals(manifest.TitleId, target.TitleId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", Path.GetFileName(zipPath)));
        }

        var partsSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in manifest.Parts)
        {
            ValidateSegmentSafe(p, p);
            if (IsConsoleBackupPart(p))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.UnsafeZipPath", p));
            }

            partsSet.Add(p);
        }

        var entriesByPart = new Dictionary<string, List<ExportZipItem>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;

        foreach (var entry in zip.Entries)
        {
            var fullName = entry.FullName;
            if (string.Equals(fullName, ExportManifestName, StringComparison.Ordinal))
            {
                continue;
            }

            ValidateExportEntryPath(fullName, out var isDirectory, out var part, out var relativePath);
            if (IsConsoleBackupPart(part))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.UnsafeZipPath", fullName));
            }

            if (!partsSet.Contains(part))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", fullName));
            }
            if (!entriesByPart.TryGetValue(part, out var list))
            {
                list = [];
                entriesByPart[part] = list;
            }

            if (isDirectory || string.IsNullOrEmpty(relativePath))
            {
                continue;
            }

            // Không bao giờ ghi đè sce_sys/param.sfo và sce_sys/keystone của save đích.
            if (IsPreservedSaveFile(relativePath) || HelperFtp.IsAppleDouble(relativePath))
            {
                continue;
            }

            if (!seen.Add(fullName))
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", fullName));
            }

            list.Add(new ExportZipItem(fullName, relativePath, Math.Max(0, entry.Length)));
            totalBytes += Math.Max(0, entry.Length);
        }

        if (partsSet.Count == 0)
        {
            throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", Path.GetFileName(zipPath)));
        }

        var targetParts = new HashSet<string>(target.Parts, StringComparer.Ordinal);
        var orderedParts = partsSet.Order(StringComparer.Ordinal).ToList();
        foreach (var part in orderedParts)
        {
            if (!targetParts.Contains(part))
            {
                throw new InvalidOperationException(Loc.F("Saves.Error.MissingPart", part, target.TitleId));
            }

            // Không được xoá dữ liệu đang có nếu gói xuất chỉ còn tên phần hoặc siêu dữ liệu.
            if (!entriesByPart.TryGetValue(part, out var entries) || entries.Count == 0)
            {
                throw new InvalidDataException(Loc.F("Saves.Error.InvalidExport", part));
            }
        }

        return new ExportImportPlan(orderedParts, entriesByPart, totalBytes);
    }

    private static void ValidateExportEntryPath(string fullName, out bool isDirectory, out string part, out string relativePath)
    {
        if (string.IsNullOrEmpty(fullName)
            || fullName.StartsWith('/')
            || fullName.StartsWith('\\')
            || fullName.Contains('\\')
            || fullName.Contains('\0'))
        {
            throw new InvalidDataException(Loc.F("Saves.Error.UnsafeZipPath", fullName));
        }

        isDirectory = fullName.EndsWith('/');
        var trimmed = isDirectory ? fullName[..^1] : fullName;
        var segments = trimmed.Split('/');
        if (segments.Length == 0 || (!isDirectory && segments.Length < 2))
        {
            throw new InvalidDataException(Loc.F("Saves.Error.UnsafeZipPath", fullName));
        }

        foreach (var seg in segments)
        {
            ValidateSegmentSafe(seg, fullName);
        }

        part = segments[0];
        relativePath = segments.Length > 1 ? string.Join('/', segments.Skip(1)) : string.Empty;
    }

    private static void ValidateSegmentSafe(string segment, string rawPath)
    {
        if (string.IsNullOrEmpty(segment)
            || segment is "." or ".."
            || segment.Contains(':')
            || segment.Contains('\\')
            || segment.Contains('/')
            || segment.Any(c => c < 0x20))
        {
            throw new InvalidDataException(Loc.F("Saves.Error.UnsafeZipPath", rawPath));
        }
    }

    private static HashSet<string> CollectNeededDirectories(IEnumerable<string> incomingRelPaths, List<HelperFtp.RemoteFile> existingFiles)
    {
        var needed = new HashSet<string>(StringComparer.Ordinal);

        void AddAncestors(string relFile)
        {
            var slash = relFile.LastIndexOf('/');
            while (slash > 0)
            {
                var dir = relFile[..slash];
                needed.Add(dir);
                slash = dir.LastIndexOf('/');
            }
        }

        foreach (var rel in incomingRelPaths)
        {
            AddAncestors(rel);
        }

        foreach (var existing in existingFiles)
        {
            if (IsPreservedSaveFile(existing.RelativePath))
            {
                AddAncestors(existing.RelativePath);
            }
        }

        return needed;
    }

    private static IProgress<CopyProgress> CreateForwardingProgress(CopyProgressTracker tracker)
    {
        long previous = 0;
        return new SynchronousProgress<CopyProgress>(p =>
        {
            var delta = p.Bytes - previous;
            if (delta > 0)
            {
                previous = p.Bytes;
                tracker.Advance(p.File, delta);
            }
        });
    }

    private sealed class SaveChangingException(string message) : IOException(message);

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class HashingWriteStream(Stream inner, IncrementalHash hasher) : Stream
    {
        public long BytesWritten { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
            {
                return;
            }

            hasher.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 0)
            {
                return;
            }

            hasher.AppendData(buffer);
            inner.Write(buffer);
            BytesWritten += buffer.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return ValueTask.CompletedTask;
            }

            hasher.AppendData(buffer.Span);
            BytesWritten += buffer.Length;
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed record BackupFileEntry(string Name, long Size, string Sha256);

    private sealed record BackupManifest(
        int Format,
        DateTime CreatedUtc,
        BackupReason Reason,
        string TitleId,
        string Name,
        SavePlatform Platform,
        uint UserId,
        string UserName,
        ulong AccountId,
        string ConsoleHost,
        string Firmware,
        IReadOnlyList<string> Parts,
        long Size,
        IReadOnlyList<BackupFileEntry> Files);

    private sealed record ExportManifest(
        int Format,
        string TitleId,
        string Name,
        SavePlatform Platform,
        IReadOnlyList<string> Parts,
        DateTime ExportedUtc);

    private sealed record ExportZipItem(string ZipFullName, string RelativePath, long Length);

    private sealed record ExportImportPlan(
        List<string> Parts,
        Dictionary<string, List<ExportZipItem>> EntriesByPart,
        long TotalUploadBytes);
}
