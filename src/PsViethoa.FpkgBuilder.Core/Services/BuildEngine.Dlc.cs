using System.Diagnostics;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Gói game, rồi mỗi DLC một gói (<see cref="BuildRequest.DlcAsPackages"/>).</summary>
public sealed partial class BuildEngine
{
    private async Task<BuildOutcome> BuildGameAndDlcAsync(
        BuildRequest request,
        Action<LogEntry> log,
        IProgress<BuildProgress>? progress,
        CancellationToken cancellationToken,
        Func<string, bool>? diskFullRetry,
        Func<IReadOnlyList<string>, OutputConflictChoice>? onOutputConflict)
    {
        if (!request.DlcAsPackages)
        {
            return await BuildWithBestEngineAsync(request, log, progress, cancellationToken, diskFullRetry, onOutputConflict).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(request.SdkReferencePackage))
        {
            // Bản update đi theo những gì đang cài: gỡ bộ giả lập khỏi một game đang nhờ nó mà có DLC thì DLC biến mất, đưa nó trở lại một game không có thì gói DLC mất tác dụng.
            if (await Task.Run(() => InstalledHoldsDlcEmu(request, cancellationToken), cancellationToken).ConfigureAwait(false))
            {
                request = request.Clone();
                request.DlcAsPackages = false;
                log(new LogEntry(LogLevel.Info, Loc.T("Dlc.UpdateKeeps")));
            }

            return await BuildWithBestEngineAsync(request, log, progress, cancellationToken, diskFullRetry, onOutputConflict).ConfigureAwait(false);
        }

        var normalized = BuildPreparer.Normalize(request);
        var list = await Task.Run(() => DlcPlan.Read(normalized.SourcePath, cancellationToken), cancellationToken).ConfigureAwait(false);
        var all = list.Items;
        if (SourceLocator.Detect(normalized.SourcePath) == SourceKind.Gp5Project || (all.Count == 0 && list.EmulatorOnly.Count > 0))
        {
            // Dự án .gp5 tự khai báo từng tệp của gói. Danh sách chỉ có quyền mà bộ giả lập mới cấp được thì bỏ nó đi là mất trắng, không có gói nào thay.
            request = request.Clone();
            request.DlcAsPackages = false;
        }
        else if (list.EmulatorOnly.Count > 0)
        {
            log(new LogEntry(LogLevel.Warning, Loc.F("Dlc.EmulatorOnly", string.Join(", ", list.EmulatorOnly))));
        }

        var items = all.Where(item => DlcPlan.IsChosen(item.Entry, request.DlcOnly)).ToList();
        if (all.Count > items.Count)
        {
            log(new LogEntry(LogLevel.Info, Loc.F("Dlc.NotChosen", string.Join(", ", all.Except(items).Select(item => item.Entry.Label)))));
        }

        if (request.DlcReady is { Count: > 0 } ready && items.Where(item => ready.Contains(item.Entry.ContentId, StringComparer.OrdinalIgnoreCase)).ToList() is { Count: > 0 } made)
        {
            log(new LogEntry(LogLevel.Info, Loc.F("Dlc.Ready", string.Join(", ", made.Select(item => item.Entry.Label)))));
            items = items.Except(made).ToList();
        }

        if (items.Count == 0)
        {
            return await BuildWithBestEngineAsync(request, log, progress, cancellationToken, diskFullRetry, onOutputConflict).ConfigureAwait(false);
        }

        var watch = Stopwatch.StartNew();
        var entries = items.Select(item => item.Entry).ToList();
        var options = DlcBuildOptions.For(normalized) with { DiskFull = diskFullRetry };
        if (onOutputConflict != null && await Task.Run(() => DlcPackageBuilder.Existing(entries, options), cancellationToken).ConfigureAwait(false) is { Count: > 0 } existing)
        {
            // Hỏi một lần cho cả lượt, ngay từ đầu: tới lúc làm gói DLC thì người dùng có thể đã đi chỗ khác.
            var ask = onOutputConflict;
            var choice = await Task.Run(() => ask([.. OutputConflict.Find(normalized.OutputFolder, normalized.ContentId), .. existing]), cancellationToken).ConfigureAwait(false);
            if (!OutputConflict.Apply(existing, choice, (from, to) => log(new LogEntry(LogLevel.Info, Loc.F("Plan.OutputKept", Path.GetFileName(from), to == null ? "—" : Path.GetFileName(to))))))
            {
                throw new OperationCanceledException();
            }

            onOutputConflict = _ => choice;
        }

        var share = new GameShare(progress, items.Sum(item => item.Bytes + DlcPackageBuilder.SmallPackageWeight), items.Count);
        var outcome = await BuildWithBestEngineAsync(request, log, share, cancellationToken, diskFullRetry, onOutputConflict).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        log(new LogEntry(LogLevel.Success, Loc.F("Dlc.GameDone", outcome.OutputPath, items.Count)));
        var gameBytes = new FileInfo(outcome.OutputPath).Length;
        using var sleepGuard = normalized.PreventSleep ? SleepInhibitor.TryAcquire() : null;
        var results = await Task.Run(() => DlcPackageBuilder.BuildAll(entries, options with { Progress = now => share.Report(now, gameBytes, watch.Elapsed) }, log, cancellationToken), cancellationToken).ConfigureAwait(false);
        return outcome with { Dlc = results, Elapsed = watch.Elapsed };
    }

