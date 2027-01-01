using System.Diagnostics;
using LibProsperoPkg;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Engine của ứng dụng (<see cref="BuildRequest.NativeEngine"/>), đường duy nhất cho gói ứng dụng chuẩn SDK Sony trên macOS và Linux: engine .NET chạy đúng dự án
/// GP5 mà công cụ đưa cho SDK Sony, với bộ nén nhanh. Windows chỉ dùng nó khi được yêu cầu.
/// </summary>
public sealed partial class BuildEngine
{
    /// <summary>
    /// Tạo gói bằng engine .NET. Trả về null khi lượt này không dùng được (chế độ tự động) — người gọi đi tiếp đường cũ, chưa có gì bị thay đổi.
    /// </summary>
    private static async Task<BuildOutcome?> TryBuildNativeAsync(
        BuildRequest original,
        Action<LogEntry> log,
        IProgress<BuildProgress>? progress,
        CancellationToken cancellationToken,
        Func<string, bool>? diskFullRetry,
        Func<IReadOnlyList<string>, OutputConflictChoice>? onOutputConflict)
    {
        var source = await Task.Run(() => SourceLocator.Resolve(original.SourcePath), cancellationToken).ConfigureAwait(false);
        if (!NativePackageBuilder.Supports(original, source, out var problem))
        {
            if (original.NativeEngine == NativeEngineMode.Required)
            {
                throw new InvalidOperationException(Loc.F(SonySdkToolchain.IsSupported ? "Native.Required" : "Native.RequiredOlderEngine", problem ?? "?"));
            }

            if (!SonySdkToolchain.IsSupported)
            {
                // Engine cũ nhận gói đầy đủ của mọi loại; bản cập nhật thì chỉ engine này làm được.
                if (!string.IsNullOrWhiteSpace(original.SdkReferencePackage))
                {
                    throw new InvalidOperationException(Loc.F("Native.UpdateUnavailable", problem ?? "?"));
                }

                log(new LogEntry(LogLevel.Info, Loc.F("Native.PlanOlderEngineWhy", problem ?? "?")));
                return null;
            }

            // Loại gói cả SDK Sony cũng không làm (DLC, homebrew, ảnh Native, dự án .gp5): đường cũ tự ghi lý do.
            if (SonySdkBuilder.Supports(original, source, out _))
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Native.PlanOff", problem ?? "?")));
            }

            return null;
        }

        // Bản sao riêng: chuẩn hoá nguồn như SDK Sony (ParamPatch đọc cờ này) mà không đụng tới yêu cầu của đường cũ.
        var request = original.Clone();
        request.SonySdkActive = true;
        ApplySonySettings(request);
        Directory.CreateDirectory(request.OutputFolder);
        Directory.CreateDirectory(request.TemporaryFolder);
        await Task.Run(() => ResolveOutputConflict(request.OutputFolder, request.ContentId, onOutputConflict, log, cancellationToken, request.SdkReferencePackage, request.InstalledUpdates), cancellationToken).ConfigureAwait(false);
        if (!PatchMergeApplies(request, source))
        {
            // Thư mục update có thể không có keystone: keystone lấy từ gói gốc, kiểm tra khi dựng GP5.
            await Task.Run(() => RequireKeystone(source), cancellationToken).ConfigureAwait(false);
        }

