using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Thẻ nguồn và thẻ base của các trang PS4: trang này cần thư mục nào, thứ đang chọn là gì (param.sfo nói, không phải tên thư mục), và khi lệch một bậc thì tự tìm ra thư mục đúng.
/// </summary>
public sealed partial class Ps4ViewModel
{
    /// <summary>Kết quả nhìn qua thứ vừa chọn, trước khi đọc kỹ.</summary>
    /// <param name="Take">Lấy thứ này thay cho thứ đã chọn: đúng một cái hợp nằm ngay trên hoặc ngay dưới.</param>
    /// <param name="IsBlocked">Core chắc chắn từ chối: không cho bắt đầu.</param>
    /// <param name="Target">Trang làm được việc với thứ này.</param>
    private sealed record Look(Ps4GameFolder? Folder = null, string? Take = null, string? Title = null, string? Text = null, bool IsBlocked = false, IReadOnlyList<(string Text, string Path)>? Others = null, AppPage? Target = null, bool Swap = false);

    private const int MostChoices = 6;

    private Look? _sourceLook, _baseLook;
    private string? _sourceNote, _baseNote, _nextNote;
    private Ps4PackageInfo? _basePackage;
    private int _baseInspection;

    [ObservableProperty] private Bitmap? _baseIcon;
    [ObservableProperty] private bool _isInspectingBase;

    /// <summary>MainViewModel gắn vào: mở một trang khác với thứ đang chọn.</summary>
    public Action<AppPage, string>? OpenElsewhere { get; set; }

    // ───────── Lời nhắn của trang ─────────

    /// <summary>Lời nhắn không thuộc lượt chạy nào (không đọc được danh sách tệp, phiên bản không tăng được nữa): hiện ở đầu trang, trước đây ghi vào dòng trạng thái mà không ai thấy.</summary>
    [ObservableProperty] private string? _notice;

    [ObservableProperty] private bool _isReadingFiles;

    /// <summary>Đường dẫn orbis-pub-cmd.exe khác chỉ có nghĩa trên Windows; macOS và Linux luôn dùng engine của ứng dụng.</summary>
    public static bool ShowEngine => OperatingSystem.IsWindows();

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    /// <summary>Có gói đọc được thì mới chọn từng tệp được.</summary>
    public bool CanPickFiles => HasSourcePath && _sourceLook is not { IsBlocked: true };

    public string SelectionText => IsReadingFiles ? Loc.T("Ps4.Selection.Reading") : SelectionSummary;

    partial void OnIsReadingFilesChanged(bool value) => OnPropertyChanged(nameof(SelectionText));

    // ───────── Thẻ nguồn ─────────

    private static Ps4Content NeedOf(Ps4Mode mode, bool isBase) => isBase || mode == Ps4Mode.Base ? Ps4Content.Base : mode == Ps4Mode.Dlc ? Ps4Content.Dlc : Ps4Content.Update;

    private static string ContentName(Ps4Content content) => content == Ps4Content.Unknown ? string.Empty : Loc.T("Ps4.Content." + content);

    public string SourceTitle => !HasSourcePath ? Loc.T("Ps4.NoSource." + Mode) : _sourceLook?.Title ?? (InfoTitle.Length > 0 && SourceVersionKnown ? InfoTitle : NameOf(SourcePath));

    private bool SourceVersionKnown => InfoTitleId != "—";

    public string? SourceNeed => !HasSourcePath || _sourceLook is { IsBlocked: true } ? Loc.T("Ps4.Source." + Mode + ".Watermark") : null;

    public string? SourceKindText => !HasSourcePath || _sourceLook is { IsBlocked: true } ? null : Kinds(File.Exists(Clean(SourcePath)), GameFolders.ContentOf(_infoCategory));

    public string? SourceFile => HasSourcePath ? NameOf(SourcePath) : null;

