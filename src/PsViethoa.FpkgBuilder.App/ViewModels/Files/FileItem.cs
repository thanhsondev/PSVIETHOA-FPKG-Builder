using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;
using RemoteEntry = PsViethoa.FpkgBuilder.Core.Ps5.ConsoleEntry;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Files;

/// <summary>Một hàng trong trang Tệp, trên PS5 hoặc trên máy tính.</summary>
public sealed partial class FileItem : ObservableObject
{
    private static readonly Dictionary<string, (string Type, string Icon)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pkg"] = ("PKG", "IconPackage"), [".fpkg"] = ("PKG", "IconPackage"), [".exfat"] = ("exFAT", "IconDisk"), [".ffpkg"] = ("FFPKG", "IconDisk"), [".ffpfsc"] = ("FFPFSC", "IconDisk"), [".ffpfs"] = ("FFPFS", "IconDisk"),
        [".elf"] = ("ELF", "IconBolt"), [".self"] = ("SELF", "IconBolt"), [".bin"] = ("BIN", "IconFile"), [".prx"] = ("PRX", "IconFile"), [".sprx"] = ("SPRX", "IconFile"),
        [".zip"] = ("ZIP", "IconZip"), [".rar"] = ("RAR", "IconZip"), [".7z"] = ("7Z", "IconZip"),
        [".png"] = ("PNG", "IconImage"), [".jpg"] = ("JPG", "IconImage"), [".jpeg"] = ("JPG", "IconImage"), [".bmp"] = ("BMP", "IconImage"), [".webp"] = ("WEBP", "IconImage"),
        [".txt"] = ("TXT", "IconFile"), [".log"] = ("LOG", "IconFile"), [".json"] = ("JSON", "IconFile"), [".xml"] = ("XML", "IconFile"), [".ini"] = ("INI", "IconFile"), [".cfg"] = ("CFG", "IconFile"), [".conf"] = ("CONF", "IconFile"),
        [".js"] = ("JS", "IconFile"), [".lua"] = ("LUA", "IconFile"), [".md"] = ("MD", "IconFile"), [".csv"] = ("CSV", "IconFile"), [".sh"] = ("SH", "IconFile"), [".html"] = ("HTML", "IconFile"), [".shn"] = ("SHN", "IconFile"),
        [".mp4"] = ("MP4", "IconFile"), [".sfo"] = ("SFO", "IconFile"), [".dat"] = ("DAT", "IconFile"),
    };

    private static readonly HashSet<string> TextTypes = ["TXT", "LOG", "JSON", "XML", "INI", "CFG", "CONF", "JS", "LUA", "MD", "CSV", "SH", "HTML", "SHN"];

    public FileItem(RemoteEntry entry, bool isHit = false)
    {
        Remote = entry;
        Name = entry.Name;
        Path = entry.Path;
        IsFolder = entry.IsFolder;
        IsLink = entry.Kind == EntryKind.Link;
        Size = entry.Size;
        Modified = entry.ModifiedUtc?.ToLocalTime();
        Location = isHit ? FilePaths.Parent(entry.Path) : string.Empty;
    }

    public FileItem(FileSystemInfo info)
    {
        Name = info.Name;
        Path = info.FullName;
        IsFolder = info is DirectoryInfo;
        IsLink = info.LinkTarget != null;
        Size = info is FileInfo file ? file.Length : 0;
        Modified = info.LastWriteTime;
        Location = string.Empty;
    }

    /// <summary>Hàng của một mục đang được chép tới: hiện ngay, cùng vạch tiến độ, tới khi thư mục được đọc lại.</summary>
    public FileItem(string name, string path, bool isFolder, long size)
    {
        Name = name;
        Path = path;
        IsFolder = isFolder;
        Size = size;
        Modified = DateTime.Now;
        Location = string.Empty;
        IsIncoming = true;
    }

    public bool IsIncoming { get; }

    public bool IsSettled => !IsIncoming;

    [ObservableProperty] private double _incomingPercent;

    /// <summary>Mục trên PS5; null khi là tệp của máy tính.</summary>
    public RemoteEntry? Remote { get; }

    public string Name { get; }

    public string Path { get; }

    public bool IsFolder { get; }

    /// <summary>Ổ cắm thêm mà mục này nằm trên đó, hoặc chính là chỗ gắn nó. Null khi ở bộ nhớ trong và trên máy tính.</summary>
    public ConsoleVolume? Drive { get; init; }

    /// <summary>Thư mục trên ổ USB cắm ngoài: màu cam, để lúc nào cũng biết mình đang ở ổ nào.</summary>
    public bool IsUsbFolder => IsFolder && Drive?.Kind == VolumeKind.Usb;

    public bool IsPlainFolder => IsFolder && !IsUsbFolder;

    private bool IsPort => IsFolder && Remote != null && FilePaths.IsPort(Path);

    /// <summary>"USB, 576 GB trống" ở một cổng có ổ, "chưa cắm ổ" ở cổng trống; trống với mọi thư mục khác.</summary>
    public string DriveNote => !IsPort ? string.Empty : Drive is { } drive ? Words.Join(VolumeRow.NameOf(drive), Loc.F("Files.Free", Formatters.Size(drive.Free))) : Loc.T("Files.NoDrive");

    public bool HasDriveNote => IsPort;

    public double Fade => IsPort && Drive == null ? 0.45 : 1;

    public bool IsLink { get; }

    public long Size { get; }

    public DateTime? Modified { get; }

    /// <summary>Thư mục chứa, chỉ có ở kết quả tìm.</summary>
    public string Location { get; }

    public bool HasLocation => Location.Length > 0;

    private (string Type, string Icon) Kind => IsFolder ? (string.Empty, "IconFolder") : Known.TryGetValue(System.IO.Path.GetExtension(Name), out var known) ? known : (System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 and <= 5 } other ? other : string.Empty, "IconFile");

    public string TypeText => IsLink ? Loc.T("Files.Link") : Kind.Type;

    public Geometry? Icon => Application.Current?.TryGetResource(Kind.Icon, null, out var value) == true ? value as Geometry : null;

    /// <summary>Cột phải của hàng: dung lượng, hoặc "Thư mục".</summary>
    public string SizeOrKind => IsFolder ? Measured is { } bytes ? Formatters.Size(bytes) : Loc.T("Files.Folder") : Formatters.Size(Size);

    /// <summary>Dung lượng thư mục, có sau khi đo.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeOrKind))]
    private long? _measured;

    public long SortSize => Measured ?? Size;

    public bool IsHidden => Name.StartsWith('.');

    /// <summary>"hôm nay", "hôm qua", "28/12", hoặc "12/2024" khi đã qua năm.</summary>
    public string ShortDate => Modified is not { } date ? string.Empty
        : date.Date == DateTime.Today ? Loc.T("Files.Today")
        : date.Date == DateTime.Today.AddDays(-1) ? Loc.T("Files.Yesterday")
        : Words.ShortDate(date);

    public string DateText => Modified is { } date ? Words.When(date) : string.Empty;

    public bool IsPackage => Kind.Type == "PKG";

    public bool IsArchive => !IsFolder && Core.Ps5.ArchiveInspector.IsArchivePath(Name);

    /// <summary>Ảnh .exfat: helper tự gắn được để đưa ra màn hình chính.</summary>
    public bool IsGameImage => Name.EndsWith(".exfat", StringComparison.OrdinalIgnoreCase);

    public bool IsPayload => Kind.Type is "ELF" or "SELF" || (Kind.Type == "BIN" && Size < 32 * 1024 * 1024);

    public bool IsImage => Kind.Icon == "IconImage";

    public bool IsText => TextTypes.Contains(Kind.Type);

    public bool CanPreview => IsImage || IsText;

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(SizeOrKind));
        OnPropertyChanged(nameof(DateText));
        OnPropertyChanged(nameof(ShortDate));
        OnPropertyChanged(nameof(DriveNote));
    }
}