        var started = DateTime.UtcNow;
        try
        {
            return await FirstFailureAsync(() => BuildNativeAsync(request, source, log, progress, cancellationToken, diskFullRetry)).ConfigureAwait(false);
        }
        catch (Exception ex) when (original.NativeEngine == NativeEngineMode.Automatic && original.UseSonySdk && IsEngineFault(ex) && OtherEngine(original, source) is not null)
        {
            // Lưới an toàn của chế độ tự động: game nào các bản trước đóng gói được thì vẫn phải đóng gói được.
            log(new LogEntry(LogLevel.Warning, Loc.F(OtherEngine(original, source)!, ex.Message)));
            await Task.Run(() => DeleteFailedPackage(request, started), CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsEngineFault(ex))
        {
            // Không engine nào làm thay: gói đã ghi mà không qua kiểm tra thì không được nằm lại để có người cài nhầm.
            await Task.Run(() => DeleteFailedPackage(request, started), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Nhiều luồng cùng dừng thì lỗi tới đây là một gói lỗi. Lấy ra đúng một lỗi, ưu tiên lỗi đọc nguồn: để nguyên thì nó trông như lỗi của engine, và cả game lại được
    /// nén thêm lần nữa bằng engine cũ rồi cũng dừng ở đúng tệp đó.
    /// </summary>
    private static async Task<BuildOutcome> FirstFailureAsync(Func<Task<BuildOutcome>> build)
    {
        try
        {
            return await build().ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            var causes = ex.Flatten().InnerExceptions.Where(inner => inner is not OperationCanceledException).ToList();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(causes.Find(inner => !IsEngineFault(inner)) ?? causes.FirstOrDefault() ?? ex);
            throw;
        }
    }

    /// <summary>
    /// Engine làm thay khi engine này dừng vì lỗi của chính nó (khoá của dòng nhật ký); null = không có, lỗi được báo ra. Gói đầy đủ: engine cũ, trên Windows là SDK
    /// Sony. Bản cập nhật: chỉ SDK Sony, và chỉ trên gói gốc do chính nó tạo ra.
    /// </summary>
    private static string? OtherEngine(BuildRequest request, SourceInfo source)
    {
        var update = !string.IsNullOrWhiteSpace(request.SdkReferencePackage);
        if (!SonySdkToolchain.IsSupported)
        {
            return update ? null : "Native.FailedUsingOldEngine";
        }

        if (update && SonySdkReferenceProbe.Probe(request.SdkReferencePackage!) != SonySdkReferenceOrigin.PublishingTools)
        {
            return null;
        }

        return source.IsGp5 ? "Native.FailedUsingOldEngine" : SonySdkToolchain.Resolve(out _) != null ? "Native.FailedUsingSdk" : null;
    }

    /// <summary>Lỗi của chính engine (dữ liệu nó không xử lý được, gói không qua kiểm tra), không phải lỗi đọc/ghi đĩa, đầu vào sai hay người dùng huỷ.</summary>
    private static bool IsEngineFault(Exception ex) =>
        ex is not (OperationCanceledException or BuildValidationException or IOException or UnauthorizedAccessException) && !ex.Data.Contains(NativePackageBuilder.SourceFault);

    /// <summary>Gói hỏng do chính lượt này ghi: xoá để engine làm thay không hỏi về một tệp trùng tên. Tệp có từ trước không bị đụng tới.</summary>
    private static void DeleteFailedPackage(BuildRequest request, DateTime started)
    {
        var update = !string.IsNullOrWhiteSpace(request.SdkReferencePackage);
        string[] names = update
            ? [SonySdkBuilder.PackageFileName(request.ContentId, request.Version, patch: true), SonySdkBuilder.CompanionFileName(request.ContentId, request.Version)]
            : [SonySdkBuilder.PackageFileName(request.ContentId, request.Version)];
        foreach (var path in names.Select(name => Path.Combine(request.OutputFolder, name)))
        {
            try
            {
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) >= started)
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Chỗ để kiểm thử giả một lỗi của engine.</summary>
    internal static Action? EngineFaultForTests { get; set; }

    private static async Task<BuildOutcome> BuildNativeAsync(
        BuildRequest request,
        SourceInfo source,
        Action<LogEntry> log,
        IProgress<BuildProgress>? progress,
        CancellationToken cancellationToken,
        Func<string, bool>? diskFullRetry)
    {
        var strategy = source.IsExFat
            ? await Task.Run(() => DecideStrategy(request, source, log), cancellationToken).ConfigureAwait(false)
            : ExFatStrategy.Auto;
        var sourcePhase = source.IsExFat
            ? strategy == ExFatStrategy.Mount ? PhaseCatalog.Mount : PhaseCatalog.Extract
            : source.IsUfs ? PhaseCatalog.Extract : null;
        // Bản cập nhật từ thư mục: tệp gói gốc có mà nguồn không có thì lấy lại từ gói gốc (hoặc thư mục game gốc).
        var update = !string.IsNullOrWhiteSpace(request.SdkReferencePackage);
        using var reference = update ? await Task.Run(() => OpenReference(request, source, cancellationToken), cancellationToken).ConfigureAwait(false) : null;
        var merge = PatchMergeApplies(request, source)
            ? await Task.Run(() => PlanPatchMerge(request, source.Path, cancellationToken), cancellationToken).ConfigureAwait(false)
            : null;
        if (merge is { FromPackage: true })
        {
            sourcePhase ??= PhaseCatalog.Extract;
        }

        var stopwatch = Stopwatch.StartNew();
        var tracker = new ProgressTracker(stopwatch, PhaseCatalog.Sequence(request.ComputeSha256, sourcePhase, request.FullVerify, native: true));
        LogPlan(request, source, source.IsGp5 ? Gp5ProjectInfo.Load(source.Path) : null, KrakenBackendKind.BuiltIn, null, true, log);
        log(new LogEntry(LogLevel.Success, Loc.F("Native.PlanOn", LibraryVersion)));
        log(new LogEntry(LogLevel.Info, Loc.F(
            "Plan.KrakenFast",
            request.KrakenLevel,
            BuildPresets.KrakenLevelName(request.KrakenLevel),
            request.Threads > 0 ? request.Threads : Environment.ProcessorCount)));
        if (reference != null)
        {
            log(new LogEntry(LogLevel.Info, Loc.F("Native.UpdateBuilding", reference.Image.Path, ContentVersion(reference.Param), Formatters.Size(new FileInfo(reference.Image.Path).Length))));
            if (request.InstalledUpdates.Count > 0)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Native.UpdateInstalled", string.Join(" + ", reference.Image.Stack.Paths.Skip(1).Select(Path.GetFileName)))));
            }
        }

        progress?.Report(tracker.Current);

        using var sleepGuard = request.PreventSleep ? SleepInhibitor.TryAcquire() : null;
        ImageMount? mount = null;
        string? staging = null;
        string? patchBase = null;
        var work = Path.Combine(request.TemporaryFolder, "native-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var sourceFolder = source.Path;
            Gp5SourceView? view = null;
            if (source.IsGp5)
            {
                view = await Task.Run(() => Gp5SourceView.Create(source.Path, Path.Combine(work, "gp5-view"), request.Passcode, cancellationToken), cancellationToken).ConfigureAwait(false);
                sourceFolder = view.Folder;
                log(new LogEntry(LogLevel.Info, Loc.T(view.PlayGo != null ? "Native.Gp5OwnPlayGo" : "Native.Gp5NoPlayGo")));
                if (view.KeystoneCreated)
                {
                    log(new LogEntry(LogLevel.Info, Loc.T("Native.Gp5Keystone")));
                }
            }

            if (source.IsExFat && strategy == ExFatStrategy.Mount)
            {
                progress?.Report(tracker.EnterPhase(sourcePhase!));
                try
                {
                    var overlays = ImageMounter.CanOverlayFiles ? BuildParamOverlay(request, source, log) : null;
                    var mountRequest = new ImageMountRequest(HideJunk: true, overlays, ImageCleanupPaths(request, source, log));
                    mount = await Task.Run(() => ImageMounter.Mount(source, mountRequest, cancellationToken), cancellationToken).ConfigureAwait(false);
                    sourceFolder = mount.SourceFolder;
                    log(new LogEntry(LogLevel.Info, Loc.F("Plan.MountedVia", mount.MountPoint, ImageMounter.BackendLabel)));
                    progress?.Report(tracker.UpdatePhasePercent(100));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log(new LogEntry(LogLevel.Warning, Loc.F("Plan.MountFailed", ex.Message)));
                }
            }

            if (mount == null && (source.IsExFat || source.IsUfs))
            {
                progress?.Report(tracker.EnterPhase(sourcePhase!));
                staging = Path.Combine(request.TemporaryFolder, "image-" + Guid.NewGuid().ToString("N")[..8]);
                await Task.Run(() => ExtractImage(source, staging, log, percent => progress?.Report(tracker.UpdatePhasePercent(percent)), cancellationToken), cancellationToken).ConfigureAwait(false);
                sourceFolder = staging;
            }

            cancellationToken.ThrowIfCancellationRequested();
            WarnAmprGame(sourceFolder, log, cancellationToken);
            using var metadata = await RestoreMetadataAsync(request, source, sourceFolder, merge != null, log, cancellationToken).ConfigureAwait(false);
            SonySdkSourcePlan plan;
            if (merge != null)
            {
                patchBase = PatchBaseFolder(request);
                (sourceFolder, plan) = await OverlayPatchBaseAsync(request, merge, sourceFolder, patchBase, patchBase == null ? null : tracker, log, progress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                plan = await Task.Run(() => PlanSonySdkSource(request, sourceFolder, log, metadata: metadata, ownPlayGo: view?.PlayGo) with { OwnLinks = view != null }, cancellationToken).ConfigureAwait(false);
            }

            var project = await Task.Run(() => NativePackageBuilder.Prepare(request, sourceFolder, plan, work, log, cancellationToken, view), cancellationToken).ConfigureAwait(false);
            var dlcEmu = await Task.Run(() => ExpectedDlcEmuPaths(request, sourceFolder, plan.OverlayRoot), cancellationToken).ConfigureAwait(false);
            var diskGate = new object();
            var approvals = 0;
            var diskFull = diskFullRetry == null ? null : (Func<string, bool>)AskDiskFull;
            if (reference != null)
            {
                var updated = await BuildNativeUpdateAsync(request, reference, project, work, dlcEmu, plan.OverlayRoot, tracker, stopwatch, Report, (done, all, written) => Show(tracker.ReportBytes(done, all, written, true)), diskFull, log, progress, cancellationToken).ConfigureAwait(false);
                await KeepProjectAsync().ConfigureAwait(false);
                return updated;
            }

            var package = await Task.Run(() => NativePackageBuilder.Build(request, project, work, NativePackageBuilder.BuildTime(), Report, diskFull, cancellationToken, (done, all, written) => Show(tracker.ReportBytes(done, all, written))), cancellationToken).ConfigureAwait(false);
            EngineFaultForTests?.Invoke();

            var outcome = await VerifyOutputAsync(request, package, [], tracker, stopwatch, log, progress, cancellationToken, dlcEmu).ConfigureAwait(false);
            await KeepProjectAsync().ConfigureAwait(false);
            return outcome;

            // Nguồn .gp5 đã có dự án của chính người dùng, và bản ở đây trỏ vào thư mục tạm sắp bị xoá.
            Task KeepProjectAsync() => request.SdkKeepIntermediate && view == null
                ? Task.Run(() => NativePackageBuilder.KeepProject(project, work, request.OutputFolder, log), cancellationToken)
                : Task.CompletedTask;

            void Report(string message)
            {
                if (tracker.TryUpdate(message, out var snapshot))
                {
                    progress?.Report(snapshot);
                }
            }

            void Show(BuildProgress? snapshot)
            {
                if (snapshot != null)
                {
                    progress?.Report(snapshot);
                }
            }

            // Nhiều luồng ghi cùng gặp đĩa đầy: chỉ hỏi một lần, câu trả lời "thử lại" dùng cho mọi luồng đang chờ.
            bool AskDiskFull(string path)
            {
                var seen = Volatile.Read(ref approvals);
                lock (diskGate)
                {
                    if (approvals != seen)
                    {
                        return true;
                    }

                    log(new LogEntry(LogLevel.Warning, Loc.F("Plan.DiskFull", path, Loc.T("Plan.DiskFullReason"))));
                    var retry = diskFullRetry(path);
                    log(new LogEntry(retry ? LogLevel.Info : LogLevel.Warning, Loc.T(retry ? "Plan.DiskFullRetry" : "Plan.DiskFullCancel")));
                    approvals += retry ? 1 : 0;
                    return retry;
                }
            }
        }
        finally
        {
            if (mount != null)
            {
                await Task.Run(mount.Dispose).ConfigureAwait(false);
                log(new LogEntry(LogLevel.Info, Loc.T("Plan.Unmounted")));
            }

            await Task.Run(() =>
            {
                TryDeleteDirectory(work);
                if (patchBase != null)
                {
                    TryDeleteDirectory(patchBase);
                    log(new LogEntry(LogLevel.Info, Loc.T("Patch.BaseRemoved")));
                }

                if (staging != null)
                {
                    TryDeleteDirectory(staging);
                }
            }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Như chế độ SDK Sony: chỉ mức nén đổi được, các tuỳ chọn riêng của engine cũ (PFS v3, shuffle, cỡ khối, bộ nén) không có tác dụng — người
    /// dùng không thấy chúng ở chế độ này nên giá trị cũ còn lưu không được lặng lẽ đổi gói.
    /// </summary>
    internal static void ApplySonySettings(BuildRequest request)
    {
        request.KrakenLevel = request.NativeCompressionLevel ?? request.SdkCompressionLevel ?? BuildRequest.SonyDefaultCompressionLevel;
        request.KrakenBackend = KrakenBackendKind.Auto;
        request.KrakenBlockKiB = BuildRequest.DefaultKrakenBlockKiB;
        request.PfsFormat = PfsFormat.V2;
        request.ShufflePattern = ShufflePatternKind.None;
        request.ShuffleAnalysis = false;
        request.ShufflePredictionLevel = null;
        request.SkipPfsInputCheck = false;
        request.LayoutOptimization = true;
    }

    /// <summary>Giải nén ảnh .exfat/.ffpfsc hoặc UFS2 (.ffpkg) ra thư mục tạm bằng bộ đọc riêng của công cụ.</summary>
    private static void ExtractImage(SourceInfo source, string target, Action<LogEntry> log, Action<double> progress, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        void Report(long done, long total) => progress(done * 100.0 / Math.Max(1, total));
        int skipped;
        if (source.IsExFat)
        {
            using var image = ExFatImage.Open(source.Path);
            var plan = ExFatExtractor.CreatePlan(image, SourceLocator.ResolveAppRoot(image, source), skipJunk: true, cancellationToken);
            log(new LogEntry(LogLevel.Info, Loc.F("Plan.Extracting", plan.Files.Count, Formatters.Size(plan.TotalBytes), target)));
            ExFatExtractor.Extract(image, plan, target, (done, total) => Report(done, total), cancellationToken);
            skipped = plan.SkippedJunk;
        }
        else
        {
            using var image = UfsImage.Open(source.Path);
            var plan = UfsExtractor.CreatePlan(image, SourceLocator.ResolveAppRoot(image, source), skipJunk: true, cancellationToken);
            log(new LogEntry(LogLevel.Info, Loc.F("Plan.Extracting", plan.Files.Count, Formatters.Size(plan.TotalBytes), target)));
            UfsExtractor.Extract(image, plan, target, (done, total) => Report(done, total), cancellationToken);
            skipped = plan.SkippedJunk;
        }

        log(new LogEntry(LogLevel.Info, Loc.F("Plan.Extracted", Formatters.Duration(watch.Elapsed), skipped > 0 ? Loc.F("Plan.SkippedJunk", skipped) : string.Empty)));
    }
}
