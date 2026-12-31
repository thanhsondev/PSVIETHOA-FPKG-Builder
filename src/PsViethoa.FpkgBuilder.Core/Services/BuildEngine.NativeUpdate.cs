using System.Diagnostics;
using System.Text.Json.Nodes;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Trang Update không cần Publishing Tools: "Chỉ update", "Game kèm update", "Cả hai". Tên tệp, thông báo và các trường hợp từ chối giữ như đường SDK Sony; gói gốc
/// có thể do SDK Sony, engine này hoặc các bản 3.x của ứng dụng tạo ra.
/// </summary>
public sealed partial class BuildEngine
{
    /// <summary>Mở gói gốc sau khi kiểm tra những gì biết được ngay, để không phải giải nén hay quét nguồn rồi mới báo lỗi.</summary>
    private static DeltaReference OpenReference(BuildRequest request, SourceInfo source, CancellationToken cancellationToken)
    {
        var info = SonySdkPatchReference.Inspect(request.SdkReferencePackage!, request.Passcode, cancellationToken, native: true);
        var version = request.SdkApplyPackageDetails && !string.IsNullOrWhiteSpace(request.Version)
            ? request.Version
            : source.Kind == SourceKind.Folder ? SonySdkPatchReference.SourceContentVersion(source.Path) : null;
        if (SonySdkPatchReference.Mismatch(info, request.ContentId, version) is { } mismatch)
        {
            throw new InvalidDataException(mismatch);
        }

        RejectOutputOverReference(request);
        var state = OpenState(info.Path, request.InstalledUpdates);
        if (request.InstalledUpdates.Count > 0 && InstalledMismatch(ContentVersion(state.Param), version) is { } older)
        {
            state.Dispose();
            throw new InvalidDataException(older);
        }

        return state;
    }

    private static string ContentVersion(byte[] paramJson) => (string?)JsonNode.Parse(paramJson)?["contentVersion"] ?? "—";

