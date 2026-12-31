using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

public enum InstallState
{
    /// <summary>Đang đọc tệp hoặc liên kết để biết nó là gì.</summary>
    Reading,

    /// <summary>Không đọc được: hàng ở lại cùng lý do và nút thử lại.</summary>
    Unreadable,

    /// <summary>Tệp nén có mật khẩu: hàng hiện ô nhập, chưa chạy được.</summary>
    Locked,
    Waiting,
    Installing,
    Done,
    Failed,

    /// <summary>Game gốc trong danh sách bị lỗi nên update / DLC của nó chờ lại.</summary>
    Held,
    Stopped,
}

/// <summary>Thứ được thả vào trang là gì.</summary>
public enum DropKind
{
    Package,
    Link,

    /// <summary>Gói đang nằm sẵn trên PS5 hoặc ổ cắm vào nó.</summary>
    ConsolePackage,
    GameFolder,
    DiskImage,
    Archive,
    Other,
}

/// <summary>Sẽ làm gì với một mục.</summary>
public enum DropAction
{
    Install,

    /// <summary>Tạo PKG từ thư mục game / ảnh đĩa bằng thiết lập của trang Tạo PKG rồi cài.</summary>
    BuildAndInstall,

    /// <summary>Cài gói đang nằm trên PS5 rồi xoá tệp .pkg đó khi máy xác nhận đã cài.</summary>
    InstallAndDelete,

    /// <summary>Chép thư mục game / ảnh .exfat vào PS5 rồi đưa ra màn hình chính, không cần PKG.</summary>
    CopyAndAdd,

    /// <summary>Cài các gói nằm trong tệp nén, không cần giải nén trước.</summary>
    InstallInside,

    /// <summary>Giải nén bản game thẳng lên PS5 rồi đưa ra màn hình chính.</summary>
    UnpackAndAdd,

    /// <summary>Giải nén thẳng lên PS5, không để bản giải nén trên máy tính.</summary>
    Unpack,

    /// <summary>Chép nguyên như vậy vào một thư mục của PS5.</summary>
    CopyToConsole,
}

/// <summary>Một mục trong danh sách của trang Cài PKG: gói, liên kết, thư mục game, ảnh đĩa, tệp nén hay tệp bất kỳ; sẽ làm gì với nó và đã tới đâu.</summary>
public sealed partial class InstallItem : ObservableObject
{
    public InstallItem(string source, DropKind kind)
    {
        Source = source;
        Kind = kind;
        _actions = kind switch
        {
            DropKind.Package or DropKind.Link => [DropAction.Install],
            DropKind.ConsolePackage => [DropAction.Install, DropAction.InstallAndDelete],
            DropKind.GameFolder => [DropAction.BuildAndInstall, DropAction.CopyAndAdd, DropAction.CopyToConsole],
            DropKind.DiskImage when source.EndsWith(".exfat", StringComparison.OrdinalIgnoreCase) => [DropAction.BuildAndInstall, DropAction.CopyAndAdd, DropAction.CopyToConsole],
            DropKind.DiskImage => [DropAction.BuildAndInstall, DropAction.CopyToConsole],
            _ => [DropAction.CopyToConsole],
        };
        _targetFolder = kind is DropKind.GameFolder or DropKind.DiskImage ? IntakeDestinations.DefaultHomebrewRoot : "/data";
        _state = InstallState.Reading;
    }

