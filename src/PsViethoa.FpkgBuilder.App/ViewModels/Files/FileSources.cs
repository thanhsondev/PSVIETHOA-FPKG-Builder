using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Files;

/// <summary>Chỗ một khung lấy danh sách: PS5 (qua ConsoleFiles) hoặc máy tính này.</summary>
public interface IFileSource
{
    bool IsConsole { get; }

    string Home { get; }

    Task<IReadOnlyList<FileItem>> ListAsync(string folder, CancellationToken ct);

    Task CreateFolderAsync(string folder, string name);

    Task RenameAsync(FileItem item, string name);

    string? ParentOf(string folder);

    IReadOnlyList<PathPart> PartsOf(string folder);

    string Normalize(string text);
}

public sealed class ConsoleSource(Func<Task<ConsoleFiles>> connect) : IFileSource
{
    public bool IsConsole => true;

    public string Home => "/data";

    public async Task<IReadOnlyList<FileItem>> ListAsync(string folder, CancellationToken ct)
    {
        var files = await connect();
        return (await Task.Run(() => files.ListAsync(folder, ct), ct)).Select(entry => new FileItem(entry)).ToList();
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
