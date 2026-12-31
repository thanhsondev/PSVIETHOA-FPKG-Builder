using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Nơi lấy dữ liệu riêng của các DLC trong một game: chính thư mục game, hoặc ảnh của nó (.exfat, .ffpfsc, .ffpkg). Ảnh được gắn chỉ đọc khi máy làm được, không thì chỉ giải nén
/// đúng những thư mục DLC, ảnh bìa và param.json ra thư mục tạm. Nguồn không bao giờ bị ghi.
/// </summary>
internal sealed class DlcSource : IDisposable
{
    private readonly ImageMount? _mount;
    private readonly string? _extracted;

    private DlcSource(string? gameFolder, ImageMount? mount = null, string? extracted = null) => (GameFolder, _mount, _extracted) = (gameFolder, mount, extracted);

    /// <summary>Thư mục game nhìn thấy được trên đĩa; null khi chỉ có danh sách DLC.</summary>
    public string? GameFolder { get; }

    /// <summary>Thư mục dữ liệu của từng DLC trên đĩa; null = DLC chỉ là quyền.</summary>
    public IReadOnlyList<string?> DataFolders(IReadOnlyList<DlcEmuEntry> entries) => DlcEmuInspector.MatchData(entries, GameFolder);

    public static DlcSource Open(string? path, string temporaryFolder, IReadOnlyList<DlcEmuEntry> entries, Action<LogEntry>? log, CancellationToken cancellationToken)
    {
        switch (SourceLocator.Detect(path))
        {
            case SourceKind.Folder:
                return new DlcSource(Path.GetFullPath(path!));
            case SourceKind.ExFatImage or SourceKind.UfsImage:
                break;
            default:
                return new DlcSource(null);
        }

        var source = SourceLocator.Resolve(path!);
        if (ImageMounter.CanMount(source))
        {
            try
            {
                var mount = ImageMounter.Mount(source, new ImageMountRequest(), cancellationToken);
                log?.Invoke(new LogEntry(LogLevel.Info, Loc.F("Plan.MountedVia", mount.MountPoint, ImageMounter.BackendLabel)));
                return new DlcSource(mount.SourceFolder, mount);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke(new LogEntry(LogLevel.Warning, Loc.F("Plan.MountFailed", ex.Message)));
            }
        }

        var target = Path.Combine(temporaryFolder, "dlc-source-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (source.IsUfs)
            {
                using var image = UfsImage.Open(source.Path);
                var root = SourceLocator.ResolveAppRoot(image, source);
                foreach (var folder in Wanted())
                {
                    if (image.Find(folder, root) is { IsDirectory: true } entry)
                    {
                        var plan = UfsExtractor.CreatePlan(image, entry, true, cancellationToken);
                        Announce(plan.Files.Count, plan.TotalBytes);
                        UfsExtractor.Extract(image, plan, Target(folder), null, cancellationToken);
                    }
                }

                foreach (var name in Metadata)
                {
                    if (image.Find(name, root) is { IsDirectory: false } entry)
                    {
                        using var stream = image.OpenRead(entry);
                        Save(name, stream);
                    }
                }
            }
            else
            {
                using var image = ExFatImage.Open(source.Path);
                var root = SourceLocator.ResolveAppRoot(image, source);
                foreach (var folder in Wanted())
                {
                    if (image.Find(folder, root) is { IsDirectory: true } entry)
                    {
                        var plan = ExFatExtractor.CreatePlan(image, entry, true, cancellationToken);
                        Announce(plan.Files.Count, plan.TotalBytes);
                        ExFatExtractor.Extract(image, plan, Target(folder), null, cancellationToken);
                    }
                }

                foreach (var name in Metadata)
                {
                    if (image.Find(name, root) is { IsDirectory: false } entry)
                    {
                        using var stream = image.OpenRead(entry);
                        Save(name, stream);
                    }
                }
            }

            return new DlcSource(target, null, target);
        }
        catch
        {
            BuildEngine.TryDeleteDirectory(target);
            throw;
        }

        List<string> Wanted()
        {
            using var tree = GameTree.Open(path);
            return tree == null ? [] : DlcEmuInspector.MatchData(entries, tree).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        string Target(string relative) => Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));

        void Announce(int files, long bytes) => log?.Invoke(new LogEntry(LogLevel.Info, Loc.F("Plan.Extracting", files, Formatters.Size(bytes), target)));

        void Save(string name, Stream content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Target(name))!);
            using var file = File.Create(Target(name));
            content.CopyTo(file);
        }
    }

    /// <summary>Những gì gói DLC mượn của game: ảnh bìa và conceptId.</summary>
    private static readonly string[] Metadata = ["sce_sys/icon0.png", "sce_sys/icon0.dds", "sce_sys/param.json"];

    public void Dispose()
    {
        _mount?.Dispose();
        if (_extracted != null)
        {
            BuildEngine.TryDeleteDirectory(_extracted);
        }
    }
}