    private static readonly HashSet<string> AnsweringForPs5 = new(DlcEmuInspector.DlcCandidates(), StringComparer.OrdinalIgnoreCase);

    private static bool InstalledHoldsDlcEmu(BuildRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = PackageReader.OpenInstalled(Path.GetFullPath(request.SdkReferencePackage!), request.InstalledUpdates, request.Passcode, request.TemporaryFolder, cancellationToken);
            return reader.Entries.Any(entry => !entry.IsDirectory && AnsweringForPs5.Contains(entry.Path.Replace('\\', '/').TrimStart('/')));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Gói gốc không đọc được: các bước sau nói rõ vì sao; ở đây chỉ là không được đổi gì.
            return true;
        }
    }

    /// <summary>
    /// Tiến độ của gói game là một phần của cả lượt, chia theo số byte; phần còn lại là của các gói DLC. Cả hai nói chung một câu "đã gói 18,4 / 204 GB".
    /// </summary>
    private sealed class GameShare(IProgress<BuildProgress>? progress, long dlcBytes, int count) : IProgress<BuildProgress>
    {
        private readonly ByteRate _rate = new();
        private long _gameBytes;
        private double _game = 1;

        public void Report(BuildProgress now)
        {
            if (now.TotalBytes > 0)
            {
                _gameBytes = now.TotalBytes;
                _game = now.TotalBytes / (double)(now.TotalBytes + dlcBytes);
            }

            var speed = now.Elapsed.TotalSeconds > 0 ? now.DoneBytes / now.Elapsed.TotalSeconds : 0;
            progress?.Report(now with
            {
                OverallPercent = now.OverallPercent * _game,
                IsComplete = false,
                Eta = now.Eta is { } left && speed > 0 ? left + TimeSpan.FromSeconds(dlcBytes / speed) : null,
                TotalBytes = now.TotalBytes > 0 ? now.TotalBytes + dlcBytes : 0,
            });
        }

        public void Report(DlcProgress now, long gamePackage, TimeSpan elapsed)
        {
            _rate.Add(elapsed.TotalSeconds, now.ReadBytes);
            var percent = now.ReadBytes * 100.0 / Math.Max(1, now.TotalBytes);
            progress?.Report(new BuildProgress(
                Loc.T("Phase.dlc"),
                percent,
                (_game + (1 - _game) * percent / 100) * 100,
                elapsed,
                _rate.Left(now.TotalBytes - now.ReadBytes),
                0,
                now.Done >= now.Total,
                _rate.PerSecond > 0 ? Formatters.Rate(_rate.PerSecond) : null,
                _gameBytes + now.ReadBytes,
                _gameBytes + now.TotalBytes,
                gamePackage + now.WrittenBytes,
                Math.Min(now.Done + 1, count),
                count));
        }
    }
}
