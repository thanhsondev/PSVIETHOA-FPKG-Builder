using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một game trong cột trái của trang Cheat.</summary>
public sealed class CheatGameRow(CheatGame game, ConsoleLink? link) : CoverRow(link, game.TitleId)
{
    public CheatGame Game { get; private set; } = game;

    /// <summary>Máy vừa báo lại về game này: giữ hàng và bìa, chỉ đổi chữ.</summary>
    public void Update(CheatGame now)
    {
        Game = now;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Meta));
    }

    /// <summary>Tên của hàng cho trình đọc màn hình.</summary>
    public override string ToString() => Words.Join(Name, Meta);

    public string Name => Game.Name;

    /// <summary>"Đang chạy, 3 đang bật" hoặc "12 cheat".</summary>
    public string Meta => Words.Join(Game.IsRunning ? Loc.T("Console.Running") : null, Game.On > 0 ? Loc.F("CheatsPage.On", Game.On) : Loc.Count("CheatsPage.Count", Game.Cheats),
        Game.IsInstalled ? null : Loc.T("CheatsPage.NotInstalled"));
}

/// <summary>Một game trong thư viện cheat trên mạng.</summary>
public sealed partial class LibraryGameRow(CheatLibraryGame game, ConsoleLink? link, bool isHere) : CoverRow(game.IsInstalled ? link : null, game.TitleId)
{
    public CheatLibraryGame Game { get; } = game;

    public string Name => Game.Name;

    /// <summary>"PPSA01628, 12 tệp".</summary>
    public string Meta => Words.Join(Game.TitleId, Loc.Count("CheatsPage.FileCount", Game.Files.Count));

    /// <summary>Có tệp hợp bản đang cài.</summary>
    public bool Fits => Game.BestFit != null && !IsHere;

    /// <summary>PS5 đã có cheat cho bản đang cài của game này.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Fits))]
    private bool _isHere = isHere;

    /// <summary>Tên của hàng cho trình đọc màn hình.</summary>
    public override string ToString() => Words.Join(Name, Meta, IsHere ? Loc.T("CheatsPage.Here") : Fits ? Loc.T("CheatsPage.Fits") : null);
}

/// <summary>Một cheat: công tắc cho lần chạy này, và có tự bật mỗi khi mở game không.</summary>
public sealed partial class CheatRow : ObservableObject
{
    private readonly CheatsViewModel _page;
    private bool _loading;

    public CheatRow(Cheat cheat, CheatsViewModel page)
    {
        _page = page;
        _cheat = cheat;
        Load(cheat);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(HasState), nameof(IsBad), nameof(CanUse), nameof(LockText))]
    private Cheat _cheat;

    [ObservableProperty] private bool _isOn;

    [ObservableProperty] private bool _isAuto;

    public string Name => Cheat.Name;

    /// <summary>Tên đầy đủ của dấu chọn "tự bật", cho trình đọc màn hình.</summary>
    public string AutoName => Words.Join(Name, Loc.T("CheatsPage.Auto"));

    public string Hint => Cheat.Hint;

    public bool HasHint => Hint.Length > 0;

    public bool IsToggle => Cheat.Kind == CheatKind.Toggle;

    public bool IsButton => Cheat.Kind == CheatKind.Button;

    public string StateText => Cheat.StateText;

    public bool HasState => StateText.Length > 0;

    public bool IsBad => Cheat.State is CheatState.Failed or CheatState.Changed;

    /// <summary>Tệp dành cho phiên bản khác thì helper sẽ từ chối: khoá công tắc, lý do nằm ở dòng trạng thái.</summary>
    public bool CanUse => Cheat.FitsInstalled != false;

    public string? LockText => CanUse ? null : StateText;

    /// <summary>Nhận trạng thái mới từ máy mà không coi đó là người dùng vừa gạt.</summary>
    public void Load(Cheat cheat)
    {
        _loading = true;
        Cheat = cheat;
        IsOn = cheat.IsOn;
        IsAuto = cheat.AutoApply;
        _loading = false;
    }

    partial void OnIsOnChanged(bool value)
    {
        if (!_loading)
        {
            _ = _page.SetAsync(this, value);
        }
    }

    partial void OnIsAutoChanged(bool value)
    {
        if (!_loading)
        {
            _ = _page.SetAutoAsync(this, value);
        }
    }
}