    public static bool IsPackage(string path) => path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".fpkg", StringComparison.OrdinalIgnoreCase);

    public static DropKind KindOf(string path) =>
        IsPackage(path) ? DropKind.Package
        : Directory.Exists(path) ? Directory.Exists(Path.Combine(path, "sce_sys")) ? DropKind.GameFolder : DropKind.Other
        : SourceLocator.HasImageExtension(path) || path.EndsWith(".ffpkg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ffpfs", StringComparison.OrdinalIgnoreCase) ? DropKind.DiskImage
        : ArchiveInspector.IsArchivePath(path) ? DropKind.Archive
        : DropKind.Other;

    /// <summary>Đường dẫn trên máy tính hoặc liên kết. Liên kết có thể mang khoá riêng nên không bao giờ ghi vào nhật ký hay cài đặt.</summary>
    public string Source { get; }

    public DropKind Kind { get; }

    // ───────── Là gì ─────────

    /// <summary>Gói đã đọc xong; null với mục khác hoặc khi chưa đọc được.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Meta), nameof(IsPs4), nameof(ContentId))]
    private InstallPackage? _package;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private Bitmap? _icon;

    /// <summary>Tên và dung lượng của mục không phải gói (thư mục game: đọc từ param.json).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Meta))]
    private long _size;

    /// <summary>Liên kết do tiện ích trình duyệt gửi tới, kèm những gì cần để tải được nó.</summary>
    public Core.Browser.CaughtLink? Caught { get; init; }

    public bool HasIcon => Icon != null;

    /// <summary>Hàng tới từ một liên kết: mang nhãn "Link".</summary>
    public bool IsLink => Kind == DropKind.Link && State == InstallState.Waiting;

    private string FileName => Caught?.FileName is { Length: > 0 } caught ? caught : Kind == DropKind.Link
        ? Uri.TryCreate(Source, UriKind.Absolute, out var link) ? Uri.UnescapeDataString(link.Segments.LastOrDefault()?.Trim('/') ?? string.Empty) is { Length: > 0 } last ? last : link.Host : Source
        : Path.GetFileName(Source.TrimEnd('/', '\\'));

    private string Host => Caught?.PageHost is { Length: > 0 } page ? page : Uri.TryCreate(Source, UriKind.Absolute, out var link) ? link.Host : string.Empty;

    public string Title => Package?.DisplayName is { Length: > 0 } title ? title : Name.Length > 0 ? Name : FileName;

    private string KindText => Loc.T(Package?.Role switch
    {
        PackageRole.Patch => "InstallPage.Tag.Update",
        PackageRole.Addon => "InstallPage.Tag.Dlc",
        PackageRole.Base => "InstallPage.Tag.Base",
        _ => "InstallPage.Kind." + Kind,
    });

    /// <summary>"Tệp nén, 3 gói bên trong, 24 GB".</summary>
    private string? InsideText => Archive?.Archive switch
    {
        { Packages.Count: > 0 and var count } => Loc.Count("InstallPage.Inside.Packages", count),
        { LooksLikeGameDump: true } => Loc.T("InstallPage.Inside.Game"),
        _ => null,
    };

    /// <summary>"Update, 01.012.000, 1,4 GB"; liên kết thì nói từ trang nào trước.</summary>
    public string Meta => Words.Join(Kind == DropKind.Link && Host.Length > 0 ? Loc.F("InstallPage.From", Host) : null, Package == null && Kind == DropKind.Link ? null : KindText, InsideText, Package?.Version,
        (Package?.Size ?? Size) is > 0 and var bytes ? Formatters.Size(bytes) : null);

    public bool IsPs4 => (Package?.Platform ?? Archive?.Platform) == SavePlatform.Ps4;

    /// <summary>Content ID, rỗng khi chưa đọc xong gói.</summary>
    public string ContentId => Package?.ContentId ?? string.Empty;

    /// <summary>Là game (có hộp đĩa); mục khác hiện bằng biểu tượng tệp.</summary>
    public bool IsGame => Kind is not (DropKind.Archive or DropKind.Other) || Icon != null;

    // ───────── Sẽ làm gì ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionTexts), nameof(Action), nameof(IsCopy), nameof(HasChoice), nameof(ShowTarget))]
    private IReadOnlyList<DropAction> _actions;

    public IReadOnlyList<string> ActionTexts => Actions.Select(action => Loc.T("InstallPage.Action." + action)).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Action), nameof(IsCopy))]
    private int _actionIndex;

    public DropAction Action => Actions[Math.Clamp(ActionIndex, 0, Actions.Count - 1)];

    public bool IsCopy => Action is DropAction.CopyToConsole or DropAction.CopyAndAdd or DropAction.Unpack or DropAction.UnpackAndAdd;

    /// <summary>Có hơn một việc làm được thì mới cho chọn.</summary>
    public bool HasChoice => Actions.Count > 1 && CanEdit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetText))]
    private string _targetFolder;

    public string TargetText => Loc.F("InstallPage.To", TargetFolder);

    public bool ShowTarget => IsCopy && CanEdit && State != InstallState.Failed;

    partial void OnActionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowTarget));
        // Bản game vào thư mục homebrew, thứ khác vào /data; nơi người dùng tự chọn thì giữ.
        if (TargetFolder is IntakeDestinations.DefaultHomebrewRoot or "/data")
        {
            TargetFolder = Action is DropAction.CopyAndAdd or DropAction.UnpackAndAdd || Kind is DropKind.GameFolder or DropKind.DiskImage ? IntakeDestinations.DefaultHomebrewRoot : "/data";
        }
    }

    // ───────── Tệp nén ─────────

    /// <summary>Kết quả đọc tệp nén: bên trong có gói, bản game hay chỉ tệp thường.</summary>
    public IntakeItem? Archive { get; private set; }

    /// <summary>Mật khẩu chỉ giữ trong bộ nhớ, không vào nhật ký hay cài đặt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWrongPassword))]
    private string _password = string.Empty;

    private bool _wrongPassword;

    public bool IsLocked => State == InstallState.Locked;

    public bool IsWrongPassword => IsLocked && _wrongPassword;

    partial void OnPasswordChanged(string value) => _wrongPassword = false;

    public void SetWrongPassword()
    {
        _wrongPassword = true;
        State = InstallState.Locked;
        OnPropertyChanged(nameof(IsWrongPassword));
    }

    /// <summary>Đã đọc xong tệp nén: việc nên làm nhất đứng đầu.</summary>
    public void SetArchive(IntakeItem archive)
    {
        Archive = archive;
        Size = archive.Size ?? 0;
        if (archive.Icon is { } icon)
        {
            Name = archive.Title;
            Icon = Decode(icon);
        }

        if (archive.Error is { Length: > 0 } error)
        {
            SetUnreadable(error);
            return;
        }

        var inside = archive.Archive;
        Actions = inside switch
        {
            { HasPackages: true } => [DropAction.InstallInside, DropAction.Unpack, DropAction.CopyToConsole],
            { LooksLikeGameDump: true } => [DropAction.UnpackAndAdd, DropAction.Unpack, DropAction.CopyToConsole],
            _ => [DropAction.Unpack, DropAction.CopyToConsole],
        };
        ActionIndex = 0;
        OnActionIndexChanged(0);
        State = archive.NeedsPassword ? InstallState.Locked : InstallState.Waiting;
        OnPropertyChanged(nameof(IsGame));
        OnPropertyChanged(nameof(IsPs4));
        OnPropertyChanged(nameof(Meta));
    }

    /// <summary>Các gói cần hỏi máy trước khi cài: chính mục này, hoặc những gói đọc được trong tệp nén.</summary>
    public IReadOnlyList<InstallPackage> Packages => Package is { } package ? [package]
        : Action == DropAction.InstallInside && Archive?.Archive is { } inside ? inside.Packages.Select(entry => entry.ProbedPackage).OfType<InstallPackage>().ToList()
        : [];

    /// <summary>Chưa chạy: còn đổi được việc và nơi đến.</summary>
    public bool CanEdit => State is InstallState.Waiting or InstallState.Stopped or InstallState.Failed or InstallState.Held;

    // ───────── Tới đâu ─────────

    /// <summary>Đã hỏi máy và người dùng về gói này rồi thì không hỏi lại ở lượt sau.</summary>
    public bool IsChecked { get; set; }

    [ObservableProperty] private InstallState _state;

    partial void OnStateChanged(InstallState value) => RaiseState();

    [ObservableProperty] private InstallProgress? _progress;

    partial void OnProgressChanged(InstallProgress? value)
    {
        Bytes = value?.Bytes ?? 0;
        Total = value?.Total ?? 0;
        RaiseProgress();
    }

    /// <summary>Tiến độ của việc đang chạy, bất kể là cài, tạo gói hay chép.</summary>
    public long Bytes { get; private set; }

    public long Total { get; private set; }

    /// <summary>Phần trăm cho bước không tính bằng byte của gói (tạo PKG).</summary>
    private double? _stepPercent;

    /// <summary>Đang tạo PKG hay đang chép: câu ngắn và phần trăm.</summary>
    public void ReportStep(string text, double? percent, long bytes = 0, long total = 0)
    {
        Preparing = text;
        _stepPercent = percent;
        Bytes = bytes;
        Total = total;
        RaiseProgress();
    }

    /// <summary>Đang kết nối, kiểm tra, tạo gói… trước khi có tiến độ gửi gói.</summary>
    [ObservableProperty] private string _preparing = string.Empty;

    [ObservableProperty] private string _error = string.Empty;

    /// <summary>Game đã chép xong tới đây nhưng chưa đưa được ra màn hình chính: thử lại thì chỉ làm nốt bước đó, không chép lần nữa sang một thư mục "(2)".</summary>
    public string CopiedTo { get; set; } = string.Empty;

    /// <summary>Công cụ gắn khác trên PS5 (ShadowMount+…) sẽ đưa game đã chép lên màn hình chính; rỗng khi app tự làm.</summary>
    public string HandledBy { get; set; } = string.Empty;

    /// <summary>Link bắt được mà người dùng chọn "Để vào danh sách": không được cài cho tới khi họ bấm Cài, kể cả khi một lượt cài đang chạy.</summary>
    public bool IsParked { get; set; }

    /// <summary>Người dùng vừa bấm cài riêng mục này trong lúc một lượt khác đang chạy: lượt đó làm nó luôn.</summary>
    public bool IsWanted { get; set; }

    /// <summary>Link này không dẫn tới gói PS4 / PS5 nào.</summary>
    public bool IsNotPackage { get; set; }

    /// <summary>Đang cài thì PS5 ngừng trả lời.</summary>
    public bool IsUnreachable { get; set; }

    /// <summary>PS5 đã nhận đủ nhưng chưa thấy gói trên máy.</summary>
    public bool Unverified { get; set; }

    public bool IsReading => State == InstallState.Reading;

    public bool IsInstalling => State == InstallState.Installing;

    public bool IsDone => State == InstallState.Done;

    public bool IsFailed => State is InstallState.Failed or InstallState.Unreadable;

    public bool CanRetry => State is InstallState.Failed or InstallState.Stopped or InstallState.Unreadable;

    public bool CanRemove => State != InstallState.Installing;

    public bool CanLaunch => State == InstallState.Done && Package is { Role: not PackageRole.Addon };

    public DotKind Dot => State switch
    {
        InstallState.Done => Unverified ? DotKind.Warn : DotKind.Ok,
        InstallState.Failed or InstallState.Unreadable => DotKind.Bad,
        InstallState.Held => DotKind.Warn,
        _ => DotKind.None,
    };

    public double Percent => _stepPercent ?? (Total > 0 ? Math.Clamp(Bytes * 100.0 / Total, 0, 100) : 0);

    /// <summary>"42%" chữ lớn dưới hộp đang cài.</summary>
    public string PercentText => Formatters.Percent(Percent);

    /// <summary>"3,6 / 8,5 GB", hoặc bước đang làm khi chưa có số.</summary>
    public string AmountText => Total > 0 && Progress is null or { Stage: InstallStage.Streaming } ? Formatters.Size(Bytes) + " / " + Formatters.Size(Total) : StepText;

    private string StepText => Progress is { } p
        ? p.Stage switch
        {
            InstallStage.Connecting => Loc.T("Console.Stage.Checking"),
            InstallStage.CheckingRoute => Loc.T("InstallPage.Stage.Route"),
            InstallStage.HandingOver => Loc.T("InstallPage.Stage.HandingOver"),
            // Máy không trả lời nữa chứ không phải nó tự tạm dừng: nói đúng như vậy.
            InstallStage.Paused => Loc.T(IsUnreachable ? "Connect.Offline.Title" : "InstallPage.Stage.Paused"),
            InstallStage.Waiting => p.HeldFor > TimeSpan.Zero ? Loc.F("InstallPage.Stage.Held", Formatters.Clock(p.HeldFor)) : Loc.T("InstallPage.Stage.Waiting"),
            InstallStage.Finishing => Loc.T("InstallPage.Stage.Finishing"),
            _ => string.Empty,
        }
        : Preparing;

    /// <summary>Hàng chỉ nói đang ở bước nào; con số nằm ở hộp lớn và ở đường truyền.</summary>
    public string StatusText => State switch
    {
        InstallState.Reading => Loc.T(Kind == DropKind.Link ? "InstallPage.State.ReadingLink" : "InstallPage.State.Reading"),
        InstallState.Done when HandledBy.Length > 0 => Loc.F("InstallPage.State.Handed", HandledBy),
        InstallState.Done => Loc.T(Unverified ? "InstallPage.State.Unverified" : Action is DropAction.CopyAndAdd or DropAction.UnpackAndAdd ? "InstallPage.State.Added" : Action == DropAction.Unpack ? "InstallPage.State.Unpacked" : IsCopy ? "InstallPage.State.Copied" : "InstallPage.State.Done"),
        InstallState.Failed => Loc.T(IsCopy ? "InstallPage.State.CopyFailed" : "InstallPage.State.Failed"),
        InstallState.Unreadable => Loc.T("InstallPage.State.Unreadable"),
        InstallState.Held => Loc.T("InstallPage.State.Held"),
        InstallState.Stopped => Loc.T("InstallPage.State.Stopped"),
        InstallState.Installing => Progress is { Stage: InstallStage.Streaming } ? Loc.T("InstallPage.State.Installing") : StepText,
        _ => string.Empty,
    };

    public bool ShowStatus => StatusText.Length > 0;

    /// <summary>Đang nằm trong lượt cài đang chạy: hộp trống cho tới khi tới lượt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaseFill))]
    private bool _isQueued;

    /// <summary>Mức đầy của hộp theo tiến độ thật; NaN = hộp nguyên vẹn (chưa bắt đầu, hoặc đã cài xong).</summary>
    public double CaseFill => State switch
    {
        InstallState.Reading => 0,
        InstallState.Installing => Percent,
        InstallState.Waiting or InstallState.Held => IsQueued ? 0 : double.NaN,
        InstallState.Failed or InstallState.Stopped when Percent > 0 => Percent,
        _ => double.NaN,
    };

    private void RaiseState()
    {
        foreach (var name in new[]
                 {
                     nameof(IsReading), nameof(IsInstalling), nameof(IsDone), nameof(IsFailed), nameof(CanRetry), nameof(CanRemove), nameof(CanLaunch), nameof(IsLink), nameof(CanEdit), nameof(HasChoice), nameof(ShowTarget), nameof(Dot), nameof(IsLocked), nameof(IsWrongPassword),
                 })
        {
            OnPropertyChanged(name);
        }

        RaiseProgress();
    }

    private void RaiseProgress()
    {
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(AmountText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ShowStatus));
        OnPropertyChanged(nameof(CaseFill));
    }

    public void Reset()
    {
        _stepPercent = null;
        Progress = null;
        Preparing = string.Empty;
        Error = string.Empty;
        Unverified = false;
        State = InstallState.Waiting;
        RaiseProgress();
    }

    /// <summary>Đã đọc được gói.</summary>
    public void SetPackage(InstallPackage package)
    {
        Package = package;
        Icon = Decode(package.Icon);
        State = InstallState.Waiting;
    }

    public void SetUnreadable(string reason)
    {
        Error = reason;
        State = InstallState.Unreadable;
    }

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(Meta));
        OnPropertyChanged(nameof(ActionTexts));
        OnPropertyChanged(nameof(TargetText));
        RaiseProgress();
    }

    private static Bitmap? Decode(byte[]? png)
    {
        if (png is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(png);
            return Bitmap.DecodeToWidth(stream, 480);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