    public string? SourceLine => !HasSourcePath || _sourceLook is { IsBlocked: true } ? null
        : _readError != null ? null
        : !SourceVersionKnown ? InfoSubtitle
        : Words.Join(Mode == Ps4Mode.Extract ? InfoBadge : null, Used(_sourceLook?.Folder));

    public IReadOnlyList<SourceFact>? SourceFacts => !HasSourcePath || _sourceLook is { IsBlocked: true } || _readError != null || !SourceVersionKnown ? null
        : SourceFact.List(("Fact.TitleId", InfoTitleId), ("Step2.VersionLabel", InfoVersion), ("Fact.Size", _infoSize));

    /// <summary>Đọc nguồn không được: tệp nào, vì sao, làm gì tiếp. Còn lỗi này thì Core cũng từ chối, nên nút bắt đầu chờ.</summary>
    private string? _readError;

    public string? SourceProblem => _sourceLook?.Text ?? _readError ?? (InfoWarn && HasSourcePath && Mode != Ps4Mode.Extract && !SourceVersionKnown ? InfoBadge : null);

    public string? SourceNote => HasSourcePath && _sourceLook is not { IsBlocked: true } ? _sourceNote : null;

    public bool IsSourceBad => _sourceLook is { IsBlocked: true } || (HasSourcePath && InfoWarn && !SourceVersionKnown);

    public SourceTone SourceTone => ToneOf(_sourceLook);

    public IReadOnlyList<SourceChoice>? SourceChoices => ChoicesOf(_sourceLook, toBase: false);

    public IReadOnlyList<GuideRow>? SourceGuide => Mode switch
    {
        Ps4Mode.Base => FolderGuide.Ps4("base"),
        Ps4Mode.Patch or Ps4Mode.Merge => FolderGuide.Ps4("update"),
        Ps4Mode.Dlc => FolderGuide.Dlc,
        _ => null,
    };

    /// <summary>Trang đóng gói có ô phiên bản sửa được, hàng chỉ đọc là của trang Giải nén.</summary>
    public bool ShowInfoVersion => HasIcon && !ShowVersion;

    private string _infoCategory = string.Empty, _infoSize = string.Empty;

    // ───────── Thẻ base ─────────

    public string BaseTitle => !HasBasePath ? Loc.T("Ps4.NoBase") : _baseLook?.Title ?? (_baseLook?.Folder?.Title ?? _basePackage?.Title) switch { { Length: > 0 } title => title, _ => NameOf(BasePath) };

    public string? BaseNeed => !HasBasePath || _baseLook is { IsBlocked: true } ? Loc.T("Ps4.Base.Watermark") : null;

    public string? BaseKindText => !HasBasePath || _baseLook is { IsBlocked: true } ? null : Kinds(File.Exists(Clean(BasePath)), GameFolders.ContentOf(_baseLook?.Folder?.Category ?? _basePackage?.Category ?? string.Empty));

    public string? BaseFile => HasBasePath ? NameOf(BasePath) : null;

    public string? BaseLine => !HasBasePath || _baseLook is { IsBlocked: true } ? null
        : Used(_baseLook?.Folder);

    public IReadOnlyList<SourceFact>? BaseFacts => !HasBasePath || _baseLook is { IsBlocked: true } ? null
        : _baseLook?.Folder is { } folder ? SourceFact.List(("Fact.TitleId", folder.TitleId), ("Step2.VersionLabel", folder.Version))
        : _basePackage is { } package ? SourceFact.List(("Fact.TitleId", package.TitleId), ("Step2.VersionLabel", package.Version), ("Fact.Size", Formatters.Size(package.Bytes))) : null;

    public string? BaseProblem => _baseLook?.Text;

    public string? BaseNote => HasBasePath && _baseLook is not { IsBlocked: true } ? _baseNote : null;

    public bool IsBaseBad => _baseLook is { Text: not null };

    public SourceTone BaseTone => ToneOf(_baseLook);

    private static SourceTone ToneOf(Look? look) => look switch
    {
        { IsBlocked: false, Text: not null, Folder: not null } => SourceTone.Warn,
        { IsBlocked: true } when look.Others is { Count: > 0 } || look.Target != null || look.Swap => SourceTone.Plain,
        _ => SourceTone.Error,
    };

