using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

internal enum FakeLoader
{
    /// <summary>Không nghe từ mạng. Payload Manager trên máy vẫn nạp được.</summary>
    Closed,
    Working,

    /// <summary>Nhận kết nối nhưng không đọc: chuyện đã gặp trên máy thật.</summary>
    Stuck,

    /// <summary>Bỏ kết nối im lặng quá lâu, như bản elfldr đã vá của ps5upload.</summary>
    Impatient,
}

/// <summary>
/// PS5 giả chỉ gồm các cổng: helper (điều khiển và FTP), ELF loader, Payload Manager. Không cần trình biên dịch nên chạy được cả trên Windows. "Nạp" một helper nghĩa là
/// nhận đúng từng byte ELF trong ứng dụng rồi mở cổng của nó.
/// </summary>
internal sealed class FakeConsole : IAsyncDisposable
{
    public const string Host = "127.0.0.1";

    private readonly PortLease _ports = PortLease.Rent(19300, 19599, 4);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _tasks = [];
    private readonly TcpListener? _loader;
    private readonly TcpListener? _manager;
    private readonly FakeLoader _mode;
    private TcpListener? _control, _ftp;

    /// <param name="manager">Phiên bản Payload Manager; null = máy không có nó.</param>
    public FakeConsole(FakeLoader loader, string? manager = null)
    {
        _mode = loader;
        ManagerVersion = manager;
        if (loader != FakeLoader.Closed)
        {
            _loader = Listen(_ports.Port + 2);
            Run(LoadAsync);
        }

        if (manager != null)
        {
            _manager = Listen(_ports.Port + 3);
            Run(ManageAsync);
        }

        Link = new ConsoleLink(Host, _ports.Port + 2, _ports.Port, _ports.Port + 3) { LoaderPatience = TimeSpan.FromSeconds(1) };
    }

    public ConsoleLink Link { get; }

    public PayloadManager Manager => Link.Manager;

    /// <summary>Mọi chuyện theo đúng thứ tự: "stop", "gone", "run 3.5.0", "upload …", "launch …", "delete …".</summary>
    public ConcurrentQueue<string> Story { get; } = new();

    /// <summary>Loader đã đọc được bao nhiêu byte khi helper cũ bị bảo dừng.</summary>
    public long ReadBeforeStop { get; private set; } = -1;

    public long Read { get; private set; }

    public int Connections { get; private set; }

    /// <summary>Đang nhận một gói / còn save mở: helper từ chối dừng.</summary>
    public string? Busy { get; set; }

    /// <summary>Tiến trình cũ còn làm nốt việc dở chừng này sau khi nhận lệnh dừng; cổng FTP chỉ đóng khi nó thoát.</summary>
    public TimeSpan ExitTakes { get; set; } = TimeSpan.FromMilliseconds(200);

    public string? ManagerVersion { get; }

    /// <summary>Payload Manager không nạp được (loader của máy đang đứng).</summary>
    public bool ManagerFails { get; set; }

    /// <summary>Payload Manager nhận lệnh ghi danh sách nhưng không giữ.</summary>
    public bool ManagerForgetsList { get; set; }

    public bool BootEnabled { get; set; } = true;

    public List<string> Boot { get; } = [];

    /// <summary>Các mục đang lưu: tên mục → (tên tệp, nội dung).</summary>
    public ConcurrentDictionary<string, (string File, byte[] Bytes)> Stored { get; } = new();

    public string Running { get; private set; } = string.Empty;

    // ── Helper ──

