using System.ComponentModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Thẻ nguồn của trang Tạo PKG / Bản update: nhận những gì, đang cầm thứ gì, và khi không dùng được thì vì sao, phải làm gì.</summary>
public sealed partial class MainViewModel
{
    /// <summary>Thứ đang chọn không phải nguồn của trang này; null khi nó là nguồn hoặc chưa chọn gì.</summary>
    [ObservableProperty] private SourceMismatch? _mismatch;

    /// <summary>Đúng kiểu nguồn mà không dùng được (ảnh hỏng, thư mục không có game): câu nói vì sao.</summary>
    [ObservableProperty] private string _sourceReason = string.Empty;

    /// <summary>Thư mục đang chọn có sẵn tệp .gp5 ở ngay trong nó: chỉ khi đó mới có hai cách đọc nguồn.</summary>
    [ObservableProperty] private bool _folderHasProject;

    /// <summary>Đã bấm Tạo PKG khi chưa chọn nguồn.</summary>
    [ObservableProperty] private bool _sourceWanted;

    private bool HasSourcePath => SourcePath.Trim().Length > 0;

    /// <summary>Chưa chọn gì: thẻ kể những kiểu nó nhận.</summary>
    public IReadOnlyList<string>? SourceAccepts => HasSourcePath ? null : SourceFormats.Build;

    public string SourceTitle => !HasSourcePath ? Loc.T("Source.Pick") : Mismatch?.Title ?? (SourceChoices != null ? Loc.F("Source.Several", SourceFormats.NameOf(SourcePath)) : MetaTitle);

    public string? SourceKindText => HasSource ? SourceFormats.KindOf(SourcePath.Trim()) : null;

    public string? SourceFile => HasSourcePath ? SourceFormats.NameOf(SourcePath) : null;

    /// <summary>Rê vào tên tệp: đường dẫn đầy đủ, và thư mục ứng dụng nằm ở đâu trong ảnh hay dự án.</summary>
    public string? SourceTip => HasSourcePath ? string.Join("\n", new[] { SourcePath.Trim(), MetaExFatRoot, MetaGp5Root }.Where(text => text.Length > 0)) : null;

    public bool IsSourceBad => Mismatch != null || MetadataWarning;

    /// <summary>Content ID, phiên bản, SDK, số tệp, dung lượng. Số tệp và dung lượng tới sau vài giây với game lớn.</summary>
    public IReadOnlyList<SourceFact>? SourceFacts
    {
        get
        {
            if (!HasSource || Mismatch != null || SourceReason.Length > 0 || _lastMetadata is not { } game)
            {
                return null;
            }

            // Game lớn thì đếm tệp mất vài giây; ô giữ chỗ để thẻ không nhảy.
            var waiting = IsScanning ? "…" : null;
            return SourceFact.List(
                ("Step2.ContentId", HasParamJson ? game.ContentId : null),
                ("Step2.VersionLabel", HasParamJson ? game.Version : null),
                ("Fact.Sdk", HasParamJson ? game.SdkMajor?.ToString() : null),
                ("Fact.Files", SourceStats is { } files ? Formatters.Count(files.FileCount) : waiting),
                ("Fact.Size", SourceStats is { } bytes ? Formatters.Size(bytes.TotalBytes) : waiting));
        }
    }

    /// <summary>Những gì không phải thông số: chọn nhầm trang, thiếu param.json, thiếu eboot.bin.</summary>
    public string? SourceLine => Mismatch is { Target: not null } elsewhere ? elsewhere.Text
        : !HasSource || SourceReason.Length > 0 ? null
        : HasParamJson && !string.IsNullOrWhiteSpace(_lastMetadata?.ContentId) ? HasEboot ? null : Loc.T("Build.NoEboot")
        : MetaSubtitle.Length > 0 ? MetaSubtitle : null;

    /// <summary>Một câu duy nhất nói nguồn sai ở đâu.</summary>
    public string? SourceProblem => Mismatch != null ? Mismatch.Target == null ? Mismatch.Text : null : (SourceReason.Length > 0 ? SourceReason : !HasSourcePath ? SourceWanted ? Loc.T("Source.PickFirst") : null : SourceError);

    /// <summary>Có nhiều game để chọn thì câu này là lời mời, không phải lỗi.</summary>
    public SourceTone SourceTone => SourceChoices != null ? SourceTone.Plain : SourceTone.Error;

    public string? SourceFixText => Mismatch?.TargetText;

