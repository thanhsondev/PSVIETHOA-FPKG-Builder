using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Trạng thái của một lượt dump game.</summary>
public enum DumpState
{
    None,
    Starting,
    Counting,
    Running,
    Downloading,
    Done,
    Failed,
    Cancelled,
}

/// <summary>Thư mục đích trên PS5 đang có gì.</summary>
public enum DumpFound
{
    None,
    Unfinished,
    Done,
}

/// <summary>Những gì cần biết trước khi dump một game: firmware, có giải mã được không, game đang mở không, dung lượng gói và nơi đích.</summary>
public sealed record DumpCheck(
    string Firmware,
    bool CanDecrypt,
    bool IsOpen,
    string Running,
    long AppBytes,
    long PatchBytes,
    long AddonBytes,
    string? Path,
    long? FreeBytes,
    DumpFound Found);

/// <summary>Tuỳ chọn cho một lượt dump.</summary>
/// <param name="Addons">Dump kèm mọi DLC đang gắn của game.</param>
/// <param name="Decrypt">Giải mã và ký giả lại tệp chạy (gửi <c>decrypt,fself</c>).</param>
public sealed record DumpOptions(bool Addons, bool Decrypt);

/// <summary>Tiến độ một lượt dump đang chạy.</summary>
public sealed record DumpProgress(
    DumpState State,
    string Phase,
    string Current,
    long Bytes,
    long TotalBytes,
    long Files,
    long TotalFiles,
    double BytesPerSecond,
    TimeSpan? Left,
    TimeSpan Elapsed);

/// <summary>Kết quả một lượt dump đã xong.</summary>
public sealed record DumpResult(
    string Path,
    long Files,
    long Bytes,
    long Decrypted,
    long DecryptFailed,
    bool DecryptSkipped,
    long Plain,
    long Missing,
    long MissingBytes,
    IReadOnlyList<string> Addons,
    TimeSpan Elapsed);

/// <summary>
/// Nói chuyện với các lệnh <c>DUMP_*</c> của PSVIETHOA Helper để chép một game đã cài (của chính người dùng) ra một ổ của PS5 hoặc kéo thẳng về máy tính.
/// Mọi lỗi nghiệp vụ từ helper giữ nguyên <see cref="HelperException"/> cùng mã lỗi gốc (<c>no_space</c>, <c>exists</c>, <c>game_closed</c>, <c>other_running</c>…).
/// </summary>
public sealed class ConsoleDump(ConsoleLink link)
{
    private const string IncompleteFileName = "dump-incomplete.txt";
    private const string MissingFileName = "dump-missing.txt";
    private const string InfoFileName = "dump-info.json";
    private const string StagePrefix = "/data/psviethoa/helper/dump-stage";
    private const string MountsPrefix = "/mnt/sandbox/pfsmnt";
    private const int MaxWalkDepth = 48;
    private const int MaxMissingFileBytes = 16 * 1024 * 1024;
    private const int MaxParamJsonBytes = 512 * 1024;

    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly StringComparer LocalPathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public ConsoleLink Link { get; } = link;