    public FakeConsole StartHelper(string version, string build = "0badc0de", int protocol = 1)
    {
        var control = _control = Listen(_ports.Port);
        var ftp = _ftp = Listen(_ports.Port + 1);
        Running = version;
        Story.Enqueue("run " + version);
        Run(async ct =>
        {
            while (true)
            {
                using var client = await control.AcceptTcpClientAsync(ct);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                switch (await reader.ReadLineAsync(ct))
                {
                    case "HELLO":
                        await Reply($"OK\tname=psviethoa-helper\tversion={version}\tbuild={build}\tprotocol={protocol}\tpid=7\tfw=10.20\tftp={_ports.Port + 1}\tinstall=ready\tinstalling=0\n");
                        break;
                    case "STOP" when Busy != null:
                        await Reply($"ERR\terror={Busy}\n");
                        break;
                    case "STOP":
                        ReadBeforeStop = Read;
                        Story.Enqueue("stop");
                        await Reply("OK\n");
                        control.Stop();
                        await Task.Delay(ExitTakes, ct);
                        ftp.Stop();
                        Running = string.Empty;
                        Story.Enqueue("gone");
                        return;
                }

                async Task Reply(string text) => await stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
            }
        });
        return this;
    }

    private void Load(ReadOnlySpan<byte> elf)
    {
        Assert.True(elf.SequenceEqual(HelperPayload.Elf()), "ELF tới máy không nguyên vẹn");
        Assert.Equal(string.Empty, Running);
        StartHelper(HelperPayload.Version, HelperPayload.Build);
    }

    // ── ELF loader: mỗi lúc một kết nối ──

    private async Task LoadAsync(CancellationToken ct)
    {
        while (true)
        {
            using var client = await _loader!.AcceptTcpClientAsync(ct);
            Connections++;
            if (_mode == FakeLoader.Stuck)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            using var elf = new MemoryStream();
            var buffer = new byte[64 << 10];
            Read = 0;
            try
            {
                while (true)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (_mode == FakeLoader.Impatient)
                    {
                        limit.CancelAfter(TimeSpan.FromMilliseconds(700));
                    }

                    var count = await client.GetStream().ReadAsync(buffer, limit.Token);
                    if (count == 0)
                    {
                        break;
                    }

                    elf.Write(buffer, 0, count);
                    Read += count;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Bị huỷ giữa chừng (RST), hoặc im lặng quá lâu: không chạy gì cả. Ghi lại trước đã: đầu kia cắt hẳn rồi thì macOS không cho đặt gì lên socket nữa
                // (EINVAL), và máy đang nặng thì kết nối có thể đã bị huỷ ngay khi vừa nhận, lúc đó GetStream cũng ném lỗi.
                Story.Enqueue("dropped");
                try
                {
                    client.Client.LingerState = new LingerOption(true, 0);
                }
                catch (SocketException)
                {
                }

                continue;
            }

            Load(elf.ToArray());
        }
    }

    // ── Payload Manager ──

