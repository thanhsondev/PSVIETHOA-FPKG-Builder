using System.Diagnostics;
using System.Security.Cryptography;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps4;

/// <summary>Bộ orbis-pub-cmd đã tìm thấy (chỉ có trên Windows).</summary>
public sealed record Ps4Runtime(string ToolDirectory);

/// <summary>
/// Publishing engine của PS4 Fake PKG Tools 3.87 (CyB1K) kèm bản Windows trong thư mục <c>orbis-pub</c>. orbis-pub-cmd.exe là chương trình Windows
/// 32-bit và chỉ chạy trên Windows; macOS và Linux đóng gói bằng engine tự viết (<see cref="Native.Ps4NativeEngine"/>).
/// </summary>
public static class Ps4Engine
{
    public const string FolderName = "orbis-pub";
    public const string ToolFileName = "orbis-pub-cmd.exe";
    public const string FastToolFileName = "orbis-pub-cmd-fast.exe";
    public const string EnvironmentVariable = "PSVIETHOA_ORBIS_PUB";

    /// <summary>SHA-256 của engine gốc (digest đầy đủ + kiểm tra toàn vẹn) và bản nhanh của Ngô Phi Phương (FAST_ENGINE_PATCH.json).</summary>
    public const string OriginalHash = "9d136a27a0739555329e46b61208b7105d4c5aea5644cbf8052bfed4250d0e1b";
    public const string FastHash = "9ff56997d84f743dae1c4bcd8769ab9721bf40da471c1e99d6b9fd0f0c3d48fb";

    /// <summary>Bộ cài Visual C++ x86 kèm bản Windows (thư mục redist): 2008 SP1 cho orbis-pub-cmd.exe, 2015-2022 cho zlib1.dll.</summary>
    public const string Vc2008RedistFileName = "vcredist_x86_2008.exe";
    public const string Vc2015RedistFileName = "vc_redist.x86.exe";

    /// <summary>
    /// Windows: thư viện Visual C++ x86 mà engine PS4 cần còn thiếu — "2008" (Microsoft.VC90.CRT trong WinSxS, cho orbis-pub-cmd.exe)
    /// và/hoặc "2015" (vcruntime140.dll 32-bit, cho zlib1.dll). Rỗng trên macOS/Linux (không dùng engine này).
    /// </summary>
    public static IReadOnlyList<string> MissingVcRuntimes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var missing = new List<string>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        try
        {
            var sxs = Path.Combine(windows, "WinSxS");
            if (!Directory.Exists(sxs) || !Directory.EnumerateDirectories(sxs, "x86_microsoft.vc90.crt_1fc8b3b9a1e18e3b_9.0.*").Any())
            {
                missing.Add("2008");
            }
        }
        catch (Exception)
        {
            missing.Add("2008");
        }

        var system32Bit = Path.Combine(windows, Environment.Is64BitOperatingSystem ? "SysWOW64" : "System32");
        if (!File.Exists(Path.Combine(system32Bit, "vcruntime140.dll")) || !File.Exists(Path.Combine(system32Bit, "msvcp140.dll")))
        {
            missing.Add("2015");
        }

        return missing;
    }

    /// <summary>Cài các bản Visual C++ x86 còn thiếu bằng bộ cài kèm ứng dụng (im lặng, một hộp UAC mỗi bộ). True khi đã đủ.</summary>
    public static bool InstallVcRuntimes(Action<string> log, TimeSpan timeout)
    {
        foreach (var version in MissingVcRuntimes())
        {
            var name = version == "2008" ? Vc2008RedistFileName : Vc2015RedistFileName;
            var installer = SonySdkToolchain.CandidateDirectories("redist").Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
            if (installer == null)
            {
                log(Loc.F("Ps4.Engine.VcRedistMissing", name));
                continue;
            }

            log(Loc.F("Ps4.Engine.VcInstalling", version));
            try
            {
                using var process = Process.Start(new ProcessStartInfo(installer)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    Arguments = version == "2008" ? "/q" : "/install /quiet /norestart",
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
                if (process == null || !process.WaitForExit(timeout))
                {
                    continue;
                }

                log(Loc.F("Sdk.VcRedistExit", process.ExitCode));
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                log(Loc.T("Sdk.VcRedistCancelled"));
            }
            catch (Exception ex)
            {
                log(ex.Message);
            }
        }

        return MissingVcRuntimes().Count == 0;
    }

    /// <summary>Thư mục chứa orbis-pub-cmd.exe, null nếu không kèm theo.</summary>
    public static string? FindTools()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(Path.Combine(fromEnvironment, ToolFileName)))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        return SonySdkToolchain.CandidateDirectories(FolderName).FirstOrDefault(directory => File.Exists(Path.Combine(directory, ToolFileName)));
    }

    /// <summary>Đủ điều kiện chạy orbis-pub-cmd chưa. Trả về bộ công cụ, hoặc null kèm lý do (đã dịch); ngoài Windows luôn null.</summary>
    public static Ps4Runtime? Resolve(out string? problem)
    {
        problem = null;
        if (!OperatingSystem.IsWindows())
        {
            problem = Loc.T("Ps4.Engine.WindowsOnly");
            return null;
        }

        var directory = FindTools();
        if (directory == null)
        {
            problem = Loc.T("Ps4.Engine.Missing");
            return null;
        }

        return new Ps4Runtime(directory);
    }

    internal static ProcessStartInfo StartInfo(string executable, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Chọn engine theo chế độ: nhanh (bỏ digest đầy đủ, bỏ kiểm tra toàn vẹn gói tham chiếu và quét delta base) hoặc đầy đủ. Ghi
    /// engine.json vào thư mục tác vụ như bản Studio.
    /// </summary>
    internal static string Select(string tool, bool fast, Ps4JobContext job)
    {
        var hash = Hash(tool);
        var selected = tool;
        if (fast && hash == OriginalHash)
        {
            var accelerated = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(tool))!, FastToolFileName);
            if (!File.Exists(accelerated) || Hash(accelerated) != FastHash)
            {
                throw new InvalidDataException(Loc.T("Ps4.Engine.FastMissing"));
            }

            selected = accelerated;
            hash = FastHash;
        }
        else if (!fast && hash == FastHash)
        {
            var original = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(tool))!, ToolFileName);
            if (!File.Exists(original) || Hash(original) != OriginalHash)
            {
                throw new InvalidDataException(Loc.T("Ps4.Engine.OriginalMissing"));
            }

            selected = original;
            hash = OriginalHash;
        }

        var skipsInternal = hash == FastHash;
        job.Save("engine.json", new
        {
            path = Path.GetFullPath(selected),
            sha256 = hash,
            fast_mode = fast,
            skip_full_digest = fast,
            skip_reference_integrity = skipsInternal,
            skip_base_delta_scan = skipsInternal,
            native_process_runs_to_completion = true,
        });
        job.Log(Loc.F("Ps4.Engine.Selected", Path.GetFullPath(selected), hash));
        job.Log(Loc.T(fast ? skipsInternal ? "Ps4.Engine.ModeFast" : "Ps4.Engine.ModeFastCustom" : "Ps4.Engine.ModeFull"));
        return selected;
    }
}
