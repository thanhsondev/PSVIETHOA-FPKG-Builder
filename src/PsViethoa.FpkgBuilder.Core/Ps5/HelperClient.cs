using System.Globalization;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Helper trả lời "ERR": <see cref="Code"/> là mã ngắn của helper, <see cref="SonyCode"/> là mã lỗi của Sony khi có. Message đã dịch.</summary>
public sealed class HelperException(string code, string detail, uint? sonyCode = null) : Exception(Describe(code, detail, sonyCode))
{
    public string Code { get; } = code;

    public string Detail { get; } = detail;

    public uint? SonyCode { get; } = sonyCode;

    /// <summary>Lớp lỗi mạng của Sony (0x8043xxxx): PS5 không mở được kết nối về máy tính. Thư viện cài giữ trạng thái hỏng tới khi helper khởi động lại.</summary>
    public bool IsConsoleNetworkError => SonyCode is { } c && (c & 0xFFFF0000) == 0x80430000;

    private static string Describe(string code, string detail, uint? sonyCode)
    {
        if (sonyCode is { } sony)
        {
            var hex = sony.ToString("X8", CultureInfo.InvariantCulture);
            var key = (sony & 0xFFFF0000) == 0x80430000 && !Known("Ps5.Sony." + hex) ? "Ps5.Sony.Network" : "Ps5.Sony." + hex;
            return Known(key) ? Loc.T(key) + " (0x" + hex + ")" : Loc.F("Ps5.Sony.Other", "0x" + hex);
        }

        var text = "Ps5.Error." + code;
        return Known(text) ? Loc.F(text, detail) : Loc.F("Ps5.Error.Other", code, detail);
    }

    private static bool Known(string key) => Loc.T(key) != key;
}