    public IReadOnlyList<SourceChoice>? BaseChoices => ChoicesOf(_baseLook, toBase: true);

    public IReadOnlyList<GuideRow> BaseGuide => FolderGuide.Ps4("base");

    /// <summary>Nguồn hoặc base mà Core sẽ từ chối: nút bắt đầu chờ tới khi chọn lại.</summary>
    private bool IsBlocked => _sourceLook is { IsBlocked: true } || (HasSourcePath && _readError != null) || (ShowBase && _baseLook is { IsBlocked: true });

    // ───────── Chung ─────────

    private static string Kinds(bool isPackage, Ps4Content content) => isPackage ? content == Ps4Content.Unknown ? ".pkg" : ContentName(content) + " .pkg" : ContentName(content);

    private static string? Used(Ps4GameFolder? folder) => folder == null ? null : folder.UsesInner ? Loc.F("Ps4.Uses.Inner", Path.GetFileName(folder.Image)) : Loc.T("Ps4.Uses.Itself");

    private IReadOnlyList<SourceChoice>? ChoicesOf(Look? look, bool toBase)
    {
        if (look == null)
        {
            return null;
        }

        var choices = (look.Others ?? []).Take(MostChoices).Select(other => new SourceChoice(Loc.F("Source.Use", other.Text), toBase ? UseBaseCommand : UseSourceCommand, other.Path)).ToList();
        if (look.Swap)
        {
            choices.Add(new SourceChoice(Loc.T(toBase ? "Ps4.Swap.ToUpdate" : "Ps4.Swap.ToBase"), SwapSidesCommand));
        }

        if (look.Target is { } page && OpenElsewhere != null)
        {
            choices.Add(new SourceChoice(Loc.F("Source.OpenIn", PageName(page)), OpenPageForCommand, (page, Clean(toBase ? BasePath : SourcePath))));
        }

        return choices.Count > 0 ? choices : null;
    }

    private static string PageName(AppPage page) => page switch
    {
        AppPage.Ps4Base => Loc.T("Nav.Ps4Base"),
        AppPage.Ps4Patch => Loc.T("Nav.Ps4Patch"),
        AppPage.Ps4Dlc => Loc.T("Nav.Ps4Dlc"),
        AppPage.Ps4Extract => Loc.T("Nav.Ps4Extract"),
        AppPage.Ps5Build => "PS5 " + Loc.T("Nav.Ps5Build"),
        AppPage.Ps5Extract => "PS5 " + Loc.T("Nav.Ps5Extract"),
        _ => Loc.T("Nav.Install"),
    };

    [RelayCommand]
    private void UseSource(string path) => SourcePath = path;

    [RelayCommand]
    private void UseBase(string path) => BasePath = path;

    /// <summary>Trang Gộp: base và update để nhầm ô thì đổi chỗ cho nhau.</summary>
    [RelayCommand]
    private void SwapSides() => (SourcePath, BasePath) = (BasePath, SourcePath);

    [RelayCommand]
    private void OpenPageFor((AppPage Page, string Path) where)
    {
        if (Clean(SourcePath) == where.Path)
        {
            SourcePath = string.Empty;
        }

        if (Clean(BasePath) == where.Path)
        {
            BasePath = string.Empty;
        }

        OpenElsewhere?.Invoke(where.Page, where.Path);
    }