    /// <summary>Mở thứ chọn nhầm ở trang của nó; trang này trở lại như chưa chọn gì.</summary>
    [RelayCommand]
    private void OpenElsewhere()
    {
        if (Mismatch?.Target is not { } page)
        {
            return;
        }

        var path = SourcePath.Trim();
        SourcePath = string.Empty;
        OpenAt(page, path);
    }

    /// <summary>Mở một trang với thứ này làm nguồn.</summary>
    private void OpenAt(AppPage page, string path)
    {
        CurrentPage = page;
        switch (page)
        {
            case AppPage.Ps5Extract when !Extraction.IsBusy:
                Extraction.LoadPackage(path);
                break;
            case AppPage.Ps5Build when !IsBuilding:
                SetSource(path);
                break;
            case AppPage.Ps4Extract or AppPage.Ps4Base or AppPage.Ps4Patch or AppPage.Ps4Dlc:
                Ps4.DropPath(path, toBase: false);
                break;
            case AppPage.ZstdPack or AppPage.ZstdUnpack or AppPage.ZstdPatch:
                Zstd.DropPath(path);
                break;
            case AppPage.Install:
                _ = Install.AddPathsAsync([path]);
                break;
        }
    }

    // ───────── Chọn lệch một bậc ─────────

    private string? _nextSourceNote;

    /// <summary>"Đã lấy PPSA12345-app trong thư mục bạn chọn".</summary>
    [ObservableProperty] private string? _sourceNote;

    /// <summary>Thư mục đã chọn chứa vài game: mỗi game một nút.</summary>
    [ObservableProperty] private IReadOnlyList<SourceChoice>? _sourceChoices;

    public string? SourceNeed => HasSourcePath ? null : Loc.T(IsUpdateMode ? "Source.Need.Update" : "Source.Need.Ps5");

    public static IReadOnlyList<GuideRow> SourceGuide => FolderGuide.Ps5;

    /// <summary>Thư mục không có game ở ngay trong nó: tìm ngay trên và ngay dưới. True: đã lấy được đúng một game, khỏi đọc tiếp.</summary>
    private async Task<bool> CorrectFolderAsync(string source, CancellationToken cancellationToken)
    {
        var (found, isPs4) = await Task.Run(() =>
        {
            var games = GameFolders.FindPs5(source);
            return (games, games.Count == 0 && GameFolders.FindPs4(source, Core.Ps4.Ps4JobKind.Base).Count > 0);
        }, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            return true;
        }

        if (isPs4)
        {
            Mismatch = new(Loc.F("Platform.IsFolder", "PS4"), Loc.T("Source.Ps4Inside"), AppPage.Ps4Base, Loc.F("Source.OpenIn", "PS4 " + Loc.T("Nav.Ps4Base")));
            return false;
        }

        if (found.Count == 1)
        {
            _nextSourceNote = Loc.F("Source.Took", SourceFormats.NameOf(found[0]));
            SetSource(found[0]);
            return true;
        }

        if (found.Count > 1)
        {
            SourceReason = Loc.F("Source.PickOne", found.Count);
            SourceChoices = found.Zip(SourceFormats.NamesOf(found)).Take(6).Select(item => new SourceChoice(Loc.F("Source.Use", item.Second), UseFolderCommand, item.First)).ToList();
        }

        return false;
    }

    [RelayCommand]
    private void UseFolder(string folder) => SetSource(folder);

    /// <summary>Một hộp chọn cho mọi kiểu tệp: ứng dụng tự nhận ra đó là ảnh nào hay dự án .gp5.</summary>
    [RelayCommand]
    private async Task BrowseSourceFileAsync()
    {
        var current = SourcePath.Trim();
        var initial = File.Exists(current) ? Path.GetDirectoryName(current) : Directory.Exists(current) ? current : null;
        var file = await _dialogs.PickFileAsync(
            Loc.T("Source.PickFile"),
            initial,
            new FilePickerFileType(Loc.T("Source.PickFilter")) { Patterns = ["*.exfat", "*.ffpfsc", "*.ffpfs", "*.ffpkg", "*.gp5", "pfs_image.dat"] },
            new FilePickerFileType(Loc.T("Pick.AllFiles")) { Patterns = ["*"] });
        if (file != null)
        {
            await AcceptSourceAsync(file);
        }
    }

    private void ExplainSource(string source) => Mismatch = source.Length == 0 ? null : SourceFormats.Explain(source);

