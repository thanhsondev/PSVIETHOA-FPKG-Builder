using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Khởi chạy bản giả lập <c>psviethoa-helper-host</c> cho các test save và sao lưu máy.
/// Tự bỏ qua (trả null) trên Windows hoặc khi không biên dịch được bản host / thiếu python3.
/// </summary>
internal sealed class SaveTestSimulator : IDisposable
{
    private static readonly object BuildGate = new();
    private static bool _buildAttempted;
    private static string? _helperDir;
    private static string? _hostBinary;

    private Process? _process;
    private readonly PortLease _ports;

    private SaveTestSimulator(string scratchDir, string rootDir, PortLease ports, Process process)
    {
        ScratchDir = scratchDir;
        RootDir = rootDir;
        _ports = ports;
        ControlPort = ports.Port;
        FtpPort = ports.Port + 1;
        _process = process;
        Link = new ConsoleLink("127.0.0.1", controlPort: ControlPort);
    }

    public string ScratchDir { get; }

    public string RootDir { get; }

    public int ControlPort { get; }

    public int FtpPort { get; }

    public ConsoleLink Link { get; }

    /// <summary>Trả về đường dẫn thật trên ổ đĩa ứng với một đường dẫn ảo của PS5 (ví dụ <c>/data/homebrew/a.bin</c>).</summary>
    public string HostPath(string consolePath)
    {
        var relative = consolePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(RootDir, relative);
    }

    public static async Task<SaveTestSimulator?> TryStartAsync(CancellationToken ct = default)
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
        var scratchDir = Path.Combine(scratchBase, "psvh-saves-tests", Guid.NewGuid().ToString("N"));
        var rootDir = Path.Combine(scratchDir, "ps5");
        Directory.CreateDirectory(scratchDir);

        if (!RunPython(helperDir, $"host/fixture.py \"{rootDir}\""))
        {
            TryDeleteDir(scratchDir);
            return null;
        }

        var ports = PortLease.Rent(20400, 20499, 3);
        var (controlPort, ftpPort) = (ports.Port, ports.Port + 1);
        var psi = new ProcessStartInfo(binary)
        {
            WorkingDirectory = helperDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["PSVH_ROOT"] = rootDir;
        psi.Environment["PSVH_PORT"] = controlPort.ToString(CultureInfo.InvariantCulture);
        psi.Environment["PSVH_FTP_PORT"] = ftpPort.ToString(CultureInfo.InvariantCulture);

        var process = Process.Start(psi);
        if (process is null)
        {
            TryDeleteDir(scratchDir);
            return null;
        }

        var sim = new SaveTestSimulator(scratchDir, rootDir, ports, process);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    throw new InvalidOperationException("helper giả thoát với mã " + process.ExitCode);
                }

                var status = await sim.Link.ProbeAsync(ct).ConfigureAwait(false);
                if (status.State == ConsoleState.Ready)
                {
                    return sim;
                }

                await Task.Delay(100, ct).ConfigureAwait(false);
            }

            throw new TimeoutException("helper giả không trả lời");
        }
        catch
        {
            sim.Dispose();
            throw;
        }
    }

    /// <summary>Tạo thư mục tạm riêng dưới scratch của phiên chạy này.</summary>
    public string CreateSubDir(string name)
    {
        var path = Path.Combine(ScratchDir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Mở kết nối FTP tới helper giả lập (dùng cho bước chuẩn bị/kiểm chứng trong test).</summary>
    public async Task<Ps5Ftp> ConnectFtpAsync(CancellationToken ct = default)
    {
        var ftp = new Ps5Ftp();
        await ftp.ConnectAsync(Link.Ftp.Host, Link.Ftp.Port, Link.Ftp.User, Link.Ftp.Pass, ct).ConfigureAwait(false);
        return ftp;
    }

    /// <summary>Dừng tiến trình giả lập ngay lập tức (dùng để thử tình huống rớt kết nối giữa chừng).</summary>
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
        var p = Interlocked.Exchange(ref _process, null);
        if (p is not null)
        {
            try
            {
                if (!p.HasExited)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        Link.Client.StopAsync(force: true, cts.Token).GetAwaiter().GetResult();
                        p.WaitForExit(1500);
                    }
                    catch
                    {
                    }
                }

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
                    // Luôn gọi make: mã nguồn helper đổi thì phải thử với bản mới. Máy không có trình biên dịch C thì dùng bản có sẵn.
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

    private static bool RunPython(string workingDir, string args) =>
        RunProcess("python3", args, workingDir);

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

    /// <summary>Chạy một câu SQL trên savedata.db của một người dùng (bằng sqlite3 có sẵn trong Python), trả về các dòng, cột cách nhau bằng '/'.</summary>
    public IReadOnlyList<string> Savedata(string uidHex, string sql, bool ps4 = false)
    {
        var path = HostPath($"/system_data/{(ps4 ? "savedata" : "savedata_prospero")}/{uidHex}/db/user/savedata.db");
        const string script = "import sqlite3,sys\nc=sqlite3.connect(sys.argv[1])\nfor r in c.execute(sys.argv[2]).fetchall(): print('/'.join(map(str,r)))\nc.commit()";
        using var proc = Process.Start(new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { "-c", script, path, sql } })!;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(10_000);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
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