/// <summary>
/// Nói chuyện với PSVIETHOA Helper ở cổng điều khiển (payload/psviethoa-helper/PROTOCOL.md): mỗi lệnh một kết nối, một dòng hỏi, trả lời tới khi đóng.
/// Lỗi mạng ném <see cref="IOException"/> / <see cref="SocketException"/>, helper từ chối ném <see cref="HelperException"/>.
/// </summary>
public sealed class HelperClient(string host, int port = HelperPayload.ControlPort)
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(20);

    public string Host { get; } = host;

    public int Port { get; } = port;

    /// <summary>Thời gian chờ mở kết nối.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(4);

    // ── Máy ──

    public async Task<HelperHello> HelloAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(TimeSpan.FromSeconds(6), ct, "HELLO").ConfigureAwait(false);
        // Không nhận nhầm dịch vụ khác chỉ trả "OK" rồi gửi STOP tới đó.
        if (string.IsNullOrWhiteSpace(r.Text("version")) || !r.Has("protocol"))
        {
            throw new IOException(Loc.T("Ps5.Error.Cut"));
        }
        return new HelperHello(
            r.Text("version"),
            r.Text("build"),
            (int)r.Number("protocol"),
            r.Text("fw"),
            (int)r.Number("ftp"),
            (int)r.Number("page"),
            r.Text("install") switch { "ready" => InstallReadiness.Ready, "failed" => InstallReadiness.Failed, _ => InstallReadiness.Starting },
            r.Number("installing") != 0);
    }

    public async Task<ConsoleInfo> InfoAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(Short, ct, "INFO").ConfigureAwait(false);
        return new ConsoleInfo(
            r.Text("fw"), r.Text("model"), TimeSpan.FromSeconds(r.Number("uptime")),
            r.Optional("cpu_temp"), r.Optional("soc_temp"), r.Optional("fan"), r.Optional("fan_target"),
            r.Text("running"), r.Text("running_name"), r.Number("installing") != 0)
        {
            FanDefault = r.Optional("fan_default"),
        };
    }

    public async Task<IReadOnlyList<ConsoleVolume>> VolumesAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(Short, ct, "VOLUMES").ConfigureAwait(false);
        return r.Rows.Select(v => new ConsoleVolume(
            v.Text("path"),
            v.Text("kind") switch { "m2" => VolumeKind.M2, "extended" => VolumeKind.Extended, "usb" => VolumeKind.Usb, _ => VolumeKind.Internal },
            v.Text("device"), v.Text("fs"), v.Number("total"), v.Number("free"))).ToList();
    }

    public async Task<IReadOnlyList<ConsoleProcess>> ProcessesAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(Short, ct, "PROCESSES").ConfigureAwait(false);
        return r.Rows.Select(p => new ConsoleProcess((int)p.Number("pid"), p.Text("name"), p.Text("title"), p.Number("memory"), p.Number("self") != 0)).ToList();
    }

    /// <summary>Dung lượng một thư mục hoặc tệp; quá 20 giây thì trả về phần đã đếm (<see cref="FolderUsage.Partial"/>).</summary>
    public async Task<FolderUsage> MeasureAsync(string path, CancellationToken ct = default)
    {
        var r = await SendAsync(TimeSpan.FromSeconds(40), ct, "DU", path).ConfigureAwait(false);
        return new FolderUsage(r.Number("bytes"), r.Number("files"), r.Number("dirs"), r.Number("partial") != 0);
    }

    public Task PowerAsync(PowerAction action, CancellationToken ct = default) =>
        SendAsync(Short, ct, "POWER", action switch { PowerAction.Restart => "restart", PowerAction.ShutDown => "off", _ => "rest" });

    /// <summary>
    /// Nhiệt độ quạt nhắm tới, từ 45 °C tới 80 °C và không cao hơn <see cref="ConsoleInfo.FanDefault"/>. Máy tự trả về mặc định khi mở / thoát game và khi
    /// thức dậy.
    /// </summary>
    public Task SetFanTargetAsync(int celsius, CancellationToken ct = default) => SendAsync(Short, ct, "FAN", celsius.ToString(CultureInfo.InvariantCulture));

    /// <summary>Trả quạt về mức Sony đặt cho máy này.</summary>
    public Task ResetFanAsync(CancellationToken ct = default) => SendAsync(Short, ct, "FAN", "default");

    /// <summary>Hiện một thông báo trên màn hình PS5.</summary>
    public Task ToastAsync(string text, CancellationToken ct = default) => SendAsync(Short, ct, "TOAST", text);

    // ── Trang helper ──

    /// <summary>Đọc công tắc và trạng thái trang mà helper phục vụ.</summary>
    public async Task<ConsolePage> GetPageAsync(CancellationToken ct = default) =>
        ConsolePages.Parse(await SendAsync(TimeSpan.FromSeconds(20), ct, "PAGE").ConfigureAwait(false));

    /// <summary>Đổi một hoặc cả hai công tắc của trang; null = để nguyên. Việc thêm/gỡ tile tiếp tục trên helper.</summary>
    public async Task<ConsolePage> SetPageAsync(bool? tile = null, bool? lan = null, CancellationToken ct = default)
    {
        ConsolePage? page = null;
        if (tile is { } icon)
        {
            page = ConsolePages.Parse(await SendAsync(TimeSpan.FromSeconds(20), ct, "PAGE", "tile", icon ? "on" : "off").ConfigureAwait(false));
        }

        if (lan is { } open)
        {
            page = ConsolePages.Parse(await SendAsync(TimeSpan.FromSeconds(20), ct, "PAGE", "lan", open ? "on" : "off").ConfigureAwait(false));
        }

        return page ?? await GetPageAsync(ct).ConfigureAwait(false);
    }

    // ── Game ──

    /// <summary>PS5 mở được kết nối về cổng này của máy tính không. Ném <see cref="HelperException"/> ("timeout" / "unreachable") khi không.</summary>
    public Task ReachAsync(int localPort, CancellationToken ct = default) =>
        SendAsync(Short, ct, "REACH", localPort.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Giao một gói cho trình cài của PS5. Trả về khi máy đã nhận; máy tự tải tiếp từ <paramref name="url"/>. Với gói lớn, máy có thể mất nhiều phút mới
    /// trả lời, nên thời gian chờ tăng theo cỡ gói.
    /// </summary>
    public Task InstallAsync(string url, string name, string? iconUrl, TimeSpan wait, CancellationToken ct = default) =>
        SendAsync(wait, ct, "INSTALL", url, name, iconUrl ?? string.Empty, ((int)wait.TotalSeconds).ToString(CultureInfo.InvariantCulture));

    public async Task<TitleStatus> TitleAsync(string titleId, string? addonLabel = null, CancellationToken ct = default)
    {
        var r = await SendAsync(Short, ct, "TITLE", titleId, addonLabel ?? string.Empty).ConfigureAwait(false);
        InstalledFile? File(string kind) => r.Has(kind) ? new InstalledFile(r.Number(kind), r.Text(kind + "_id"), r.Text(kind + "_path")) : null;
        return new TitleStatus(titleId, r.Text("name"), r.Text("version"), File("base"), File("patch"), File("addon"))
        {
            Task = r.Has("task") ? new InstallTask(r.Number("task"), r.Number("task_closed") != 0, (uint)r.Hex("task_error")) : null,
        };
    }

    public Task LaunchAsync(string titleId, CancellationToken ct = default) => SendAsync(TimeSpan.FromSeconds(40), ct, "LAUNCH", titleId);

    /// <summary>Đóng game đang chạy. false khi không có game nào.</summary>
    public async Task<bool> CloseGameAsync(CancellationToken ct = default) =>
        (await SendAsync(TimeSpan.FromSeconds(40), ct, "CLOSE").ConfigureAwait(false)).Number("was_running") != 0;

    /// <summary>Gỡ bằng trình cài của Sony. true khi thư mục của game đã biến mất, false khi máy nhận lệnh nhưng còn đang gỡ.</summary>
    public async Task<bool> UninstallAsync(InstalledPart part, string titleId, string? addonLabel = null, CancellationToken ct = default) =>
        (await SendAsync(TimeSpan.FromMinutes(4), ct, "UNINSTALL", part switch { InstalledPart.Patch => "patch", InstalledPart.Addon => "addon", _ => "app" }, titleId, addonLabel ?? string.Empty)
            .ConfigureAwait(false)).Number("gone") != 0;

    // ── Người dùng ──

    public async Task<IReadOnlyList<ConsoleUser>> UsersAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(Short, ct, "USERS").ConfigureAwait(false);
        return r.Rows.Select(u => new ConsoleUser((uint)u.Hex("uid"), u.Text("name"), u.Hex("account"), u.Number("front") != 0)).ToList();
    }

    /// <summary>Đặt mã tài khoản cho người dùng ngoại tuyến; null = tự suy từ tên. Trả về mã đã đặt.</summary>
    public async Task<ulong> SetAccountAsync(uint userId, ulong? accountId, CancellationToken ct = default) =>
        (await SendAsync(Short, ct, "ACCOUNT", userId.ToString("x8"), accountId?.ToString("x16") ?? "auto").ConfigureAwait(false)).Hex("account");

    // ── Đăng nhập PSN giả ──

    public async Task<SignInStatus> SignInStatusAsync(uint userId, CancellationToken ct = default) =>
        SignInStatus.Parse(await SendAsync(Short, ct, "SIGNIN", userId.ToString("x8")).ConfigureAwait(false));

    /// <summary>Ghi cho PS5 tin là người này đã đăng nhập PSN. <paramref name="sessionPath"/> là tệp phiên đã đưa vào inbox (xem <see cref="ConsoleSignIn"/>); helper luôn xoá nó.</summary>
    internal async Task<SignInStatus> SignInAsync(uint userId, string sessionPath, CancellationToken ct = default) =>
        SignInStatus.Parse(await SendAsync(TimeSpan.FromSeconds(40), ct, "SIGNIN", userId.ToString("x8"), "on", sessionPath).ConfigureAwait(false));

    /// <summary>Trả lại mọi thứ lượt đăng nhập giả đã đổi.</summary>
    public async Task<SignInStatus> UndoSignInAsync(uint userId, CancellationToken ct = default) =>
        SignInStatus.Parse(await SendAsync(TimeSpan.FromSeconds(40), ct, "SIGNIN", userId.ToString("x8"), "undo").ConfigureAwait(false));

    // ── Remote Play ──

    /// <summary>Đọc hoặc đổi Remote Play của máy: bật, tắt, tạo mã PIN để ghép một thiết bị, bỏ mã đó. Helper tự chờ thiết bị và tự bỏ mã khi hết hạn, kể cả khi ứng dụng đã đóng.</summary>
    public async Task<RemotePlayStatus> RemotePlayAsync(RemotePlayCommand command = RemotePlayCommand.Read, CancellationToken ct = default)
    {
        string[] fields = command switch
        {
            RemotePlayCommand.NewPin => ["REMOTEPLAY", "pin"],
            RemotePlayCommand.Cancel => ["REMOTEPLAY", "cancel"],
            RemotePlayCommand.TurnOn => ["REMOTEPLAY", "on"],
            RemotePlayCommand.TurnOff => ["REMOTEPLAY", "off"],
            _ => ["REMOTEPLAY"],
        };
        return RemotePlayStatus.Parse(await SendAsync(command == RemotePlayCommand.NewPin ? TimeSpan.FromSeconds(40) : Short, ct, fields).ConfigureAwait(false));
    }

    // ── Save ──

    public async Task<IReadOnlyList<ConsoleSave>> SavesAsync(uint? userId = null, CancellationToken ct = default)
    {
        var r = await SendAsync(TimeSpan.FromSeconds(60), ct, "SAVES", userId?.ToString("x8") ?? string.Empty).ConfigureAwait(false);
        return r.Rows.Select(s => new ConsoleSave(
            (uint)s.Hex("uid"), s.Text("kind") == "ps4" ? SavePlatform.Ps4 : SavePlatform.Ps5, s.Text("title"), s.Text("name"), s.Text("path"), s.Number("size"),
            DateTimeOffset.FromUnixTimeSeconds(s.Number("mtime")).UtcDateTime,
            s.Text("parts").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            Label = s.Text("label"),
            IconPath = s.Text("icon"),
        }).ToList();
    }

    /// <summary>Mở một ảnh save (mỗi lúc một save). Nội dung đã giải mã đọc / sửa qua FTP ở <see cref="OpenSave.MountPath"/>.</summary>
    public async Task<OpenSave> OpenSaveAsync(string imagePath, bool readOnly, CancellationToken ct = default)
    {
        var r = await SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_OPEN", imagePath, readOnly ? "ro" : "rw").ConfigureAwait(false);
        return ToOpenSave(r) ?? throw new IOException(Loc.T("Ps5.Error.Cut"));
    }

    /// <summary>Đóng save đang mở. true khi có sửa đổi và đã ghi lại vào save thật.</summary>
    public async Task<bool> CloseSaveAsync(CancellationToken ct = default) =>
        (await SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_CLOSE").ConfigureAwait(false)).Number("written") != 0;

    /// <summary>Đóng save đang mở và bỏ mọi sửa đổi; save thật không bị đụng tới.</summary>
    public Task DiscardSaveAsync(CancellationToken ct = default) => SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_CLOSE", "discard");

    /// <summary>Save đang mở, hoặc bản sửa còn nợ (<see cref="OpenSave.Pending"/>). null khi không có gì.</summary>
    public async Task<OpenSave?> OpenedSaveAsync(CancellationToken ct = default) => ToOpenSave(await SendAsync(Short, ct, "SAVE_STATUS").ConfigureAwait(false));

    public async Task<SaveOwner> SaveOwnerAsync(string imagePath, CancellationToken ct = default) =>
        ToOwner(await SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_OWNER", "info", imagePath).ConfigureAwait(false));

    /// <summary>
    /// Đổi chủ save PS5 hoặc PS4. Ảnh nằm trong thư mục của người dùng nào thì thành của người đó và được thêm vào danh sách save của máy; ảnh ở inbox thì phải
    /// cho biết tài khoản và người dùng, và với save PS4 phải có tệp khoá .bin nằm cạnh.
    /// </summary>
    public async Task<SaveOwner> SetSaveOwnerAsync(string imagePath, ulong? accountId = null, uint? userId = null, CancellationToken ct = default) =>
        ToOwner(await SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_OWNER", "set", imagePath, accountId?.ToString("x16") ?? string.Empty, userId?.ToString("x8") ?? string.Empty).ConfigureAwait(false));

    /// <summary>Bỏ một save khỏi danh sách save của máy (hoàn tác một save vừa thêm rồi bỏ).</summary>
    public Task ForgetSaveAsync(string imagePath, CancellationToken ct = default) => SendAsync(Short, ct, "SAVE_OWNER", "forget", imagePath);

    /// <summary>
    /// Đặt ảnh save đã tải lên inbox vào chỗ của save thật: thay nguyên tệp, không bao giờ để dở dang. Helper so số byte trước khi thay, nên một lượt tải lên bị cụt
    /// không bao giờ đè lên save tốt. Save PS4 phải kèm khoá .bin (<paramref name="key"/>); hai tệp được thay cùng nhau.
    /// </summary>
    public Task PutSaveAsync(InboxFile image, InboxFile? key = null, CancellationToken ct = default) => key is null
        ? SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_PUT", image.InboxPath, image.SavePath, Size(image))
        : SendAsync(TimeSpan.FromMinutes(5), ct, "SAVE_PUT", image.InboxPath, image.SavePath, Size(image), key.InboxPath, key.SavePath, Size(key));

    private static string Size(InboxFile file) => file.Size.ToString(CultureInfo.InvariantCulture);

    // ── Dọn dẹp ──

    public async Task<IReadOnlyList<JunkItem>> JunkAsync(CancellationToken ct = default)
    {
        var r = await SendAsync(TimeSpan.FromMinutes(3), ct, "JUNK").ConfigureAwait(false);
        return r.Rows.Select(j => new JunkItem(
            j.Text("kind") switch { "system" => JunkKind.System, "temp" => JunkKind.Temporary, "download" => JunkKind.Download, "patch" => JunkKind.OrphanPatch, "unsaved" => JunkKind.UnsavedEdit, _ => JunkKind.Package },
            j.Text("path"), j.Number("size"), j.Has("count") ? (int)j.Number("count") : 1, j.Text("title"), j.Text("name"),
            j.Has("mtime") ? DateTimeOffset.FromUnixTimeSeconds(j.Number("mtime")).UtcDateTime : null)).ToList();
    }

    public async Task DeleteJunkAsync(JunkItem item, CancellationToken ct = default)
    {
        var reply = await SendAsync(TimeSpan.FromMinutes(5), ct, "JUNK_DELETE", item.Kind switch { JunkKind.System => "system", JunkKind.Temporary => "temp", JunkKind.Download => "download", JunkKind.OrphanPatch => "patch", JunkKind.UnsavedEdit => "unsaved", _ => "pkg" }, item.Path).ConfigureAwait(false);
        if (reply.Number("failed") > 0)
        {
            throw new IOException(Loc.F("Junk.DeleteFailed", item.Path));
        }
    }

    // ── Helper ──

    public Task StopAsync(bool force = false, CancellationToken ct = default) => force ? SendAsync(Short, ct, "STOP", "force") : SendAsync(Short, ct, "STOP");

    // ── Giao thức ──

    private static OpenSave? ToOpenSave(HelperReply r) => r.Number("open") == 0 && r.Number("pending") == 0
        ? null
        : new OpenSave(r.Text("image"), r.Text("mount"), r.Text("kind") == "ps4" ? SavePlatform.Ps4 : SavePlatform.Ps5, r.Number("read_only") != 0)
        {
            Pending = r.Number("pending") != 0,
        };

    private static SaveOwner ToOwner(HelperReply r) =>
        new(r.Text("title"), r.Text("dir"), r.Text("main_title"), r.Text("sub_title"), r.Hex("account"), (uint)r.Hex("user"));

    /// <summary>Gửi một lệnh và đọc trọn câu trả lời.</summary>
    public async Task<HelperReply> SendAsync(TimeSpan timeout, CancellationToken ct, params string[] fields)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            limit.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(Host, Port, limit.Token).ConfigureAwait(false);
            limit.CancelAfter(timeout);
            // Lượt cài có thể chờ rất lâu: PS5 khởi động lại giữa chừng thì keepalive kết thúc việc chờ trong khoảng một phút.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            }
            catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
            {
                // Bản hệ điều hành cũ chỉ hỗ trợ thời gian mặc định của TCP.
            }
            await using var stream = new NetworkStream(socket);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(string.Join('\t', fields.Select(HelperReply.Encode)) + "\n"), limit.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, limit.Token).ConfigureAwait(false);
            if (buffer.Length == 0 || buffer.GetBuffer()[buffer.Length - 1] != '\n')
            {
                throw new IOException(Loc.T("Ps5.Error.Cut"));
            }
            return HelperReply.Parse(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(Loc.F("Ps5.Error.NoAnswer", Host));
        }
    }
}

