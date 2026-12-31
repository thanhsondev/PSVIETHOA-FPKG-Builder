using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Zstd;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Thẻ nguồn của các trang ZSTD: cần thư mục game PS5 (Đóng) hay thư mục có ampr_zstd.index (Giải, Vá), chọn lệch một bậc thì tự tìm.</summary>
public sealed partial class ZstdViewModel
{
    private const int MostChoices = 6;

    private string? _nextNote;

    /// <summary>Khung chính gắn vào: mở trang khác với thứ đang chọn.</summary>
    public Action<AppPage, string>? OpenElsewhere { get; set; }

    [ObservableProperty] private SourceMismatch? _mismatch;
    [ObservableProperty] private IReadOnlyList<SourceChoice>? _sourceChoices;
    [ObservableProperty] private string? _sourceNote;

    public string SourceTitle => Mismatch?.Title ?? (Info != null ? InfoTitle : HasSourcePath ? SourceFormats.NameOf(Clean(SourcePath)) : Loc.T("Zstd.Ui.Source.Pick." + Mode));

    public string? SourceNeed => Info != null || IsInspecting ? null : Loc.T("Zstd.Ui.Hero.Empty." + Mode);

    public string? SourceKindText => Info == null ? null : Loc.T(Info.Packed ? "Zstd.Cli.Packed" : "Zstd.Cli.NotPacked");

    public string? SourceFile => HasSourcePath ? SourceFormats.NameOf(Clean(SourcePath)) : null;

    public string? SourceLine => Info == null ? null : InfoRuntime;

    public IReadOnlyList<SourceFact>? SourceFacts => Info is not { } info ? null
        : SourceFact.List(("Fact.TitleId", info.TitleId), ("Step2.VersionLabel", info.ContentVersion), ("Fact.Size", Core.Services.Formatters.Size(info.DiskBytes)));

    public string? SourceProblem => Mismatch?.Text ?? (HasSourcePath && InfoWarn ? InfoBadge : null);

    public string? ReadyNote => SourceNote ?? (HasSourcePath && InfoOk ? InfoBadge : null);

    public bool IsSourceBad => Mismatch != null || (HasSourcePath && InfoWarn);

    public SourceTone SourceTone => SourceChoices != null || Mismatch?.Target != null ? SourceTone.Plain : Info != null ? SourceTone.Warn : SourceTone.Error;

    public string? SourceFixText => Mismatch?.TargetText ?? WrongState?.Text;

    public IReadOnlyList<GuideRow> SourceGuide => IsPack ? FolderGuide.Ps5 : FolderGuide.Zstd;

    /// <summary>Game đã đóng rồi mà đang ở trang Đóng, hoặc ngược lại: nút sang đúng trang.</summary>
    private (AppPage Page, string Text)? WrongState => Info is not { } info || info.Packed != IsPack ? null
        : IsPack ? (AppPage.ZstdUnpack, Loc.F("Source.OpenIn", Loc.T("Nav.ZstdUnpack"))) : (AppPage.ZstdPack, Loc.F("Source.OpenIn", Loc.T("Nav.ZstdPack")));

    private static readonly string[] SourceCardNames =
    [
        nameof(SourceTitle), nameof(SourceNeed), nameof(SourceKindText), nameof(SourceFile), nameof(SourceLine), nameof(SourceFacts), nameof(SourceProblem), nameof(ReadyNote), nameof(IsSourceBad), nameof(SourceTone), nameof(SourceFixText), nameof(SourceGuide),
    ];

    [RelayCommand]
    private void OpenOther()
    {
        var path = Clean(SourcePath);
        if (Mismatch?.Target is { } page)
        {
            SourcePath = string.Empty;
            OpenElsewhere?.Invoke(page, path);
        }
        else if (WrongState is { } state)
        {
            OpenElsewhere?.Invoke(state.Page, path);
        }
    }

    [RelayCommand]
    private void UseFolder(string folder)
    {
        SourcePath = folder;
        SuggestOutput();
    }

    private void ClearSourceCard()
    {
        Mismatch = null;
        SourceChoices = null;
        SourceNote = _nextNote;
        _nextNote = null;
    }

    /// <summary>Thư mục này đọc thẳng được cho trang đang mở không (cùng luật với Core: eboot.bin, param.json hoặc ampr_zstd.index).</summary>
    private static bool Fits(string folder, bool isPack) => AmprZstd.LooksLikeGame(folder) && (isPack ? !IsPs4(folder) : File.Exists(Path.Combine(folder, AmprZstd.IndexName)));

    /// <summary>Game PS4 cũng có eboot.bin; param.sfo mới nói đây là máy nào.</summary>
    private static bool IsPs4(string folder) => !File.Exists(Path.Combine(folder, "sce_sys", "param.json")) && !File.Exists(Path.Combine(folder, AmprZstd.IndexName)) && GameFolders.ReadPs4(folder, Ps4JobKind.Base) != null;

    /// <summary>False: nguồn không dùng được hoặc đã đổi sang thư mục đúng, khỏi đọc tiếp.</summary>
    private async Task<bool> LookAtSourceAsync(string source, int id)
    {
        if (File.Exists(source))
        {
            Mismatch = new(SourceFormats.Explain(source).Title, Loc.T("Zstd.Ui.Look.NeedFolder"));
            return false;
        }

        if (!Directory.Exists(source))
        {
            Mismatch = SourceFormats.Explain(source);
            return false;
        }

        if (await Task.Run(() => SourceFormats.CannotOpen(source)) is { } locked)
        {
            if (id == _inspection)
            {
                Mismatch = new(Loc.T("Source.Unreadable"), SourceFormats.ReadError(source, locked));
            }

            return false;
        }

        var isPack = IsPack;
        var (isGame, found, isPs4) = await Task.Run<(bool, IReadOnlyList<string>, bool)>(() =>
        {
            if (AmprZstd.LooksLikeGame(source))
            {
                return (true, [], IsPs4(source));
            }

            var around = GameFolders.Find(source, folder => Fits(folder, isPack));
            return (false, around, around.Count == 0 && GameFolders.FindPs4(source, Ps4JobKind.Base).Count > 0);
        });
        if (id != _inspection)
        {
            return false;
        }

        if (isPs4)
        {
            Mismatch = new(Loc.F("Platform.IsFolder", "PS4"), Loc.T("Zstd.Ui.Look.Ps5Only"), AppPage.Ps4Base, Loc.F("Source.OpenIn", "PS4 " + Loc.T("Nav.Ps4Base")));
            return false;
        }

        if (isGame)
        {
            return true;
        }

        switch (found.Count)
        {
            case 1:
                _nextNote = Loc.F("Source.Took", SourceFormats.NameOf(found[0]));
                UseFolder(found[0]);
                break;
            case > 1:
                Mismatch = new(Loc.F("Source.Several", SourceFormats.NameOf(source)), Loc.F("Source.PickOne", found.Count));
                SourceChoices = found.Zip(SourceFormats.NamesOf(found)).Take(MostChoices).Select(item => new SourceChoice(Loc.F("Source.Use", item.Second), UseFolderCommand, item.First)).ToList();
                break;
            default:
                Mismatch = new(Loc.T(isPack ? "Zstd.Ui.Look.NoGame" : "Zstd.Ui.Look.NoPacked"), Loc.F("Ps4.Look.NothingText", SourceFormats.NameOf(source)));
                break;
        }

        return false;
    }
}