/// <summary>Đường dẫn kiểu Unix của PS5, dùng được trên mọi hệ điều hành.</summary>
public static class FilePaths
{
    public static string Parent(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    public static string Combine(string folder, string name) => folder.TrimEnd('/') + "/" + name;

    /// <summary>/mnt/usb0 … /mnt/usb7, /mnt/ext0, /mnt/ext1: chỗ PS5 gắn ổ cắm thêm, có sẵn cả khi chưa cắm gì.</summary>
    public static bool IsPort(string path) => path.Length == 9 && (path.StartsWith("/mnt/usb", StringComparison.Ordinal) || path.StartsWith("/mnt/ext", StringComparison.Ordinal)) && char.IsAsciiDigit(path[8]);

    /// <summary>Ổ cắm thêm chứa một đường dẫn; bộ nhớ trong thì null.</summary>
    public static ConsoleVolume? DriveOf(string path, IReadOnlyList<ConsoleVolume> volumes) =>
        volumes.FirstOrDefault(volume => volume.Kind != VolumeKind.Internal && (path + "/").StartsWith(volume.Path.TrimEnd('/') + "/", StringComparison.Ordinal));

    /// <summary>Chữ người dùng gõ thành đường dẫn chuẩn: thêm / ở đầu, bỏ // và / ở cuối.</summary>
    public static string Normalize(string text)
    {
        var parts = text.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts);
    }
}

/// <summary>Một đoạn bấm được của thanh đường dẫn.</summary>
public sealed record PathPart(string Name, string Path, bool IsLast)
{
    /// <summary>Đoạn đầu không có dấu gạch chéo đứng trước.</summary>
    public bool IsFirst { get; init; }
}

/// <summary>Một nơi trong menu Nơi: ổ, thư mục ghim, thư mục gần đây.</summary>
public sealed record FilePlace(string Name, string Detail, string Path, double? UsedPercent)
{
    /// <summary>Một ổ của PS5. Ổ trong được gắn ở /user nhưng chỗ người dùng để tệp là /data, cùng một ổ.</summary>
    public static FilePlace Of(ConsoleVolume volume) => new(VolumeRow.NameOf(volume), Loc.F("Files.Free", Formatters.Size(volume.Free)), volume.Kind == VolumeKind.Internal ? "/data" : volume.Path, volume.Total > 0 ? volume.Used * 100.0 / volume.Total : 0);

    public bool IsUsb => Path.StartsWith("/mnt/usb", StringComparison.Ordinal);
}

/// <summary>Một ổ trên hàng ổ của trang Tệp; ổ chứa thư mục đang mở thì tô màu.</summary>
public sealed record DriveChip(FilePlace Place, bool IsCurrent);