    /// <summary>Thứ vừa chọn có dùng được cho trang này không; không thì đúng ra là gì, ở đâu. Chạy ở luồng nền.</summary>
    private static Look LookAt(string path, Ps4Mode mode, bool isBase)
    {
        var need = NeedOf(mode, isBase);
        var takesPackage = mode is Ps4Mode.Extract or Ps4Mode.Merge || isBase;
        if (File.Exists(path))
        {
            // Gói mang tên khác (.bin, không đuôi) vẫn là gói: nhìn bốn byte đầu, như bộ đọc.
            if (!GameFolders.IsPs4Package(path) && Path.GetExtension(path).ToLowerInvariant() is not (".pkg" or ".fpkg"))
            {
                return new Look(Title: takesPackage ? Loc.T("Extract.Look.NotPkg") : SourceFormats.Explain(path).Title, Text: Loc.T("Ps4.Look.OtherFile"), IsBlocked: true);
            }

            if (ContentPlatform.Detect(path) == SavePlatform.Ps5)
            {
                return new Look(Title: Loc.F("Source.Package.Title", "PS5"), Text: Loc.T("Ps4.Look.OtherFile"), IsBlocked: true, Target: AppPage.Ps5Extract);
            }

            return takesPackage ? new Look() : new Look(Title: Loc.F("Source.Package.Title", "PS4"), Text: Loc.T("Ps4.Look.UnpackFirst"), IsBlocked: true, Target: AppPage.Ps4Extract);
        }

        if (!Directory.Exists(path))
        {
            var missing = SourceFormats.Explain(path);
            return new Look(Title: missing.Title, Text: missing.Text, IsBlocked: true);
        }

        if (SourceFormats.CannotOpen(path) is { } locked)
        {
            return new Look(Title: Loc.T("Source.Unreadable"), Text: SourceFormats.ReadError(path, locked), IsBlocked: true);
        }

        var kind = need switch { Ps4Content.Update => Ps4JobKind.Patch, Ps4Content.Dlc => Ps4JobKind.Dlc, _ => Ps4JobKind.Base };
        if (mode == Ps4Mode.Extract)
        {
            return LookForPackage(path, kind);
        }

        if (GameFolders.ReadPs4(path, kind) is { } game)
        {
            return game.Content == need || game.Content == Ps4Content.Unknown ? new Look(game) : OtherContent(game, need, mode, isBase);
        }

        var found = GameFolders.FindPs4(path, kind);
        var right = found.Where(item => item.Content == need).ToList();
        var name = SourceFormats.NameOf(path);
        if (right.Count == 1)
        {
            return new Look(Take: right[0].Folder);
        }

        if (right.Count > 1)
        {
            return new Look(Title: Loc.F("Source.Several", name), Text: Loc.F("Ps4.Look.PickOne", right.Count, ContentName(need)), IsBlocked: true, Others: Named(right));
        }

        if (found.Count > 0)
        {
            var list = string.Join(", ", found.Take(MostChoices).Select(item => item.Name + " (" + ContentName(item.Content) + ")"));
            // Tạo base và Tạo update nhận cả loại kia như trước nay; Gộp và DLC thì Core từ chối nên không mời.
            var offer = mode is Ps4Mode.Base or Ps4Mode.Patch && !isBase;
            return new Look(Title: Loc.F("Ps4.Look.NoneOf", ContentName(need)), Text: Loc.F("Ps4.Look.Found", list), IsBlocked: true, Others: offer ? Named(found) : null);
        }

        if (GameFolders.IsPs5(path))
        {
            return new Look(Title: Loc.F("Platform.IsFolder", "PS5"), Text: Loc.T("Ps4.Look.Ps5"), IsBlocked: true, Target: AppPage.Ps5Build);
        }

        return new Look(Title: Loc.T("Ps4.Look.Nothing"), Text: Loc.F("Ps4.Look.NothingText", name), IsBlocked: true);
    }

    private static List<(string, string)> Named(IReadOnlyList<Ps4GameFolder> found) => SourceFormats.NamesOf(found.Select(item => item.Folder).ToList()).Zip(found, (name, item) => (name, item.Folder)).ToList();

