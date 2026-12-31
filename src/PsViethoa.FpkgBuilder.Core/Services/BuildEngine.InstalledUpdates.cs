using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Bản cập nhật cho máy đã có sẵn bản cập nhật khác. PS5 chỉ nhận bản được tạo từ đúng trạng thái đang cài, nên gói gốc cùng các bản đã cài
/// (<see cref="BuildRequest.InstalledUpdates"/>) được đọc như một gói duy nhất.
/// </summary>
public sealed partial class BuildEngine
{
    /// <summary>Mở gói gốc cùng các bản cập nhật đã cài; lỗi đã dịch, nêu tên tệp.</summary>
    internal static DeltaReference OpenState(string basePath, IReadOnlyList<string> installedUpdates)
    {
        foreach (var path in installedUpdates)
        {
            try
            {
                using var view = DeltaUpdateView.Open(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException)
            {
                throw new InvalidDataException(Loc.F("Patch.InstalledUnreadable", Path.GetFileName(path), ex.Message), ex);
            }
        }

        try
        {
            return DeltaReference.Open(basePath, installedUpdates);
        }
        catch (DeltaStackException ex)
        {
            throw new InvalidDataException(Loc.F("Patch.InstalledMismatch", Path.GetFileName(ex.UpdatePath)), ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or OverflowException)
        {
            throw new InvalidDataException(Loc.F("Patch.ReferenceUnreadable", Path.GetFileName(basePath), ex.Message), ex);
        }
    }

    /// <summary>
    /// Đọc gói gốc để hiện trên giao diện; có bản cập nhật đã cài thì phiên bản và dung lượng là của trạng thái trên máy. Lỗi đã dịch.
    /// </summary>
    public static SonySdkReferenceInfo InspectReference(string path, IReadOnlyList<string> installedUpdates, string passcode, bool native, CancellationToken cancellationToken)
    {
        var info = SonySdkPatchReference.Inspect(path, passcode, cancellationToken, native);
        if (installedUpdates.Count == 0)
        {
            return info;
        }

        using var state = OpenState(info.Path, installedUpdates);
        return info with { ContentVersion = ContentVersion(state.Param), Length = state.Image.Length };
    }

    /// <summary>Lý do (đã dịch) phiên bản mới không cài được lên bản cập nhật đang có, null khi được.</summary>
    public static string? InstalledMismatch(string? installedVersion, string? newVersion) =>
        !string.IsNullOrWhiteSpace(newVersion) && !string.IsNullOrWhiteSpace(installedVersion) && SonySdkPatchReference.CompareVersions(newVersion, installedVersion) <= 0
            ? Loc.F("Patch.InstalledVersionNotHigher", newVersion, installedVersion)
            : null;

    /// <summary>Không bao giờ ghi đè gói gốc hay một bản cập nhật đang được đọc.</summary>
    private static void RejectOutputOverReference(BuildRequest request)
    {
        string[] outputs = [SonySdkBuilder.PackageFileName(request.ContentId, request.Version, patch: true), SonySdkBuilder.CompanionFileName(request.ContentId, request.Version)];
        var written = outputs.Select(name => SonySdkProject.RealPath(Path.Combine(request.OutputFolder, name))).ToList();
        foreach (var path in request.InstalledUpdates.Prepend(request.SdkReferencePackage!).Select(path => SonySdkProject.RealPath(Path.GetFullPath(path))))
        {
            if (written.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Loc.F("Patch.ReferenceIsOutput", path));
            }
        }
    }

    /// <summary>
    /// Publishing Tools chỉ nhận một tệp làm gốc: ghép gói gốc với các bản đã cài thành một gói tạm, tạo bản cập nhật từ đó rồi xoá.
    /// </summary>
    private async Task<BuildOutcome> BuildOnAssembledStateAsync(
        BuildRequest request,
        Action<LogEntry> log,
        IProgress<BuildProgress>? progress,
        CancellationToken cancellationToken,
        Func<string, bool>? diskFullRetry,
        Func<IReadOnlyList<string>, OutputConflictChoice>? onOutputConflict)
    {
        RejectOutputOverReference(request);
        Directory.CreateDirectory(request.TemporaryFolder);
        var assembled = Path.Combine(request.TemporaryFolder, "installed-" + Guid.NewGuid().ToString("N")[..8] + ".pkg");
        try
        {
            await Task.Run(() =>
            {
                using var state = OpenState(request.SdkReferencePackage!, request.InstalledUpdates);
                if (InstalledMismatch(ContentVersion(state.Param), request.SdkApplyPackageDetails ? request.Version : null) is { } mismatch)
                {
                    throw new InvalidDataException(mismatch);
                }

                if (DiskSpaceAdvisor.Probe(request.TemporaryFolder)?.FreeBytes is { } available && available < state.Image.Length + (256L << 20))
                {
                    throw new IOException(Loc.F("Patch.StateNoSpace", Formatters.Size(state.Image.Length), request.TemporaryFolder, Formatters.Size(available)));
                }

                log(new LogEntry(LogLevel.Info, Loc.F("Patch.StateAssembling", request.InstalledUpdates.Count, Formatters.Size(state.Image.Length), assembled)));
                using var output = File.OpenHandle(assembled, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                state.Image.Stack.CopyTo(output, request.Threads, null, null, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);

            var next = request.Clone();
            next.NativeEngine = NativeEngineMode.Off;
            next.SdkReferencePackage = assembled;
            next.InstalledUpdates = [];
            next.KeepFiles = [request.SdkReferencePackage!, .. request.InstalledUpdates];
            return await BuildAsync(next, log, progress, cancellationToken, diskFullRetry, onOutputConflict).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(assembled))
            {
                await Task.Run(() => File.Delete(assembled)).ConfigureAwait(false);
                log(new LogEntry(LogLevel.Info, Loc.T("Patch.BaseRemoved")));
            }
        }
    }
}
