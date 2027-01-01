using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Thay bản cũ bằng bản mới: phần chạy trong bản cũ (giao việc rồi thoát) và phần chạy trong bản mới (--apply-update).</summary>
public static partial class AppUpdater
{
    private const string PlanFileName = "plan.json";
    private const string ReadyFileName = "ready";

    /// <summary>Mã lỗi Windows khi người dùng bấm "Không" ở hộp thoại quyền quản trị.</summary>
    private const int ErrorCancelled = 1223;

    // ===================== Trong ứng dụng đang chạy =====================

    /// <summary>
    /// Giao việc cài cho bản mới rồi trả về khi nó đã sẵn sàng; người gọi phải thoát ứng dụng ngay sau đó. Không giao được thì ném
    /// <see cref="UpdateException"/> và ứng dụng cứ chạy tiếp như thường.
    /// </summary>
    /// <returns>Để rút lại khi ứng dụng rốt cuộc không thoát (<see cref="UpdateHandoff.Cancel"/>).</returns>
    public static async Task<UpdateHandoff> LaunchInstallerAsync(StagedUpdate staged, string folder, CancellationToken cancellationToken, UpdaterOptions? options = null)
    {
        options ??= UpdaterOptions.Default;
        if (!await CloseOthersAsync(staged.Layout, options, cancellationToken).ConfigureAwait(false))
        {
            throw new UpdateException(UpdateFailure.OtherInstance, Loc.T("Updater.Error.OtherInstance"));
        }

        var state = LoadState(folder);
        state.Kind = staged.Layout.Kind;
        state.FromVersion = staged.FromVersion;
        state.ToVersion = staged.ToVersion;
        state.Started = true;
        TryDeleteFile(Path.Combine(folder, ResultFileName));
        SaveState(folder, state);
        try
        {
            var process = staged.Layout.Kind == UpdateLayoutKind.WindowsSetup
                ? await StartSetupAsync(staged, folder, cancellationToken).ConfigureAwait(false)
                : await StartRunnerAsync(staged, folder, options, cancellationToken).ConfigureAwait(false);
            return new UpdateHandoff(process, folder);
        }
        catch (Exception ex)
        {
            state.Started = false;
            TrySaveState(folder, state);
            if (ex is UpdateException or OperationCanceledException)
            {
                throw;
            }

            throw new UpdateException(UpdateFailure.Installer, Loc.F("Updater.Error.Installer", ex.Message), ex);
        }
    }