    /// <summary>Trang Giải nén mà chọn thư mục: có đúng một gói trong đó thì lấy, nhiều thì hỏi, thư mục đã xả rồi thì mời sang trang đóng gói.</summary>
    private static Look LookForPackage(string path, Ps4JobKind kind)
    {
        IReadOnlyList<string> packages;
        try
        {
            packages = GameFolders.PackagesIn(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Look(Title: Loc.T("Source.Unreadable"), Text: ex.Message, IsBlocked: true);
        }

        if (packages.Count == 1)
        {
            return new Look(Take: packages[0]);
        }

        if (packages.Count > 1)
        {
            return new Look(Title: Loc.F("Source.SeveralPkg", SourceFormats.NameOf(path)), Text: Loc.F("Ps4.Look.PickPackage", packages.Count), IsBlocked: true, Others: packages.Select(file => (Path.GetFileName(file), file)).ToList());
        }

        return GameFolders.ReadPs4(path, kind) is { } game
            ? new Look(Title: Loc.T("Ps4.Look.Unpacked"), Text: Loc.T("Ps4.Look.UnpackedText"), IsBlocked: true, Target: game.Content switch { Ps4Content.Update => AppPage.Ps4Patch, Ps4Content.Dlc => AppPage.Ps4Dlc, _ => AppPage.Ps4Base })
            : new Look(Title: Loc.T("Ps4.Look.NoPackage"), Text: Loc.F("Ps4.Look.NothingText", SourceFormats.NameOf(path)), IsBlocked: true);
    }

    /// <summary>param.sfo ghi loại khác với loại trang cần. Tạo base / Tạo update vẫn đóng được như trước nay nên chỉ báo; Gộp, DLC và ô base thì Core từ chối.</summary>
    private static Look OtherContent(Ps4GameFolder game, Ps4Content need, Ps4Mode mode, bool isBase)
    {
        var page = game.Content switch { Ps4Content.Update => AppPage.Ps4Patch, Ps4Content.Dlc => AppPage.Ps4Dlc, _ => AppPage.Ps4Base };
        if (mode is Ps4Mode.Base or Ps4Mode.Patch && !isBase)
        {
            return new Look(game, Text: Loc.F("Ps4.Look.Other." + mode, ContentName(game.Content)), Target: page);
        }

        var swap = mode == Ps4Mode.Merge && game.Content != Ps4Content.Dlc;
        return new Look(game, Title: Loc.F("Ps4.Look.WrongKind", ContentName(game.Content)), Text: Loc.F("Ps4.Look.Needs", ContentName(need)), IsBlocked: true, Target: swap || isBase ? null : page, Swap: swap);
    }

    /// <summary>Nhìn qua nguồn. False: đã đổi sang thư mục đúng hoặc nguồn không dùng được, khỏi đọc tiếp.</summary>
    private async Task<bool> LookAtSourceAsync(string path, Ps4Mode mode, int generation)
    {
        var look = await Task.Run(() => LookAt(path, mode, isBase: false));
        if (generation != _inspection)
        {
            return false;
        }

        if (look.Take is { } take)
        {
            _nextNote = Loc.F("Source.Took", SourceFormats.NameOf(take));
            SourcePath = take;
            return false;
        }

        _sourceLook = look;
        RaiseCards();
        return !look.IsBlocked;
    }

    partial void OnBasePathChanged(string value)
    {
        _baseLook = null;
        _basePackage = null;
        BaseIcon = null;
        _baseNote = _nextNote;
        _nextNote = null;
        RaiseCards();
        _ = InspectBaseAsync();
    }

    /// <summary>Đọc base: trước đây ô này chỉ hiện đường dẫn, chọn nhầm thì tới lúc đóng gói mới biết.</summary>
    private async Task InspectBaseAsync()
    {
        var path = Clean(BasePath);
        var generation = ++_baseInspection;
        if (path.Length == 0 || !ShowBase)
        {
            IsInspectingBase = false;
            return;
        }

        var mode = Mode;
        var passcode = mode == Ps4Mode.Merge ? Passcode : Clean(BasePasscode) is { Length: > 0 } own ? own : DefaultPasscode;
        IsInspectingBase = true;
        try
        {
            var look = await Task.Run(() => LookAt(path, mode, isBase: true));
            if (generation != _baseInspection)
            {
                return;
            }

            if (look.Take is { } take)
            {
                _nextNote = Loc.F("Source.Took", SourceFormats.NameOf(take));
                BasePath = take;
                return;
            }

            _baseLook = look;
            RaiseCards();
            if (look.IsBlocked)
            {
                return;
            }

            var (package, icon) = await Task.Run(() => ReadBase(path, look.Folder, passcode));
            if (generation != _baseInspection)
            {
                return;
            }

            _basePackage = package;
            BaseIcon = icon;
            if (package is { } read && GameFolders.ContentOf(read.Category) is var content and not (Ps4Content.Base or Ps4Content.Unknown))
            {
                _baseLook = new Look(Title: Loc.F("Ps4.Look.WrongKind", ContentName(content)), Text: Loc.F("Ps4.Look.Needs", ContentName(Ps4Content.Base)), IsBlocked: true, Swap: mode == Ps4Mode.Merge && content == Ps4Content.Update);
            }
        }
        catch (Exception ex)
        {
            if (generation == _baseInspection)
            {
                _baseLook = new Look(Title: Loc.T("Source.Unreadable"), Text: SourceFormats.ReadError(path, ex), IsBlocked: true);
            }
        }
        finally
        {
            if (generation == _baseInspection)
            {
                IsInspectingBase = false;
                RaiseCards();
            }
        }
    }

    private static (Ps4PackageInfo? Package, Bitmap? Icon) ReadBase(string path, Ps4GameFolder? folder, string passcode)
    {
        if (folder != null)
        {
            var icon = Ps4ProjectBuilder.LocateMetadata(folder.Image, "icon0.png");
            return (null, File.Exists(icon) ? LoadBitmap(File.ReadAllBytes(icon)) : null);
        }

        return (Ps4PackageReader.Inspect(path, passcode), Ps4PackageReader.ReadIcon(path) is { Length: > 0 } data ? LoadBitmap(data) : null);
    }

    /// <summary>Gói PKG chọn làm nguồn của trang Gộp phải là update; đọc xong mới biết.</summary>
    private void CheckPackageContent()
    {
        if (Mode == Ps4Mode.Merge && File.Exists(Clean(SourcePath)) && GameFolders.ContentOf(_infoCategory) is var content and not (Ps4Content.Update or Ps4Content.Unknown))
        {
            _sourceLook = new Look(Title: Loc.F("Ps4.Look.WrongKind", ContentName(content)), Text: Loc.F("Ps4.Look.Needs", ContentName(Ps4Content.Update)), IsBlocked: true, Swap: content == Ps4Content.Base);
        }
    }

    private void RaiseCards()
    {
        foreach (var name in CardProperties)
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(name));
        }

