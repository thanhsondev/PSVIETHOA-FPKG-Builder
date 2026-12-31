using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public enum InstallStage
{
    /// <summary>Đưa helper lên máy.</summary>
    Connecting,

    /// <summary>Kiểm tra PS5 mở được kết nối về máy tính không.</summary>
    CheckingRoute,

    /// <summary>Đã giao gói, đợi trình cài của Sony nhận.</summary>
    HandingOver,

    /// <summary>PS5 đang tải gói.</summary>
    Streaming,

    /// <summary>PS5 ngừng xin dữ liệu một lúc (tạm dừng trên máy, chế độ nghỉ, đang cài game khác). Vẫn phục vụ, không phải lỗi.</summary>
    Paused,

    /// <summary>Máy chủ của liên kết không đưa dữ liệu: máy tính mất mạng, hoặc nó đang chặn một lúc (<see cref="InstallProgress.HeldFor"/>). Có lại là tự tải tiếp.</summary>
    Waiting,

    /// <summary>Đã tải đủ, máy đang hoàn tất.</summary>
    Finishing,

    Done,
}

/// <param name="BytesPerSecond">Tốc độ đã làm mượt; 0 khi không tải.</param>
/// <param name="Remaining">Thời gian còn lại ước tính, null khi chưa biết.</param>
public sealed record InstallProgress(InstallStage Stage, long Bytes, long Total, double BytesPerSecond, TimeSpan? Remaining)
{
    /// <summary>Máy chủ của liên kết đang chặn vì quá nhiều yêu cầu: còn chừng này nữa mới hỏi lại. 0 khi không.</summary>
    public TimeSpan HeldFor { get; init; }
}

/// <summary>Kết quả một gói. <see cref="Verified"/>: đã thấy gói nằm trên máy; false = máy đã nhận đủ dữ liệu nhưng chưa xác nhận được.</summary>
public sealed record InstallOutcome(InstallPackage Package, bool Verified, TimeSpan Elapsed)
{
    /// <summary>Gói nằm trên PS5 đã được xoá sau khi cài, theo yêu cầu.</summary>
    public bool PackageDeleted { get; init; }
}

/// <summary>Lý do cần hỏi người dùng trước khi cài.</summary>
public enum InstallWarning
{
    None,

    /// <summary>Game đã có trên máy: PS5 gỡ bản cũ trước khi ghi bản mới.</summary>
    AlreadyInstalled,

    /// <summary>Bản update này không mới hơn bản đang có: cài lại có thể đưa game về phiên bản gốc.</summary>
    UpdateNotNewer,

    /// <summary>Bản update PS5 làm từ một phiên bản khác với bản đang có trên máy: PS5 chỉ nhận bản làm từ đúng những gì đang cài, nên sẽ từ chối (0x80B21605).</summary>
    UpdateOtherVersion,

    /// <summary>Update hoặc DLC mà game gốc chưa cài trên máy.</summary>
    BaseMissing,

    /// <summary>Có thể không đủ chỗ: PS5 đòi cỡ gói + 1/5 + 2 GB.</summary>
    LowSpace,

    /// <summary>Game đang chạy, phải đóng trước.</summary>
    Running,

    /// <summary>Game này đang ở màn hình chính từ một thư mục hoặc ảnh đĩa: phải bỏ nó ra trước, không thì hai bản tranh nhau một chỗ và lượt cài bị từ chối.</summary>
    AddedFromFolder,
}