    /// <summary>Ghi kế hoạch, chạy bản sao tệp chạy mới với --apply-update và chờ nó báo đã đọc xong kế hoạch.</summary>
    private static async Task<Process> StartRunnerAsync(StagedUpdate staged, string folder, UpdaterOptions options, CancellationToken cancellationToken)
    {
        var updateFolder = staged.UpdateFolder!;
        using var current = Process.GetCurrentProcess();
        var plan = new UpdatePlan
        {
            Schema = UpdatePlan.CurrentSchema,
            FromVersion = staged.FromVersion,
            ToVersion = staged.ToVersion,
            OldProcessId = current.Id,
            OldProcessStartedUtc = current.StartTime.ToUniversalTime(),
            UpdateFolder = updateFolder,
            Items = PlanItems(staged.Layout, updateFolder),
            Executable = staged.Layout.ExecutablePath,
            Programs = staged.Layout.Programs.ToList(),
            RelaunchPath = staged.Layout.RelaunchPath,
            StateFolder = folder,
            ResultFile = Path.Combine(folder, ResultFileName),
        };
        var planPath = Path.Combine(updateFolder, PlanFileName);
        var ready = Path.Combine(updateFolder, ReadyFileName);
        File.Delete(ready);
        if (!JsonFileStore.Save(planPath, plan))
        {
            throw new UpdateException(UpdateFailure.Storage, Loc.F("Updater.Error.Storage", planPath));
        }

        // Thư mục làm việc nằm ngoài mọi thứ sắp bị chuyển: Windows khoá thư mục làm việc của tiến trình đang chạy.
        var info = new ProcessStartInfo(staged.Runner!) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder };
        info.ArgumentList.Add(ApplyArgument);
        info.ArgumentList.Add(planPath);
        var process = Process.Start(info) ?? throw new Win32Exception(staged.Runner);
        try
        {
            var deadline = Environment.TickCount64 + (long)options.InstallerTimeout.TotalMilliseconds;
            while (!File.Exists(ready))
            {
                if (process.HasExited)
                {
                    throw new UpdateException(UpdateFailure.Installer, Loc.F("Updater.Error.Installer", "exit " + process.ExitCode));
                }

                if (Environment.TickCount64 > deadline)
                {
                    throw new UpdateException(UpdateFailure.Installer, Loc.F("Updater.Error.Installer", Loc.T("Updater.Error.NoAnswer")));
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }

            return process;
        }
        catch (Exception)
        {
            Kill(process);
            process.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Windows, bản cài bằng Setup.exe: chạy Setup.exe mới ở chế độ cập nhật (installer/windows/PSVIETHOA.nsi). Tệp được giữ mở, cấm ghi và
    /// xoá, từ lúc băm lại tới khi Windows đã nạp nó — nó chạy với quyền quản trị nên không được để ai tráo vào phút cuối.
    /// </summary>
    private static async Task<Process> StartSetupAsync(StagedUpdate staged, string folder, CancellationToken cancellationToken)
    {
        await using var setup = new FileStream(staged.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (!await MatchesAsync(setup, setup.Length, staged.Sha256, cancellationToken).ConfigureAwait(false))
        {
            throw new UpdateException(UpdateFailure.HashMismatch, Loc.T("Updater.Error.Hash"));
        }

        // /D= phải đứng cuối và không có ngoặc kép kể cả khi đường dẫn có dấu cách (quy ước của NSIS).
        var info = new ProcessStartInfo(staged.ArchivePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = "/S /UPDATE /D=" + staged.Layout.AppPath,
            WorkingDirectory = folder,
        };
        try
        {
            var process = await Task.Run(() => Process.Start(info), cancellationToken).ConfigureAwait(false) ?? throw new Win32Exception(staged.ArchivePath);

            // Setup.exe chờ ứng dụng này thoát, nên nếu nó đã dừng ngay thì chắc chắn là lỗi — báo luôn thay vì đóng ứng dụng.
            if (process.WaitForExit(TimeSpan.FromSeconds(1.5)))
            {
                var code = process.ExitCode;
                process.Dispose();
                throw new UpdateException(UpdateFailure.Installer, Loc.F("Updater.Error.Installer", "exit " + code));
            }

            return process;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            throw new UpdateException(UpdateFailure.Declined, Loc.T("Updater.Error.Declined"), ex);
        }
    }

    /// <summary>
    /// Danh sách thứ sẽ thay, đọc từ bản mới đã giải nén trong <paramref name="updateFolder"/>. Chỉ những gì có trong gói mới bị thay: thư mục
    /// nào đã có thì đi vào từng tệp, nên tệp người dùng để thêm ở bất kỳ cấp nào vẫn còn. Riêng .app của macOS thay cả gói (chữ ký niêm phong
    /// toàn bộ nội dung). fpkg-cli chỉ được thay khi nó đang có cạnh ứng dụng. Tệp chạy của ứng dụng đứng cuối để khoảng thời gian không mở
    /// được ứng dụng là ngắn nhất.
    /// </summary>
    public static List<UpdateItem> PlanItems(UpdateLayout layout, string updateFolder)
    {
        var unpacked = Path.Combine(updateFolder, NewFolderName);
        var backup = Path.Combine(updateFolder, OldFolderName);
        var executable = FindStagedExecutable(layout.Kind, unpacked);
        var items = new List<UpdateItem>();
        if (layout.CliFolder != null && IsRealDirectory(Path.Combine(unpacked, CliFolderName)))
        {
            AddMerged(items, Path.Combine(unpacked, CliFolderName), layout.CliFolder, Path.Combine(backup, CliFolderName));
        }

        if (layout.Kind == UpdateLayoutKind.MacBundle)
        {
            var bundle = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(executable)))!;
            items.Add(new UpdateItem(bundle, layout.AppPath, Path.Combine(backup, Path.GetFileName(layout.AppPath))));
            return items;
        }

        if (layout.Kind == UpdateLayoutKind.LinuxFolder)
        {
            // sony-sdk/, orbis-pub/ và các tệp rời nằm cạnh app/.
            AddMerged(items, unpacked, layout.StagingParent, backup, name => name is not (AppFolderName or CliFolderName));
        }

        AddMerged(items, Path.Combine(unpacked, AppFolderName), layout.AppPath, Path.Combine(backup, AppFolderName));

        // Người dùng có thể đã đổi tên tệp chạy: đặt bản mới đúng vào tên đó, nếu không lần sau vẫn mở phải bản cũ.
        var main = items.FindIndex(item => string.Equals(item.From, executable, PathComparison));
        var renamed = items[main] with { To = layout.ExecutablePath, Backup = Path.Combine(backup, AppFolderName, Path.GetFileName(layout.ExecutablePath)) };
        items.RemoveAt(main);
        items.Add(renamed);
        return items;
    }

    private static void AddMerged(List<UpdateItem> items, string from, string to, string backup, Func<string, bool>? include = null)
    {
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            if (IsSystemJunk(entry.Name) || include?.Invoke(entry.Name) == false)
            {
                continue;
            }

            var target = Path.Combine(to, entry.Name);
            var saved = Path.Combine(backup, entry.Name);
            if (IsRealDirectory(entry.FullName) && IsRealDirectory(target))
            {
                AddMerged(items, entry.FullName, target, saved);
            }
            else
            {
                items.Add(new UpdateItem(entry.FullName, target, saved));
            }
        }
    }