    private async Task ManageAsync(CancellationToken ct)
    {
        while (true)
        {
            var client = await _manager!.AcceptTcpClientAsync(ct);
            // HttpClient có lúc mở sẵn một kết nối rồi không dùng tới: kết nối đó không được chặn các yêu cầu sau.
            Run(async stop =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    if (await RequestAsync(stream, stop) is not var (method, path, query, marked, body))
                    {
                        return;
                    }

                    var (status, text) = method == "POST" && !marked ? (403, "marker") : Answer(method, path, query, body);
                    var bytes = Encoding.UTF8.GetBytes(text);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), stop);
                    await stream.WriteAsync(bytes, stop);
                }
            });
        }
    }

    private (int, string) Answer(string method, string path, Dictionary<string, string> query, byte[] body)
    {
        switch (method, path)
        {
            case ("GET", "/version"):
                return (200, ManagerVersion + "\n");
            case ("GET", "/manage:check"):
                var key = Key(query["filename"]);
                return (200, Stored.TryGetValue("local/" + key, out var item)
                    ? JsonSerializer.Serialize(new { status = "ok", key, folder_exists = true, file_exists = true, folder_name = key, existing = new { slot = "local/" + key, filename = item.File } })
                    : JsonSerializer.Serialize(new { status = "ok", key, folder_exists = false, file_exists = false, folder_name = key, existing = (object?)null }));
            case ("POST", "/manage:upload"):
                var slot = "local/" + Key(query["filename"]);
                if (Stored.ContainsKey(slot) && query.GetValueOrDefault("mode") != "replace")
                {
                    return (500, "conflict");
                }

                Stored[slot] = (query["filename"], body);
                Story.Enqueue("upload " + query["filename"]);
                return (200, "OK\n");
            case ("POST", "/manage:delete"):
                Story.Enqueue("delete " + query["slot"]);
                Boot.Remove(query["slot"]);
                return Stored.TryRemove(query["slot"], out _) ? (200, "OK\n") : (500, "no\n");
            case ("GET", "/get_config"):
                return (200, JsonSerializer.Serialize(new { AUTOLOAD_ENABLED = BootEnabled, AUTOLOAD_LIST = string.Join(',', Boot), AUTOLOAD_DELAY = 5 }));
            case ("POST", "/set_config"):
                var sent = JsonDocument.Parse(body).RootElement;
                Assert.Equal(["AUTOLOAD_LIST"], sent.EnumerateObject().Select(p => p.Name));
                if (!ManagerForgetsList)
                {
                    Boot.Clear();
                    Boot.AddRange(sent.GetProperty("AUTOLOAD_LIST").GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries));
                }

                return (200, "OK\n");
            case ("POST", _) when path.StartsWith("/loadpayload:", StringComparison.Ordinal):
                Story.Enqueue("launch " + path["/loadpayload:".Length..]);
                if (ManagerFails || !Stored.TryGetValue(path["/loadpayload:".Length..], out var payload))
                {
                    return (500, "Failed to launch payload\n");
                }

                Load(payload.Bytes);
                return (200, "OK\n");
            default:
                return (404, "404\n");
        }
    }

    /// <summary>Payload Manager đặt tên mục theo tên tệp, cắt từ chỗ bắt đầu phiên bản.</summary>
    private static string Key(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file.EndsWith(".elf", StringComparison.Ordinal) ? file : file + ".elf");
        for (var i = 0; i + 1 < name.Length; i++)
        {
            if (name[i] is '-' or '_' or '.' && char.IsAsciiDigit(name[i + 1]))
            {
                return name[..i];
            }
        }

        return name;
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Query, bool Marked, byte[] Body)?> RequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || !(head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            if (await stream.ReadAsync(one, ct) == 0)
            {
                return null;
            }

            head.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
        var first = lines[0].Split(' ');
        var target = first[1].Split('?', 2);
        var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } header ? int.Parse(header.Split(':')[1]) : 0;
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        var query = target.Length < 2 ? [] : target[1].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        return (first[0], Uri.UnescapeDataString(target[0]), query, lines.Any(l => l.Equals("X-PLDMGR-Request: 1", StringComparison.OrdinalIgnoreCase)), body);
    }

    // ── Chung ──

    private static TcpListener Listen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        // Nhỏ như PS5: loader đứng thì không nuốt được cả tệp vào bộ đệm.
        listener.Server.ReceiveBufferSize = 64 << 10;
        if (!OperatingSystem.IsWindows())
        {
            // Bài trước vừa dùng đúng cổng này: kết nối của nó còn nằm lại vài chục giây sau khi đóng. (Trên Windows cờ này cho hai chương trình giành nhau một cổng.)
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }

        listener.Start();
        return listener;
    }

    private void Run(Func<CancellationToken, Task> work) => _tasks.Add(Task.Run(async () =>
    {
        try
        {
            await work(_stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or SocketException && _stop.IsCancellationRequested)
        {
            // Hết bài thử.
        }
    }));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var listener in new[] { _loader, _manager, _control, _ftp })
        {
            listener?.Stop();
        }

        await Task.WhenAll(_tasks);
        _stop.Dispose();
        _ports.Dispose();
    }
}
