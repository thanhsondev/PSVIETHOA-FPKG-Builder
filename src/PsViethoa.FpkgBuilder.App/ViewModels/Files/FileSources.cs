using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Files;

/// <summary>Chỗ một khung lấy danh sách: PS5 (qua ConsoleFiles) hoặc máy tính này.</summary>
public interface IFileSource
{
    bool IsConsole { get; }

    /// <summary>Chỗ mở đầu tiên.</summary>
    string Home { get; }

    /// <summary>Nơi nút ngôi nhà đưa tới: trên PS5 là thư mục gốc của máy, thấy cả data lẫn mnt.</summary>
    string Top { get; }

    Task<IReadOnlyList<FileItem>> ListAsync(string folder, CancellationToken ct);

    Task CreateFolderAsync(string folder, string name);

    Task RenameAsync(FileItem item, string name);

    string? ParentOf(string folder);

    IReadOnlyList<PathPart> PartsOf(string folder);

    string Normalize(string text);
}

/// <param name="connect">Nối tới PS5.</param>
/// <param name="drives">Các ổ đang gắn; <c>true</c> là hỏi lại máy.</param>
public sealed class ConsoleSource(Func<Task<ConsoleFiles>> connect, Func<bool, CancellationToken, Task<IReadOnlyList<ConsoleVolume>>> drives) : IFileSource
{
    /// <summary>Cho một hộp chọn thư mục ngoài trang Tệp: tự nối, tự đọc các ổ.</summary>
    public static ConsoleSource For(ConsoleHub hub)
    {
        IReadOnlyList<ConsoleVolume>? known = null;
        return new ConsoleSource(async () => new ConsoleFiles(await hub.EnsureAsync()), async (again, ct) =>
        {
            if (known == null || again)
            {
                try
                {
                    var link = await hub.EnsureAsync(null, ct);
                    known = await Task.Run(() => link.Client.VolumesAsync(ct), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DebugLog.Write("Files: " + ex.Message);
                }
            }

            return known ?? [];
        });
    }

    public bool IsConsole => true;

    public string Home => "/data";

    public string Top => "/";

    /// <summary>Các ổ đang gắn, hỏi lại máy.</summary>
    public Task<IReadOnlyList<ConsoleVolume>> DrivesAsync(CancellationToken ct) => drives(true, ct);

    public async Task<IReadOnlyList<FileItem>> ListAsync(string folder, CancellationToken ct)
    {
        var files = await connect();
        // Trong /mnt máy luôn có sẵn usb0 tới usb7. Cổng nào thật sự có ổ thì phải hỏi máy: người dùng có thể vừa cắm hay rút.
        var volumes = await drives(folder == "/mnt", ct);
        return (await Task.Run(() => files.ListAsync(folder, ct), ct)).Select(entry => new FileItem(entry) { Drive = FilePaths.DriveOf(entry.Path, volumes) }).ToList();
    }

    public async Task CreateFolderAsync(string folder, string name)
    {
        var files = await connect();
        await Task.Run(() => files.CreateFolderAsync(FilePaths.Combine(folder, name)));
    }

    public async Task RenameAsync(FileItem item, string name)
    {
        var files = await connect();
        await Task.Run(() => files.RenameAsync(item.Path, name));
    }

    public string? ParentOf(string folder) => folder is "/" or "" ? null : FilePaths.Parent(folder);

    public IReadOnlyList<PathPart> PartsOf(string folder)
    {
        var parts = new List<PathPart>();
        var path = string.Empty;
        var names = folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < names.Length; i++)
        {
            path += "/" + names[i];
            parts.Add(new PathPart(names[i], path, i == names.Length - 1) { IsFirst = i == 0 });
        }

        return parts;
    }

    public string Normalize(string text) => FilePaths.Normalize(text);
}

public sealed class LocalSource : IFileSource
{
    public bool IsConsole => false;

    public string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Top => Home;

    public Task<IReadOnlyList<FileItem>> ListAsync(string folder, CancellationToken ct) => Task.Run<IReadOnlyList<FileItem>>(() =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
            .Where(info => !info.Name.StartsWith('.')).Select(info => new FileItem(info)).ToList(), ct);

    public Task CreateFolderAsync(string folder, string name) => Task.Run(() =>
    {
        var path = Path.Combine(folder, name);
        if (Path.Exists(path))
        {
            throw new IOException(Loc.F("Files.NameTaken", name));
        }

        Directory.CreateDirectory(path);
    });

    public Task RenameAsync(FileItem item, string name) => Task.Run(() =>
    {
        var target = Path.Combine(Path.GetDirectoryName(item.Path)!, name);
        // Ổ không phân biệt hoa thường: đổi "Game" thành "game" thì đích "đã có" chính là nó.
        if (Path.Exists(target) && !string.Equals(target, item.Path, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(Loc.F("Files.NameTaken", name));
        }

        if (item.IsFolder)
        {
            Directory.Move(item.Path, target);
        }
        else
        {
            File.Move(item.Path, target);
        }
    });

    public string? ParentOf(string folder) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder));

    public IReadOnlyList<PathPart> PartsOf(string folder)
    {
        var parts = new List<PathPart>();
        for (var path = Path.TrimEndingDirectorySeparator(folder); path is { Length: > 0 }; path = Path.GetDirectoryName(path))
        {
            var name = Path.GetFileName(path);
            parts.Insert(0, new PathPart(name.Length > 0 ? name : path, path, parts.Count == 0) { IsFirst = name.Length == 0 });
        }

        return parts;
    }

    public string Normalize(string text)
    {
        var path = text.Trim().Trim('"');
        return path.StartsWith('~') ? Home + path[1..] : Path.GetFullPath(path.Length == 0 ? Home : path);
    }

    /// <summary>Các ổ ghi được của máy tính (macOS và Linux: ổ hệ thống trỏ vào thư mục người dùng).</summary>
    public static async Task<IReadOnlyList<FilePlace>> DrivesAsync() =>
        (await DriveChoice.ListAsync()).Select(drive => new FilePlace(drive.Letter, drive.Detail, drive.Root, null)).ToList();
}