    // ===================== Trong bản mới (--apply-update) =====================

    /// <summary>
    /// Điểm vào của <see cref="ApplyArgument"/>: gọi từ Main trước khi Avalonia khởi động, không mở cửa sổ. Mã thoát: 0 đã thay, 1 giữ bản cũ,
    /// 2 kế hoạch không dùng được.
    /// </summary>
    public static int Apply(string planPath)
    {
        // Tách khỏi nhóm tiến trình của ứng dụng cũ: nó thoát (hay cửa sổ dòng lệnh mở nó bị đóng) không được kéo tiến trình này theo.
        if (!OperatingSystem.IsWindows())
        {
            _ = setsid();
        }

        return Apply(planPath, UpdaterOptions.Default);
    }

    /// <summary>Phần làm thật của <see cref="Apply(string)"/>; phép thử gọi thẳng hàm này với các giới hạn riêng.</summary>
    public static int Apply(string planPath, UpdaterOptions options)
    {
        var plan = JsonFileStore.Load<UpdatePlan>(planPath);
        if (!IsUsable(plan))
        {
            return 2;
        }

        File.WriteAllText(Path.Combine(plan.UpdateFolder, ReadyFileName), Environment.ProcessId.ToString());
        var result = Replace(plan, options);

        // Bản cũ chưa thoát thì nó vẫn đang mở, đừng mở thêm cái nữa. Mọi trường hợp khác đều phải mở lại: cửa sổ của người dùng đã đóng.
        if (result.Outcome != UpdateOutcome.OldStillRunning)
        {
            options.Relaunch(plan);
        }

        return result.Success ? 0 : 1;
    }

