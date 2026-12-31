using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Chuẩn bị bản mới cạnh bản đang cài: giải nén, kiểm chữ ký, cho chạy thử, tạo bản sao dùng làm tiến trình cài.</summary>
public static partial class AppUpdater
{
    /// <summary>Bản mới đã giải nén, chờ chuyển vào chỗ.</summary>
    private const string NewFolderName = "new";

    /// <summary>
    /// Bản sao tệp chạy mới, dùng để thay tệp. Không chạy thẳng từ new/: .NET nạp thư viện theo đường dẫn đúng lúc cần, nên khi new/ đã bị
    /// chuyển đi thì tiến trình cài không nạp thêm được gì (đo được: System.Text.Json, System.Diagnostics.Process đều báo
    /// FileNotFoundException) — không ghi nổi kết quả, không trả lại được bản cũ, không mở lại được ứng dụng. Trên Windows tệp chạy đang mở
    /// cũng không chuyển đi chắc chắn được. Có bản sao này thì mọi thứ trong new/ chỉ cần đổi tên trên cả ba hệ điều hành.
    /// </summary>
    private const string RunnerFolderName = "runner";

    /// <summary>
    /// Tên của bản sao đó trên macOS. Tệp chạy thật tên là "PsViethoa.FpkgBuilder.App": đuôi ".App" mà nằm ngoài một gói .app thì macOS 27 giết
    /// ngay lúc chạy (SIGKILL, đo được ở thư mục tạm). Nơi khác giữ tên cũ — Windows đặt thư mục giải nén thư viện native theo tên tệp chạy, trùng
    /// tên thì dùng lại được thư mục mà phép chạy thử vừa tạo.
    /// </summary>
    private const string MacRunnerName = "psviethoa-runner";

