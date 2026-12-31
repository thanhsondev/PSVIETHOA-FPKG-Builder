using System.Diagnostics;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Các bước đưa helper lên máy, để giao diện nói đang làm gì.</summary>
public enum LinkStage
{
    Checking,
    Sending,

    /// <summary>Gửi qua Payload Manager thay vì cổng của loader.</summary>
    SendingByManager,

    /// <summary>Bản mới đã nằm gần trọn trên PS5, đang đợi bản cũ thoát.</summary>
    StoppingOld,
    Waiting,
    Ready,
}

/// <summary>
/// Kết nối tới một PS5: hỏi trạng thái và tự nạp helper khi cần. Mọi trang dùng chung một đối tượng cho mỗi máy, nên hai trang bấm cùng lúc chỉ nạp
/// helper một lần.
/// </summary>
public sealed class ConsoleLink(string host, int loaderPort = HelperPayload.LoaderPort, int controlPort = HelperPayload.ControlPort, int managerPort = PayloadManager.DefaultPort)
{
    /// <summary>
    /// Windows gửi lại lời mở kết nối thêm hai lần sau khi đã bị từ chối, nên một cổng đóng mất khoảng 2 giây mới báo. Đợi ngắn hơn thế thì PS5 đang bật mà chưa có
    /// helper bị coi là không trả lời, và helper không bao giờ được gửi.
    /// </summary>
    private static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 6 : 3);

    /// <summary>Không thay được helper cũ (loader đóng, máy đang nhận gói…) thì dùng tiếp bản cũ chừng này rồi mới thử lại.</summary>
    private static readonly TimeSpan UpdatePause = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _kept = string.Empty;
    private long _keptAt;

    public string Host { get; } = host;

    public int LoaderPort { get; } = loaderPort;

    public HelperClient Client { get; } = new(host, controlPort);

    public PayloadManager Manager { get; } = new(host, managerPort);

    /// <summary>Đợi loader chừng này: không mở cổng, hoặc không nhận thêm byte nào, thì thôi.</summary>
    public TimeSpan LoaderPatience { get; init; } = ElfLoader.Patience;

    /// <summary>Lời chào gần nhất; null khi chưa từng kết nối được.</summary>
    public HelperHello? Hello { get; private set; }

    /// <summary>Vì sao PS5 còn chạy helper cũ hơn bản trong ứng dụng; null khi không có gì phải thay.</summary>
    public Exception? UpdateProblem { get; private set; }

    /// <summary>FTP của helper. Chỉ dùng sau khi <see cref="EnsureAsync"/> thành công.</summary>
    public FtpConnectionInfo Ftp => new(Host, Hello?.FtpPort ?? HelperPayload.FtpPort, "anonymous", string.Empty);

    /// <summary>
    /// Chỉ hỏi, không nạp gì và không đụng tới cổng 9021: loader nhận một kết nối trống có thể đứng luôn tới khi nạp lại jailbreak. Bị từ chối kết nối nghĩa là
    /// máy có trên mạng nhưng helper chưa chạy; hết giờ nghĩa là máy tắt, nghỉ hoặc sai địa chỉ.
    /// </summary>
    public async Task<ConsoleStatus> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            var hello = await new HelperClient(Host, Client.Port) { ConnectTimeout = ConnectWait }.HelloAsync(ct).ConfigureAwait(false);
            Hello = hello;
            if (IsCurrent(hello))
            {
                UpdateProblem = null;
                return new ConsoleStatus(ConsoleState.Ready, hello);
            }

            return new ConsoleStatus(_kept == Name(hello) ? ConsoleState.Ready : ConsoleState.OtherHelper, hello);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return new ConsoleStatus(ConsoleState.NoHelper, null);
        }
        catch (Exception ex) when (ex is IOException or SocketException or HelperException)
        {
            return new ConsoleStatus(ConsoleState.Offline, null);
        }
    }

    /// <summary>
    /// Đảm bảo có helper dùng được: chưa chạy thì nạp (qua cổng của loader, không được thì qua Payload Manager), khác bản thì thay. Bản cũ chỉ bị dừng khi bản mới đã nằm
    /// gần trọn trên PS5; không thay được mà nó cùng giao thức thì dùng tiếp (<see cref="UpdateProblem"/> nói vì sao). Ném lỗi đã dịch khi không có helper nào.
    /// </summary>
    public Task<HelperHello> EnsureAsync(IProgress<LinkStage>? progress = null, CancellationToken ct = default) => RunAsync(progress, force: false, ct);

    /// <summary>
    /// Thay helper đang chạy bằng một tiến trình mới. Cần sau một lượt cài hỏng vì mạng (thư viện cài của Sony giữ trạng thái hỏng tới khi tiến trình kết thúc), và khi người
    /// dùng bấm gửi lại. Loader không nhận thì ném lỗi, helper đang chạy vẫn còn.
    /// </summary>
    public Task<HelperHello> RestartAsync(IProgress<LinkStage>? progress = null, CancellationToken ct = default) =>
        RunAsync(progress, force: true, ct);

    private async Task<HelperHello> RunAsync(IProgress<LinkStage>? progress, bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            progress?.Report(LinkStage.Checking);
            var status = await ProbeAsync(ct).ConfigureAwait(false);
            if (status.State == ConsoleState.Offline)
            {
                throw new IOException(Loc.F("Ps5.Error.NoAnswer", Host));
            }

            if (status.Hello is not { } running)
            {
                return await StartAsync(progress, ct).ConfigureAwait(false);
            }

            if (!force && (IsCurrent(running) || _kept == Name(running) && Stopwatch.GetElapsedTime(_keptAt) < UpdatePause))
            {
                progress?.Report(LinkStage.Ready);
                return running;
            }

            try
            {
                return await ReplaceAsync(running, progress, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!force && running.Protocol == HelperPayload.Protocol && ex is LoaderException or HelperException && !ct.IsCancellationRequested)
            {
                // Chưa thay được thì bản đang chạy vẫn hơn là không có gì.
                (_kept, _keptAt, UpdateProblem) = (Name(running), Stopwatch.GetTimestamp(), ex);
                progress?.Report(LinkStage.Ready);
                return running;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsCurrent(HelperHello hello)
    {
        if (hello.Protocol != HelperPayload.Protocol)
        {
            return false;
        }

        // Một helper mới hơn được giữ nguyên. Bản cũ bị thay, còn cùng phiên bản cần cùng mã dựng.
        if (HelperPayload.IsNewer(hello.Version, HelperPayload.Version))
        {
            return true;
        }

        if (HelperPayload.IsNewer(HelperPayload.Version, hello.Version))
        {
            return false;
        }

        return UpdateChecker.IsSameVersion(hello.Version, HelperPayload.Version) && string.Equals(hello.Build, HelperPayload.Build, StringComparison.OrdinalIgnoreCase);
    }

    private static string Name(HelperHello hello) => hello.Version + "+" + hello.Build;

    // ── Nạp ──

    private async Task<HelperHello> StartAsync(IProgress<LinkStage>? progress, CancellationToken ct)
    {
        progress?.Report(LinkStage.Sending);
        try
        {
            await ElfLoader.SendAsync(Host, LoaderPort, HelperPayload.Elf(), null, ct, patience: LoaderPatience).ConfigureAwait(false);
        }
        catch (LoaderException ex) when (!ct.IsCancellationRequested)
        {
            if (await Manager.VersionAsync(ct).ConfigureAwait(false) == null)
            {
                throw;
            }

            return await StartByManagerAsync(ex, progress, ct).ConfigureAwait(false);
        }

        return await WaitAsync(progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Vài jailbreak để loader chỉ nhận payload từ chính PS5; Payload Manager chạy trên đó nên vẫn nạp được. Chỉ dùng khi chưa có helper nào chạy: thay một helper đang chạy theo
    /// đường này từng làm sập PS5 Pro (ps5upload #903).
    /// </summary>
    private async Task<HelperHello> StartByManagerAsync(LoaderException direct, IProgress<LinkStage>? progress, CancellationToken ct)
    {
        progress?.Report(LinkStage.SendingByManager);
        try
        {
            // Payload Manager cũng nạp qua cổng 9021 của máy: loader đứng thật thì nó đợi vô ích nửa phút, còn loader sống thì xong trong một giây.
            await Manager.LaunchAsync(HelperPayload.Elf(), HelperPayload.Version, direct.Problem == LoaderProblem.Closed ? TimeSpan.FromSeconds(40) : TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new LoaderException(direct.Problem, direct.Problem == LoaderProblem.Closed ? Loc.F("Ps5.Error.NoWay", LoaderPort) : direct.Message, ex);
        }

        try
        {
            return await WaitAsync(progress, ct).ConfigureAwait(false);
        }
        finally
        {
            await Manager.ForgetAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gửi gần trọn bản mới trong lúc bản cũ vẫn chạy: loader đóng hay đứng thì lộ ra ở đây và bản cũ không hề bị đụng tới. Loader đọc xong phần đó rồi mới dừng bản cũ, đợi
    /// nó thoát hẳn (hai helper cùng làm việc với nhân máy là điều phải tránh), rồi gửi phần đuôi để loader chạy bản mới.
    /// </summary>
    private async Task<HelperHello> ReplaceAsync(HelperHello old, IProgress<LinkStage>? progress, CancellationToken ct)
    {
        if (old.Installing)
        {
            throw new HelperException("busy", string.Empty);
        }

        progress?.Report(LinkStage.Sending);
        var elf = HelperPayload.Elf();
        var stopped = false;
        try
        {
            await ElfLoader.SendAsync(Host, LoaderPort, elf, null, ct, async () =>
            {
                progress?.Report(LinkStage.StoppingOld);
                // Không ép thoát khi trang khác đang sửa save: helper từ chối thì lượt gửi bị huỷ và nó chạy tiếp.
                await Client.StopAsync(ct: ct).ConfigureAwait(false);
                stopped = true;
                await WaitGoneAsync(old).ConfigureAwait(false);
            }, LoaderPatience).ConfigureAwait(false);
        }
        catch (LoaderException) when (stopped)
        {
            // Đợi bản cũ lâu quá, loader đã bỏ kết nối. Bản cũ thoát rồi nên gửi lại trọn tệp, và không dừng giữa chừng.
            await ElfLoader.SendAsync(Host, LoaderPort, elf, null, CancellationToken.None, patience: LoaderPatience).ConfigureAwait(false);
        }

        return await WaitAsync(progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Đợi tiến trình cũ thoát hẳn. Cổng điều khiển đóng ngay khi nhận lệnh dừng, còn cổng FTP chỉ đóng khi tiến trình kết thúc, có thể lâu hơn nhiều nếu một việc ghi hay một
    /// lời gọi Sony còn dở.
    /// </summary>
    private async Task WaitGoneAsync(HelperHello old)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(75))
        {
            var closed = await Task.WhenAll(IsClosedAsync(Client.Port), IsClosedAsync(old.FtpPort > 0 ? old.FtpPort : Client.Port)).ConfigureAwait(false);
            if (closed.All(yes => yes))
            {
                Hello = null;
                // Nhân máy dọn nốt tiến trình vừa thoát.
                await Task.Delay(750).ConfigureAwait(false);
                return;
            }

            await Task.Delay(150).ConfigureAwait(false);
        }

        throw new IOException(Loc.F("Install.StopFailed", Host));
    }

    private async Task<bool> IsClosedAsync(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var limit = new CancellationTokenSource(ConnectWait);
        try
        {
            await socket.ConnectAsync(Host, port, limit.Token).ConfigureAwait(false);
            return false;
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode == SocketError.ConnectionRefused;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<HelperHello> WaitAsync(IProgress<LinkStage>? progress, CancellationToken ct)
    {
        progress?.Report(LinkStage.Waiting);
        // Thường lên sau nửa giây; máy vừa bật có thể lâu hơn.
        var watch = Stopwatch.StartNew();
        for (var i = 0; watch.Elapsed < TimeSpan.FromSeconds(45); i++)
        {
            await Task.Delay(i < 8 ? 250 : 500, ct).ConfigureAwait(false);
            if (await ProbeAsync(ct).ConfigureAwait(false) is { Hello: { } hello } && IsCurrent(hello))
            {
                _kept = string.Empty;
                progress?.Report(LinkStage.Ready);
                return hello;
            }
        }

        throw new IOException(Loc.F("Ps5.Error.HelperSilent", Client.Port));
    }
}
