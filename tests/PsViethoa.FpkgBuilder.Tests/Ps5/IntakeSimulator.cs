using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Khởi chạy trình giả lập <c>psviethoa-helper-host</c> cho các phép thử Intake và Archive trong dải cổng 19800–19899.
/// Dọn sạch tiến trình và thư mục tạm trong /private/tmp ngay khi Dispose.
/// </summary>
internal sealed class IntakeSimulator : IAsyncDisposable
{
    private const int PortRangeStart = 19800;
    private const int PortRangeEnd = 19898; // mỗi cặp dùng (port, port + 1)

    private static readonly object BuildGate = new();
    private static bool _buildAttempted;
    private static string? _helperDir;
    private static string? _hostBinary;

    private readonly ConcurrentQueue<string> _log = new();
    private Process? _process;
    private readonly PortLease _ports;

    private IntakeSimulator(string scratchDir, string rootDir, PortLease ports, string binary, string helperDir)
    {
        ScratchDir = scratchDir;
        RootDir = rootDir;
        _ports = ports;
        ControlPort = ports.Port;
        FtpPort = ports.Port + 1;
        BinaryPath = binary;
        HelperDir = helperDir;
        Link = new ConsoleLink("127.0.0.1", controlPort: ControlPort);
        Files = new ConsoleFiles(Link);
    }

    public string ScratchDir { get; }
    public string RootDir { get; }
    public int ControlPort { get; }
    public int FtpPort { get; }
    public string BinaryPath { get; }
    public string HelperDir { get; }
    public ConsoleLink Link { get; }
    public ConsoleFiles Files { get; }
    public string Log => string.Join(Environment.NewLine, _log);

    public string HostPath(string consolePath)
    {
        var relative = consolePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(RootDir, relative);
    }

    public string CreateLocalDir(string name)
    {
        var path = Path.Combine(ScratchDir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public static async Task<IntakeSimulator?> TryStartAsync(
        IReadOnlyDictionary<string, string>? env = null,
        CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!EnsureHostBuilt(out var helperDir, out var binary))
        {
            return null;
        }

        var scratchBase = Directory.Exists("/private/tmp") ? "/private/tmp" : Path.GetTempPath();
        var scratchDir = Path.Combine(scratchBase, "psvh-intake-tests", Guid.NewGuid().ToString("N"));
        var rootDir = Path.Combine(scratchDir, "ps5");
        Directory.CreateDirectory(scratchDir);

        if (!RunProcess("python3", $"host/fixture.py \"{rootDir}\"", helperDir))
        {
            TryDeleteDir(scratchDir);
            return null;
        }

        var ports = PortLease.Rent(PortRangeStart, PortRangeEnd + 1, 3);
        var sim = new IntakeSimulator(scratchDir, rootDir, ports, binary, helperDir);
        try
        {
            await sim.StartProcessAsync(env, ct);
            return sim;
        }
        catch
        {
            await sim.DisposeAsync();
            throw;
        }
    }

    private async Task StartProcessAsync(IReadOnlyDictionary<string, string>? env, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(BinaryPath)
        {
            WorkingDirectory = HelperDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["PSVH_ROOT"] = RootDir;
        psi.Environment["PSVH_PORT"] = ControlPort.ToString(CultureInfo.InvariantCulture);
        psi.Environment["PSVH_FTP_PORT"] = FtpPort.ToString(CultureInfo.InvariantCulture);
        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                psi.Environment[k] = v;
            }
        }

        var proc = Process.Start(psi) ?? throw new IOException("Không khởi động được trình giả lập helper.");
        _process = proc;
        proc.BeginOutputReadLine();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                _log.Enqueue(e.Data);
            }
        };
        proc.BeginErrorReadLine();

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited)
            {
                throw new IOException($"Helper thoát sớm ({proc.ExitCode}): {Log}");
            }

            if ((await Link.ProbeAsync(ct)).State == ConsoleState.Ready)
            {
                return;
            }

            await Task.Delay(40, ct);
        }

        throw new IOException("Hết thời gian chờ trình giả lập helper sẵn sàng.");
    }

    public async ValueTask DisposeAsync()
    {
        var p = Interlocked.Exchange(ref _process, null);
        if (p is not null)
        {
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    await p.WaitForExitAsync();
                }
            }
            catch
            {
            }
            finally
            {
                p.Dispose();
            }
        }

        _ports.Dispose();

        TryDeleteDir(ScratchDir);
    }

    private static bool EnsureHostBuilt(out string helperDir, out string binary)
    {
        lock (BuildGate)
        {
            if (!_buildAttempted)
            {
                _buildAttempted = true;
                var repoRoot = FindRepoRoot();
                if (repoRoot is not null)
                {
                    var dir = Path.Combine(repoRoot, "payload", "psviethoa-helper");
                    var bin = Path.Combine(dir, "build", "host", "psviethoa-helper-host");
                    HostBuild.Make(dir, () => RunProcess("make", "-C \"" + dir + "\" host", dir));
                    if (File.Exists(bin) && RunProcess("python3", "--version", dir))
                    {
                        _helperDir = dir;
                        _hostBinary = bin;
                    }
                }
            }

            helperDir = _helperDir ?? string.Empty;
            binary = _hostBinary ?? string.Empty;
            return _hostBinary is not null;
        }
    }

    private static string? FindRepoRoot()
    {
        var current = AppContext.BaseDirectory;
        for (var depth = 0; depth < 10 && current is not null; depth++)
        {
            if (File.Exists(Path.Combine(current, "Directory.Build.props"))
                && File.Exists(Path.Combine(current, "payload", "psviethoa-helper", "Makefile")))
            {
                return current;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    private static bool RunProcess(string fileName, string arguments, string workingDir)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(30_000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