        StartCommand.NotifyCanExecuteChanged();
    }

    private static readonly string[] CardProperties =
    [
        nameof(SourceTitle), nameof(SourceNeed), nameof(SourceKindText), nameof(SourceFile), nameof(SourceLine), nameof(SourceFacts), nameof(SourceProblem), nameof(SourceNote), nameof(IsSourceBad), nameof(SourceTone), nameof(SourceChoices), nameof(SourceGuide), nameof(ShowInfoVersion), nameof(CanPickFiles),
        nameof(BaseTitle), nameof(BaseNeed), nameof(BaseKindText), nameof(BaseFile), nameof(BaseLine), nameof(BaseFacts), nameof(BaseProblem), nameof(BaseNote), nameof(IsBaseBad), nameof(BaseTone), nameof(BaseChoices), nameof(CanStart),
        nameof(SourceFolderCommand), nameof(SourceFileCommand),
    ];

    /// <summary>Trang nào nhận thư mục, trang nào nhận .pkg: nút không dùng được thì không hiện.</summary>
    public IAsyncRelayCommand? SourceFolderCommand => ShowSourceFolderButton ? BrowseSourceFolderCommand : null;

    public IAsyncRelayCommand? SourceFileCommand => SourcePicksFile ? BrowseSourceCommand : null;
}