    /// <summary>Thời gian im lặng tối đa khi mất mạng ngắn lúc theo dõi lượt dump trên PS5.</summary>
    internal TimeSpan QuietLimit { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Chu kỳ hỏi <c>DUMP_STATUS</c>.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Chu kỳ hỏi <c>INFO</c> trong lúc kéo cây game về máy tính để phát hiện game đã đóng.</summary>
    internal TimeSpan GameCheckInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Đo dung lượng trống trên máy tính; mặc định dùng <see cref="DiskSpaceAdvisor.Probe"/>.</summary>
    internal Func<string, long?>? LocalFreeSpace { get; init; }

    /// <summary>Kiểm tra trước khi dump: không đổi gì trên PS5.</summary>
    public async Task<DumpCheck> CheckAsync(string title, string? folder = null, CancellationToken ct = default)
    {
        var r = string.IsNullOrWhiteSpace(folder)
            ? await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_CHECK", title).ConfigureAwait(false)
            : await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_CHECK", title, folder).ConfigureAwait(false);

        string? path = r.Has("path") ? r.Text("path") : null;
        long? free = r.Has("free") && r.Number("free") >= 0 ? r.Number("free") : null;
        var found = r.Text("found") switch
        {
            "unfinished" => DumpFound.Unfinished,
            "done" => DumpFound.Done,
            _ => DumpFound.None,
        };

        return new DumpCheck(
            r.Text("fw"),
            r.Number("decrypt") != 0,
            r.Number("open") != 0,
            r.Text("running"),
            r.Number("app"),
            r.Number("patch"),
            r.Number("addcont"),
            path,
            free,
            found);
    }

    /// <summary>Dump game ra một ổ của PS5 (bộ nhớ trong, M.2, ổ mở rộng hoặc USB). Mất mạng ngắn tự nối lại tới 10 phút.</summary>
    public async Task<DumpResult> ToConsoleAsync(
        string title,
        string folder,
        DumpOptions options,
        IProgress<DumpProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var wireOptions = FormatOptions(options, lite: false);
        var started = await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_START", title, folder, wireOptions).ConfigureAwait(false);
        var jobId = started.Number("id");
        return await WatchConsoleDumpAsync(jobId, initialReply: null, emitTerminalDone: true, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Dump game PS5 (<c>PPSA*</c>) thẳng về máy tính theo chế độ <c>lite</c>:
    /// helper chỉ làm phần máy tính không tự đọc được (metadata, trophy, tệp chạy giải mã) rồi máy tính kéo nốt cây đang gắn bằng tải nhanh nhiều luồng.
    /// </summary>
    public async Task<DumpResult> ToComputerAsync(
        string title,
        string localFolder,
        DumpOptions options,
        IProgress<DumpProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsValidTitleId(title))
        {
            throw new HelperException("bad_title", title ?? string.Empty);
        }

        if (!title.StartsWith("PPSA", StringComparison.Ordinal))
        {
            throw new HelperException("ps5_only", title);
        }

        if (string.IsNullOrWhiteSpace(localFolder))
        {
            throw new ArgumentException(Loc.T("Files.Error.InvalidName"), nameof(localFolder));
        }

        var totalWatch = Stopwatch.StartNew();
        var baseDir = Path.GetFullPath(localFolder);
        var targetDir = Path.Combine(baseDir, title + "-app");
        EnsureStrictlyInside(targetDir, baseDir);

        // 1. Đọc phiên bản hiện có trên PS5 (nếu appmeta có) và kiểm tra dấu dở dang trước khi chạm vào ổ hay mở game.
        var titleStatus = await Link.Client.TitleAsync(title, ct: ct).ConfigureAwait(false);
        var contentVersion = titleStatus.Version ?? string.Empty;
        var existingMark = CheckExistingTarget(targetDir, title, contentVersion, options, out var resuming);

        var liteStarted = false;
        var dropped = false;
        var helperRunning = false;

        try
        {
            // 2. Bắt đầu DUMP_START … lite (kèm launch) và chờ helper làm xong phần stage.
            var wireOptions = FormatOptions(options, lite: true);
            var startReply = await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_START", title, "-", wireOptions).ConfigureAwait(false);
            liteStarted = true;
            helperRunning = true;
            var jobId = startReply.Number("id");

            var stageOutcome = await WatchConsoleDumpWithReplyAsync(jobId, initialReply: null, emitTerminalDone: false, progress, ct).ConfigureAwait(false);
            helperRunning = false;

            var stageAppPath = ValidateStagePath(stageOutcome.Result.Path);
            var stageRoot = ConsoleFilesProtocol.RemoteParent(stageAppPath);
            var files = new ConsoleFiles(Link);

            // Nếu TITLE chưa có contentVersion (ví dụ appmeta chưa có), đọc từ param.json trong stage hoặc cây đang gắn trước khi ghi gì.
            if (string.IsNullOrEmpty(contentVersion))
            {
                contentVersion = await TryReadContentVersionAsync(files, stageAppPath, $"{MountsPrefix}/{title}-app0", ct).ConfigureAwait(false);
                if (resuming && existingMark is not null && !string.Equals(existingMark.ContentVersion, contentVersion, StringComparison.Ordinal))
                {
                    throw new HelperException("other_dump", targetDir);
                }
            }

            // Lập kế hoạch tải cho game chính và từng DLC hợp lệ.
            var targets = new List<ComputerTarget>();
            var allAddons = new List<string>();
            var appTarget = await PlanTargetAsync(
                files,
                title,
                contentVersion,
                options,
                stagePath: stageAppPath,
                mountedPath: $"{MountsPrefix}/{title}-app0",
                localDir: targetDir,
                resuming: resuming,
                isAddon: false,
                ct).ConfigureAwait(false);
            targets.Add(appTarget);

            foreach (var rawAddon in stageOutcome.Result.Addons)
            {
                if (!IsSafeDlcName(rawAddon, title))
                {
                    continue;
                }

                var safeAddonFolder = SanitizeLocalName(rawAddon);
                var addonDir = Path.Combine(baseDir, safeAddonFolder);
                EnsureStrictlyInside(addonDir, baseDir);

                if (File.Exists(addonDir))
                {
                    continue;
                }

                if (Directory.Exists(addonDir))
                {
                    var addonMarkPath = Path.Combine(addonDir, IncompleteFileName);
                    if (!File.Exists(addonMarkPath))
                    {
                        // DLC đã hoàn tất từ trước: giữ nguyên, không ghi đè.
                        allAddons.Add(rawAddon);
                        continue;
                    }

                    var addonMark = ReadIncompleteMark(addonMarkPath);
                    if (addonMark is null || !MatchesMark(addonMark, title, contentVersion, options))
                    {
                        throw new HelperException("other_dump", addonDir);
                    }
                }

                allAddons.Add(rawAddon);
                var addonTarget = await PlanTargetAsync(
                    files,
                    title,
                    contentVersion,
                    options,
                    stagePath: ConsoleFilesProtocol.CombineRemote(stageRoot, rawAddon),
                    mountedPath: $"{MountsPrefix}/{rawAddon}",
                    localDir: addonDir,
                    resuming: Directory.Exists(addonDir),
                    isAddon: true,
                    ct).ConfigureAwait(false);
                targets.Add(addonTarget);
            }

            // Kiểm tra dung lượng trống trên máy tính bằng DiskSpaceAdvisor trước khi ghi.
            long totalExpectedFiles = 0;
            long totalExpectedBytes = 0;
            long keptFiles = 0;
            long keptBytes = 0;
            foreach (var t in targets)
            {
                totalExpectedFiles += t.ExpectedFiles.Count;
                totalExpectedBytes += t.TotalExpectedBytes;
                keptFiles += t.KeptFiles;
                keptBytes += t.KeptBytes;
            }

            var needBytes = Math.Max(0L, totalExpectedBytes - keptBytes);
            CheckLocalFreeSpace(baseDir, needBytes);

            // Đặt dấu dump-incomplete.txt (JSON) trước khi ghi tệp đầu tiên vào từng thư mục đích.
            var mark = new IncompleteMark(title, contentVersion, options.Addons, options.Decrypt);
            foreach (var t in targets)
            {
                Directory.CreateDirectory(t.LocalDir);
                await WriteIncompleteMarkAsync(Path.Combine(t.LocalDir, IncompleteFileName), mark, ct).ConfigureAwait(false);
            }

            // 3. Tải stage về trước rồi tải cây đang gắn; song song hỏi INFO mỗi vài giây để dừng ngay nếu game đóng.
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var monitorStopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var gameClosed = 0;
            var monitorTask = MonitorGameOpenAsync(title, downloadCts, () => Interlocked.Exchange(ref gameClosed, 1), monitorStopCts.Token);

            FileJobProgress? lastRate = null;
            var rateReporter = new FileProgressReporter(FileJobKind.Download, new SyncProgress<FileJobProgress>(p => lastRate = p), startScanning: false);
            var bytesToTransfer = Math.Max(0L, totalExpectedBytes - keptBytes);
            var filesToTransfer = Math.Max(0L, totalExpectedFiles - keptFiles);
            rateReporter.UpdateAbsolute(string.Empty, 0, bytesToTransfer, 0, filesToTransfer, scanning: false, force: true);

            void EmitDownloadProgress(string phase, string current, long transferredBytes, long transferredFiles, bool force = false)
            {
                if (progress is null)
                {
                    return;
                }

                var clampedBytes = Math.Max(0L, transferredBytes);
                var clampedFiles = Math.Max(0L, transferredFiles);
                rateReporter.UpdateAbsolute(current, clampedBytes, bytesToTransfer, clampedFiles, filesToTransfer, scanning: false, force: force);
                var speed = lastRate?.BytesPerSecond ?? 0.0;
                var left = lastRate?.Remaining;
                progress.Report(new DumpProgress(
                    DumpState.Downloading,
                    phase,
                    current,
                    Math.Min(totalExpectedBytes, keptBytes + clampedBytes),
                    totalExpectedBytes,
                    Math.Min(totalExpectedFiles, keptFiles + clampedFiles),
                    totalExpectedFiles,
                    speed,
                    left,
                    totalWatch.Elapsed));
            }

            EmitDownloadProgress("downloading", string.Empty, 0, 0, force: true);

            long baseTransferredBytes = 0;
            long baseTransferredFiles = 0;

            try
            {
                foreach (var t in targets)
                {
                    var phase = t.IsAddon ? "dlc" : "downloading";
                    var innerProgress = new SyncProgress<FileJobProgress>(p =>
                    {
                        if (p.Scanning)
                        {
                            return;
                        }

                        EmitDownloadProgress(phase, p.Current, baseTransferredBytes + p.Bytes, baseTransferredFiles + p.Files);
                    });

                    // Tải stage về trước (luôn ghi đè để chắc chắn có metadata và tệp giải mã mới nhất).
                    if (t.StageTopEntries.Count > 0)
                    {
                        var stageDl = await files.DownloadAsync(
                            t.StageTopEntries,
                            t.LocalDir,
                            ConflictChoice.Replace,
                            innerProgress,
                            downloadCts.Token,
                            skip: path => t.StageSkipPaths.Contains(path) || !IsSafeRemoteChild(path, t.StagePath, t.LocalDir)).ConfigureAwait(false);
                        await ThrowIfDownloadFailedAsync(stageDl, title, ct).ConfigureAwait(false);
                        baseTransferredBytes += stageDl.Bytes;
                        baseTransferredFiles += stageDl.Files;
                    }

                    // Tạo các thư mục trống đã có trong stage (ví dụ sce_sys/trophy2, sce_sys/uds).
                    foreach (var dir in t.StageDirs)
                    {
                        Directory.CreateDirectory(dir);
                    }

                    // Tải cây đang gắn: không đè tệp từ stage, bỏ tệp trong dump-missing.txt, giữ tệp đã có đúng cỡ.
                    if (t.MountedTopEntries.Count > 0)
                    {
                        var mountedDl = await files.DownloadAsync(
                            t.MountedTopEntries,
                            t.LocalDir,
                            ConflictChoice.Replace,
                            innerProgress,
                            downloadCts.Token,
                            skip: path => t.MountedSkipPaths.Contains(path) || !IsSafeRemoteChild(path, t.MountedPath, t.LocalDir)).ConfigureAwait(false);
                        await ThrowIfDownloadFailedAsync(mountedDl, title, ct).ConfigureAwait(false);
                        baseTransferredBytes += mountedDl.Bytes;
                        baseTransferredFiles += mountedDl.Files;
                    }

                    foreach (var dir in t.MountedDirs)
                    {
                        Directory.CreateDirectory(dir);
                    }
                }
            }
            catch (OperationCanceledException) when (Volatile.Read(ref gameClosed) != 0 && !ct.IsCancellationRequested)
            {
                throw new HelperException("game_closed", title);
            }
            catch (Exception ex) when (ex is IOException or HelperException && !ct.IsCancellationRequested)
            {
                if (Volatile.Read(ref gameClosed) != 0 || await IsGameClosedNowAsync(title).ConfigureAwait(false))
                {
                    throw new HelperException("game_closed", title);
                }

                throw;
            }
            finally
            {
                await monitorStopCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await monitorTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (Volatile.Read(ref gameClosed) != 0)
            {
                throw new HelperException("game_closed", title);
            }

            // 4. Kiểm số tệp và cỡ, chuyển danh sách thiếu ra cạnh thư mục, bỏ dấu dump-incomplete.txt, DUMP_DROP.
            long verifiedFiles = 0;
            long verifiedBytes = 0;
            foreach (var t in targets)
            {
                VerifyTargetFiles(t, out var filesCount, out var bytesCount);
                verifiedFiles += filesCount;
                verifiedBytes += bytesCount;
            }

            foreach (var t in targets)
            {
                // Chuyển danh sách tệp thiếu ra cạnh thư mục (<thư mục>-missing.txt) giống bản dump ra ổ PS5.
                HelperFtp.TryDeleteFile(Path.Combine(t.LocalDir, MissingFileName));
                HelperFtp.TryDeleteFile(Path.Combine(t.LocalDir, InfoFileName));
                if (t.MissingLines.Count > 0)
                {
                    var missingOut = t.LocalDir + "-missing.txt";
                    EnsureStrictlyInside(missingOut, baseDir);
                    await WriteMissingListAtomicAsync(missingOut, t.MissingLines, ct).ConfigureAwait(false);
                }

                // Bỏ dấu dở dang sau cùng.
                File.Delete(Path.Combine(t.LocalDir, IncompleteFileName));
            }

            await DropBestEffortAsync().ConfigureAwait(false);
            dropped = true;

            var elapsed = totalWatch.Elapsed;
            progress?.Report(new DumpProgress(
                DumpState.Done,
                "done",
                string.Empty,
                verifiedBytes,
                verifiedBytes,
                verifiedFiles,
                verifiedFiles,
                0,
                TimeSpan.Zero,
                elapsed));

            return new DumpResult(
                targetDir,
                verifiedFiles,
                verifiedBytes,
                stageOutcome.Result.Decrypted,
                stageOutcome.Result.DecryptFailed,
                stageOutcome.Result.DecryptSkipped,
                stageOutcome.Result.Plain,
                stageOutcome.Result.Missing,
                stageOutcome.Result.MissingBytes,
                allAddons,
                elapsed);
        }
        finally
        {
            if (helperRunning)
            {
                await CancelAndWaitStoppedBestEffortAsync().ConfigureAwait(false);
            }

            if (liteStarted && !dropped)
            {
                await DropBestEffortAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Mở lại ứng dụng khi helper vẫn đang chạy một lượt dump: theo dõi tiếp tới khi xong. Trả về null nếu không có lượt nào đang chạy.</summary>
    public async Task<DumpResult?> ResumeWatchingAsync(IProgress<DumpProgress>? progress = null, CancellationToken ct = default)
    {
        var r = await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_STATUS").ConfigureAwait(false);
        var state = ParseState(r.Text("state"));
        if (state is not (DumpState.Starting or DumpState.Counting or DumpState.Running))
        {
            return null;
        }

        var jobId = r.Number("id");
        return await WatchConsoleDumpAsync(jobId, initialReply: r, emitTerminalDone: true, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Game mà helper đang dump ra một ổ của PS5, và thư mục chứa bản dump đó; null khi không có. Lượt do một máy tính kéo về thì máy tính ấy theo dõi, không phải ở đây.</summary>
    public async Task<(string TitleId, string Folder)?> RunningAsync(CancellationToken ct = default)
    {
        var r = await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_STATUS").ConfigureAwait(false);
        return ParseState(r.Text("state")) is DumpState.Starting or DumpState.Counting or DumpState.Running && r.Number("lite") == 0 ? (r.Text("title"), r.Text("folder")) : null;
    }

    /// <summary>Ở một thư mục trên máy tính đã có bản dump của game này chưa. Không đọc được thì coi như chưa.</summary>
    public static DumpFound FoundAt(string localFolder, string title)
    {
        var target = Path.Combine(localFolder, title + "-app");
        return File.Exists(Path.Combine(target, IncompleteFileName)) ? DumpFound.Unfinished : Path.Exists(target) ? DumpFound.Done : DumpFound.None;
    }

    /// <summary>Yêu cầu helper dừng lượt dump đang chạy và đợi nó dừng hẳn. Không báo lỗi nếu không có lượt nào.</summary>
    public async Task CancelAsync()
    {
        try
        {
            await Link.Client.SendAsync(ShortTimeout, CancellationToken.None, "DUMP_CANCEL").ConfigureAwait(false);
        }
        catch (HelperException ex) when (ex.Code == "no_dump")
        {
            return;
        }

        await WaitStoppedAsync().ConfigureAwait(false);
    }

    // ── Nội bộ: theo dõi DUMP_STATUS trên PS5 ────────────────────────────────

    private async Task<DumpResult> WatchConsoleDumpAsync(
        long expectedId,
        HelperReply? initialReply,
        bool emitTerminalDone,
        IProgress<DumpProgress>? progress,
        CancellationToken ct) =>
        (await WatchConsoleDumpWithReplyAsync(expectedId, initialReply, emitTerminalDone, progress, ct).ConfigureAwait(false)).Result;

    private async Task<(DumpResult Result, HelperReply Reply)> WatchConsoleDumpWithReplyAsync(
        long expectedId,
        HelperReply? initialReply,
        bool emitTerminalDone,
        IProgress<DumpProgress>? progress,
        CancellationToken ct)
    {
        FileJobProgress? lastRate = null;
        var rateReporter = new FileProgressReporter(FileJobKind.Copy, new SyncProgress<FileJobProgress>(p => lastRate = p), startScanning: true);
        var quietClock = Stopwatch.StartNew();
        var attempt = 0;
        var next = initialReply;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                HelperReply r;
                if (next is not null)
                {
                    r = next;
                    next = null;
                    quietClock.Restart();
                    attempt = 0;
                }
                else
                {
                    try
                    {
                        r = await Link.Client.SendAsync(ShortTimeout, ct, "DUMP_STATUS").ConfigureAwait(false);
                        quietClock.Restart();
                        attempt = 0;
                    }
                    catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
                    {
                        if (quietClock.Elapsed >= QuietLimit)
                        {
                            throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                        }

                        var backoffMs = Math.Min(3000, 500 * (1 << Math.Min(attempt++, 3)));
                        var leftMs = (int)Math.Max(50, (QuietLimit - quietClock.Elapsed).TotalMilliseconds);
                        await Task.Delay(Math.Min(backoffMs, leftMs), ct).ConfigureAwait(false);
                        continue;
                    }
                }

                var state = ParseState(r.Text("state"));
                var id = r.Number("id");
                if (state == DumpState.None || (expectedId > 0 && id != expectedId))
                {
                    throw new IOException(Loc.T("Files.Error.HelperRestarted"));
                }

                var phase = r.Text("phase");
                var current = r.Text("current");
                var files = r.Number("files");
                var totalFiles = r.Number("total_files");
                var bytes = r.Number("bytes");
                var totalBytes = r.Number("total_bytes");
                var keptBytes = r.Number("kept_bytes");
                var elapsed = TimeSpan.FromSeconds(r.Number("elapsed"));

                // Phần đã có từ lượt trước (kept_bytes) không được tính vào tốc độ.
                var scanning = state is DumpState.Starting or DumpState.Counting
                               || phase is "starting" or "counting" or "clearing" or "resuming";
                var freshBytes = Math.Max(0L, bytes - keptBytes);
                var freshTotal = Math.Max(0L, totalBytes - keptBytes);
                var terminal = state is DumpState.Done or DumpState.Failed or DumpState.Cancelled;

                rateReporter.UpdateAbsolute(current, freshBytes, freshTotal, files, totalFiles, scanning, force: true);

                if (!terminal || (state == DumpState.Done && emitTerminalDone) || state is DumpState.Failed or DumpState.Cancelled)
                {
                    var speed = terminal || scanning ? 0.0 : (lastRate?.BytesPerSecond ?? 0.0);
                    var left = state == DumpState.Done ? TimeSpan.Zero : (terminal || scanning ? null : lastRate?.Remaining);
                    progress?.Report(new DumpProgress(
                        state,
                        phase.Length > 0 ? phase : state.ToString().ToLowerInvariant(),
                        current,
                        bytes,
                        totalBytes,
                        files,
                        totalFiles,
                        speed,
                        left,
                        elapsed));
                }

                if (state == DumpState.Done)
                {
                    var addons = r.Rows
                        .Select(row => row.Text("name"))
                        .Where(name => name.Length > 0)
                        .ToList();

                    var result = new DumpResult(
                        r.Text("path"),
                        files,
                        bytes,
                        r.Number("decrypted"),
                        r.Number("decrypt_failed"),
                        r.Number("decrypt_skipped") != 0,
                        r.Number("plain"),
                        r.Number("missing"),
                        r.Number("missing_bytes"),
                        addons,
                        elapsed);
                    return (result, r);
                }

                if (state == DumpState.Failed)
                {
                    var code = r.Text("error");
                    throw new HelperException(code.Length > 0 ? code : "io", r.Text("detail"));
                }

                if (state == DumpState.Cancelled)
                {
                    throw new OperationCanceledException(ct);
                }

                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CancelAndWaitStoppedBestEffortAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task CancelAndWaitStoppedBestEffortAsync()
    {
        try
        {
            await CancelAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task WaitStoppedAsync()
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < StopWaitTimeout)
        {
            try
            {
                var r = await Link.Client.SendAsync(TimeSpan.FromSeconds(5), CancellationToken.None, "DUMP_STATUS").ConfigureAwait(false);
                var state = ParseState(r.Text("state"));
                if (state is not (DumpState.Starting or DumpState.Counting or DumpState.Running))
                {
                    return;
                }
            }
            catch
            {
                return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    private async Task DropBestEffortAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Link.Client.SendAsync(TimeSpan.FromSeconds(5), cts.Token, "DUMP_DROP").ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // ── Nội bộ: kéo thẳng về máy tính (lite) ────────────────────────────────

    private sealed record IncompleteMark(string TitleId, string ContentVersion, bool Addons, bool Decrypt);

    private sealed class ComputerTarget(string stagePath, string mountedPath, string localDir, bool isAddon)
    {
        public string StagePath { get; } = stagePath;
        public string MountedPath { get; } = mountedPath;
        public string LocalDir { get; } = localDir;
        public bool IsAddon { get; } = isAddon;
        public List<ConsoleEntry> StageTopEntries { get; } = [];
        public HashSet<string> StageSkipPaths { get; } = new(StringComparer.Ordinal);
        public List<string> StageDirs { get; } = [];
        public List<ConsoleEntry> MountedTopEntries { get; } = [];
        public HashSet<string> MountedSkipPaths { get; } = new(StringComparer.Ordinal);
        public List<string> MountedDirs { get; } = [];
        public List<string> MissingLines { get; } = [];
        public Dictionary<string, long> ExpectedFiles { get; } = new(LocalPathComparer);
        public long TotalExpectedBytes { get; set; }
        public long KeptFiles { get; set; }
        public long KeptBytes { get; set; }
    }

    private static IncompleteMark? CheckExistingTarget(
        string targetDir,
        string title,
        string contentVersion,
        DumpOptions options,
        out bool resuming)
    {
        resuming = false;
        if (File.Exists(targetDir))
        {
            throw new HelperException("exists", targetDir);
        }

        if (!Directory.Exists(targetDir))
        {
            return null;
        }

        var markPath = Path.Combine(targetDir, IncompleteFileName);
        if (!File.Exists(markPath))
        {
            throw new HelperException("exists", targetDir);
        }

        var mark = ReadIncompleteMark(markPath);
        if (mark is null
            || !string.Equals(mark.TitleId, title, StringComparison.Ordinal)
            || mark.Addons != options.Addons
            || mark.Decrypt != options.Decrypt
            || (!string.IsNullOrEmpty(contentVersion) && !string.Equals(mark.ContentVersion, contentVersion, StringComparison.Ordinal)))
        {
            throw new HelperException("other_dump", targetDir);
        }

        resuming = true;
        return mark;
    }

    private static bool MatchesMark(IncompleteMark mark, string title, string contentVersion, DumpOptions options) =>
        string.Equals(mark.TitleId, title, StringComparison.Ordinal)
        && string.Equals(mark.ContentVersion, contentVersion, StringComparison.Ordinal)
        && mark.Addons == options.Addons
        && mark.Decrypt == options.Decrypt;

    private static IncompleteMark? ReadIncompleteMark(string path)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var mark = JsonSerializer.Deserialize<IncompleteMark>(text, JsonOptions);
            return mark is not null && !string.IsNullOrEmpty(mark.TitleId) ? mark : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteIncompleteMarkAsync(string path, IncompleteMark mark, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(mark, JsonOptions) + "\n";
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task WriteMissingListAtomicAsync(string path, IReadOnlyList<string> lines, CancellationToken ct)
    {
        var text = string.Join("\n", lines) + "\n";
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    private void CheckLocalFreeSpace(string baseDir, long needBytes)
    {
        if (needBytes <= 0)
        {
            return;
        }

        var free = LocalFreeSpace is not null
            ? LocalFreeSpace(baseDir)
            : DiskSpaceAdvisor.Probe(baseDir)?.FreeBytes;

        if (free is { } available && available < needBytes)
        {
            throw new HelperException("no_space", $"{needBytes.ToString(CultureInfo.InvariantCulture)} {available.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private async Task<string> TryReadContentVersionAsync(ConsoleFiles files, string stageAppPath, string mountedAppPath, CancellationToken ct)
    {
        foreach (var candidate in new[] { stageAppPath + "/sce_sys/param.json", mountedAppPath + "/sce_sys/param.json" })
        {
            try
            {
                var bytes = await files.ReadHeadAsync(candidate, MaxParamJsonBytes, ct).ConfigureAwait(false);
                if (bytes.Length == 0)
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.TryGetProperty("contentVersion", out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString() ?? string.Empty;
                }
            }
            catch
            {
            }
        }

        return string.Empty;
    }

    private async Task<ComputerTarget> PlanTargetAsync(
        ConsoleFiles files,
        string title,
        string contentVersion,
        DumpOptions options,
        string stagePath,
        string mountedPath,
        string localDir,
        bool resuming,
        bool isAddon,
        CancellationToken ct)
    {
        var target = new ComputerTarget(stagePath, mountedPath, localDir, isAddon);
        var stageRelPaths = new HashSet<string>(StringComparer.Ordinal);
        var stageLocalPaths = new HashSet<string>(LocalPathComparer);
        var missingRelPaths = new HashSet<string>(StringComparer.Ordinal);

        // 1. Quét thư mục stage trên PS5 (nếu có): đọc dump-missing.txt, bỏ dump-info.json, ghi nhận mọi tệp lấy từ stage.
        IReadOnlyList<ConsoleEntry>? stageTop = null;
        try
        {
            stageTop = await files.ListAsync(stagePath, ct).ConfigureAwait(false);
        }
        catch (HelperException ex) when (ex.Code == "missing")
        {
        }

        if (stageTop is not null)
        {
            var dirQueue = new Queue<(string RemoteDir, string RelDir, string LocalDir, int Depth)>();
            foreach (var entry in stageTop)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsSafeEntryName(entry.Name))
                {
                    target.StageSkipPaths.Add(entry.Path);
                    continue;
                }

                if (entry.Kind == EntryKind.File && string.Equals(entry.Name, InfoFileName, StringComparison.OrdinalIgnoreCase))
                {
                    target.StageSkipPaths.Add(entry.Path);
                    continue;
                }

                if (entry.Kind == EntryKind.File && string.Equals(entry.Name, MissingFileName, StringComparison.OrdinalIgnoreCase))
                {
                    target.StageSkipPaths.Add(entry.Path);
                    await LoadMissingListAsync(files, entry, missingRelPaths, target.MissingLines, ct).ConfigureAwait(false);
                    continue;
                }

                if (entry.Kind is EntryKind.Link or EntryKind.Other)
                {
                    target.StageSkipPaths.Add(entry.Path);
                    continue;
                }

                var safeName = SanitizeLocalName(entry.Name);
                var childLocal = Path.Combine(localDir, safeName);
                if (!IsStrictlyInside(childLocal, localDir))
                {
                    target.StageSkipPaths.Add(entry.Path);
                    continue;
                }

                target.StageTopEntries.Add(entry);
                if (entry.Kind == EntryKind.Folder)
                {
                    target.StageDirs.Add(childLocal);
                    dirQueue.Enqueue((entry.Path, entry.Name, childLocal, 1));
                }
                else if (entry.Kind == EntryKind.File)
                {
                    var size = Math.Max(0L, entry.Size);
                    stageRelPaths.Add(entry.Name);
                    stageLocalPaths.Add(childLocal);
                    target.ExpectedFiles[childLocal] = size;
                }
            }

            while (dirQueue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (remoteDir, relDir, curLocal, depth) = dirQueue.Dequeue();
                if (depth > MaxWalkDepth)
                {
                    continue;
                }

                var children = await files.ListAsync(remoteDir, ct).ConfigureAwait(false);
                foreach (var child in children)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!IsSafeEntryName(child.Name) || child.Kind is EntryKind.Link or EntryKind.Other)
                    {
                        target.StageSkipPaths.Add(child.Path);
                        continue;
                    }

                    var safeName = SanitizeLocalName(child.Name);
                    var childLocal = Path.Combine(curLocal, safeName);
                    if (!IsStrictlyInside(childLocal, localDir))
                    {
                        target.StageSkipPaths.Add(child.Path);
                        continue;
                    }

                    var childRel = relDir + "/" + child.Name;
                    if (child.Kind == EntryKind.Folder)
                    {
                        target.StageDirs.Add(childLocal);
                        dirQueue.Enqueue((child.Path, childRel, childLocal, depth + 1));
                    }
                    else if (child.Kind == EntryKind.File)
                    {
                        var size = Math.Max(0L, child.Size);
                        stageRelPaths.Add(childRel);
                        stageLocalPaths.Add(childLocal);
                        target.ExpectedFiles[childLocal] = size;
                    }
                }
            }
        }

        // 2. Quét cây đang gắn (/mnt/sandbox/pfsmnt/<mã>-app0 hoặc DLC): bỏ tệp từ stage, bỏ tệp thiếu, giữ tệp đã có đúng cỡ.
        IReadOnlyList<ConsoleEntry> mountedTop;
        try
        {
            mountedTop = await files.ListAsync(mountedPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HelperException or IOException && !ct.IsCancellationRequested)
        {
            if (await IsGameClosedNowAsync(title).ConfigureAwait(false))
            {
                throw new HelperException("game_closed", title);
            }

            throw;
        }

        var mQueue = new Queue<(string RemoteDir, string RelDir, string LocalDir, int Depth)>();
        foreach (var entry in mountedTop)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSafeEntryName(entry.Name) || entry.Kind is EntryKind.Link or EntryKind.Other)
            {
                target.MountedSkipPaths.Add(entry.Path);
                continue;
            }

            var safeName = SanitizeLocalName(entry.Name);
            var childLocal = Path.Combine(localDir, safeName);
            if (!IsStrictlyInside(childLocal, localDir))
            {
                target.MountedSkipPaths.Add(entry.Path);
                continue;
            }

            if (entry.Kind == EntryKind.Folder)
            {
                target.MountedTopEntries.Add(entry);
                target.MountedDirs.Add(childLocal);
                mQueue.Enqueue((entry.Path, entry.Name, childLocal, 1));
            }
            else if (entry.Kind == EntryKind.File)
            {
                if (ShouldSkipMountedFile(entry, entry.Name, childLocal, stageRelPaths, stageLocalPaths, missingRelPaths, resuming, target))
                {
                    target.MountedSkipPaths.Add(entry.Path);
                    continue;
                }

                target.MountedTopEntries.Add(entry);
            }
        }

        while (mQueue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (remoteDir, relDir, curLocal, depth) = mQueue.Dequeue();
            if (depth > MaxWalkDepth)
            {
                continue;
            }

            IReadOnlyList<ConsoleEntry> children;
            try
            {
                children = await files.ListAsync(remoteDir, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HelperException or IOException && !ct.IsCancellationRequested)
            {
                if (await IsGameClosedNowAsync(title).ConfigureAwait(false))
                {
                    throw new HelperException("game_closed", title);
                }

                throw;
            }

            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsSafeEntryName(child.Name) || child.Kind is EntryKind.Link or EntryKind.Other)
                {
                    target.MountedSkipPaths.Add(child.Path);
                    continue;
                }

                var safeName = SanitizeLocalName(child.Name);
                var childLocal = Path.Combine(curLocal, safeName);
                if (!IsStrictlyInside(childLocal, localDir))
                {
                    target.MountedSkipPaths.Add(child.Path);
                    continue;
                }

                var childRel = relDir + "/" + child.Name;
                if (child.Kind == EntryKind.Folder)
                {
                    target.MountedDirs.Add(childLocal);
                    mQueue.Enqueue((child.Path, childRel, childLocal, depth + 1));
                }
                else if (child.Kind == EntryKind.File)
                {
                    if (ShouldSkipMountedFile(child, childRel, childLocal, stageRelPaths, stageLocalPaths, missingRelPaths, resuming, target))
                    {
                        target.MountedSkipPaths.Add(child.Path);
                    }
                }
            }
        }

        long totalBytes = 0;
        foreach (var size in target.ExpectedFiles.Values)
        {
            totalBytes += size;
        }

        target.TotalExpectedBytes = totalBytes;
        return target;
    }

    private static bool ShouldSkipMountedFile(
        ConsoleEntry entry,
        string relPath,
        string localPath,
        HashSet<string> stageRelPaths,
        HashSet<string> stageLocalPaths,
        HashSet<string> missingRelPaths,
        bool resuming,
        ComputerTarget target)
    {
        if (stageRelPaths.Contains(relPath) || stageLocalPaths.Contains(localPath))
        {
            return true;
        }

        if (missingRelPaths.Contains(relPath))
        {
            return true;
        }

        var size = Math.Max(0L, entry.Size);
        target.ExpectedFiles[localPath] = size;

        if (resuming && File.Exists(localPath))
        {
            try
            {
                if (new FileInfo(localPath).Length == size)
                {
                    target.KeptFiles++;
                    target.KeptBytes += size;
                    return true;
                }
            }
            catch (IOException)
            {
            }
        }

        return false;
    }

    private static async Task LoadMissingListAsync(
        ConsoleFiles files,
        ConsoleEntry entry,
        HashSet<string> missingRelPaths,
        List<string> missingLines,
        CancellationToken ct)
    {
        if (entry.Size <= 0)
        {
            return;
        }

        var limit = (int)Math.Min(entry.Size, MaxMissingFileBytes);
        var raw = await files.ReadHeadAsync(entry.Path, limit, ct).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(raw);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || !IsSafeRelativePath(line))
            {
                continue;
            }

            if (missingRelPaths.Add(line))
            {
                missingLines.Add(line);
            }
        }
    }

    private async Task MonitorGameOpenAsync(
        string title,
        CancellationTokenSource downloadCts,
        Action onGameClosed,
        CancellationToken monitorCt)
    {
        try
        {
            while (!monitorCt.IsCancellationRequested)
            {
                await Task.Delay(GameCheckInterval, monitorCt).ConfigureAwait(false);
                try
                {
                    var info = await Link.Client.InfoAsync(monitorCt).ConfigureAwait(false);
                    if (!string.Equals(info.RunningTitleId, title, StringComparison.Ordinal))
                    {
                        onGameClosed();
                        await downloadCts.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
                catch (OperationCanceledException) when (monitorCt.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex))
                {
                    // Rớt mạng ngắn: bỏ qua lượt kiểm tra này, đợi chu kỳ sau.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> IsGameClosedNowAsync(string title)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var info = await Link.Client.InfoAsync(cts.Token).ConfigureAwait(false);
            return !string.Equals(info.RunningTitleId, title, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private async Task ThrowIfDownloadFailedAsync(FileJobResult result, string title, CancellationToken ct)
    {
        if (result.Failed.Count == 0)
        {
            return;
        }

        if (!ct.IsCancellationRequested && await IsGameClosedNowAsync(title).ConfigureAwait(false))
        {
            throw new HelperException("game_closed", title);
        }

        var first = result.Failed[0];
        throw new HelperException("io", $"{first.Item}: {first.Reason}");
    }

    private static void VerifyTargetFiles(ComputerTarget target, out long files, out long bytes)
    {
        files = 0;
        bytes = 0;
        foreach (var (localPath, expectedSize) in target.ExpectedFiles)
        {
            if (!File.Exists(localPath))
            {
                throw new HelperException("io", $"missing file after download: {localPath}");
            }

            var actual = new FileInfo(localPath).Length;
            if (actual != expectedSize)
            {
                throw new HelperException("io", $"size mismatch for {localPath}: got {actual}, expected {expectedSize}");
            }

            files++;
            bytes += actual;
        }
    }

    // ── Nội bộ: kiểm tra tên, đường dẫn và định dạng lệnh ───────────────────

    private static string FormatOptions(DumpOptions options, bool lite)
    {
        var parts = new List<string>(5) { "launch" };
        if (options.Addons)
        {
            parts.Add("dlc");
        }

        if (options.Decrypt)
        {
            parts.Add("decrypt");
            parts.Add("fself");
        }

        if (lite)
        {
            parts.Add("lite");
        }

        return string.Join(',', parts);
    }

    private static DumpState ParseState(string state) => state switch
    {
        "starting" => DumpState.Starting,
        "counting" => DumpState.Counting,
        "running" => DumpState.Running,
        "done" => DumpState.Done,
        "failed" => DumpState.Failed,
        "cancelled" => DumpState.Cancelled,
        _ => DumpState.None,
    };

    private static bool IsValidTitleId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length != 9)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            if (id[i] is < 'A' or > 'Z')
            {
                return false;
            }
        }

        for (var i = 4; i < 9; i++)
        {
            if (id[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static string ValidateStagePath(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath))
        {
            throw new HelperException("bad_path", rawPath ?? string.Empty);
        }

        string norm;
        try
        {
            norm = ConsoleFilesProtocol.NormalizeRemotePath(rawPath);
        }
        catch (ArgumentException)
        {
            throw new HelperException("bad_path", rawPath);
        }

        if (!norm.StartsWith(StagePrefix + "/", StringComparison.Ordinal))
        {
            throw new HelperException("bad_path", rawPath);
        }

        return norm;
    }

    internal static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] is '/' or '\\' || path.Contains('\\') || path.Contains('\0') || Path.IsPathRooted(path))
        {
            return false;
        }

        foreach (var seg in path.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeEntryName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name is not ("." or "..")
        && !name.Contains('/')
        && !name.Contains('\\')
        && !name.Contains('\0')
        && !Path.IsPathRooted(name);

    internal static bool IsSafeDlcName(string? name, string titleId) =>
        IsSafeEntryName(name)
        && name!.Length >= 20
        && name.Length < 96
        && name.Contains($"-{titleId}_00-", StringComparison.Ordinal)
        && name.EndsWith("-ac", StringComparison.Ordinal);

    private static string SanitizeLocalName(string remoteName) =>
        HelperFtp.SanitizeWindowsSegment(remoteName, "item", maxLength: 180);

    internal static bool IsSafeRemoteChild(string remotePath, string remoteRoot, string localRoot)
    {
        if (string.IsNullOrEmpty(remotePath) || !remotePath.StartsWith(remoteRoot + "/", StringComparison.Ordinal))
        {
            return false;
        }

        var rel = remotePath[(remoteRoot.Length + 1)..];
        if (!IsSafeRelativePath(rel))
        {
            return false;
        }

        var cur = localRoot;
        foreach (var seg in rel.Split('/'))
        {
            cur = Path.Combine(cur, SanitizeLocalName(seg));
        }

        return IsStrictlyInside(cur, localRoot);
    }

    internal static bool IsStrictlyInside(string candidate, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate);
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return fullCandidate.Length > fullRoot.Length
            && fullCandidate.StartsWith(fullRoot, cmp)
            && (fullCandidate[fullRoot.Length] == Path.DirectorySeparatorChar || fullCandidate[fullRoot.Length] == Path.AltDirectorySeparatorChar);
    }

    private static void EnsureStrictlyInside(string candidate, string root)
    {
        if (!IsStrictlyInside(candidate, root))
        {
            throw new HelperException("bad_path", candidate);
        }
    }

    /// <summary>Chạy hàm nhận tiến độ ngay trên luồng gọi để số liệu tốc độ không bị trễ sang luồng khác.</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
