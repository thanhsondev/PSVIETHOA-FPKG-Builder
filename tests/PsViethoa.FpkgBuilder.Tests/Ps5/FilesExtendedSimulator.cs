using System.Diagnostics;
using System.Globalization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Khởi chạy bản giả lập <c>psviethoa-helper-host</c> cho các test mở rộng của <see cref="ConsoleFiles"/> trong dải cổng 20200–20259.
/// </summary>
internal sealed class FilesExtendedSimulator : IDisposable
{
    private const int PortRangeStart = 20200;
    private const int PortRangeEnd = 20258; // mỗi cặp dùng (port, port + 1), dành 20260–20299 cho máy chủ HTTP test

    private static readonly object BuildGate = new();
    private static bool _buildAttempted;
    private static string? _helperDir;
    private static string? _hostBinary;

    private Process? _process;
    private readonly PortLease _ports;

    private FilesExtendedSimulator(string scratchDir, string rootDir, PortLease ports, string binary, string helperDir)
    {
        ScratchDir = scratchDir;
        RootDir = rootDir;
        _ports = ports;
        ControlPort = ports.Port;
        FtpPort = ports.Port + 1;
        BinaryPath = binary;
        HelperDir = helperDir;
        Link = new ConsoleLink("127.0.0.1", controlPort: ControlPort);
    }

    public string ScratchDir { get; }
    public string RootDir { get; }
    public int ControlPort { get; }
    public int FtpPort { get; }
    public string BinaryPath { get; }
    public string HelperDir { get; }
    public ConsoleLink Link { get; }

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

    public static async Task<FilesExtendedSimulator?> TryStartAsync(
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
        var scratchDir = Path.Combine(scratchBase, "psvh-filesx-tests", Guid.NewGuid().ToString("N"));
        var rootDir = Path.Combine(scratchDir, "ps5");
        Directory.CreateDirectory(scratchDir);

        if (!RunProcess("python3", $"host/fixture.py \"{rootDir}\"", helperDir))
        {
            TryDeleteDir(scratchDir);
            return null;
        }

        Directory.CreateDirectory(Path.Combine(rootDir, "system", "priv"));
        await File.WriteAllBytesAsync(Path.Combine(rootDir, "system", "priv", "keep.bin"), "sys"u8.ToArray(), ct);

        var ports = PortLease.Rent(PortRangeStart, PortRangeEnd + 1, 3);
        var sim = new FilesExtendedSimulator(scratchDir, rootDir, ports, binary, helperDir);
        try
        {
            await sim.StartProcessAsync(env, ct);
            return sim;
        }
        catch
        {
            sim.Dispose();
            throw;
        }
    }

    public async Task StartProcessAsync(IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default)
    {
        KillNow();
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

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited)
            {
                throw new IOException($"Helper thoát sớm với mã {proc.ExitCode}.");
            }

            if ((await Link.ProbeAsync(ct)).State == ConsoleState.Ready)
            {
                return;
            }

            await Task.Delay(50, ct);
        }

        throw new IOException("Hết thời gian chờ trình giả lập helper sẵn sàng.");
    }

    public void KillNow()
    {
        var p = Interlocked.Exchange(ref _process, null);
        if (p is null)
        {
            return;
        }

        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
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

    public void Dispose()
    {
        KillNow();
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
                // Khôi phục quyền ghi để xoá sạch thư mục test chứa tệp chmod 000 / 444.
                if (!OperatingSystem.IsWindows())
                {
                    foreach (var f in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        }
                        catch
                        {
                        }
                    }
                }

                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
