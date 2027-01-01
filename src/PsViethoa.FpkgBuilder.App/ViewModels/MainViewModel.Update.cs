using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Việc cập nhật đang ở bước nào: quyết định dòng chữ cạnh logo và nút chính của tấm Phiên bản.</summary>
public enum UpdateStep
{
    None,

    /// <summary>Có bản mới, chưa tải.</summary>
    Available,
    Downloading,

    /// <summary>Đang giải nén, kiểm chữ ký và cho bản mới chạy thử.</summary>
    Checking,

    /// <summary>Đã sẵn sàng, chờ khởi động lại.</summary>
    Ready,

    /// <summary>Đã giao cho tiến trình cài, ứng dụng sắp đóng.</summary>
    Installing,

    /// <summary>Lần mở đầu tiên sau khi cập nhật xong.</summary>
    Updated,
}

/// <summary>Kiểm tra bản mới và tự cập nhật (phần tải, kiểm tra và thay tệp nằm ở <see cref="AppUpdater"/>).</summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Thử trọn vòng cập nhật mà không cần phát hành: PSVIETHOA_UPDATE_API=http://127.0.0.1:&lt;cổng&gt;/latest.json, JSON cùng dạng với GitHub và
    /// tệp tải nằm trên cùng máy chủ đó. Chỉ nhận địa chỉ của chính máy này; không đặt thì luôn là GitHub.
    /// </summary>
    private static readonly Uri? UpdateTestFeed =
        Uri.TryCreate(Environment.GetEnvironmentVariable("PSVIETHOA_UPDATE_API"), UriKind.Absolute, out var feed) &&
        feed.IsLoopback && (feed.Scheme == Uri.UriSchemeHttp || feed.Scheme == Uri.UriSchemeHttps) ? feed : null;

    /// <summary>PSVIETHOA_UPDATE_NOW=1 kèm PSVIETHOA_UPDATE_API: cập nhật ngay, không hỏi (kiểm thử tự động).</summary>
    private static readonly bool UpdateWithoutAsking = UpdateTestFeed != null && Environment.GetEnvironmentVariable("PSVIETHOA_UPDATE_NOW") == "1";

    private static readonly UpdaterOptions UpdateOptions = UpdateTestFeed == null
        ? UpdaterOptions.Default
        : new UpdaterOptions { AllowUrl = url => url.IsLoopback && url.Port == UpdateTestFeed.Port };

    /// <summary>Thư mục trạng thái của bộ cập nhật; đi theo thư mục cài đặt riêng khi chạy thử (PSVIETHOA_FPKG_SETTINGS).</summary>
    private static string UpdateFolder => Environment.GetEnvironmentVariable("PSVIETHOA_FPKG_SETTINGS") is { Length: > 0 }
        ? Path.Combine(SettingsService.Directory, "updates")
        : AppUpdater.DefaultFolder();

    private const long BytesPerMegabyte = 1024 * 1024;

    [ObservableProperty] private string _updateLabel = string.Empty;
    [ObservableProperty] private bool _isCheckingUpdate;
    [ObservableProperty] private bool _checkUpdatesOnStartup = true;
    [ObservableProperty] private bool _autoInstallUpdates;
    [ObservableProperty] private UpdateStep _updateStep;

    /// <summary>Phiên bản mới nhất GitHub vừa trả lời; trống khi chưa hỏi được.</summary>
    [ObservableProperty] private string _latestVersion = string.Empty;

    /// <summary>Vì sao lần hỏi gần nhất không có câu trả lời.</summary>
    [ObservableProperty] private string _updateProblem = string.Empty;

    private UpdateInfo? _updateInfo;
    private UpdateLayout? _updateLayout;
    private UpdateProgress? _updateProgress;
    private StagedUpdate? _stagedUpdate;
    private UpdateLock? _updateLock;
    private CancellationTokenSource? _updateCancellation;
    private Task? _updateWork;

    /// <summary>Câu đầy đủ trong tấm Phiên bản: "Có bản mới v4.1.0", "Đang tải 42% · 92 / 209 MB", "Khởi động lại để cài v3.5.0"…</summary>
    public string UpdateBannerText => UpdateStep switch
    {
        UpdateStep.Downloading => Loc.F("Updater.Badge.Downloading", (int)(_updateProgress?.Percent ?? 0),
            (_updateProgress?.Received ?? 0) / BytesPerMegabyte, (_updateInfo?.AssetSize ?? 0) / BytesPerMegabyte),
        UpdateStep.Checking => Loc.F("Updater.Badge.Checking", UpdateLabel),
        UpdateStep.Ready => Loc.F("Updater.Badge.Ready", UpdateLabel),
        UpdateStep.Installing => Loc.F("Updater.Badge.Installing", UpdateLabel),
        UpdateStep.Updated => Loc.F("Updater.Badge.Updated", UpdateLabel),
        _ => Loc.F("Update.Banner", UpdateLabel),
    };

    /// <summary>Còn việc đang chạy ở bất kỳ trang nào (tạo gói, hàng chờ, truyền tệp, cài driver…): không khởi động lại để cập nhật lúc này.</summary>
    private bool HasRunningJob =>
        HasRunningBuild || IsInstallingDokan || Queue.IsBusy || Extraction.IsBusy || Ps4.IsBusy || Zstd.IsBusy ||
        Ftp.IsBusy || Ftp.RemoteLoading || RemotePkg.IsBusy || Save.IsBusy || HasActivity || RunningWork().Count > 0;

    partial void OnUpdateLabelChanged(string value) => NotifyUpdateBadge();

    partial void OnUpdateStepChanged(UpdateStep value) => NotifyUpdateBadge();

    partial void OnIsCheckingUpdateChanged(bool value) => NotifyUpdateBadge();

    partial void OnLatestVersionChanged(string value) => NotifyUpdateBadge();

    partial void OnUpdateProblemChanged(string value) => NotifyUpdateBadge();

    partial void OnCheckUpdatesOnStartupChanged(bool value) => _settings.CheckUpdatesOnStartup = value;

    partial void OnAutoInstallUpdatesChanged(bool value) => _settings.AutoInstallUpdates = value;

    private void NotifyUpdateBadge()
    {
        OnPropertyChanged(nameof(UpdateBannerText));
        NotifyVersions();
    }

    // ===================== Lúc khởi động =====================

    /// <summary>Báo kết quả lần cập nhật trước, rồi kiểm tra bản mới (nếu bật).</summary>
    private void StartupUpdateCheck()
    {
        Loc.Current.LanguageChanged += (_, _) => NotifyUpdateBadge();
        WatchVersions();
        _dialogs.Owner.Closed += (_, _) => DropUnfinishedUpdate();
        _ = StartupUpdateAsync();
    }

    private async Task StartupUpdateAsync()
    {
        // Vừa báo "chưa cài được" kèm đường tới trang tải thì đừng hỏi thêm lần nữa: dòng chữ cạnh logo là đủ.
        var failed = await ReportLastUpdateAsync();
        if (CheckUpdatesOnStartup)
        {
            await CheckUpdatesCoreAsync(manual: false, quiet: failed);
        }
    }

    /// <summary>True khi lần cập nhật trước hỏng (đã báo cho người dùng).</summary>
    private async Task<bool> ReportLastUpdateAsync()
    {
        var folder = UpdateFolder;
        var result = await Task.Run(() => AppUpdater.TakeLastResult(folder, AppInfo.Version));

        // Bản cũ chỉ bị xoá khi ứng dụng đã mở được một lúc: bản mới mà văng ngay lúc mở thì bản cũ vẫn còn trên đĩa.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            AppUpdater.CleanUp(folder, AppInfo.Version);
        });

        if (result == null)
        {
            return false;
        }

        if (result.Success)
        {
            UpdateLabel = "v" + result.ToVersion;
            UpdateStep = UpdateStep.Updated;
            Log(LogLevel.Success, Loc.F("Updater.Log.Updated", result.FromVersion, result.ToVersion));
            return false;
        }

        var reason = Loc.F("Updater.Result." + result.Outcome, result.Detail ?? string.Empty);
        if (result.KeptFolder != null)
        {
            reason += " " + Loc.F("Updater.Result.Kept", result.KeptFolder);
        }

        // Tự cập nhật hỏng ở bước thay tệp thì lần mở này (và các lần sau) hỏi trước, không tự làm lại.
        _settings.AutoUpdateFailedVersion = result.ToVersion;
        await WindowShownAsync();
        await OfferReleasePageAsync(result.ToVersion, UpdateChecker.ReleasesPage, reason);
        return true;
    }

    /// <summary>Hộp thoại cần cửa sổ chính đã hiện; hàm khởi tạo chạy trước lúc đó.</summary>
    private async Task WindowShownAsync()
    {
        var owner = _dialogs.Owner;
        if (owner.IsVisible)
        {
            return;
        }

        var shown = new TaskCompletionSource();
        owner.Opened += (_, _) => shown.TrySetResult();
        await shown.Task;
    }

    // ===================== Kiểm tra, hỏi =====================

    /// <summary>Hàng "Kiểm tra bản mới" trong Cài đặt: hỏi GitHub Releases và báo kết quả bằng hộp thoại.</summary>
    [RelayCommand]
    private Task CheckUpdateAsync() => CheckUpdatesCoreAsync(manual: true);

    /// <summary>Nút chính của tấm Phiên bản: huỷ khi đang tải, khởi động lại khi đã sẵn sàng, còn lại thì hỏi cập nhật.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenUpdateAsync()
    {
        switch (UpdateStep)
        {
            case UpdateStep.Downloading or UpdateStep.Checking:
                _updateCancellation?.Cancel();
                break;
            case UpdateStep.Ready:
                await InstallReadyUpdateAsync(ask: true);
                break;
            case UpdateStep.Available when _updateInfo is { } info && _updateLayout is { } layout:
                if (await AskUpdateAsync(info, layout))
                {
                    await PrepareUpdateAsync(info, layout, automatic: false);
                }

                break;
        }
    }

    /// <param name="quiet">Chỉ hiện cạnh logo và trong tấm Phiên bản, không hỏi và không tự tải.</param>
    private async Task CheckUpdatesCoreAsync(bool manual, bool quiet = false)
    {
        if (IsCheckingUpdate || UpdateStep is UpdateStep.Downloading or UpdateStep.Checking or UpdateStep.Installing)
        {
            return;
        }

        if (UpdateStep == UpdateStep.Ready)
        {
            await InstallReadyUpdateAsync(ask: true);
            return;
        }

        UpdateInfo info;
        UpdateLayout layout;
        bool automatic, update;
        UpdateProblem = string.Empty;
        IsCheckingUpdate = true;
        try
        {
            info = await UpdateChecker.CheckAsync(AppInfo.Version, UpdateChecker.PlatformAssetHint(), CancellationToken.None, UpdateChecker.PreferredAssetToken(), UpdateTestFeed?.AbsoluteUri);
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            LatestVersion = info.LatestVersion;
            if (!info.IsNewer)
            {
                if (UpdateStep != UpdateStep.Updated)
                {
                    UpdateStep = UpdateStep.None;
                }

                IsCheckingUpdate = false;
                if (manual)
                {
                    await _dialogs.ShowInfoAsync(Loc.T("Update.Title"), Loc.F("Update.UpToDate", AppInfo.Version, info.LatestVersion));
                }

                return;
            }

            layout = await Task.Run(AppUpdater.Detect);
            _updateInfo = info;
            _updateLayout = layout;
            UpdateLabel = "v" + info.LatestVersion;
            UpdateStep = UpdateStep.Available;
            Log(LogLevel.Info, Loc.F("Update.LogAvailable", info.LatestVersion, AppInfo.Version, info.ReleaseUrl));

            if (quiet)
            {
                return;
            }

            var installable = AppUpdater.InstallProblem(layout, info) == null;
            automatic = installable && !manual && AutoInstallUpdates && _settings.AutoUpdateFailedVersion != info.LatestVersion;

            // Luôn hỏi mỗi lần mở ứng dụng khi còn bản mới (theo yêu cầu của chủ dự án); "Để sau" chỉ đóng hộp thoại.
            await WindowShownAsync();
            update = automatic || (installable && UpdateWithoutAsking) || await AskUpdateAsync(info, layout);
        }
        catch (Exception ex)
        {
            // Không biết chắc bản mới nhất là bản nào thì không ghi số cũ.
            LatestVersion = string.Empty;
            UpdateProblem = ex.Message;
            IsCheckingUpdate = false;
            if (manual)
            {
                await _dialogs.ShowErrorAsync(Loc.T("Update.Title"), Loc.F("Update.Failed", ex.Message));
            }
            else
            {
                DebugLog.Write("Update check failed: " + ex.Message);
            }

            return;
        }
        finally
        {
            IsCheckingUpdate = false;
        }

        if (update)
        {
            await PrepareUpdateAsync(info, layout, automatic);
        }
    }

    /// <summary>"Cập nhật ngay" hay "Để sau"; bản không tự cài được thì nói lý do và hỏi mở trang tải. True = tải và cài.</summary>
    private async Task<bool> AskUpdateAsync(UpdateInfo info, UpdateLayout layout)
    {
        if (AppUpdater.InstallProblem(layout, info) is { } problem)
        {
            if (await _dialogs.ConfirmAsync(Loc.T("Update.Title"), Loc.F("Updater.Ask.Manual", info.LatestVersion, AppInfo.Version, problem), Loc.T("Updater.Ask.OpenPage"), Loc.T("Update.Later")))
            {
                await OpenPageAsync(info.ReleaseUrl);
            }

            return false;
        }

        return await _dialogs.ConfirmAsync(
            Loc.T("Update.Title"),
            Loc.F("Updater.Ask.Body", info.LatestVersion, AppInfo.Version, info.AssetName, Formatters.Size(info.AssetSize)),
            Loc.T("Updater.Ask.Now"),
            Loc.T("Update.Later"));
    }

    // ===================== Tải, kiểm tra, cài =====================

    /// <summary>Tải và chuẩn bị bản mới (cạnh logo hiện tiến độ, bấm vào để huỷ), xong thì khởi động lại để cài.</summary>
    /// <param name="automatic">Tự tải theo tuỳ chọn, người dùng chưa đồng ý gì: phải hỏi trước khi khởi động lại.</param>
    private async Task PrepareUpdateAsync(UpdateInfo info, UpdateLayout layout, bool automatic)
    {
        var folder = UpdateFolder;
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _updateCancellation = cancellation;
        _updateProgress = null;
        UpdateStep = UpdateStep.Downloading;
        try
        {
            _updateLock ??= AppUpdater.TryLock(folder) ?? throw new UpdateException(UpdateFailure.OtherInstance, Loc.T("Updater.Error.OtherUpdate"));
            var progress = new Progress<UpdateProgress>(value =>
            {
                _updateProgress = value;
                NotifyUpdateBadge();
            });
            var download = Task.Run(() => AppUpdater.DownloadAsync(info, folder, progress, token, UpdateOptions));
            _updateWork = download;
            var archive = await download;
            UpdateStep = UpdateStep.Checking;
            var stage = Task.Run(() => AppUpdater.StageAsync(layout, info, archive, folder, AppInfo.Version, token, UpdateOptions));
            _updateWork = stage;
            _stagedUpdate = await stage;
            UpdateStep = UpdateStep.Ready;
            Log(LogLevel.Info, Loc.F("Updater.Log.Ready", info.LatestVersion));
        }
        catch (Exception ex)
        {
            _updateLock?.Dispose();
            _updateLock = null;
            UpdateStep = UpdateStep.Available;
            if (ex is OperationCanceledException)
            {
                Log(LogLevel.Info, Loc.F("Updater.Log.Canceled", info.LatestVersion));
                return;
            }

            // Đứt mạng hay có cửa sổ khác đang cập nhật thì lần mở sau cứ tự tải tiếp; lỗi khác sẽ lặp lại y như vậy.
            if (automatic && ex is not UpdateException { Reason: UpdateFailure.Network or UpdateFailure.OtherInstance })
            {
                _settings.AutoUpdateFailedVersion = info.LatestVersion;
            }

            await OfferReleasePageAsync(info.LatestVersion, info.ReleaseUrl, ex.Message);
            return;
        }
        finally
        {
            _updateCancellation = null;
        }

        // Tự tải trong lúc người dùng đang tạo gói: để dòng chữ cạnh logo báo là đủ, không chen hộp thoại vào giữa.
        if (!automatic || !HasRunningJob)
        {
            await InstallReadyUpdateAsync(ask: automatic && !UpdateWithoutAsking);
        }
    }

    /// <summary>Giao cho tiến trình cài rồi đóng ứng dụng. Còn việc đang chạy thì chỉ nhắc, không bao giờ cắt ngang.</summary>
    private async Task InstallReadyUpdateAsync(bool ask)
    {
        if (_stagedUpdate is not { } staged)
        {
            return;
        }

        if (!HasRunningJob && ask &&
            !await _dialogs.ConfirmAsync(Loc.T("Update.Title"), Loc.F("Updater.Ready.Body", staged.ToVersion), Loc.T("Updater.Ready.Restart"), Loc.T("Update.Later")))
        {
            return;
        }

        if (HasRunningJob)
        {
            await ShowUpdateWaitsAsync(staged);
            return;
        }

        UpdateStep = UpdateStep.Installing;
        try
        {
            using var handoff = await Task.Run(() => AppUpdater.LaunchInstallerAsync(staged, UpdateFolder, CancellationToken.None, UpdateOptions));
            if (HasRunningJob)
            {
                // Người dùng vừa bắt đầu một việc trong lúc tiến trình cài khởi động: rút lại, nó chưa đụng tới gì.
                handoff.Cancel();
                UpdateStep = UpdateStep.Ready;
                await ShowUpdateWaitsAsync(staged);
                return;
            }

            // Đóng như khi người dùng bấm nút đóng: ConfirmCloseAsync lưu cài đặt và dọn các trang.
            _dialogs.Owner.Close();
        }
        catch (Exception ex)
        {
            // Còn cửa sổ khác, hay lỡ bấm "Không" ở hộp thoại quyền quản trị: bản đã chuẩn bị vẫn tốt, bấm phiên bản cạnh logo để thử lại. Lỗi khác thì
            // chuẩn bị lại từ đầu (tệp đã tải mà còn khớp thì không phải tải lại).
            var retry = ex is UpdateException { Reason: UpdateFailure.OtherInstance or UpdateFailure.Declined };
            _stagedUpdate = retry ? staged : null;
            UpdateStep = retry ? UpdateStep.Ready : UpdateStep.Available;
            await OfferReleasePageAsync(staged.ToVersion, _updateInfo?.ReleaseUrl ?? UpdateChecker.ReleasesPage, ex.Message);
        }
    }

    /// <summary>
    /// Đóng ứng dụng mà chưa cài: dừng việc tải / kiểm tra và xoá thư mục chuẩn bị nằm cạnh ứng dụng (vài trăm MB, để đó thì chỉ lần mở sau mới
    /// dọn). Tệp đã tải đủ và khớp SHA-256 được giữ, lần sau khỏi tải lại.
    /// </summary>
    private void DropUnfinishedUpdate()
    {
        if (_updateLock == null || UpdateStep == UpdateStep.Installing)
        {
            return;
        }

        _updateCancellation?.Cancel();
        try
        {
            _updateWork?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Bị huỷ hoặc lỗi: đằng nào cũng dọn.
        }

        _updateLock.Dispose();
        _updateLock = null;
        AppUpdater.CleanUp(UpdateFolder, AppInfo.Version);
    }

    private Task ShowUpdateWaitsAsync(StagedUpdate staged) =>
        _dialogs.ShowInfoAsync(Loc.T("Update.Title"), Loc.F("Updater.Busy.Body", staged.ToVersion, AppNewest));

    /// <summary>Không tự cài được: nói lý do, bản đang dùng vẫn nguyên, và mời mở trang tải để tự cài.</summary>
    private async Task OfferReleasePageAsync(string version, string page, string reason)
    {
        Log(LogLevel.Warning, Loc.F("Updater.Log.Failed", version, reason));
        if (await _dialogs.ConfirmAsync(Loc.T("Update.Title"), Loc.F("Updater.Failed.Body", version, reason, AppInfo.Version), Loc.T("Updater.Ask.OpenPage"), Loc.T("Common.Close")))
        {
            await OpenPageAsync(page);
        }
    }

    private async Task OpenPageAsync(string url)
    {
        if (!await _dialogs.OpenUriAsync(url))
        {
            await _dialogs.ShowInfoAsync(Loc.T("Update.Title"), url);
        }
    }
}
