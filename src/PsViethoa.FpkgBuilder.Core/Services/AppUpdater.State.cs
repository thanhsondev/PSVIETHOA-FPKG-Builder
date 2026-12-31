using System.Diagnostics;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Trạng thái giữa các lần mở: báo kết quả đúng một lần và dọn những gì lần cập nhật trước để lại.</summary>
public static partial class AppUpdater
{
    private const string StateFileName = "state.json";
    private const string ResultFileName = "result.json";
    private const string LockFileName = "update.lock";

    /// <summary>
    /// Khoá của bộ cập nhật (một tệp mở độc quyền trong <paramref name="folder"/>): hai cửa sổ của ứng dụng không cùng tải, cùng chuẩn bị, và
    /// cửa sổ mới mở không dọn mất thứ cửa sổ kia đang chuẩn bị. Giữ từ lúc bắt đầu tải tới khi ứng dụng thoát. Null = tiến trình khác đang giữ.
    /// </summary>
    public static UpdateLock? TryLock(string folder)
    {
        try
        {
            CreatePrivateFolder(folder);
            return new UpdateLock(new FileStream(Path.Combine(folder, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Kết quả của lần cập nhật trước, trả về đúng một lần; null = không có gì để báo. Chỉ đọc, chưa xoá gì: việc xoá do <see cref="CleanUp"/>
    /// làm sau khi ứng dụng đã mở ổn, để bản mới mà văng ngay lúc mở thì bản cũ vẫn còn trên đĩa.
    /// </summary>
    /// <param name="currentVersion">Phiên bản đang chạy: cho biết đã thay xong hay chưa khi không có tệp kết quả (Setup.exe, tắt máy giữa chừng).</param>
    public static UpdateResult? TakeLastResult(string folder, string currentVersion)
    {
        var resultPath = Path.Combine(folder, ResultFileName);
        if (!File.Exists(Path.Combine(folder, StateFileName)))
        {
            return null;
        }

        // Không khoá được: tiến trình cài hoặc cửa sổ khác còn đang làm — để lần mở sau.
        using var gate = TryLock(folder);
        var state = LoadState(folder);
        if (gate == null || !state.Started)
        {
            return null;
        }

        var result = File.Exists(resultPath) ? JsonFileStore.Load<UpdateResult>(resultPath) : new UpdateResult
        {
            Outcome = UpdateChecker.IsSameVersion(currentVersion, state.ToVersion) ? UpdateOutcome.Updated
                : state.Kind == UpdateLayoutKind.WindowsSetup ? UpdateOutcome.SetupFailed
                : UpdateOutcome.Interrupted,
        };
        result.FromVersion = state.FromVersion;
        result.ToVersion = state.ToVersion;

        // Dừng giữa chừng mà thư mục lưu còn thứ gì thì đó là bản duy nhất: giữ lại và chỉ cho người dùng.
        if (result.Outcome == UpdateOutcome.Interrupted)
        {
            result.KeptFolder = state.Folders.Select(path => Path.Combine(path, OldFolderName))
                .FirstOrDefault(path => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any());
        }

        state.Started = false;
        state.KeptFolder = result.KeptFolder;
        state.ToVersion = string.Empty; // xong lượt này: tệp đã tải không còn để làm gì
        TryDeleteFile(resultPath);
        TrySaveState(folder, state);
        return result;
    }

    /// <summary>
    /// Xoá những gì lần cập nhật trước để lại: bản cũ, thư mục chuẩn bị, tệp tải. Bản đã tải mà chưa cài (người dùng chọn "Để sau") được giữ để
    /// lần sau khỏi tải lại. Windows: tiến trình cài có thể chưa thoát hẳn nên thử lại một lúc; còn sót thì lần mở sau xoá tiếp.
    /// </summary>
    public static void CleanUp(string folder, string currentVersion)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        using var gate = TryLock(folder);
        if (gate == null)
        {
            return;
        }

        var state = LoadState(folder);
        if (state.Started)
        {
            return; // chưa báo kết quả
        }

        for (var attempt = 0; DeleteFolders(state) > 0 && OperatingSystem.IsWindows() && attempt < 20; attempt++)
        {
            Thread.Sleep(500);
        }

        var downloads = Path.Combine(folder, DownloadsFolderName);
        var keepDownload = state.ToVersion.Length > 0 && UpdateChecker.IsNewer(state.ToVersion, currentVersion);
        if (Directory.Exists(downloads))
        {
            foreach (var file in Directory.EnumerateFiles(downloads).Where(file => !keepDownload || file.EndsWith(PartSuffix, StringComparison.Ordinal)).ToArray())
            {
                TryDeleteFile(file);
            }
        }

        if (state.Folders.Count == 0 && !keepDownload)
        {
            TryDeleteFile(Path.Combine(folder, StateFileName));
        }
        else
        {
            TrySaveState(folder, state);
        }
    }

    internal static void CancelHandoff(Process process, string folder)
    {
        Kill(process);
        var state = LoadState(folder);
        state.Started = false;
        TrySaveState(folder, state);
        TryDeleteFile(Path.Combine(folder, ResultFileName));
    }

    /// <summary>
    /// Xoá các thư mục chuẩn bị đã ghi trong trạng thái và bỏ khỏi danh sách những cái đã xoá; trả về số còn lại. Chỉ xoá thư mục mang đúng tên
    /// ".psviethoa-update-…", và chừa thư mục lưu bản cũ khi nó là bản duy nhất. Từng phần xoá riêng: một tệp còn bị giữ không được làm hàng
    /// trăm MB còn lại nằm đó.
    /// </summary>
    private static int DeleteFolders(UpdateState state)
    {
        foreach (var path in state.Folders.ToArray())
        {
            if (!IsUpdateFolder(path) || !Directory.Exists(path))
            {
                state.Folders.Remove(path);
                continue;
            }

            var keepsOld = state.KeptFolder != null && string.Equals(Path.GetDirectoryName(state.KeptFolder), path, PathComparison);
            var deleted = TryDeleteTree(Path.Combine(path, NewFolderName)) & TryDeleteTree(Path.Combine(path, RunnerFolderName));
            if (deleted && (keepsOld || TryDeleteTree(path)))
            {
                state.Folders.Remove(path);
            }
        }

        return state.Folders.Count;
    }

    private static bool TryDeleteTree(string path)
    {
        try
        {
            RobustDelete.Tree(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsUpdateFolder(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetFileName(path).StartsWith(FolderPrefix, StringComparison.Ordinal);

    private static UpdateState LoadState(string folder) => JsonFileStore.Load<UpdateState>(Path.Combine(folder, StateFileName));

    private static bool TrySaveState(string folder, UpdateState state) => JsonFileStore.Save(Path.Combine(folder, StateFileName), state);

    private static void SaveState(string folder, UpdateState state)
    {
        if (!TrySaveState(folder, state))
        {
            throw new UpdateException(UpdateFailure.Storage, Loc.F("Updater.Error.Storage", Path.Combine(folder, StateFileName)));
        }
    }
}

/// <summary>Khoá của bộ cập nhật; nhả khi Dispose hoặc khi tiến trình thoát.</summary>
public sealed class UpdateLock : IDisposable
{
    private readonly FileStream _file;

    internal UpdateLock(FileStream file) => _file = file;

    public void Dispose() => _file.Dispose();
}