/// <summary>Một câu trả lời của helper: dòng đầu "OK" kèm các trường, mỗi dòng sau là một bản ghi.</summary>
public sealed class HelperReply
{
    private readonly Dictionary<string, string> _values;

    private HelperReply(Dictionary<string, string> values, IReadOnlyList<HelperReply> rows)
    {
        _values = values;
        Rows = rows;
    }

    public IReadOnlyList<HelperReply> Rows { get; }

    public bool Has(string key) => _values.ContainsKey(key);

    public string Text(string key) => _values.GetValueOrDefault(key, string.Empty);

    public long Number(string key) => long.TryParse(Text(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public ulong Hex(string key) => ulong.TryParse(Text(key), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : 0;

    public int? Optional(string key) => Has(key) ? (int)Number(key) : null;

    public static HelperReply Parse(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            throw new IOException(Loc.T("Ps5.Error.Cut"));
        }

        var head = Fields(lines[0]);
        var status = lines[0].TrimEnd('\r').Split('\t', 2)[0];
        if (status == "ERR")
        {
            var sony = head.TryGetValue("code", out var hex) && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code) ? code : (uint?)null;
            throw new HelperException(head.GetValueOrDefault("error", "unknown"), head.GetValueOrDefault("detail", string.Empty), sony);
        }

        if (status != "OK")
        {
            throw new IOException(Loc.T("Ps5.Error.Cut"));
        }

        return new HelperReply(head, lines.Skip(1).Select(line => new HelperReply(Fields(line), [])).ToList());
    }

    private static Dictionary<string, string> Fields(string line)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in line.TrimEnd('\r').Split('\t').Skip(1))
        {
            var at = part.IndexOf('=');
            if (at > 0)
            {
                values[part[..at]] = Uri.UnescapeDataString(part[(at + 1)..]);
            }
        }

        return values;
    }

    /// <summary>Mã hoá phần trăm các ký tự phân cách của giao thức.</summary>
    public static string Encode(string value)
    {
        if (value.AsSpan().IndexOfAnyInRange('\0', '\u001f') < 0 && !value.Contains('%'))
        {
            return value;
        }

        var text = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is < ' ' or '%')
            {
                text.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }
}