    /// <summary>
    /// Chờ rồi thay, và ghi kết quả. Giữ khoá của bộ cập nhật cho tới khi ghi xong: ứng dụng được mở đúng lúc này (người dùng tự bấm) sẽ
    /// không đọc phải trạng thái dở dang.
    /// </summary>
    private static UpdateResult Replace(UpdatePlan plan, UpdaterOptions options)
    {
        var result = new UpdateResult { FromVersion = plan.FromVersion, ToVersion = plan.ToVersion };
        UpdateLock? gate = null;
        try
        {
            if (!WaitForExit(plan.OldProcessId, plan.OldProcessStartedUtc, options))
            {
                result.Outcome = UpdateOutcome.OldStillRunning;
                return result;
            }

            var asked = new HashSet<int>();
            var deadline = Environment.TickCount64 + (long)options.OtherInstanceTimeout.TotalMilliseconds;
            while ((gate ??= TryLock(plan.StateFolder)) == null || CloseOthers(plan.Programs, plan.Executable, options, asked) != OthersLeft.None)
            {
                if (Environment.TickCount64 > deadline)
                {
                    result.Outcome = UpdateOutcome.OtherInstance;
                    return result;
                }

                Thread.Sleep(200);
            }

            // Tắt máy / đóng phiên gửi SIGTERM, SIGHUP: việc đổi tên chỉ mất vài chục mili giây, làm cho xong rồi mới thoát.
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => context.Cancel = true);
            using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true);
            Swap(plan, result);
            return result;
        }
        catch (Exception ex)
        {
            // Swap tự xử lý lỗi của nó, nên tới đây là chưa đụng gì. Đừng để tiến trình này văng: cửa sổ của người dùng đã đóng, còn phải mở lại.
            result.Outcome = UpdateOutcome.Interrupted;
            result.Detail = ex.Message;
            return result;
        }
        finally
        {
            JsonFileStore.Save(plan.ResultFile, result);
            gate?.Dispose();
        }
    }

    /// <summary>
    /// Thay lần lượt từng thứ: bản cũ sang thư mục lưu, bản mới vào chỗ — toàn là đổi tên trong cùng một ổ. Lỗi ở bất kỳ bước nào thì đi
    /// ngược lại từ bước cuối: bản mới trả về thư mục chuẩn bị, bản cũ về chỗ cũ.
    /// </summary>
    private static void Swap(UpdatePlan plan, UpdateResult result)
    {
        var undo = new Stack<(string From, string To)>();
        var oldFolder = Path.Combine(plan.UpdateFolder, OldFolderName);
        var current = string.Empty;
        try
        {
            foreach (var item in plan.Items)
            {
                current = item.To;
                if (Path.Exists(item.To) || new FileInfo(item.To).LinkTarget != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Backup)!);
                    Move(item.To, item.Backup);
                    undo.Push((item.Backup, item.To));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(item.To)!);
                Move(item.From, item.To);
                undo.Push((item.To, item.From));
            }

            result.Outcome = UpdateOutcome.Updated;
        }
        catch (Exception ex)
        {
            result.Outcome = UpdateOutcome.RolledBack;
            result.Detail = Path.GetFileName(current) + " — " + ex.Message;
            while (undo.TryPop(out var step))
            {
                try
                {
                    Move(step.From, step.To);
                }
                catch (Exception)
                {
                    // Cứ trả lại tiếp những thứ còn lại. Bản cũ của thứ này mà còn trong thư mục lưu thì đó là bản duy nhất, không được xoá.
                    result.Outcome = UpdateOutcome.RollbackIncomplete;
                    if (step.From.StartsWith(oldFolder, PathComparison))
                    {
                        result.KeptFolder = oldFolder;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Đổi tên tệp, thư mục hoặc chính liên kết (không đi theo liên kết); người gọi bảo đảm đích đang trống. Windows: phần mềm diệt virus hay
    /// giữ tệp vừa chạy vài giây nên thử lại một lúc.
    /// </summary>
    private static void Move(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(from))
                {
                    Directory.Move(from, to);
                }
                else
                {
                    // overwrite: true là một lệnh rename duy nhất. Với false, .NET trên macOS / Linux tạo liên kết cứng rồi xoá tên cũ: lỗi ở
                    // bước sau (gặp thật với tệp bị khoá "uchg") để lại cả hai.
                    File.Move(from, to, overwrite: true);
                }

                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 40 && ex is IOException or UnauthorizedAccessException && ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(250);
            }
        }
    }

    /// <summary>
    /// Kế hoạch đủ phần và mọi thao tác đều nằm trong phạm vi: nguồn và bản lưu ở trong thư mục chuẩn bị mang đúng tên, đích là đường dẫn đầy
    /// đủ. Tệp hỏng hay ghi dở thì thà không làm gì.
    /// </summary>
    private static bool IsUsable(UpdatePlan plan)
    {
        if (plan.Schema != UpdatePlan.CurrentSchema || plan.Items.Count == 0 || plan.RelaunchPath.Length == 0 || plan.ResultFile.Length == 0 ||
            plan.StateFolder.Length == 0 || !IsUpdateFolder(plan.UpdateFolder))
        {
            return false;
        }

        var root = Path.GetFullPath(plan.UpdateFolder) + Path.DirectorySeparatorChar;
        return plan.Items.All(item =>
            Path.IsPathFullyQualified(item.To) &&
            Path.GetFullPath(item.From).StartsWith(root, PathComparison) &&
            Path.GetFullPath(item.Backup).StartsWith(root, PathComparison));
    }

    /// <summary>
    /// Chờ bản cũ thoát hẳn; false = quá hạn mà nó vẫn chạy. Lúc đang thoát có một khoảnh khắc tiến trình còn đó nhưng không đọc được gì, nên phải
    /// xem lại chứ không kết luận từ một lần. macOS / Linux: không đọc được suốt 3 giây thì nó chỉ còn cái tên (cha nó chưa nhận mã thoát), không
    /// giữ tệp nào nữa; Windows không có trạng thái đó. Ngược lại trên Windows biết được cửa sổ của nó đã đóng: kẹt ở đó quá <see cref="UpdaterOptions.StuckAfter"/>
    /// thì kết thúc hộ, chứ không bỏ cả lượt cập nhật.
    /// </summary>
    private static bool WaitForExit(int processId, DateTime? startedUtc, UpdaterOptions options)
    {
        const int pollMilliseconds = 100, unreadableLimit = 3000 / pollMilliseconds;
        var begun = Environment.TickCount64;
        var deadline = begun + (long)options.OldProcessTimeout.TotalMilliseconds;
        for (var unreadable = 0; ; Thread.Sleep(pollMilliseconds))
        {
            if (Environment.TickCount64 - begun > options.StuckAfter.TotalMilliseconds)
            {
                EndWindowless(processId, startedUtc, options);
            }

            var alive = IsAlive(processId, startedUtc);
            unreadable = alive == null ? unreadable + 1 : 0;
            if (alive == false || (unreadable >= unreadableLimit && !OperatingSystem.IsWindows()))
            {
                return true;
            }

            if (Environment.TickCount64 > deadline)
            {
                return false;
            }
        }
    }

    /// <summary>Kết thúc bản cũ khi cửa sổ của nó đã đóng mà nó không thoát được.</summary>
    private static void EndWindowless(int processId, DateTime? startedUtc, UpdaterOptions options)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (IsAlive(processId, startedUtc) == true && options.HasWindow(process) == false)
            {
                // Chỉ một mình nó: tiến trình đang chạy đoạn này là con của nó.
                process.Kill();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Vừa tự thoát.
        }
    }

    /// <summary>Tiến trình mang số này còn chạy và đúng là cái khởi động lúc <paramref name="startedUtc"/>; null = còn đó nhưng không đọc được.</summary>
    private static bool? IsAlive(int processId, DateTime? startedUtc)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited || (OperatingSystem.IsLinux() && IsZombie(processId)))
            {
                return false;
            }

            // Số tiến trình có thể đã được cấp lại cho chương trình khác. Linux tính giờ khởi động từ giờ bật máy nên lệch được vài giây.
            return startedUtc is not { } started || Math.Abs((process.StartTime.ToUniversalTime() - started).TotalSeconds) <= 5;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Linux: trạng thái Z / X trong /proc/&lt;số&gt;/stat (ngay sau tên chương trình đặt trong ngoặc) là tiến trình đã thoát.</summary>
    private static bool IsZombie(int processId)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{processId}/stat");
            return stat[(stat.LastIndexOf(')') + 1)..].TrimStart() is ['Z' or 'X', ..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Có tiến trình nào (trừ <paramref name="exceptProcessId"/>) đang chạy một trong các tệp này không: cửa sổ khác của ứng dụng có thể đang tạo
    /// gói bằng bộ công cụ trong thư mục cài, fpkg-cli cũng vậy — không được rút tệp dưới chân chúng.
    /// </summary>
    public static bool IsRunning(IReadOnlyList<string> programs, int exceptProcessId) => Running(programs, exceptProcessId).Any();

    /// <summary>Từng tiến trình như thế và tệp nó đang chạy. Tiến trình được trả lại cho hệ điều hành ngay sau lượt của nó.</summary>
    private static IEnumerable<(Process Process, string Path)> Running(IReadOnlyList<string> programs, int exceptProcessId)
    {
        // Linux và macOS cắt tên tiến trình dài, nên so phần đầu rồi mới đọc đường dẫn đầy đủ (đọc của mọi tiến trình thì chậm).
        var names = programs.Select(program => OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(program) : Path.GetFileName(program)).ToList();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? path = null;
                try
                {
                    var name = process.ProcessName;
                    if (process.Id == exceptProcessId || name.Length == 0 || !names.Any(candidate => candidate.StartsWith(name[..Math.Min(name.Length, 15)], PathComparison)))
                    {
                        continue;
                    }

                    path = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Vừa thoát, hoặc của tài khoản khác.
                }

                if (path != null && programs.Any(program => string.Equals(program, path, PathComparison)))
                {
                    yield return (process, path);
                }
            }
        }
    }

    /// <summary>
    /// Mở lại ứng dụng như khi người dùng tự bấm. macOS: qua "open" để LaunchServices cho nó một phiên riêng (biểu tượng Dock, quyền riêng tư
    /// tính cho chính nó); -n vì tiến trình cài này cũng mang mã của ứng dụng. Không mở được thì thôi: kết quả đã ghi, người dùng tự mở.
    /// </summary>
    public static void Relaunch(UpdatePlan plan)
    {
        // Avalonia trên macOS không mở được khi màn hình đang tắt (RenderTimer báo lỗi -6661, ứng dụng văng ngay): người dùng bấm "Cập nhật ngay"
        // rồi rời máy thì quay lại sẽ thấy ứng dụng biến mất. Chờ màn hình sáng rồi mới mở, trừ khi người dùng đã tự mở trước.
        var waited = 0;
        for (; waited < DisplayWaitSeconds && IsDisplayAsleep(); waited += 2)
        {
            Thread.Sleep(2000);
        }

        if (waited > 0 && IsRunning([plan.Executable], Environment.ProcessId))
        {
            return;
        }

        var path = plan.RelaunchPath;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (OperatingSystem.IsMacOS() && Directory.Exists(path))
                {
                    // Finder và LaunchServices dựa vào giờ sửa của .app để đọc lại biểu tượng, số phiên bản.
                    Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                    var info = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                    info.ArgumentList.Add("-n");
                    info.ArgumentList.Add(path);
                    using var open = Process.Start(info);
                    if (open != null && open.WaitForExit(TimeSpan.FromSeconds(30)) && open.ExitCode == 0)
                    {
                        return;
                    }
                }
                else
                {
                    using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = OperatingSystem.IsWindows(), WorkingDirectory = Path.GetDirectoryName(path) });
                    return;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
            }

            Thread.Sleep(1000);
        }
    }

    /// <summary>macOS: không màn hình nào vẽ được (đang tắt, hoặc gập máy mà không cắm màn hình ngoài).</summary>
    private static bool IsDisplayAsleep()
    {
        try
        {
            return OperatingSystem.IsMacOS() && (CGGetActiveDisplayList(0, 0, out var active) != 0 || active == 0 || CGDisplayIsAsleep(CGMainDisplayID()) != 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private const int DisplayWaitSeconds = 12 * 60 * 60;

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [DllImport(CoreGraphics)]
    private static extern int CGGetActiveDisplayList(uint maxDisplays, nint displays, out uint count);

    [DllImport(CoreGraphics)]
    private static extern uint CGMainDisplayID();

    [DllImport(CoreGraphics)]
    private static extern int CGDisplayIsAsleep(uint display);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();
}

/// <summary>Tiến trình cài đang chờ ứng dụng này thoát.</summary>
public sealed class UpdateHandoff : IDisposable
{
    private readonly Process _process;
    private readonly string _folder;

    internal UpdateHandoff(Process process, string folder)
    {
        _process = process;
        _folder = folder;
    }

    /// <summary>
    /// Ứng dụng không thoát nữa: dừng tiến trình cài. An toàn vì khi ứng dụng này còn sống thì tiến trình cài chỉ đang chờ, chưa đụng tới gì.
    /// </summary>
    public void Cancel() => AppUpdater.CancelHandoff(_process, _folder);

    public void Dispose() => _process.Dispose();
}