    private static async Task<BuildOutcome> BuildNativeUpdateAsync(
        BuildRequest request,
        DeltaReference reference,
        NativePackageProject project,
        string work,
        IReadOnlyList<string>? dlcEmu,
        ProgressTracker tracker,
        Stopwatch stopwatch,
        Action<string> report,
        Action<long, long, long> bytes,
        Func<string, bool>? diskFull,
        Action<LogEntry> log,
        IProgress<BuildProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Phiên bản thật sự đi vào gói (nguồn là ảnh đĩa hoặc thư mục update chỉ biết tới đây).
        var basePath = reference.Image.Path;
        var info = new SonySdkReferenceInfo(basePath, reference.ContentId, ContentVersion(reference.Param), new FileInfo(basePath).Length);
        var version = ContentVersion(project.ParamJson);
        if ((request.InstalledUpdates.Count > 0 ? InstalledMismatch(info.ContentVersion, version) : SonySdkPatchReference.Mismatch(info, request.ContentId, version)) is { } mismatch)
        {
            throw new InvalidDataException(mismatch);
        }

        var updatePath = request.SdkPatchOutput == SdkPatchOutput.FullOnly ? null : Path.Combine(request.OutputFolder, SonySdkBuilder.PackageFileName(request.ContentId, request.Version, patch: true));
        var fullPath = request.SdkPatchOutput == SdkPatchOutput.UpdateOnly ? null : Path.Combine(request.OutputFolder, SonySdkBuilder.CompanionFileName(request.ContentId, request.Version));
        var written = await Task.Run(
            () => NativePackageBuilder.BuildUpdate(request, project, reference, updatePath, fullPath, work, NativePackageBuilder.BuildTime(), report, diskFull, cancellationToken, bytes),
            cancellationToken).ConfigureAwait(false);
        EngineFaultForTests?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        log(new LogEntry(LogLevel.Success, Loc.F(
            "Native.UpdateDone",
            string.Join(" + ", new[] { updatePath, fullPath }.OfType<string>().Select(path => $"{Path.GetFileName(path)} ({Formatters.Size(new FileInfo(path).Length)})")),
            written.ReusedSectors,
            written.Sectors,
            Formatters.Size(written.NewData))));

        string? sha256 = null;
        if (request.ComputeSha256)
        {
            log(new LogEntry(LogLevel.Info, Loc.T("Plan.VerifyingSha")));
            progress?.Report(tracker.EnterPhase(PhaseCatalog.Sha256));
            sha256 = await Task.Run(() =>
            {
                using var stream = File.OpenRead(updatePath ?? fullPath!);
                return PackageVerifier.ComputeSha256(stream, cancellationToken, percent => progress?.Report(tracker.UpdatePhasePercent(percent)));
            }, cancellationToken).ConfigureAwait(false);
        }

        // Bản cập nhật được ghép với gói gốc trong bộ nhớ như máy sẽ làm; gói đầy đủ đi kèm qua đúng các bước kiểm tra của gói thường.
        log(new LogEntry(LogLevel.Info, Loc.T(request.FullVerify ? "Plan.VerifyingFull" : "Plan.Verifying")));
        progress?.Report(tracker.EnterPhase(request.FullVerify ? PhaseCatalog.VerifyFull : PhaseCatalog.Verify));
        var workers = request.Threads > 0 ? request.Threads : Environment.ProcessorCount;
        ContentVerification? contents = null;
        if (updatePath != null)
        {
            contents = await Task.Run(
                () => DeltaVerifier.Verify(updatePath, reference, request.Passcode, request.FullVerify, workers, cancellationToken, percent => progress?.Report(tracker.UpdatePhasePercent(percent))),
                cancellationToken).ConfigureAwait(false);
            await AcceptAsync(contents, null).ConfigureAwait(false);
        }

        var verification = new PackageVerification("Update", 0, 0, 13, PackageVerifier.PlaintextMarker, sha256, request.ContentId, written.Entries, false, contents);
        if (fullPath != null)
        {
            verification = await Task.Run(() => PackageVerifier.Verify(fullPath, request.ImageMode, false, cancellationToken), cancellationToken).ConfigureAwait(false);
            var full = await Task.Run(() => PackageVerifier.VerifyContents(fullPath, request.Passcode, request.FullVerify && updatePath == null, cancellationToken), cancellationToken).ConfigureAwait(false);
            await AcceptAsync(full, fullPath).ConfigureAwait(false);
            verification = verification with { Sha256 = sha256, Contents = contents ?? full };
            if (dlcEmu is { Count: > 0 })
            {
                await Task.Run(() => ConfirmDlcEmuInPackage(request, fullPath, dlcEmu, log, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }
        else if (dlcEmu is { Count: > 0 })
        {
            var listed = project.Files.Select(file => file.Path).Concat(project.Folders).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = dlcEmu.Where(path => !listed.Contains(path.Trim('/')) && !listed.Any(item => item.StartsWith(path.Trim('/') + "/", StringComparison.OrdinalIgnoreCase))).ToList();
            log(missing.Count == 0
                ? new LogEntry(LogLevel.Success, Loc.F("Plan.DlcEmuConfirmed", dlcEmu.Count, string.Join(", ", dlcEmu)))
                : new LogEntry(LogLevel.Warning, Loc.F("Plan.DlcEmuMissingInPackage", string.Join(", ", missing))));
        }

        if (updatePath != null)
        {
            log(new LogEntry(LogLevel.Warning, request.InstalledUpdates.Count == 0
                ? Loc.T("Patch.InstallNoteBase")
                : Loc.F("Patch.InstallNoteState", string.Join(" + ", reference.Image.Stack.Paths.Select(Path.GetFileName)))));
        }

        stopwatch.Stop();
        progress?.Report(tracker.Complete());
        var kept = updatePath ?? fullPath!;
        return new BuildOutcome(kept, [], verification with { Length = new FileInfo(kept).Length }, stopwatch.Elapsed);

        async Task AcceptAsync(ContentVerification result, string? packagePath)
        {
            result = await Task.Run(() => ExcuseBrokenNpbind(request, packagePath ?? updatePath!, result, log), cancellationToken).ConfigureAwait(false);
            foreach (var check in result.Checks)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Plan.VerifyCheck", check)));
            }

            if (!result.IsValid)
            {
                foreach (var issue in result.Issues)
                {
                    log(new LogEntry(LogLevel.Error, Loc.F("Plan.VerifyIssue", issue.Stage, issue.Message)));
                }

                throw new InvalidDataException(Loc.F("Verify.ContentFailed", string.Join("; ", result.Issues)));
            }

            log(new LogEntry(LogLevel.Success, Loc.F(result.IsFull ? "Plan.VerifiedFull" : "Plan.VerifiedQuick", result.Checks.Count, Formatters.Duration(result.Elapsed))));
        }
    }
}