/// <summary>Tệp cheat trên PS5; chỉ tệp của PSVIETHOA mới xoá được từ đây.</summary>
public sealed class CheatFileRow(CheatFile file)
{
    public CheatFile File { get; } = file;

    public string Name => File.FileName;

    public string Detail => File.ProblemText.Length > 0 ? File.ProblemText
        : Words.Join(Loc.Count("CheatsPage.Count", File.Cheats), File.MadeForVersion.Length > 0 ? Loc.F("CheatsPage.For", File.MadeForVersion) : null, File.Author.Length > 0 ? File.Author : null, File.Source);

    public bool IsBad => File.ProblemText.Length > 0;

    public bool CanDelete => File.IsOurs;
}

/// <summary>Tên một nhóm trong thư viện: "Trên PS5 này", "Mọi game".</summary>
public sealed record LibraryHeading(string Text);

/// <summary>Một tệp của game đang xem trong thư viện.</summary>
public sealed partial class OnlineCheatRow(OnlineCheatFile file) : ObservableObject
{
    public OnlineCheatFile File { get; } = file;

    public string Title => File.Version.Length > 0 ? Loc.F("CheatsPage.Version", File.Version) : Loc.T("CheatsPage.NoVersion");

    public string Detail => Words.Join(Peek is { } peek ? Loc.Count("CheatsPage.Count", peek.Names.Count) : null, File.Format.ToString().ToUpperInvariant(),
        Peek is { Author.Length: > 0 } made ? made.Author : null, File.Collection.Split('/')[0]);

    /// <summary>Tên các cheat bên trong, đọc sau khi game được chọn.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail), nameof(Names), nameof(AllNames))]
    private CheatPeek? _peek;

    public string? Names => Peek is { Names.Count: > 0 } peek ? string.Join(", ", peek.Names) : null;

    /// <summary>Mỗi cheat một dòng, cho phần chú thích khi rê chuột.</summary>
    public string AllNames => Peek is { Names.Count: > 0 } peek
        ? string.Join(Environment.NewLine, peek.Names.Take(40)) + (peek.Names.Count > 40 ? Environment.NewLine + "…" : string.Empty) : File.FileName;

    /// <summary>Đúng phiên bản đang cài.</summary>
    public bool Fits => File.FitsInstalled == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGet))]
    private bool _isTaken;

    public bool CanGet => !IsTaken;
}

/// <summary>
/// Trang Cheat: các game có cheat, cheat của game đang chọn, tệp cheat và bộ sưu tập trên mạng. Chỉ đọc lại trạng thái khi trang đang mở và game đang chạy hoặc có
/// cheat đang đợi; chỉ ra mạng khi người dùng bấm tìm.
/// </summary>
public sealed partial class CheatsViewModel : Ps5PageViewModel
{
    private static readonly string CacheFolder = Path.Combine(SettingsService.Directory, "cheats");

    private readonly DispatcherTimer _timer;
    private ConsoleCheats? _engine;
    private bool _reading;

    public CheatsViewModel(ConsoleHub hub, DialogService dialogs)
        : base(hub, dialogs)
    {
        _timer = Timers.Idle(2500, () => _ = PollAsync());
    }

    // ───────── Danh sách game ─────────

