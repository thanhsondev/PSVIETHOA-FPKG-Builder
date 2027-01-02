using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một nơi để lưu bản dump: máy tính này (<paramref name="Volume"/> null) hoặc một ổ đang cắm ở PS5.</summary>
/// <param name="Free">Chỗ trống; null khi không đo được.</param>
/// <param name="Refused">Vì sao không chọn được; null khi chọn được.</param>
public sealed record DumpPlace(ConsoleVolume? Volume, long? Free, string? Refused)
{
    /// <summary>Ổ nào cũng ghi vào một thư mục cố định ngay dưới gốc: dễ tìm, và lượt sau chép tiếp được bản dở. Trang trên PS5 dùng cùng tên này.</summary>
    private const string Folder = "psviethoa-dump";

    public bool IsComputer => Volume == null;

    public bool IsUsb => Volume?.Kind == VolumeKind.Usb;

    public bool IsDrive => Volume is { Kind: not VolumeKind.Usb };

    public bool CanChoose => Refused == null;

    public string Name => Volume is { } volume ? VolumeRow.NameOf(volume) : Loc.T("Dump.Computer");

    /// <summary>Với ổ USB thì nói cả cổng: "/mnt/usb0, còn 619 GB".</summary>
    public string Detail => Refused ?? Words.Join(IsUsb ? Volume!.Path : null, Free is { } free ? Loc.F("Files.Free", Formatters.Size(free)) : null);

    /// <summary>Thư mục trên PS5 mà bản dump nằm trong đó.</summary>
    public string Root => Volume is { } volume ? DumpViewModel.DriveRoot(volume) + "/" + Folder : string.Empty;

    /// <summary>Cùng một ổ giữa hai lần đọc, dù chỗ trống đã đổi. Rút ổ này cắm ổ khác vào đúng cổng đó thì là ổ khác.</summary>
    public string Key => Volume is { } volume ? volume.Path + "|" + volume.Total.ToString(CultureInfo.InvariantCulture) : string.Empty;

    /// <summary>Tên của hàng cho trình đọc màn hình.</summary>
    public override string ToString() => Words.Join(Name, Detail);
}

/// <summary>
/// Dump một game đã cài: chọn chỗ lưu, xem trước có đủ chỗ không và firmware có giải mã được không, chạy, rồi nói được gì và thiếu gì. Một lượt một lúc, vì PS5 cũng chỉ
/// làm một lượt. Ra ổ của PS5 thì helper tự làm và cứ chạy khi ứng dụng đóng; mở lại thì theo dõi tiếp.
/// </summary>
public sealed partial class DumpViewModel : ObservableObject
{
    private static readonly TimeSpan DriveInterval = TimeSpan.FromSeconds(2.5);

    private readonly ConsoleHub _hub;
    private readonly DialogService _dialogs;
    private readonly AppSettings _settings;
    private readonly ActivityCenter _activity;

    private CancellationTokenSource? _stop;
    private CancellationTokenSource? _checking;
    private DumpCheck? _check;
    private long? _localFree;
    private bool _pickedByHand;
    private bool _toComputer;
    private bool _isFollowed;
    private bool _isStarting;
    private ActivityJob? _job;

    public DumpViewModel(ConsoleHub hub, DialogService dialogs, AppSettings settings, ActivityCenter activity)
    {
        _hub = hub;
        _dialogs = dialogs;
        _settings = settings;
        _activity = activity;
    }

    /// <summary>Mở một thư mục trên PS5 ở trang Tệp.</summary>
    public Action<string>? ShowOnConsole { get; set; }

    /// <summary>Đưa một thư mục trên máy tính sang trang Tạo gói.</summary>
    public Action<string>? Pack { get; set; }

