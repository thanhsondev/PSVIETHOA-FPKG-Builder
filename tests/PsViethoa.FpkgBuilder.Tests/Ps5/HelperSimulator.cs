using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Biên dịch một lần trong thư mục tạm, mỗi phép thử chạy tiến trình riêng với ổ riêng. Start trả null nếu thiếu bộ công cụ.
/// Ví dụ: await using var sim = await HelperSimulator.Start(root => Directory.CreateDirectory(Path.Combine(root, "user")));
/// </summary>
internal sealed class HelperSimulator : IAsyncDisposable
{
    private static readonly Lazy<Task<byte[]?>> Binary = new(BuildAsync);
    private readonly PortLease _ports = PortLease.Rent(19145, 19199, 3);
    private readonly List<Process> _processes = [];
    private readonly ConcurrentQueue<string> _log = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _scratch;
    private readonly TcpListener _loader;
    private Task _loading = Task.CompletedTask;
    private Task _old = Task.CompletedTask;

    private HelperSimulator()
    {
        ControlPort = _ports.Port;
        FtpPort = ControlPort + 1;
        LoaderPort = ControlPort + 2;
        _loader = new TcpListener(IPAddress.Loopback, LoaderPort);
        Link = new ConsoleLink(Host, LoaderPort, ControlPort);
        _scratch = Directory.CreateTempSubdirectory("psvh-host-").FullName;
        Root = Directory.CreateDirectory(Path.Combine(_scratch, "ps5")).FullName;
    }

    public string Host => "127.0.0.1";
    public int ControlPort { get; }
    public int Port => ControlPort;
    public int FtpPort { get; }
    public int LoaderPort { get; }
    public string Root { get; }
    public ConsoleLink Link { get; }
    public HelperClient Client => Link.Client;
    public string Log => string.Join(Environment.NewLine, _log);
    public int PayloadsReceived { get; private set; }
    public bool OldStopped { get; private set; }

    public static async Task<HelperSimulator?> Start(Action<string>? rootPopulator = null,
        IReadOnlyDictionary<string, string>? environment = null, bool missing = false, bool old = false)
    {
        if (OperatingSystem.IsWindows() || await Binary.Value is not { } binary)
        {
            return null;
        }

        var sim = new HelperSimulator();
        try
        {
            var exe = Path.Combine(sim._scratch, "helper");
            await File.WriteAllBytesAsync(exe, binary);
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            rootPopulator?.Invoke(sim.Root);
            sim._loader.Start();
            sim._loading = sim.ReceiveElfAsync(exe, sim._stop.Token);
            if (old)
            {
                sim._old = sim.OldHelperAsync(sim._stop.Token);
            }
            else if (!missing)
            {
                var process = sim.Launch(exe, environment);
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while ((await sim.Link.ProbeAsync(limit.Token)).State != ConsoleState.Ready)
                {
                    if (process.HasExited)
                    {
                        throw new IOException(sim.Log);
                    }
                    await Task.Delay(30, limit.Token);
                }
            }
            return sim;
        }
        catch
        {
            await sim.DisposeAsync();
            throw;
        }
    }

    private Process Launch(string exe, IReadOnlyDictionary<string, string>? environment)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = _scratch, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        // Biến PSVH_* của máy đang chạy bài thử không được lọt vào máy giả lập.
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("PSVH_", StringComparison.Ordinal)).ToList())
        {
            start.Environment.Remove(name);
        }
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }
        start.Environment["PSVH_ROOT"] = Root;
        start.Environment["PSVH_PORT"] = ControlPort.ToString();
        start.Environment["PSVH_FTP_PORT"] = FtpPort.ToString();
        var process = Process.Start(start)!;
        _processes.Add(process);
        process.BeginOutputReadLine();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                _log.Enqueue(e.Data);
            }
        };
        process.BeginErrorReadLine();
        return process;
    }

    // Loader không chạy mã nhận qua mạng. Chỉ khi nhận đủ ELF nhúng mới khởi động bản host đã biên dịch.
    private async Task ReceiveElfAsync(string exe, CancellationToken ct)
    {
        using var socket = await _loader.AcceptTcpClientAsync(ct);
        var expected = HelperPayload.Elf();
        var bytes = new byte[expected.Length];
        var stream = socket.GetStream();
        await stream.ReadExactlyAsync(bytes, ct);
        if (await stream.ReadAsync(new byte[1], ct) != 0 || !expected.AsSpan().SequenceEqual(bytes))
        {
            throw new InvalidDataException();
        }
        PayloadsReceived++;
        // PSVH_FAIL_TIMES đếm trong từng tiến trình. Sau khi nạp lại, thư viện mới không còn lỗi mạng.
        Launch(exe, null);
    }

    private async Task OldHelperAsync(CancellationToken ct)
    {
        using var old = new TcpListener(IPAddress.Loopback, ControlPort);
        old.Start();
        while (!OldStopped)
        {
            using var socket = await old.AcceptTcpClientAsync(ct);
            var stream = socket.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            var command = await reader.ReadLineAsync(ct);
            OldStopped = command == "STOP";
            var reply = command == "HELLO" ? "OK\tversion=0.1.0\tprotocol=1\n" : OldStopped ? "OK\n" : "ERR\terror=busy\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), ct);
        }
    }

    private static async Task<byte[]?> BuildAsync()
    {
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (source != null && !File.Exists(Path.Combine(source.FullName, "Directory.Build.props")))
        {
            source = source.Parent;
        }
        var helper = Path.Combine(source!.FullName, "payload", "psviethoa-helper");
        var temp = Directory.CreateTempSubdirectory("psvh-build-");
        try
        {
            var probe = Path.Combine(temp.FullName, "probe.c");
            await File.WriteAllTextAsync(probe, "#include <sqlite3.h>\nint main(void) { return !sqlite3_libversion(); }\n");
            if ((await RunAsync(temp.FullName, "cc", "probe.c", "-lsqlite3", "-o", "probe")).Code != 0)
            {
                return null;
            }

            var result = await RunAsync(helper, "make", "-j4", "host", "BUILD=" + temp.FullName);
            if (result.Code != 0)
            {
                // Một số bản Linux không có header BSD mà bản host dùng để mô phỏng ổ đĩa.
                if (OperatingSystem.IsLinux() && (result.Error.Contains("sys/sysctl.h") || result.Error.Contains("struct statfs")))
                {
                    return null;
                }
                throw new IOException(result.Error);
            }
            return await File.ReadAllBytesAsync(Path.Combine(temp.FullName, "host", "psviethoa-helper-host"));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            return null;
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static async Task<(int Code, string Error)> RunAsync(string cwd, string command, params string[] args)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error, process.WaitForExitAsync());
        return (process.ExitCode, await error);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await Task.WhenAll(_loading, _old);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _loader.Stop();
            _stop.Dispose();
            foreach (var process in _processes)
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
                await process.WaitForExitAsync();
                process.Dispose();
            }
            _ports.Dispose();
            Directory.Delete(_scratch, true);
        }
    }
}
