using PsViethoa.FpkgBuilder.Core.ExFat;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Nhìn vào một game chưa đóng gói mà không cần biết nó là thư mục hay ảnh đĩa (.exfat, .ffpfsc, .ffpkg). Đường dẫn tính từ gốc game và dùng "/". Chỉ đọc.
/// </summary>
internal abstract class GameTree : IDisposable
{
    /// <summary>Tên các thư mục ngay dưới gốc game.</summary>
    public abstract IReadOnlyList<string> Folders { get; }

    /// <summary>Thư mục này có ít nhất một tệp, không kể tệp rác của hệ điều hành.</summary>
    public abstract bool HasFiles(string folder);

    public abstract long SizeOf(string folder, CancellationToken cancellationToken);

    /// <summary>Null khi không có tệp đó hoặc nó lớn hơn <paramref name="maxBytes"/>.</summary>
    public abstract byte[]? Read(string file, long maxBytes);

    public virtual void Dispose()
    {
    }

    /// <summary>Null khi đường dẫn không phải thư mục hay ảnh của một game, hoặc ảnh không đọc được.</summary>
    public static GameTree? Open(string? path)
    {
        try
        {
            switch (SourceLocator.Detect(path))
            {
                case SourceKind.Folder:
                    return new OnDisk(SourceLocator.Resolve(path!).Path);
                case SourceKind.ExFatImage:
                    var source = SourceLocator.Resolve(path!);
                    var exFat = ExFatImage.Open(source.Path);
                    return Guard(exFat, () => new InImage<ExFatEntry>(exFat, SourceLocator.ResolveAppRoot(exFat, source), exFat.Find, exFat.Enumerate, entry => exFat.Walk(entry), entry => (entry.IsDirectory, entry.Name, entry.Length), exFat.ReadAllBytes));
                case SourceKind.UfsImage:
                    var disk = SourceLocator.Resolve(path!);
                    var ufs = UfsImage.Open(disk.Path);
                    return Guard(ufs, () => new InImage<UfsEntry>(ufs, SourceLocator.ResolveAppRoot(ufs, disk), ufs.Find, ufs.Enumerate, entry => ufs.Walk(entry), entry => (entry.IsDirectory, entry.Name, entry.Length), ufs.ReadAllBytes));
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Một thư mục có sẵn trên đĩa, kể cả thư mục update chỉ có vài tệp.</summary>
    public static GameTree OfFolder(string folder) => new OnDisk(folder);

    private static GameTree Guard(IDisposable image, Func<GameTree> make)
    {
        try
        {
            return make();
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private sealed class OnDisk(string root) : GameTree
    {
        public override IReadOnlyList<string> Folders
        {
            get
            {
                try
                {
                    return new DirectoryInfo(root).EnumerateDirectories().Select(folder => folder.Name).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return [];
                }
            }
        }

        public override bool HasFiles(string folder)
        {
            try
            {
                return Directory.Exists(Full(folder)) && Directory.EnumerateFiles(Full(folder), "*", SearchOption.AllDirectories).Any(file => !JunkFileFinder.IsJunkFileName(Path.GetFileName(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }

        public override long SizeOf(string folder, CancellationToken cancellationToken) => FolderScanner.ScanFolder(Full(folder), cancellationToken).TotalBytes;

        public override byte[]? Read(string file, long maxBytes)
        {
            var info = new FileInfo(Full(file));
            return info.Exists && info.Length <= maxBytes ? File.ReadAllBytes(info.FullName) : null;
        }

        private string Full(string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private sealed class InImage<TEntry>(IDisposable image, TEntry root, Func<string, TEntry?, TEntry?> find, Func<TEntry, IEnumerable<TEntry>> list, Func<TEntry, IEnumerable<TEntry>> walk, Func<TEntry, (bool IsDirectory, string Name, long Length)> look, Func<TEntry, long, byte[]> read) : GameTree
        where TEntry : class
    {
        public override IReadOnlyList<string> Folders => list(root).Select(look).Where(entry => entry.IsDirectory).Select(entry => entry.Name).ToList();

        public override bool HasFiles(string folder) => Files(folder).Any();

        public override long SizeOf(string folder, CancellationToken cancellationToken)
        {
            long total = 0;
            foreach (var file in Files(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                total += file.Length;
            }

            return total;
        }

        public override byte[]? Read(string file, long maxBytes) => find(file, root) is { } entry && look(entry) is { IsDirectory: false } info && info.Length <= maxBytes ? read(entry, maxBytes) : null;

        public override void Dispose() => image.Dispose();

        private IEnumerable<(bool IsDirectory, string Name, long Length)> Files(string folder) =>
            find(folder, root) is { } entry && look(entry).IsDirectory ? walk(entry).Select(look).Where(item => !item.IsDirectory && !JunkFileFinder.IsJunkFileName(item.Name)) : [];
    }
}