    /// <summary>Trang Game mở tấm của lượt đang chạy, khi bấm việc này trên dải hoạt động.</summary>
    public Action? ShowSheet { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsPs4), nameof(CanDecrypt), nameof(DecryptNote))]
    private GameRow? _game;

    public string Title => Game is { } game ? Loc.F("Dump.Title", game.Name) : string.Empty;

    public bool IsPs4 => Game?.IsPs4 == true;

    // ───────── Chỗ lưu ─────────

    [ObservableProperty] private IReadOnlyList<DumpPlace> _places = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToComputer), nameof(CanStart))]
    private DumpPlace? _place;

    public bool IsToComputer => Place is { IsComputer: true };

    /// <summary>Thư mục trên máy tính; bản dump nằm trong một thư mục con mang mã game.</summary>
    public string LocalFolder => _settings.DumpFolder is { Length: > 0 } chosen ? chosen : DefaultFolder();

    private static string DefaultFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        return Directory.Exists(downloads) ? downloads : home;
    }

    /// <summary>Danh sách được thay khi ổ vừa cắm hay rút; lựa chọn lúc đó là của ứng dụng chứ không phải của người dùng.</summary>
    private bool _filling;

    partial void OnPlaceChanged(DumpPlace? oldValue, DumpPlace? newValue)
    {
        if (_filling)
        {
            return;
        }

        _pickedByHand |= newValue != null;
        _ = CheckAsync();
    }

    /// <summary>Tấm đang mở: đọc các ổ ngay, rồi cứ vài giây một lần, để ổ vừa cắm hiện ra và ổ vừa rút biến mất.</summary>
    public async Task WatchDrivesAsync(CancellationToken ct)
    {
        try
        {
            using var clock = new PeriodicTimer(DriveInterval);
            do
            {
                if (!IsRunning && !_isStarting)
                {
                    await ReadPlacesAsync(ct);
                }
            }
            while (await clock.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReadPlacesAsync(CancellationToken ct)
    {
        IReadOnlyList<ConsoleVolume> volumes;
        try
        {
            var link = await _hub.EnsureAsync(null, ct);
            volumes = await Task.Run(() => link.Client.VolumesAsync(ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mất liên lạc một nhịp: giữ danh sách đang có, nhịp sau hỏi lại.
            DebugLog.Write("Dump: " + ex.Message);
            return;
        }

        var folder = LocalFolder;
        _localFree = await Task.Run(() => DiskSpaceAdvisor.Probe(folder)?.FreeBytes, ct);
        if (!IsRunning && !_isStarting)
        {
            Fill(volumes);
        }
    }

    /// <summary>Máy tính này, rồi các ổ của PS5. Ổ cắm ngoài đứng trước: dump thường là để mang đi.</summary>
    private List<DumpPlace> PlacesOf(IReadOnlyList<ConsoleVolume> volumes) =>
    [
        new DumpPlace(null, _localFree, IsPs4 ? Loc.T("Ps5.Error.ps5_only") : null),
        .. volumes.OrderByDescending(volume => volume.Kind == VolumeKind.Usb).ThenByDescending(volume => volume.Free).Select(volume => new DumpPlace(volume, volume.Free, null)),
    ];

    private void Fill(IReadOnlyList<ConsoleVolume> volumes)
    {
        var places = PlacesOf(volumes);
        if (places.SequenceEqual(Places))
        {
            return;
        }

        var before = Places.Select(place => place.Key).ToHashSet();
        // Ổ USB vừa cắm trong lúc tấm đang mở mà người dùng chưa chọn gì: họ cắm nó vào là để dùng.
        var plugged = before.Count > 0 && !_pickedByHand ? places.FirstOrDefault(place => place.IsUsb && !before.Contains(place.Key)) : null;
        var keep = plugged ?? places.FirstOrDefault(place => Place != null && place.Key == Place.Key) ?? Best(places);
        var moved = keep?.Key != Place?.Key;
        _filling = true;
        Places = places;
        Place = keep;
        _filling = false;
        // Máy đang ghi gì đó thì chỗ trống đổi liên tục: hỏi lại ở nền, nút chính không được chớp theo.
        _ = CheckAsync(quiet: !moved && _check != null);
    }

    /// <summary>Chọn sẵn ổ USB đủ chỗ cho bản bung ra; không có thì máy tính này; game PS4 thì ổ trống nhất.</summary>
    private DumpPlace? Best(List<DumpPlace> places)
    {
        var need = (Game?.Size ?? 0) * 2;
        return places.FirstOrDefault(place => place.IsUsb && place.Free > need) ?? places.FirstOrDefault(place => place is { IsComputer: true, CanChoose: true })
            ?? places.Where(place => place.CanChoose).MaxBy(place => place.Free);
    }

    [RelayCommand]
    private async Task ChooseFolderAsync()
    {
        if (await _dialogs.PickFolderAsync(Loc.T("Dump.Where"), LocalFolder) is not { } folder)
        {
            return;
        }

        _settings.DumpFolder = folder;
        SettingsService.Save(_settings);
        OnPropertyChanged(nameof(LocalFolder));
        await ReadPlacesAsync(CancellationToken.None);
        await CheckAsync();
    }

    // ───────── Xem trước ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    private bool _isChecking;

    /// <summary>Kèm mọi DLC đã cài.</summary>
    [ObservableProperty] private bool _withAddons = true;

    /// <summary>Giải mã và ký giả tệp chạy, để bản dump đóng gói được.</summary>
    [ObservableProperty] private bool _decrypts = true;

    partial void OnWithAddonsChanged(bool value) => RaiseCheck();

    public bool HasAddons => _check is { AddonBytes: > 0 };

    public string AddonSize => Formatters.Size(_check?.AddonBytes ?? 0);

    /// <summary>FPKG không mã hoá nên không có gì để giải.</summary>
    private bool IsFake => Game?.Title.Made == PackageMake.Fake;

    public bool CanDecrypt => !IsFake && _check is { CanDecrypt: true };

    public string DecryptNote => IsFake ? Loc.T("Dump.DecryptFake") : _check is { CanDecrypt: false } check ? Loc.F("Dump.DecryptNo", check.Firmware) : Loc.T("Dump.DecryptText");

    private long Least => _check is { } check ? check.AppBytes + check.PatchBytes + (WithAddons ? check.AddonBytes : 0) : 0;

    private long? FreeHere => IsToComputer ? _localFree : _check?.FreeBytes ?? Place?.Free;

    /// <summary>Bản dở chép tiếp chỉ cần thêm phần còn thiếu, mà phần đó là bao nhiêu thì máy tự biết.</summary>
    private bool IsTight => _check is { Found: not DumpFound.Unfinished } && FreeHere is { } free && free < Least;

    /// <summary>"Ít nhất 58 GB. Bung ra, game có thể chiếm gấp đôi."</summary>
    public string SizeText => Least > 0 ? Loc.F("Dump.Size", Formatters.Size(Least)) : string.Empty;

    /// <summary>Điều cần biết về chỗ đang chọn: không đủ chỗ, có bản dở, đã có bản xong, hoặc lỗi.</summary>
    public string PlaceNote => _checkError.Length > 0 ? _checkError
        : IsTight ? Loc.F("Dump.Short", Formatters.Size(Least - FreeHere!.Value))
        : _check?.Found switch { DumpFound.Unfinished => Loc.T("Dump.FoundPart"), DumpFound.Done => Loc.T("Dump.FoundDone"), _ => string.Empty };

    public bool HasPlaceNote => PlaceNote.Length > 0;

    public Controls.NoticeKind PlaceNoteKind => _check is { Found: DumpFound.Unfinished } && _checkError.Length == 0 ? Controls.NoticeKind.Info : Controls.NoticeKind.Warning;

    private string _checkError = string.Empty;

    public bool CanStart => !IsRunning && !IsChecking && Place is { CanChoose: true } && _check is { Found: not DumpFound.Done } && _checkError.Length == 0 && !IsTight;

    private string StartText => Loc.T(_check?.Found == DumpFound.Unfinished ? "Dump.GoOn" : "Dump.Start");

    /// <summary>Hỏi máy về chỗ đang chọn. Chọn chỗ khác trong lúc hỏi thì bỏ câu trả lời cũ.</summary>
    /// <param name="quiet">Vẫn là chỗ đó, chỉ xem lại: câu trả lời đang có còn dùng được tới khi có câu mới.</param>
    private async Task CheckAsync(bool quiet = false)
    {
        _checking?.Cancel();
        if (Game is not { } game || Place is not { } place || IsRunning)
        {
            return;
        }

        var turn = _checking = new CancellationTokenSource();
        IsChecking = !quiet || IsChecking;
        if (!quiet)
        {
            // Cỡ của game không đổi theo chỗ lưu; còn bản dở, chỗ trống và lỗi là của chỗ trước.
            _check = _check is { } last ? last with { FreeBytes = null, Found = DumpFound.None } : null;
            _checkError = string.Empty;
            RaiseCheck();
        }

        try
        {
            var link = await _hub.EnsureAsync(null, turn.Token);
            var folder = LocalFolder;
            var check = await Task.Run(async () =>
            {
                var answer = await new ConsoleDump(link).CheckAsync(game.TitleId, place.IsComputer ? null : place.Root, turn.Token);
                return place.IsComputer ? answer with { Found = ConsoleDump.FoundAt(folder, game.TitleId) } : answer;
            }, turn.Token);
            if (turn.IsCancellationRequested)
            {
                return;
            }

            _check = check;
            _checkError = string.Empty;
        }
        catch (OperationCanceledException) when (turn.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (turn.IsCancellationRequested)
            {
                return;
            }

            DebugLog.Write("Dump: " + ex.Message);
            _checkError = _hub.Describe(ex);
        }

        IsChecking = false;
        RaiseCheck();
    }

    private void RaiseCheck()
    {
        foreach (var name in new[] { nameof(HasAddons), nameof(AddonSize), nameof(CanDecrypt), nameof(DecryptNote), nameof(SizeText), nameof(PlaceNote), nameof(HasPlaceNote), nameof(PlaceNoteKind), nameof(CanStart), nameof(MainText), nameof(Caption) })
        {
            OnPropertyChanged(name);
        }
    }

    // ───────── Chạy ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(Caption), nameof(Note), nameof(RunNote), nameof(PlacesFade), nameof(ShowsOptions))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDone), nameof(Caption), nameof(Note), nameof(MainText), nameof(CanPack), nameof(ResultSize), nameof(ResultIsOnConsole))]
    private DumpResult? _result;

    /// <summary>Lượt vừa rồi hỏng hoặc bị dừng: câu nói vì sao.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption), nameof(HasFailure), nameof(IsFailed))]
    private string _failure = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption), nameof(IsFailed), nameof(FailureKind))]
    private bool _isStopped;

    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _line = string.Empty;
    [ObservableProperty] private string _amount = string.Empty;
    [ObservableProperty] private string _left = string.Empty;

    public bool HasFailure => Failure.Length > 0;

    /// <summary>Hỏng thật, không phải người dùng bấm dừng.</summary>
    public bool IsFailed => HasFailure && !IsStopped;

    public Controls.NoticeKind FailureKind => IsStopped ? Controls.NoticeKind.Info : Controls.NoticeKind.Error;

    /// <summary>Chữ trên nút chính; xong rồi thì không còn nút này.</summary>
    public string MainText => IsDone ? string.Empty : StartText;

    public bool IsDone => Result != null;

    /// <summary>Theo dõi một lượt không bắt đầu từ đây thì không biết nó chạy với lựa chọn nào: không bày ra.</summary>
    public bool ShowsOptions => !(IsRunning && _isFollowed);

    /// <summary>Bản dump vừa xong nằm trên một ổ của PS5.</summary>
    public bool ResultIsOnConsole => IsDone && !_toComputer;

    /// <summary>Câu dưới hộp game: ước lượng, hoặc lượt vừa rồi ra sao.</summary>
    public string Caption => IsDone ? Loc.T("Dump.Done") : IsStopped ? Loc.T("Dump.Stopped") : HasFailure ? Loc.T("Dump.Failed") : SizeText;

    public string Note => IsDone || IsRunning ? string.Empty : Loc.T("Dump.Open");

    /// <summary>Đang chạy thì lời dặn giữ game mở vẫn phải ở trước mắt.</summary>
    public string RunNote => IsRunning ? Loc.T("Dump.Open") : string.Empty;

    public double PlacesFade => IsRunning ? 0.5 : 1;

    /// <summary>Mở tấm cho một game. Đang dump dở một game thì tấm vẫn nói về lượt đó.</summary>
    public void Prepare(GameRow game)
    {
        if (IsRunning || _isStarting)
        {
            return;
        }

        _checking?.Cancel();
        Game = game;
        Result = null;
        Failure = string.Empty;
        IsStopped = false;
        _check = null;
        _checkError = string.Empty;
        _pickedByHand = false;
        _filling = true;
        Places = [];
        Place = null;
        _filling = false;
        WithAddons = Decrypts = true;
        RaiseCheck();
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (!CanStart || Game is not { } game || Place is not { } place || _check is not { } check)
        {
            return;
        }

        ConsoleLink link;
        _isStarting = true;
        try
        {
            link = await _hub.EnsureAsync();
            if (!await CloseOtherGameAsync(link, game))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            Failure = _hub.Describe(ex);
            return;
        }
        finally
        {
            _isStarting = false;
        }

        var options = new DumpOptions(WithAddons && check.AddonBytes > 0, Decrypts && CanDecrypt);
        var folder = LocalFolder;
        _toComputer = place.IsComputer;
        _isFollowed = false;
        await RunAsync(game, (report, ct) => place.IsComputer
            ? new ConsoleDump(link).ToComputerAsync(game.TitleId, folder, options, report, ct)
            : new ConsoleDump(link).ToConsoleAsync(game.TitleId, place.Root, options, report, ct));
    }

    /// <summary>Đang chạy game khác thì hỏi rồi đóng nó: PS5 chỉ mở được một game.</summary>
    private async Task<bool> CloseOtherGameAsync(ConsoleLink link, GameRow game)
    {
        var info = await Task.Run(() => link.Client.InfoAsync());
        if (!info.IsGameRunning || info.RunningTitleId == game.TitleId)
        {
            return true;
        }

        if (!await _dialogs.ConfirmAsync(Loc.F("GamesPage.Switch.Title", info.RunningName, game.Name), Loc.T("Console.CloseGame.Text"), Loc.T("GamesPage.Switch.Yes"), Loc.T("Common.Cancel"), destructive: true))
        {
            return false;
        }

        await Task.Run(() => link.Client.CloseGameAsync());
        return true;
    }

    private readonly HashSet<ConsoleLink> _asked = [];

    /// <summary>Vừa nối được một PS5: lần đầu trong phiên này thì hỏi xem nó có đang dump dở không.</summary>
    public void OnConnected(ConsoleLink link)
    {
        if (_asked.Add(link))
        {
            _ = FollowAsync(link);
        }
    }

    /// <summary>Helper đang dump mà ứng dụng vừa mở (hoặc điện thoại vừa bắt đầu): theo dõi tiếp lượt đó.</summary>
    public async Task FollowAsync(ConsoleLink link)
    {
        if (IsRunning || _isStarting)
        {
            return;
        }

        GameRow? game;
        string folder;
        IReadOnlyList<ConsoleVolume> volumes;
        try
        {
            if (await Task.Run(() => new ConsoleDump(link).RunningAsync()) is not { } running)
            {
                return;
            }

            folder = running.Folder + "/";
            volumes = await Task.Run(() => link.Client.VolumesAsync());
            var games = GameShelf.Last(link) ?? await GameShelf.LoadAsync(link, CancellationToken.None);
            game = games.Find(row => row.TitleId == running.TitleId);
        }
        catch (Exception ex)
        {
            // Helper cũ chưa biết lệnh này, hoặc vừa mất liên lạc: không có gì để theo dõi.
            DebugLog.Write("Dump: " + ex.Message);
            return;
        }

        if (game == null || IsRunning || _isStarting)
        {
            return;
        }

        Prepare(game);
        // Nơi lưu là nơi lượt đó đang ghi: dừng nó rồi thì "Dump tiếp" phải chép tiếp đúng ở đó.
        _filling = true;
        Places = PlacesOf(volumes);
        Place = Places.Where(place => !place.IsComputer).FirstOrDefault(place => folder.StartsWith(DriveRoot(place.Volume!) + "/", StringComparison.Ordinal));
        _filling = false;
        _pickedByHand = true;
        _toComputer = false;
        _isFollowed = true;
        await RunAsync(game, async (report, ct) => await new ConsoleDump(link).ResumeWatchingAsync(report, ct) ?? throw new OperationCanceledException());
    }

    private async Task RunAsync(GameRow game, Func<IProgress<DumpProgress>, CancellationToken, Task<DumpResult>> work)
    {
        var stop = _stop = new CancellationTokenSource();
        _checking?.Cancel();
        IsChecking = false;
        Result = null;
        Failure = string.Empty;
        IsStopped = false;
        Percent = 0;
        Amount = Left = string.Empty;
        Line = Loc.T("Dump.Phase.Starting");
        var job = _job = new ActivityJob(AppPage.Games, Loc.F("Dump.Job", game.Name), AskToStop) { Game = game.Name, Cover = game.Cover, Platform = game.IsPs4 ? "PS4" : "PS5", Detail = Line, Verb = Loc.T("Activity.Verb.Dump"), Open = () => ShowSheet?.Invoke() };
        _activity.Add(job);
        IsRunning = true;
        try
        {
            using var awake = SleepInhibitor.TryAcquire();
            var report = new Progress<DumpProgress>(progress => Report(job, progress));
            var result = await Task.Run(() => work(report, stop.Token), stop.Token);
            Percent = job.Percent is { } ? 100 : Percent;
            job.Percent = 100;
            job.Detail = Words.Join(Loc.Count("Files.Job.Done", result.Files), Formatters.Size(result.Bytes));
            job.State = ActivityState.Done;
            job.Write(Loc.F("Dump.Log", game.Name, PlaceOf(result.Path), result.Files.ToString("N0", Loc.Numbers), Formatters.Size(result.Bytes)));
            Facts = FactsOf(result);
            Result = result;
        }
        catch (OperationCanceledException)
        {
            IsStopped = true;
            Failure = Loc.T("Dump.StoppedText");
            job.Detail = Loc.T("Activity.Stopped");
            job.State = ActivityState.Stopped;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Dump: " + ex);
            Failure = Describe(ex);
            job.Problems = [new DialogRow(job.Name, Failure)];
            job.Detail = Failure;
            job.State = ActivityState.Problems;
        }
        finally
        {
            IsRunning = false;
            _job = null;
        }

        if (!IsDone)
        {
            // Phần đã chép còn đó: nút chính giờ là "Dump tiếp".
            await CheckAsync();
        }
    }

    /// <summary>Hết chỗ giữa chừng thì câu lỗi nói còn thiếu bao nhiêu, thay cho hai con số thô của helper.</summary>
    private string Describe(Exception ex) =>
        ex is HelperException { Code: "no_space" } full && full.Detail.Split(' ') is [var need, var free] && long.TryParse(need, NumberStyles.None, CultureInfo.InvariantCulture, out var wanted)
        && long.TryParse(free, NumberStyles.None, CultureInfo.InvariantCulture, out var have) && wanted > have
            ? Loc.F("Dump.Short", Formatters.Size(wanted - have))
            : _hub.Describe(ex);

    private void Report(ActivityJob job, DumpProgress p)
    {
        if (!IsRunning || job != _job)
        {
            return;
        }

        var phase = Loc.T("Dump.Phase." + PhaseKey(p.Phase));
        job.Cover ??= Game?.Cover;
        Percent = p.TotalBytes > 0 ? Math.Clamp(p.Bytes * 100.0 / p.TotalBytes, 0, 100) : 0;
        Line = Words.Join(phase, p.BytesPerSecond > 0 ? Formatters.Rate(p.BytesPerSecond) : null);
        Amount = p.TotalBytes > 0 ? Formatters.Size(p.Bytes) + " / " + Formatters.Size(p.TotalBytes) : string.Empty;
        Left = Words.Left(p.Left);
        job.Percent = p.TotalBytes > 0 ? Percent : null;
        job.Detail = Words.Join(p.TotalBytes > 0 ? Percent.ToString("0", CultureInfo.InvariantCulture) + "%" : phase, p.BytesPerSecond > 0 ? Formatters.Rate(p.BytesPerSecond) : null, Left);
        job.Write(p.Current);
    }

    private static string PhaseKey(string phase) => phase switch
    {
        "starting" => "Starting",
        "counting" => "Counting",
        "clearing" => "Clearing",
        "resuming" => "Resuming",
        "package" => "Package",
        "extras" => "Extras",
        "decrypting" => "Decrypting",
        "dlc" => "Dlc",
        "downloading" => "Downloading",
        _ => "Copying",
    };

    /// <summary>Nút dừng trên dải hoạt động: bấm hai lần cũng chỉ hỏi một câu.</summary>
    private void AskToStop()
    {
        if (StopCommand.CanExecute(null))
        {
            StopCommand.Execute(null);
        }
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        if (IsRunning && Game is { } game && await _dialogs.ConfirmAsync(Loc.F("Dump.StopAsk", game.Name), Loc.T("Dump.StoppedText"), Loc.T("Common.Stop"), Loc.T("Common.Cancel"), destructive: true))
        {
            _stop?.Cancel();
        }
    }

    /// <summary>Đóng ứng dụng: bản đang kéo về máy tính phải dừng, còn bản PS5 tự chép ra ổ của nó thì cứ chạy tiếp.</summary>
    public void Shutdown()
    {
        if (IsRunning && _toComputer)
        {
            _stop?.Cancel();
        }
    }

    /// <summary>Đóng ứng dụng có cắt ngang lượt này không.</summary>
    public bool EndsWithApp => IsRunning && _toComputer;

    public bool IsJob(ActivityJob job) => job == _job;

    // ───────── Xong ─────────

    /// <summary>Được gì, thiếu gì, nằm ở đâu.</summary>
    [ObservableProperty] private IReadOnlyList<string> _facts = [];

    public string ResultSize => Result is { } result ? Formatters.Size(result.Bytes) : string.Empty;

    private string PlaceOf(string path) => _toComputer ? path : VolumeOf(path) is { } volume ? Words.Join(VolumeRow.NameOf(volume), path) : path;

    private ConsoleVolume? VolumeOf(string path) => Places.Select(place => place.Volume).OfType<ConsoleVolume>().FirstOrDefault(volume => path.StartsWith(DriveRoot(volume) + "/", StringComparison.Ordinal));

    /// <summary>Thư mục trên cùng của một ổ mà người dùng ghi vào được.</summary>
    internal static string DriveRoot(ConsoleVolume volume) => volume.Kind == VolumeKind.Internal ? "/data" : volume.Path.TrimEnd('/');

    /// <summary>Tệp chạy vẫn còn mã hoá: bản này chỉ để giữ.</summary>
    private bool IsLocked(DumpResult result) => result.DecryptFailed == 0 && (result.DecryptSkipped || (result.Decrypted == 0 && Game?.Title.Made == PackageMake.Retail));

    private List<string> FactsOf(DumpResult result)
    {
        var facts = new List<string> { Loc.F("Dump.DoneText", result.Files.ToString("N0", Loc.Numbers), Formatters.Size(result.Bytes), PlaceOf(result.Path)) };
        if (result.Decrypted > 0)
        {
            facts.Add(Loc.F("Dump.DoneDecrypted", result.Decrypted));
        }

        if (result.DecryptFailed > 0)
        {
            facts.Add(Loc.F("Dump.DoneFailed", result.DecryptFailed));
        }
        else if (IsLocked(result))
        {
            facts.Add(Loc.T("Dump.DoneLocked"));
        }

        if (result.Missing > 0)
        {
            facts.Add(Loc.F("Dump.DoneMissing", result.Missing.ToString("N0", Loc.Numbers)));
        }

        return facts;
    }

    /// <summary>Bản dump nằm trên máy tính và tệp chạy đã giải mã: đóng gói được ngay.</summary>
    public bool CanPack => Result is { DecryptFailed: 0 } result && _toComputer && !IsPs4 && !IsLocked(result);

    [RelayCommand]
    private async Task ShowResultAsync()
    {
        if (Result is not { } result)
        {
            return;
        }

        if (_toComputer)
        {
            await _dialogs.OpenFolderAsync(result.Path);
        }
        else
        {
            ShowOnConsole?.Invoke(Files.FilePaths.Parent(result.Path));
        }
    }

    [RelayCommand]
    private void PackResult()
    {
        if (CanPack)
        {
            Pack?.Invoke(Result!.Path);
        }
    }

    public void RefreshTexts()
    {
        Places = Places.Select(place => place.IsComputer && place.Refused != null ? place with { Refused = Loc.T("Ps5.Error.ps5_only") } : place with { }).ToList();
        if (Result is { } result)
        {
            Facts = FactsOf(result);
        }

        OnPropertyChanged(string.Empty);
    }
}