/// <summary>
/// Cài gói kiểu stream: đảm bảo helper đang chạy, phục vụ gói bằng <see cref="PkgStreamServer"/>, giao URL cho PS5, theo dõi tới khi tải đủ và gói xuất hiện
/// trên máy. Dùng chung một đối tượng cho cả hàng đợi.
/// </summary>
public sealed class PkgInstaller : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<(string Host, int Port), SemaphoreSlim> Handovers = new();
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(60);
    private readonly PkgStreamServer _server = new();
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Máy không xin gì trong ngần này thì coi là đang tạm dừng, và bắt đầu hỏi xem nó còn giữ lượt tải không. Chỉ bài thử mới đổi.</summary>
    internal TimeSpan QuietLimit { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Hỏi máy trước khi cài. Không bao giờ ném lỗi vì một câu trả lời thiếu: không biết thì coi như không có cảnh báo.</summary>
    public async Task<IReadOnlyList<InstallWarning>> CheckAsync(ConsoleLink link, InstallPackage package, CancellationToken ct = default)
    {
        await link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var client = link.Client;
        var title = await OptionalAsync(GetTitleAsync(client, package, ct)).ConfigureAwait(false);
        var folder = await OptionalAsync(ConsoleGames.SourceOfAsync(client, package.TitleId, ct)).ConfigureAwait(false);
        var info = await OptionalAsync(client.InfoAsync(ct)).ConfigureAwait(false);
        var volumes = await OptionalAsync(client.VolumesAsync(ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var warnings = new List<InstallWarning>();
        if (folder is { Path.Length: > 0 } && package.Role != PackageRole.Addon)
        {
            warnings.Add(InstallWarning.AddedFromFolder);
        }

        if (title != null)
        {
            if ((package.Role == PackageRole.Base && title.Base != null) || (package.Role == PackageRole.Addon && title.Addon != null))
            {
                warnings.Add(InstallWarning.AlreadyInstalled);
            }

            var current = PkgProbe.ParseVersion(title.Version);
            if (title.Base != null && current != null && PkgProbe.ParseVersion(package.InstallsOver ?? "") is { } needed && needed != current)
            {
                warnings.Add(InstallWarning.UpdateOtherVersion);
            }
            else if (package.Role == PackageRole.Patch && PkgProbe.ParseVersion(package.Version) is { } update && current != null && update <= current)
            {
                warnings.Add(InstallWarning.UpdateNotNewer);
            }

            if ((package.Platform == SavePlatform.Ps4 && package.Role != PackageRole.Base || package.InstallsOver is { Length: > 0 }) && title.Base == null)
            {
                warnings.Add(InstallWarning.BaseMissing);
            }
        }

        // Bản vá đi theo game đã cài. Với game mới chưa biết ổ đích, chỉ cảnh báo khi không có ổ phù hợp nào đủ chỗ.
        if (volumes != null)
        {
            var disks = volumes.Where(v => v.Total > 0 && (v.Kind is VolumeKind.Internal or VolumeKind.M2
                || package.Platform == SavePlatform.Ps4 && v.Kind == VolumeKind.Extended)).ToList();
            var target = disks.FirstOrDefault(v => v.Path.Length > 0 && title?.Base?.Path.StartsWith(v.Path + "/", StringComparison.Ordinal) == true);
            var free = target?.Free ?? disks.Max(v => (long?)v.Free);
            if (free < package.Size * 1.2 + (2L << 30))
            {
                warnings.Add(InstallWarning.LowSpace);
            }
        }

        if (info?.RunningTitleId == package.TitleId)
        {
            warnings.Add(InstallWarning.Running);
        }
        return warnings;
    }

    private static async Task<T?> OptionalAsync<T>(Task<T> query) where T : class
    {
        try
        {
            return await query.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HelperException or IOException or SocketException)
        {
            return null;
        }
    }

    private static Task<TitleStatus> GetTitleAsync(HelperClient client, InstallPackage package, CancellationToken ct) =>
        client.TitleAsync(package.TitleId, package.Role == PackageRole.Addon ? package.Label : null, ct);

    /// <summary>
    /// Như <see cref="InstallAsync(ConsoleLink, InstallPackage, IProgress{InstallProgress}?, CancellationToken)"/>, và với gói nằm trên PS5
    /// (<see cref="InstallPackage.ConsolePath"/>) thì xoá tệp gói khi máy đã xác nhận cài xong. Gói ở máy tính không bao giờ bị xoá.
    /// </summary>
    public Task<InstallOutcome> InstallAsync(ConsoleLink link, InstallPackage package, bool deleteFromConsole, IProgress<InstallProgress>? progress, CancellationToken ct) =>
        package.ConsolePath == null ? InstallAsync(link, package, progress, ct) : InstallFromConsoleAsync(link, package, deleteFromConsole, progress, ct);

    private async Task<InstallOutcome> InstallFromConsoleAsync(ConsoleLink link, InstallPackage package, bool delete, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        return await ConsolePackages.InstallAsync(link, package, delete, progress, ct, lifetime.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Cài một gói. Ném <see cref="HelperException"/> khi Sony từ chối, <see cref="IOException"/> (đã dịch) khi không nối được, <see cref="OperationCanceledException"/>
    /// khi người dùng dừng.
    /// </summary>
    public async Task<InstallOutcome> InstallAsync(ConsoleLink link, InstallPackage package, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        if (package.ConsolePath != null)
        {
            return await InstallFromConsoleAsync(link, package, delete: false, progress, ct).ConfigureAwait(false);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        ct = lifetime.Token;
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        using var sleep = SleepInhibitor.TryAcquire();
        ServedPackage? served = null, report = null;
        TitleStatus? before;
        try
        {
            progress?.Report(new(InstallStage.Connecting, 0, package.Size, 0, null));
            var gate = Handovers.GetOrAdd((link.Host.ToUpperInvariant(), link.Client.Port), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await link.EnsureAsync(ct: ct).ConfigureAwait(false);
                // Cài đè lên một game đang chạy từ thư mục thì cả hai bản đều hỏng. Gói nằm trên PS5 do helper tự kiểm tra.
                if (package.Role != PackageRole.Addon
                    && await OptionalAsync(ConsoleGames.SourceOfAsync(link.Client, package.TitleId, ct)).ConfigureAwait(false) is { Held: true } folder)
                {
                    throw new HelperException("game_folder", folder.Path);
                }

                before = await OptionalAsync(GetTitleAsync(link.Client, package, ct)).ConfigureAwait(false);
                report = served = _server.Serve(package, link.Host);
                await HandOverAsync(link, package, served, progress, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }

            var download = new DownloadWatch(link.Client, package, before?.Task?.Id, QuietLimit);
            await WaitForDownloadAsync(served, download, progress, ct).ConfigureAwait(false);
            var verified = await VerifyAsync(link.Client, package, served, before?.Task?.Id, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(InstallStage.Done, package.Size, package.Size, 0, TimeSpan.Zero));
            // Gói giải nén tạm từ kho lưu trữ: nếu đã xác nhận cài xong thì đóng ngay để xoá tệp tạm, không giữ 60 giây.
            if (verified && package.ArchiveSource?.IsTemporary == true)
            {
                served.Dispose();
                served = null;
            }
            else
            {
                // Không giữ hàng đợi chỉ để đợi các yêu cầu muộn. URL vẫn còn hiệu lực đến khi máy im hẳn.
                served.ReleaseWhenIdle(QuietPeriod);
                served = null;
            }
            return new InstallOutcome(package, verified, watch.Elapsed);
        }
        catch (Exception ex) when (ex is SocketException or IOException { InnerException: SocketException })
        {
            throw new IOException(Loc.F("Ps5.Error.NoAnswer", link.Host), ex);
        }
        finally
        {
            if (report?.LinkReport is { } line)
            {
                Diary?.Invoke($"{line}, {watch.Elapsed.TotalSeconds:F0} s");
            }

            // Bị từ chối, hỏng nguồn hoặc người dùng dừng: huỷ ngay cả các luồng đang gửi.
            served?.Dispose();
        }
    }

    /// <summary>Nơi ghi nhật ký chi tiết (không có địa chỉ link). Ứng dụng gán lúc khởi động.</summary>
    public static Action<string>? Diary { get; set; }

    /// <summary>Thư mục tạm người dùng tự chọn, để đặt tệp đệm khi tải từ liên kết; trả về null thì dùng thư mục tạm của hệ thống.</summary>
    public static Func<string?>? BufferFolder
    {
        get => PkgSpool.Folder;
        set => PkgSpool.Folder = value;
    }

    private async Task HandOverAsync(ConsoleLink link, InstallPackage package, ServedPackage served, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        // Giới hạn của helper là 4 giờ. Với gói lớn chừa thêm một phút cho mỗi 4 GiB.
        var wait = TimeSpan.FromMinutes(Math.Min(239, 15 + package.Size / (4L << 30)));
        var displayName = package.DisplayName;
        var name = Encoding.UTF8.GetByteCount(displayName) <= 127 && !displayName.Contains('\0') ? displayName : package.ContentId;
        for (var attempt = 0; ; attempt++)
        {
            progress?.Report(new(InstallStage.CheckingRoute, 0, package.Size, 0, null));
            await link.Client.ReachAsync(_server.Port, ct).ConfigureAwait(false);
            progress?.Report(new(InstallStage.HandingOver, 0, package.Size, 0, null));
            try
            {
                var handover = link.Client.InstallAsync(served.Url, name, served.IconUrl, wait, ct);
                if (package.Link != null && progress != null)
                {
                    // Sony đọc đầu gói trước khi trả lời INSTALL, mạng có thể mất từ lúc đó.
                    var paused = false;
                    while (!handover.IsCompleted && !ct.IsCancellationRequested)
                    {
                        await Task.WhenAny(handover, Task.Delay(500, ct)).ConfigureAwait(false);
                        var nowPaused = served.SourcePaused;
                        if ((paused || nowPaused) && !handover.IsCompleted)
                        {
                            paused = nowPaused;
                            progress.Report(new(paused ? InstallStage.Waiting : InstallStage.HandingOver, served.Stats.Covered, package.Size, 0, null) { HeldFor = served.SourceHeldFor });
                        }
                    }
                }
                await handover.ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when ((ex is HelperException || package.Link != null && ex is IOException or SocketException) && served.Failure != null)
            {
                throw new IOException(served.Failure, ex);
            }
            catch (HelperException ex) when (attempt == 0 && ex.IsConsoleNetworkError)
            {
                progress?.Report(new(InstallStage.Connecting, 0, package.Size, 0, null));
                await link.RestartAsync(ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException && served.Stats.Covered > 0)
            {
                // Mất riêng câu trả lời INSTALL khi máy đã bắt đầu tải. Không giao lần hai, không thu hồi URL.
                ct.ThrowIfCancellationRequested();
                return;
            }
        }
    }

    /// <summary>
    /// Lượt tải trong danh sách của máy. Nó bị xoá khỏi mục Tải xuống, hoặc máy bỏ cuộc với một mã lỗi, thì không còn gì tới nữa: đợi thêm là đợi mãi và giữ cả hàng
    /// đợi lại. Máy tắt, nghỉ hay mất mạng thì hỏi không ai trả lời: vẫn đợi, có lại là máy tự tải tiếp. Lỗi giữa chừng có thể tự hết nên phải còn đó thêm một lúc.
    /// </summary>
    private sealed class DownloadWatch(HelperClient client, InstallPackage package, long? previous, TimeSpan quiet)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Task<TitleStatus?>? _question;
        private TimeSpan _next;
        private long? _task;
        private TimeSpan? _gone, _broken;

        public async Task LookAsync(TimeSpan idle, CancellationToken ct)
        {
            if (_question is { IsCompleted: true } answered)
            {
                _question = null;
                _next = _clock.Elapsed + quiet / 4;
                if (await answered.ConfigureAwait(false) is { } title)
                {
                    Judge(title.Task is { } last && last.Id != previous ? last : null, idle);
                }
                else
                {
                    _gone = _broken = null;
                }
            }

            // Lúc mới giao thì hỏi để biết lượt nào là của gói này, sau đó chỉ hỏi khi máy im.
            if (_question == null && _clock.Elapsed >= _next && (idle >= quiet || _task == null && _clock.Elapsed < quiet))
            {
                _question = OptionalAsync(GetTitleAsync(client, package, ct));
            }
        }

        private void Judge(InstallTask? task, TimeSpan idle)
        {
            _task ??= task?.Id;
            var now = _clock.Elapsed;
            _gone = idle >= quiet && _task != null && task == null ? _gone ?? now : null;
            _broken = idle >= quiet && task is { Error: not 0, IsClosed: false } && task.Id == _task ? _broken ?? now : null;
            if (_gone is { } since && now - since >= quiet / 2)
            {
                throw new HelperException("pkg_dropped", package.ContentId);
            }

            if (_broken is { } from && now - from >= quiet * 2)
            {
                throw new HelperException("sony", package.ContentId, task!.Error);
            }
        }
    }

    private async Task WaitForDownloadAsync(ServedPackage served, DownloadWatch download, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var previous = TimeSpan.Zero;
        long bytes = 0;
        double speed = 0;
        var first = true;
        // Từ liên kết thì dữ liệu về theo từng đoạn của nhiều kết nối, từng giây có thể lệch nhau nhiều: con số phải nói tốc độ thật chứ không nhảy theo.
        var smoothing = served.LinkReport == null ? 3.0 : 6.0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (served.Failure is { } message)
            {
                throw new IOException(message);
            }

            var stats = served.Stats;
            if (stats.IsComplete)
            {
                if (first)
                {
                    progress?.Report(new(InstallStage.Streaming, stats.Covered, stats.Total, 0, TimeSpan.Zero));
                }
                progress?.Report(new(InstallStage.Finishing, stats.Covered, stats.Total, 0, null));
                return;
            }

            var now = watch.Elapsed;
            var idle = DateTime.UtcNow - stats.LastActivityUtc;
            await download.LookAsync(idle, ct).ConfigureAwait(false);
            var stage = served.SourcePaused ? InstallStage.Waiting : !first && idle >= QuietLimit ? InstallStage.Paused : InstallStage.Streaming;
            if (first || stage != InstallStage.Streaming || idle.TotalSeconds >= 2)
            {
                speed = 0;
            }
            else
            {
                var elapsed = (now - previous).TotalSeconds;
                var sample = (stats.Covered - bytes) / elapsed;
                speed = speed == 0 ? sample : speed + (sample - speed) * (1 - Math.Exp(-elapsed / smoothing));
            }

            var seconds = speed > 0 ? (stats.Total - stats.Covered) / speed : double.PositiveInfinity;
            TimeSpan? remaining = seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
            progress?.Report(new(stage, stats.Covered, stats.Total, speed, remaining) { HeldFor = served.SourceHeldFor });
            first = false;
            previous = now;
            bytes = stats.Covered;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// true khi gói đã nằm trên máy và máy đã đóng lượt cài. Tệp đủ trên ổ trước đó khoảng một giây; bản update của cùng game mà tới trong khoảng ấy thì máy huỷ
    /// lượt cài gốc: update bị từ chối (0x80B21141) và game kẹt, không mở được cho tới khi gỡ ra.
    /// </summary>
    /// <param name="previousTask">Lượt cài mới nhất của game này trước khi giao gói, để không nhầm với lượt của gói này.</param>
    private static async Task<bool> VerifyAsync(HelperClient client, InstallPackage package, ServedPackage served, long? previousTask, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        TimeSpan? failing = null, landing = null;
        var limit = TimeSpan.FromSeconds(Math.Min(900, 120 + package.Size / (128L << 20)));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var title = await OptionalAsync(GetTitleAsync(client, package, ct)).ConfigureAwait(false);
            var file = package.Role switch
            {
                PackageRole.Patch => title?.Patch,
                PackageRole.Addon => title?.Addon,
                _ => title?.Base,
            };
            if (served.Failure is { } message)
            {
                throw new IOException(message);
            }
            // Bản update PS5 được nhập thẳng vào gói gốc, máy không ghi riêng nó: xong khi phiên bản của game đúng bằng phiên bản của gói.
            var landed = file?.ContentId == package.ContentId
                || package.InstallsOver is { Length: > 0 } && PkgProbe.ParseVersion(package.Version) is { } wanted && PkgProbe.ParseVersion(title?.Version ?? "") == wanted;
            var task = title?.Task is { } last && last.Id != previousTask ? last : null;
            landing = landed ? landing ?? watch.Elapsed : null;
            // Không có lượt này trong danh sách tải xuống: cho máy ba giây rồi tin vào tệp. Có mà không bao giờ ghi giờ cài xong (firmware khác): một phút.
            var grace = task switch { null => TimeSpan.FromSeconds(3), { IsClosed: true } => TimeSpan.Zero, _ => TimeSpan.FromMinutes(1) };
            if (landing is { } arrived && watch.Elapsed - arrived >= grace)
            {
                return true;
            }

            // Dữ liệu đã tới đủ mà máy báo hỏng trong danh sách tải xuống, và không tự gỡ được: nói mã của Sony thay vì đợi hết giờ.
            failing = task is { Error: not 0, IsClosed: false } ? failing ?? watch.Elapsed : null;
            if (failing is { } since && watch.Elapsed - since >= TimeSpan.FromSeconds(4))
            {
                throw new HelperException("sony", package.ContentId, task!.Error);
            }

            var stats = served.Stats;
            if (watch.Elapsed >= limit && stats.Connections == 0 && DateTime.UtcNow - stats.LastActivityUtc >= QuietPeriod)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(watch.Elapsed.TotalSeconds < 15 ? 0.5 : 5), ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _server.DisposeAsync().ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
