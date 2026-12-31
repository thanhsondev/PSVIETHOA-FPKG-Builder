using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public static partial class ConsolePackages
{
    /// <summary>Mất liên lạc bao lâu thì thôi chờ. Lượt cài trên máy không phụ thuộc máy tính nên vẫn chạy tiếp.</summary>
    internal static TimeSpan LostContactLimit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Cài một gói đã nằm trên PS5: helper tự phục vụ tệp cho trình cài qua 127.0.0.1, máy tính chỉ theo dõi. <paramref name="userCancel"/> bị huỷ thì dừng cả
    /// trên máy; <paramref name="ct"/> bị huỷ mà người dùng không bấm dừng (đóng ứng dụng) thì chỉ thôi theo dõi.
    /// </summary>
    internal static async Task<InstallOutcome> InstallAsync(ConsoleLink link, InstallPackage package, bool deletePackage, IProgress<InstallProgress>? progress,
        CancellationToken userCancel, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        progress?.Report(new(InstallStage.Connecting, 0, package.Size, 0, null));
        await link.EnsureAsync(ct: ct).ConfigureAwait(false);
        progress?.Report(new(InstallStage.HandingOver, 0, package.Size, 0, null));
        var name = Encoding.UTF8.GetByteCount(package.DisplayName) <= 127 && !package.DisplayName.Contains('\0') ? package.DisplayName : package.ContentId;
        // Sau khi giao lệnh phải nhận mã lượt cài mới dừng được nếu người dùng vừa bấm huỷ.
        ct.ThrowIfCancellationRequested();
        var reply = await link.Client.SendAsync(TimeSpan.FromSeconds(90), CancellationToken.None, "LOCAL_INSTALL", package.ConsolePath!, name, deletePackage ? "delete" : "keep").ConfigureAwait(false);
        var id = reply.Text("id");
        if (id.Length == 0)
        {
            throw new IOException(Loc.T("Ps5.Error.Cut"));
        }
        try
        {
            return await FollowAsync(link, package, id, watch, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (userCancel.IsCancellationRequested)
        {
            try
            {
                await link.Client.SendAsync(TimeSpan.FromSeconds(5), CancellationToken.None, "LOCAL_CANCEL", id).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HelperException or IOException or SocketException)
            {
                // Máy đã tắt hoặc lượt cài vừa xong: không còn gì để dừng.
            }

            throw;
        }
    }

    private static async Task<InstallOutcome> FollowAsync(ConsoleLink link, InstallPackage package, string id, Stopwatch watch,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var lastAnswer = Stopwatch.StartNew();
        var sampled = TimeSpan.Zero;
        long bytes = 0;
        double speed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ConsoleInstall? now = null;
            try
            {
                var status = await link.Client.SendAsync(TimeSpan.FromSeconds(10), ct, "LOCAL_STATUS", id).ConfigureAwait(false);
                now = status.Rows.Select(Parse).FirstOrDefault(row => row.Id == id);
                if (now is null || now.Path != package.ConsolePath || (now.ContentId.Length > 0 && now.ContentId != package.ContentId))
                {
                    throw new HelperException("no_install", id);
                }

                lastAnswer.Restart();
            }
            catch (HelperException ex) when (ex.Code == "no_install")
            {
                // Helper khởi động lại giữa chừng nên không còn phục vụ gói.
                throw new IOException(Loc.T("ConsolePkg.HelperRestarted"), ex);
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                if (lastAnswer.Elapsed >= LostContactLimit)
                {
                    throw new IOException(Loc.F("ConsolePkg.LostContact", link.Host), ex);
                }
            }

            switch (now)
            {
                case { State: ConsoleInstallState.Failed, Failure: { } failure }:
                    throw failure;
                case { State: ConsoleInstallState.Failed }:
                    throw new IOException(Loc.T("Ps5.Error.Cut"));
                case { State: ConsoleInstallState.Done }:
                    progress?.Report(new(InstallStage.Done, package.Size, package.Size, 0, TimeSpan.Zero));
                    return new InstallOutcome(package, now.Verified, watch.Elapsed) { PackageDeleted = now.PackageDeleted };
                case { State: ConsoleInstallState.HandingOver }:
                    progress?.Report(new(InstallStage.HandingOver, now.Bytes, now.Total, 0, null));
                    break;
                case { State: ConsoleInstallState.Finishing }:
                    progress?.Report(new(InstallStage.Finishing, now.Bytes, now.Total, 0, null));
                    break;
                case { } copying:
                    var elapsed = (watch.Elapsed - sampled).TotalSeconds;
                    var sample = sampled == TimeSpan.Zero ? 0 : (copying.Bytes - bytes) / elapsed;
                    speed = copying.Idle.TotalSeconds >= 2 ? 0 : speed == 0 ? sample : speed + (sample - speed) * (1 - Math.Exp(-elapsed / 3));
                    sampled = watch.Elapsed;
                    bytes = copying.Bytes;
                    var stage = copying.Idle.TotalSeconds >= 20 ? InstallStage.Paused : InstallStage.Streaming;
                    var seconds = speed > 0 ? (copying.Total - bytes) / speed : double.PositiveInfinity;
                    progress?.Report(new(stage, bytes, copying.Total, speed, seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null));
                    break;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }
}