    private CheatOverview? _overview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGames), nameof(IsEmpty), nameof(HasNoGameMatch))]
    private IReadOnlyList<CheatGameRow> _games = [];

    [ObservableProperty] private string _filter = string.Empty;

    private List<CheatGameRow> _all = [];

    partial void OnFilterChanged(string value)
    {
        ApplyFilter();
        FollowSelection();
    }

    /// <summary>Gõ tìm làm game đang chọn biến khỏi danh sách thì mục chọn nhảy sang game khác: cheat hiện bên phải phải theo nó.</summary>
    private void FollowSelection()
    {
        if (Selected is not { } game)
        {
            Detail = null;
            Cheats = [];
            Files = [];
            UpdateTimer();
        }
        else if (Detail?.Game.TitleId != game.Game.TitleId)
        {
            _ = ReadGameAsync(game.Game.TitleId, CancellationToken.None);
        }
    }

    public bool HasGames => Games.Count > 0;

    /// <summary>Gõ tìm mà không game nào khớp.</summary>
    public bool HasNoGameMatch => _all.Count > 0 && Games.Count == 0;

    public bool IsEmpty => _overview is { Games.Count: 0 };

    public bool IsPartial => _overview?.Partial == true;

    /// <summary>Firmware 14 trở lên mới có lựa chọn này.</summary>
    public bool HasCodeOption => _overview?.ProgramCodeAllowed != null;

    public bool CodeAllowed
    {
        get => _overview?.ProgramCodeAllowed == true;
        set
        {
            if (_overview is { } overview && value != (overview.ProgramCodeAllowed == true))
            {
                _ = AllowCodeAsync(value);
            }
        }
    }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var engine = _engine = new ConsoleCheats(link, CacheFolder);
        var overview = await Task.Run(() => engine.OverviewAsync(ct), ct);
        ct.ThrowIfCancellationRequested();
        Take(overview);
        if (Selected is { } game)
        {
            await ReadGameAsync(game.Game.TitleId, ct);
        }

        UpdateTimer();
    }

    private void Take(CheatOverview overview)
    {
        _overview = overview;
        var link = Hub.Current?.Link;
        var before = _all;
        _all = overview.Games.Select(game =>
        {
            if (before.Find(old => old.IsOf(link, game.TitleId)) is not { } row)
            {
                return new CheatGameRow(game, link);
            }

            row.Update(game);
            return row;
        }).ToList();
        ApplyFilter();
        foreach (var gone in before.Except(_all))
        {
            gone.Leave();
        }
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsPartial));
        OnPropertyChanged(nameof(HasCodeOption));
        OnPropertyChanged(nameof(CodeAllowed));
    }

    private void ApplyFilter()
    {
        var text = Filter.Trim();
        var keep = Selected?.Game.TitleId ?? _overview?.RunningTitleId;
        _changing = true;
        Games = _all.Where(row => text.Length == 0 || row.Game.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) || row.Game.TitleId.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        Selected = Games.FirstOrDefault(row => row.Game.TitleId == keep) ?? Games.FirstOrDefault();
        _changing = false;
    }

    private bool _changing;

    protected override void Clear()
    {
        _engine = null;
        _overview = null;
        _library = null;
        _libraryRows.ForEach(row => row.Leave());
        _libraryRows = [];
        LibraryGames = [];
        Picked = null;
        IsOnline = false;
        var gone = _all;
        _all = [];
        Games = [];
        gone.ForEach(row => row.Leave());
        Selected = null;
        Detail = null;
        Cheats = [];
        Files = [];
        UpdateTimer();
    }

    [RelayCommand]
    private Task RefreshAsync() => OpenAsync();

    // ───────── Một game ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private CheatGameRow? _selected;

    partial void OnSelectedChanged(CheatGameRow? value)
    {
        if (value != null && !_changing)
        {
            _ = ReadGameAsync(value.Game.TitleId, CancellationToken.None);
        }
    }

    public bool HasSelection => Selected != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TitleText), nameof(VersionText), nameof(IsPaused), nameof(OtherText), nameof(HasOther), nameof(HasOn))]
    private CheatGameDetail? _detail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoCheats), nameof(HasToggles))]
    private IReadOnlyList<CheatRow> _cheats = [];

    [ObservableProperty] private IReadOnlyList<CheatFileRow> _files = [];

    public bool HasToggles => Cheats.Any(cheat => cheat.IsToggle);

    public bool HasNoCheats => Detail != null && Cheats.Count == 0;

    public string TitleText => Detail?.Game.Name ?? string.Empty;

    public string VersionText => Detail is { Game: { } game } ? Words.Join(game.TitleId, game.InstalledVersion.Length > 0 ? game.InstalledVersion : null) : string.Empty;

    public bool IsPaused => Detail?.Game.IsPaused == true;

    public string OtherText => Detail?.Other?.Text ?? string.Empty;

    public bool HasOther => OtherText.Length > 0;

    public bool HasOn => Detail?.Game.On > 0;

    private async Task ReadGameAsync(string titleId, CancellationToken ct)
    {
        if (_engine is not { } cheats)
        {
            return;
        }

        try
        {
            var detail = await Task.Run(() => cheats.GameAsync(titleId, ct), ct);
            // Hai máy có thể cùng có game này: câu trả lời của máy cũ không được hiện lên trang của máy mới.
            if (Selected?.Game.TitleId != titleId || cheats != _engine)
            {
                return;
            }

            Selected.Update(detail.Game);
            Show(detail);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && cheats == _engine)
            {
                Say(Hub.Describe(ex), NoticeKind.Error);
            }
        }

        UpdateTimer();
    }

    /// <summary>Cùng danh sách cheat thì cập nhật từng hàng tại chỗ, công tắc không nhấp nháy; khác thì thay cả danh sách.</summary>
    private void Show(CheatGameDetail detail)
    {
        Detail = detail;
        if (Cheats.Count == detail.Cheats.Count && Cheats.Zip(detail.Cheats).All(pair => pair.First.Cheat.Id == pair.Second.Id))
        {
            foreach (var (row, cheat) in Cheats.Zip(detail.Cheats))
            {
                row.Load(cheat);
            }
        }
        else
        {
            Cheats = detail.Cheats.Select(cheat => new CheatRow(cheat, this)).ToList();
        }

        Files = detail.Files.Select(file => new CheatFileRow(file)).ToList();
        OnPropertyChanged(nameof(HasNoCheats));
    }

    // ───────── Bật, tắt ─────────

    public Task SetAsync(CheatRow row, bool on) => ChangeAsync(row, (cheats, title, ct) => cheats.SetAsync(title, row.Cheat.Id, on, ct));

    public Task SetAutoAsync(CheatRow row, bool auto) => ChangeAsync(row, (cheats, title, ct) => cheats.SetAutoApplyAsync(title, row.Cheat.Id, auto, ct));

    [RelayCommand]
    private Task PressAsync(CheatRow? row) => row == null ? Task.CompletedTask : SetAsync(row, true);

    private async Task ChangeAsync(CheatRow row, Func<ConsoleCheats, string, CancellationToken, Task<Cheat>> change)
    {
        // Cheat đang hiện là của Detail, không phải của mục đang chọn: hai cái lệch nhau trong lúc game vừa chọn còn đang đọc.
        if (_engine is not { } cheats || Detail?.Game.TitleId is not { } titleId)
        {
            return;
        }

        Notice = string.Empty;
        try
        {
            row.Load(await Task.Run(() => change(cheats, titleId, CancellationToken.None)));
        }
        catch (Exception ex)
        {
            // Công tắc trở về đúng trạng thái trên máy.
            row.Load(row.Cheat);
            if (cheats == _engine)
            {
                Say(Hub.Describe(ex), NoticeKind.Error);
            }
        }

        await ReadGameAsync(titleId, CancellationToken.None);
    }

    [RelayCommand]
    private async Task AllOffAsync()
    {
        if (await RunAsync(string.Empty, (link, ct) => Task.Run(() => new ConsoleCheats(link, CacheFolder).AllOffAsync(ct), ct)))
        {
            await OpenAsync();
        }
    }

    [RelayCommand]
    private async Task ResumeAsync()
    {
        if (Detail?.Game.TitleId is { } titleId && await RunAsync(string.Empty, (link, ct) => Task.Run(() => new ConsoleCheats(link, CacheFolder).ResumeAsync(titleId, ct), ct)))
        {
            await ReadGameAsync(titleId, CancellationToken.None);
        }
    }

    private async Task AllowCodeAsync(bool allow)
    {
        if (!allow || await Dialogs.ConfirmAsync(Loc.T("CheatsPage.Code.Title"), Loc.T("CheatsPage.Code.Text"), Loc.T("CheatsPage.Code.Yes"), Loc.T("Common.Cancel"), destructive: true))
        {
            await RunAsync(string.Empty, async (link, ct) =>
            {
                var cheats = new ConsoleCheats(link, CacheFolder);
                await Task.Run(() => cheats.AllowProgramCodeAsync(allow, ct), ct);
                Take(await Task.Run(() => cheats.OverviewAsync(ct), ct));
                FollowSelection();
            });
        }

        OnPropertyChanged(nameof(CodeAllowed));
    }

    // ───────── Tệp ─────────

    public static bool Accepts(IReadOnlyList<string> paths) => paths.Any(IsCheatFile);

    private static bool IsCheatFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".json" or ".shn" or ".mc4" or ".xml" && !Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal);

    [RelayCommand]
    private async Task ImportAsync()
    {
        var files = await Dialogs.PickFilesAsync(Loc.T("CheatsPage.Import"), null, new FilePickerFileType(Loc.T("CheatsPage.FileFilter")) { Patterns = ["*.json", "*.shn", "*.mc4", "*.xml"] });
        await ImportFilesAsync(files);
    }

    /// <summary>Đưa tệp cheat lên PS5: của game đang chọn khi tên tệp không nói của game nào.</summary>
    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        var files = paths.Where(IsCheatFile).ToList();
        if (files.Count == 0)
        {
            return;
        }

        IsOnline = false;
        CheatImport? last = null;
        var bad = new List<string>();
        var ran = await RunAsync(string.Empty, async (link, ct) =>
        {
            var cheats = new ConsoleCheats(link, CacheFolder);
            foreach (var file in files)
            {
                try
                {
                    last = await Task.Run(() => cheats.ImportAsync(file, files.Count == 1 ? Selected?.Game.TitleId : null, ct), ct);
                }
                catch (Exception ex) when (ex is CheatException or UnauthorizedAccessException or FileNotFoundException)
                {
                    // Một tệp hỏng không được chặn các tệp còn lại, và phải nói rõ là tệp nào.
                    bad.Add(Path.GetFileName(file) + ": " + Hub.Describe(ex));
                }
            }
        });
        if (last != null)
        {
            await AfterImportAsync(last);
        }

        if (ran && bad.Count > 0)
        {
            Say(string.Join(Environment.NewLine, bad), NoticeKind.Error);
        }
    }

    private async Task AfterImportAsync(CheatImport import)
    {
        await OpenAsync();
        Selected = Games.FirstOrDefault(row => row.Game.TitleId == import.TitleId) ?? Selected;
        Say(import.FitsInstalled == false ? Loc.F("CheatsPage.Imported.Other", import.FileName, import.MadeForVersion, import.InstalledVersion) : Loc.F("CheatsPage.Imported", import.Cheats, import.FileName),
            import.FitsInstalled == false ? NoticeKind.Warning : NoticeKind.Success);
    }

    [RelayCommand]
    private async Task DeleteFileAsync(CheatFileRow? row)
    {
        if (row is { CanDelete: true } && Selected is { } game
            && await Dialogs.ConfirmAsync(Loc.F("Files.Delete.One", row.Name), Loc.Count("CheatsPage.Count", row.File.Cheats), Loc.T("Common.Delete"), Loc.T("Common.Cancel"), destructive: true)
            && await RunAsync(string.Empty, (link, ct) => Task.Run(() => new ConsoleCheats(link, CacheFolder).DeleteFileAsync(row.File, ct), ct)))
        {
            await OpenAsync();
        }
    }

    // ───────── Thư viện trên mạng ─────────

    private CheatLibrary? _library;
    private List<LibraryGameRow> _libraryRows = [];

    /// <summary>Đang xem thư viện trên mạng thay cho cheat có trên PS5.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocal))]
    private bool _isOnline;

    public bool IsLocal => !IsOnline;

    /// <summary>Chữ đang gõ: lọc ngay theo tên hoặc mã game.</summary>
    [ObservableProperty] private string _libraryFilter = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoMatch))]
    private IReadOnlyList<object> _libraryGames = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicked), nameof(PickedName), nameof(PickedInfo), nameof(PickedNote))]
    private LibraryGameRow? _picked;

    [ObservableProperty] private IReadOnlyList<OnlineCheatRow> _pickedFiles = [];

    /// <summary>"1.967 game, 11.654 tệp cheat".</summary>
    [ObservableProperty] private string _libraryCount = string.Empty;

    [ObservableProperty] private bool _isSearching;

    [ObservableProperty] private string _resultText = string.Empty;

    /// <summary>Đang lấy cheat cho mọi game đang cài.</summary>
    [ObservableProperty] private bool _isGettingAll;

    public bool HasNoMatch => _library != null && LibraryGames.Count == 0;

    public bool HasPicked => Picked != null;

    public string PickedName => Picked?.Name ?? string.Empty;

    public string PickedInfo => Picked is { Game: { } game } ? Words.Join(game.TitleId, game.InstalledVersion.Length > 0 ? game.InstalledVersion : null) : string.Empty;

    /// <summary>Game đang cài mà thư viện chưa có tệp cho đúng bản đó.</summary>
    public string? PickedNote => Picked is { Game: { InstalledVersion.Length: > 0, BestFit: null } game } ? Loc.F("CheatsPage.NoFit", game.InstalledVersion) : null;

    [RelayCommand]
    private Task OpenOnlineAsync()
    {
        IsOnline = true;
        return ReadLibraryAsync(false);
    }

    [RelayCommand]
    private void CloseOnline() => IsOnline = false;

    [RelayCommand]
    private Task RefreshLibraryAsync() => ReadLibraryAsync(true);

    private async Task ReadLibraryAsync(bool refresh)
    {
        if (_engine is not { } cheats || IsSearching)
        {
            return;
        }

        IsSearching = true;
        ResultText = string.Empty;
        try
        {
            var link = Hub.Current?.Link;
            var library = await Task.Run(async () =>
            {
                IReadOnlyList<InstalledTitle> installed = [];
                try
                {
                    installed = link == null ? [] : await new ConsoleGames(link).TitlesAsync();
                }
                catch (Exception ex) when (ex is IOException or HelperException or System.Net.Sockets.SocketException)
                {
                    // Không đọc được danh sách game của máy thì vẫn xem được thư viện, chỉ không biết game nào đang cài.
                }

                return await cheats.LibraryAsync(installed, refresh);
            });
            if (_engine != cheats)
            {
                return;
            }

            _library = library;
            var gone = _libraryRows;
            _libraryRows = library.Games.Select(game => new LibraryGameRow(game, link, _all.Any(row => row.Game.TitleId == game.TitleId && row.Game is { Files: > 0, FitsInstalled: not false }))).ToList();
            LibraryCount = Loc.F("CheatsPage.Library.Count", library.Games.Count.ToString("N0", Loc.Numbers), library.FileCount.ToString("N0", Loc.Numbers));
            ShowLibrary(Picked?.Game.TitleId ?? Selected?.Game.TitleId);
            gone.ForEach(row => row.Leave());
            ResultText = library.Unreachable.Count > 0 ? Loc.F("CheatsPage.Unreachable", string.Join(", ", library.Unreachable)) : string.Empty;
        }
        catch (Exception ex)
        {
            ResultText = Hub.Describe(ex);
        }
        finally
        {
            IsSearching = false;
        }
    }

    partial void OnLibraryFilterChanged(string value) => ShowLibrary(Picked?.Game.TitleId);

    /// <summary>Lọc theo chữ đang gõ và chia hai nhóm: game có trên PS5 này, rồi mọi game. Mỗi nhóm có một hàng tên đứng đầu.</summary>
    private void ShowLibrary(string? keep)
    {
        var words = ConsoleCheats.WordsOf(LibraryFilter);
        var rows = _libraryRows.Where(row => row.Game.Matches(words)).ToList();
        LibraryGames = rows.GroupBy(row => row.Game.IsInstalled)
            .SelectMany(group => group.Cast<object>().Prepend(new LibraryHeading(Loc.T(group.Key ? "CheatsPage.Library.Here" : "CheatsPage.Library.All")))).ToList();
        Picked = rows.FirstOrDefault(row => row.Game.TitleId == keep) ?? rows.FirstOrDefault();
    }

    partial void OnPickedChanged(LibraryGameRow? value)
    {
        PickedFiles = value?.Game.Files.Select(file => new OnlineCheatRow(file)).ToList() ?? [];
        _ = PeekFilesAsync(PickedFiles);
        // Danh sách nhớ tạm có thể chưa có cheat vừa đăng: game đang cài mà chưa có tệp hợp bản thì đọc danh sách mới một lần.
        if (value is { Game: { InstalledVersion.Length: > 0, BestFit: null } } && DateTime.UtcNow - _library?.ListedUtc > TimeSpan.FromMinutes(20))
        {
            _ = ReadLibraryAsync(true);
        }
    }

    /// <summary>Đọc tên cheat trong các tệp của game vừa chọn. Đợi một nhịp để lướt qua danh sách không kéo theo hàng loạt lượt tải.</summary>
    private async Task PeekFilesAsync(IReadOnlyList<OnlineCheatRow> rows)
    {
        await Task.Delay(300);
        if (_engine is not { } cheats)
        {
            return;
        }

        foreach (var part in rows.Take(60).Chunk(4))
        {
            if (!ReferenceEquals(rows, PickedFiles) || !IsOnline)
            {
                return;
            }

            await Task.WhenAll(part.Select(async row => row.Peek = await Task.Run(() => cheats.PeekAsync(row.File))));
        }
    }

    [RelayCommand]
    private async Task GetAsync(OnlineCheatRow? row)
    {
        CheatImport? import = null;
        if (row == null || !await RunAsync(string.Empty, async (link, ct) =>
        {
            var cheats = new ConsoleCheats(link, CacheFolder);
            import = await Task.Run(() => cheats.DownloadAsync(row.File, ct), ct);
        }))
        {
            return;
        }

        row.IsTaken = true;
        if (row.Fits && _libraryRows.Find(game => game.Game.TitleId == row.File.TitleId) is { } owner)
        {
            owner.IsHere = true;
        }

        await AfterImportAsync(import!);
    }

    private CancellationTokenSource? _gettingAll;

    /// <summary>Lấy tệp hợp bản đang cài cho mọi game trên PS5 chưa có cheat dùng được.</summary>
    [RelayCommand]
    private async Task GetAllAsync()
    {
        var wanted = _libraryRows.Where(row => row.Fits).ToList();
        if (wanted.Count == 0)
        {
            Say(Loc.T("CheatsPage.GotNone"), NoticeKind.Info);
            return;
        }

        int done = 0, failed = 0;
        using var stop = _gettingAll = new CancellationTokenSource();
        IsGettingAll = true;
        await RunAsync(string.Empty, async (link, ct) =>
        {
            var cheats = new ConsoleCheats(link, CacheFolder);
            foreach (var row in wanted)
            {
                ct.ThrowIfCancellationRequested();
                BusyText = Loc.F("CheatsPage.GettingAll", done + failed + 1, wanted.Count, row.Name);
                try
                {
                    await Task.Run(async () => await cheats.DownloadAsync(await cheats.BestFileAsync(row.Game, ct) ?? row.Game.BestFit!, ct), ct);
                    row.IsHere = true;
                    done++;
                }
                catch (Exception ex) when (ex is CheatException or HelperException)
                {
                    DebugLog.Write(row.Game.TitleId + ": " + ex);
                    failed++;
                }
            }
        }, stop.Token);
        IsGettingAll = false;
        _gettingAll = null;
        if (done > 0)
        {
            await OpenAsync();
        }

        if (done + failed > 0)
        {
            Say(failed == 0 ? Loc.F("CheatsPage.GotAll", done) : Loc.F("CheatsPage.GotAllExcept", done, failed), failed == 0 ? NoticeKind.Success : NoticeKind.Warning);
        }
    }

    [RelayCommand]
    private void StopGettingAll() => _gettingAll?.Cancel();

    // ───────── Đọc lại ─────────

    public override void OnShown()
    {
        base.OnShown();
        UpdateTimer();
    }

    public override void OnHidden()
    {
        base.OnHidden();
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (IsShown && Detail is { } detail && (detail.Game.IsRunning || detail.Cheats.Any(cheat => cheat.State == CheatState.Waiting)))
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private async Task PollAsync()
    {
        if (_reading || IsBusy || !Hub.IsActive || Selected is not { } game)
        {
            return;
        }

        _reading = true;
        try
        {
            await ReadGameAsync(game.Game.TitleId, CancellationToken.None);
        }
        finally
        {
            _reading = false;
        }
    }

    protected override void RefreshTexts()
    {
        foreach (var row in _all)
        {
            row.Update(row.Game);
        }

        if (Detail is { } detail)
        {
            Cheats = detail.Cheats.Select(cheat => new CheatRow(cheat, this)).ToList();
            Files = detail.Files.Select(file => new CheatFileRow(file)).ToList();
            OnPropertyChanged(nameof(OtherText));
        }
    }
}