    private static bool HasProjectInside(string source)
    {
        try
        {
            return Directory.Exists(source) && Directory.EnumerateFiles(source, "*" + SourceLocator.Gp5Extension).Any(file => !Path.GetFileName(file).StartsWith("._", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Những gì thẻ nguồn và các hàng phụ thuộc kiểu nguồn suy ra từ đâu.</summary>
    private static readonly HashSet<string> SourceInputs =
    [
        nameof(SourcePath), nameof(HasSource), nameof(HasParamJson), nameof(MetaTitle), nameof(MetaSubtitle), nameof(Mismatch), nameof(SourceReason), nameof(SourceWanted), nameof(SourceChoices), nameof(SourceNote), nameof(SourceError), nameof(MetadataWarning),
        nameof(MetaExFatRoot), nameof(MetaGp5Root), nameof(FolderHasProject), nameof(IsExFatSource), nameof(IsUfsSource), nameof(IsPfsContainerSource), nameof(IsGp5Source), nameof(IsFolderSource), nameof(IsUpdateMode), nameof(UseSonySdk),
    ];

    private static readonly string[] SourceOutputs =
    [
        nameof(SourceAccepts), nameof(SourceNeed), nameof(SourceTitle), nameof(SourceKindText), nameof(SourceFile), nameof(SourceTip), nameof(IsSourceBad), nameof(SourceLine), nameof(SourceFacts), nameof(SourceProblem), nameof(SourceTone), nameof(SourceFixText),
        nameof(ShowSuggestId), nameof(ShowSourceMode), nameof(ShowDiskImageGroup), nameof(DiskImageNote), nameof(SonySdkUi), nameof(EngineDetail), nameof(SourceNoteText), nameof(ShowMetadataRestore),
    ];

    private void RaiseSourceCard(string? changed)
    {
        if (changed != null && SourceInputs.Contains(changed))
        {
            foreach (var name in SourceOutputs)
            {
                base.OnPropertyChanged(new PropertyChangedEventArgs(name));
            }
        }

        if (changed is nameof(SdkActive) or nameof(IsBuilding) or nameof(CanEdit) or nameof(ThreadsEnabled) or nameof(ThreadsHint) or nameof(CpuCoresHint))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(CanSetCores)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(CanSetCoresNow)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(CoresHint)));
        }
    }

    // ───────── Tuỳ chọn nào có nghĩa với kiểu nguồn này ─────────

    /// <summary>Gợi ý Content ID chỉ có nghĩa khi đã có nguồn mà nguồn không mang Content ID.</summary>
    public bool ShowSuggestId => HasSource && !HasParamJson && SourceReason.Length == 0;

    public bool ShowSourceMode => IsFolderSource && FolderHasProject;

    public bool ShowDiskImageGroup => IsExFatSource || IsUfsSource;

    /// <summary>Ảnh .ffpkg và (trên máy không gắn được) .ffpfsc luôn được giải nén: nói ra thay vì để một lựa chọn không có tác dụng.</summary>
    public string? DiskImageNote => IsUfsSource ? Loc.T("Advanced.UfsNote") : ShowPfsContainerHint ? Loc.T("Advanced.PfsContainerHint") : null;

    /// <summary>Lấy lại metadata qua mạng không chạy với dự án .gp5 và bản update.</summary>
    public bool ShowMetadataRestore => !IsGp5Source && !IsUpdateMode;

    /// <summary>Công tắc "Dùng SDK Sony": dự án .gp5 không đi qua SDK nên hiện tắt, lựa chọn của người dùng vẫn giữ cho nguồn sau.</summary>
    public bool SonySdkUi
    {
        get => UseSonySdk && !IsGp5Source;
        set
        {
            if (!IsGp5Source)
            {
                UseSonySdk = value;
            }
        }
    }

    public string? EngineDetail => IsGp5Source && !HasOwnEngine ? Loc.T("Build.EngineGp5") : null;

    /// <summary>Lời nhắn xanh của thẻ: vừa lấy thư mục nào, hoặc dự án .gp5 quyết định gói có gì.</summary>
    public string? SourceNoteText => SourceNote ?? (IsGp5Source ? Loc.T("Source.Gp5Note") : null);

    /// <summary>Số nhân đổi được cả khi đang tạo gói bằng dự án của SDK Sony; engine cũ thì chỉ trước khi chạy.</summary>
    public bool CanSetCores => ThreadsEnabled && (CanEdit || SdkActive);

    public string CoresHint => SdkActive ? CpuCoresHint : ThreadsHint;

    public bool CanSetCoresNow => IsBuilding && _jobTakesCores;

    /// <summary>Lượt đang chạy nhận số nhân mới giữa chừng; nhớ lúc bắt đầu vì đổi trang hay đổi cách đóng gói không đổi lượt đang chạy.</summary>
    private bool _jobTakesCores;
}