    private const string OldFolderName = "old";

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Chuẩn bị xong nghĩa là bản mới đã qua mọi phép kiểm trên chính máy này; lỗi hay huỷ thì thư mục chuẩn bị bị xoá và bản đang cài không
    /// bị đụng tới. Bản cài bằng Setup.exe không có gì để giải nén: Setup.exe tự làm các phép kiểm này trước khi ghi đè.
    /// </summary>
    public static async Task<StagedUpdate> StageAsync(
        UpdateLayout layout, UpdateInfo info, string archivePath, string folder, string currentVersion, CancellationToken cancellationToken, UpdaterOptions? options = null)
    {
        options ??= UpdaterOptions.Default;
        if (InstallProblem(layout, info) is { } problem)
        {
            throw new UpdateException(info.AssetSha256 == null ? UpdateFailure.NoDigest : UpdateFailure.NoAsset, problem);
        }

        var state = LoadState(folder);
        DeleteFolders(state);
        state.Kind = layout.Kind;
        state.FromVersion = currentVersion;
        state.ToVersion = info.LatestVersion;
        state.Started = false;
        if (layout.Kind == UpdateLayoutKind.WindowsSetup)
        {
            SaveState(folder, state);
            return new StagedUpdate(layout, currentVersion, info.LatestVersion, archivePath, info.AssetSha256!, null, null);
        }

        // Ghi tên thư mục TRƯỚC khi tạo: mất điện giữa chừng thì lần mở sau vẫn biết phải xoá gì.
        var updateFolder = Path.Combine(layout.StagingParent, FolderPrefix + Guid.NewGuid().ToString("N")[..8]);
        state.Folders.Add(updateFolder);
        SaveState(folder, state);
        try
        {
            CreatePrivateFolder(updateFolder);
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(updateFolder, File.GetAttributes(updateFolder) | FileAttributes.Hidden);
            }

            var unpacked = Path.Combine(updateFolder, NewFolderName);
            await ExtractAsync(layout.Platform, archivePath, unpacked, cancellationToken).ConfigureAwait(false);
            var executable = FindStagedExecutable(layout.Kind, unpacked);
            if (layout.Kind == UpdateLayoutKind.MacBundle)
            {
                await VerifySignatureAsync(unpacked, executable, layout.CliFolder != null, cancellationToken).ConfigureAwait(false);
            }

            await RunSelfTestAsync(executable, info.LatestVersion, options.SelfTestTimeout, cancellationToken).ConfigureAwait(false);
            var runner = CreateRunner(executable, Path.Combine(updateFolder, RunnerFolderName), cancellationToken);
            return new StagedUpdate(layout, currentVersion, info.LatestVersion, archivePath, info.AssetSha256!, updateFolder, runner);
        }
        catch (Exception ex)
        {
            DeleteFolders(state);
            TrySaveState(folder, state);
            if (ex is IOException or UnauthorizedAccessException)
            {
                throw new UpdateException(UpdateFailure.Storage, Loc.F("Updater.Error.Storage", ex.Message), ex);
            }

            throw;
        }
    }

    // ===================== Giải nén =====================

    /// <summary>
    /// Giải nén gói tải về vào thư mục mới <paramref name="destination"/>. macOS dùng ditto để giữ symlink và quyền chạy trong .app; Windows và
    /// Linux dùng bộ giải nén của .NET. Mục có đường dẫn trỏ ra ngoài thư mục đích thì từ chối cả gói.
    /// </summary>
    public static async Task ExtractAsync(UpdatePlatform platform, string archivePath, string destination, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(destination);
            if (platform == UpdatePlatform.Linux)
            {
                // Không biết trước dung lượng sau giải nén của .tar.gz; bản phát hành giãn ra chừng 2,7 lần.
                RequireSpace(destination, new FileInfo(archivePath).Length * 4);
                ExtractTarGz(archivePath, destination, cancellationToken);
                return;
            }

            using (var zip = ZipFile.OpenRead(archivePath))
            {
                CheckZipEntries(zip);
                // Thêm một nửa cho bản sao tệp chạy ở runner/.
                RequireSpace(destination, zip.Entries.Sum(entry => entry.Length) * 3 / 2);
                if (platform == UpdatePlatform.Windows)
                {
                    ExtractZip(zip, destination, cancellationToken);
                    return;
                }
            }

            var ditto = await RunToolAsync("/usr/bin/ditto", ["-x", "-k", archivePath, destination], ToolTimeout, cancellationToken).ConfigureAwait(false);
            if (ditto.ExitCode != 0)
            {
                throw new UpdateException(UpdateFailure.BadContent, Loc.F("Updater.Error.Unpack", ditto.Describe()));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or Win32Exception)
        {
            throw new UpdateException(UpdateFailure.BadContent, Loc.F("Updater.Error.Unpack", ex.Message), ex);
        }
    }

    private static void ExtractZip(ZipArchive zip, string destination, CancellationToken cancellationToken)
    {
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(destination, entry.FullName);
            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(path);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: false);
        }
    }

    private static void ExtractTarGz(string archivePath, string destination, CancellationToken cancellationToken)
    {
        using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var links = new HashSet<string>(StringComparer.Ordinal);
        while (tar.GetNextEntry() is { } entry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes)
            {
                continue;
            }

            RequireSafeEntry(entry.Name, links);
            var path = Path.Combine(destination, entry.Name.TrimEnd('/'));
            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            switch (entry.EntryType)
            {
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    entry.ExtractToFile(path, overwrite: false);
                    break;
                case TarEntryType.SymbolicLink:
                    RequireSafeLink(entry.Name, entry.LinkName);
                    File.CreateSymbolicLink(path, entry.LinkName);
                    links.Add(Normalize(entry.Name));
                    break;
                case TarEntryType.HardLink:
                    RequireSafeEntry(entry.LinkName, links);
                    File.Copy(Path.Combine(destination, entry.LinkName), path);
                    break;
                default:
                    // Thiết bị, FIFO…: bản phát hành không bao giờ có.
                    throw Unsafe(entry.Name);
            }
        }
    }

    private static void CheckZipEntries(ZipArchive zip)
    {
        // Symlink trong zip của Unix: 4 bit cao của mode là 0xA, nội dung mục là đích của liên kết.
        static bool IsLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

        var links = zip.Entries.Where(IsLink).Select(entry => Normalize(entry.FullName)).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            RequireSafeEntry(entry.FullName, links);
            if (IsLink(entry))
            {
                using var reader = new StreamReader(entry.Open());
                RequireSafeLink(entry.FullName, reader.ReadToEnd());
            }
        }
    }

    /// <summary>
    /// Tên mục phải là đường dẫn tương đối nằm trong thư mục đích trên mọi hệ điều hành: không "..", không "/" ở đầu, không "\", không ký tự ổ
    /// đĩa, và không đi xuyên qua một liên kết có trong gói (liên kết nối tiếp nhau có thể dẫn ra ngoài dù từng cái trông vô hại).
    /// </summary>
    private static void RequireSafeEntry(string name, IReadOnlySet<string> links)
    {
        if (name.Length == 0 || name[0] == '/' || name.Contains('\\') || name.Contains('\0') ||
            (name.Length > 1 && name[1] == ':') || (OperatingSystem.IsWindows() && name.Contains(':')) || name.Split('/').Contains(".."))
        {
            throw Unsafe(name);
        }

        if (links.Count == 0)
        {
            return;
        }

        var normalized = Normalize(name);
        for (var slash = normalized.IndexOf('/'); slash >= 0; slash = normalized.IndexOf('/', slash + 1))
        {
            if (links.Contains(normalized[..slash]))
            {
                throw Unsafe(name);
            }
        }
    }

    /// <summary>Liên kết chỉ được trỏ tới chỗ khác trong cùng gói.</summary>
    private static void RequireSafeLink(string name, string target)
    {
        var depth = -1; // chính tên liên kết không phải một cấp thư mục
        var safe = target.Length > 0 && target[0] != '/' && !target.Contains('\\') && !(target.Length > 1 && target[1] == ':');
        foreach (var segment in Normalize(name).Split('/'))
        {
            depth += segment.Length > 0 ? 1 : 0;
        }

        foreach (var segment in target.Split('/'))
        {
            depth += segment switch { "" or "." => 0, ".." => -1, _ => 1 };
            safe &= depth >= 0;
        }

        if (!safe)
        {
            throw Unsafe(name + " -> " + target);
        }
    }

    /// <summary>"./a//b/" → "a/b".</summary>
    private static string Normalize(string name) =>
        string.Join('/', name.Split('/').Where(segment => segment.Length > 0 && segment != "."));

    private static UpdateException Unsafe(string name) =>
        new(UpdateFailure.UnsafeArchive, Loc.F("Updater.Error.Archive", name));

    // ===================== Kiểm tra bản mới =====================

    /// <summary>Tệp chạy của ứng dụng trong gói vừa giải nén, đúng bố cục mà scripts/publish-*.sh tạo ra.</summary>
    private static string FindStagedExecutable(UpdateLayoutKind kind, string unpacked)
    {
        var app = Path.Combine(unpacked, AppFolderName);
        string? executable = null;
        switch (kind)
        {
            case UpdateLayoutKind.MacBundle:
                if (Directory.GetDirectories(unpacked, "*.app") is [var bundle] && ReadBundleValue(bundle, "CFBundleIdentifier") == MacBundleId &&
                    ReadBundleValue(bundle, "CFBundleExecutable") is { Length: > 0 } name && Path.GetFileName(name) == name)
                {
                    executable = Path.Combine(bundle, "Contents", "MacOS", name);
                }

                break;
            case UpdateLayoutKind.WindowsPortable:
                executable = Directory.Exists(app) && Directory.GetFiles(app, "*.exe") is [var single] ? single : null;
                break;
            case UpdateLayoutKind.LinuxFolder:
                executable = Path.Combine(app, LinuxExecutableName);
                break;
        }

        return executable != null && File.Exists(executable)
            ? executable
            : throw new UpdateException(UpdateFailure.BadContent, Loc.T("Updater.Error.Content"));
    }

    /// <summary>
    /// Chữ ký ad-hoc không chứng minh ai làm ra gói (việc đó do SHA-256 của GitHub lo) nhưng cho biết gói có nguyên vẹn không: gói 3.3.0 hỏng
    /// chữ ký nên bị macOS giết ngay lúc mở.
    /// </summary>
    private static async Task VerifySignatureAsync(string unpacked, string executable, bool includeCli, CancellationToken cancellationToken)
    {
        var bundle = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(executable)))!;
        var targets = new List<string> { bundle };
        if (includeCli && Path.Combine(unpacked, CliFolderName, CliFileName(UpdatePlatform.MacOS)) is var cli && File.Exists(cli))
        {
            targets.Add(cli);
        }

        foreach (var target in targets)
        {
            var codesign = await RunToolAsync("/usr/bin/codesign", ["--verify", "--deep", "--strict", target], ToolTimeout, cancellationToken).ConfigureAwait(false);
            if (codesign.ExitCode != 0)
            {
                throw new UpdateException(UpdateFailure.Signature, Loc.F("Updater.Error.Signature", codesign.Describe().Replace(unpacked + Path.DirectorySeparatorChar, string.Empty)));
            }
        }
    }

    /// <summary>
    /// Cho bản mới chạy thật trên máy này rồi mới được thay bản cũ. Bản 3.4.0 chạy tốt trên máy đóng gói nhưng văng ngay lúc mở trên mọi máy
    /// không có Homebrew (#40) — chỉ phép thử này phát hiện được loại lỗi đó.
    /// </summary>
    private static async Task RunSelfTestAsync(string executable, string expectedVersion, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ToolResult result;
        try
        {
            result = await RunToolAsync(executable, [SelfTestArgument], timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new UpdateException(UpdateFailure.SelfTest, Loc.F("Updater.Error.SelfTest", ex.Message), ex);
        }

        var printed = result.Output.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.Contains(' '));
        if (result.ExitCode != 0 || !printed.Any(line => UpdateChecker.IsSameVersion(line, expectedVersion)))
        {
            throw new UpdateException(UpdateFailure.SelfTest, Loc.F("Updater.Error.SelfTest", result.Describe()));
        }
    }

    /// <summary>
    /// Chép tệp chạy mới và các tệp cùng cấp (thư viện của .NET trên Linux, thư viện native trên macOS) sang <paramref name="folder"/>; các thư
    /// mục con là bộ công cụ PS4 / PS5, tiến trình cài không cần.
    /// </summary>
    private static string CreateRunner(string executable, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(executable)!).Where(file => !IsSystemJunk(Path.GetFileName(file))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        var runner = Path.Combine(folder, Path.GetFileName(executable));
        if (OperatingSystem.IsMacOS())
        {
            var renamed = Path.Combine(folder, MacRunnerName);
            File.Move(runner, renamed);
            return renamed;
        }

        return runner;
    }

    /// <summary>
    /// Tệp macOS tự sinh cạnh tệp thật, không thuộc bản phát hành: "._tên" trên ổ exFAT / FAT32, .DS_Store. Lệnh tar của macOS cũng nhét "._tên"
    /// vào gói Linux đóng trên máy Mac (gói 3.4.0 có khoảng 470 tệp như vậy).
    /// </summary>
    private static bool IsSystemJunk(string name) => name.StartsWith("._", StringComparison.Ordinal) || name is ".DS_Store" or "__MACOSX";

    // ===================== Chạy công cụ =====================

    private sealed record ToolResult(int ExitCode, string Output, string Error)
    {
        /// <summary>Mã thoát và dòng lỗi đầu tiên, đủ để người dùng gửi lại khi báo lỗi.</summary>
        public string Describe()
        {
            var line = (Error.Trim().Length > 0 ? Error : Output).Split('\n').Select(text => text.Trim()).FirstOrDefault(text => text.Length > 0) ?? string.Empty;
            return line.Length == 0 ? "exit " + ExitCode : (line.Length > 300 ? line[..300] + "…" : line) + " (exit " + ExitCode + ")";
        }
    }

    /// <summary>Chạy một chương trình không cửa sổ và lấy hết đầu ra; quá hạn thì giết và trả mã -1, huỷ thì giết và ném OperationCanceledException.</summary>
    private static async Task<ToolResult> RunToolAsync(string file, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new Win32Exception(file);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            // Đọc song song cả hai luồng để ống không bị đầy; tiến trình con còn sót có thể giữ ống mở nên việc đọc cũng có hạn.
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return new ToolResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            cancellationToken.ThrowIfCancellationRequested();
            return new ToolResult(-1, string.Empty, Loc.T("Updater.Error.NoAnswer"));
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
        }
    }
}
