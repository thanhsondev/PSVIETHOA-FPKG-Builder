using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Những gì trang Tạo PKG / Bản update cần để hiện, suy từ trạng thái sẵn có: thẻ nguồn, cột kết quả, các bước. Cách tạo gói không đổi.</summary>
public sealed partial class MainViewModel
{
    /// <summary>Các bước và nhật ký của lượt tạo gói.</summary>
    public JobPanel BuildJob { get; private set; } = null!;

    private Dictionary<string, (string StepKey, bool IsHeavy)> _buildSteps = [];

    private void InitBuildPage()
    {
        BuildJob = new JobPanel("ps5-build", this, ReadBuild, LogEntries, () => MakesDlc ? ["Job.Step.Read", "Job.Step.Write", "Job.Step.Check", "Job.Step.Dlc"] : ["Job.Step.Read", "Job.Step.Write", "Job.Step.Check"])
        {
            CopyCommand = CopyLogCommand,
            SaveCommand = SaveLogCommand,
            ClearCommand = ClearLogCommand,
            ShownChanged = () =>
            {
                foreach (var name in new[] { nameof(IsBuildDone), nameof(IsBuildFailed), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote) })
                {
                    OnPropertyChanged(name);
                }
            },
        };
        MapBuildSteps();
        Loc.Current.LanguageChanged += (_, _) => MapBuildSteps();
    }

    /// <summary>Engine báo tiến độ bằng tên giai đoạn (đã dịch): gom hơn chục giai đoạn thành ba bước người dùng hiểu được.</summary>
    private void MapBuildSteps()
    {
        var steps = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        foreach (var phase in new[] { PhaseCatalog.Mount, PhaseCatalog.Extract, PhaseCatalog.Prepare, PhaseCatalog.InnerRead, PhaseCatalog.SdkRuntime, PhaseCatalog.SdkProject, PhaseCatalog.SdkPrescan })
        {
            steps[phase.Name] = ("Job.Step.Read", true);
        }

        foreach (var phase in new[] { PhaseCatalog.InnerData, PhaseCatalog.SdkImage, PhaseCatalog.Layout, PhaseCatalog.Naps, PhaseCatalog.Outer, PhaseCatalog.Keys, PhaseCatalog.Cnt, PhaseCatalog.Finalize, PhaseCatalog.SdkConvert })
        {
            steps[phase.Name] = ("Job.Step.Write", phase == PhaseCatalog.InnerData || phase == PhaseCatalog.SdkImage);
        }

        foreach (var phase in new[] { PhaseCatalog.Verify, PhaseCatalog.VerifyFull, PhaseCatalog.Sha256 })
        {
            steps[phase.Name] = ("Job.Step.Check", true);
        }

        _buildSteps = steps;
    }

    private JobSnapshot ReadBuild()
    {
        var step = _lastProgress is not { } progress ? ("Job.Step.Read", false) : progress.DlcNumber > 0 ? ("Job.Step.Dlc", true) : _buildSteps.TryGetValue(progress.Phase, out var found) ? found : ("Job.Step.Read", false);
        // Các giai đoạn ngắn sau phần nén vẫn thuộc bước "Nén và ghi gói": giữ gần 100% thay vì chạy lại từ 0.
        double? percent = _lastProgress == null ? null : step.Item2 ? PhasePercent : 99;
        return new JobSnapshot(IsBuilding, Loc.T(step.Item1), percent, StatusKind == StatusKind.Error, StatusKind == StatusKind.Canceled, MetaTitle, ErrorBanner, PackageSoFar);
    }

    // ───────── Thẻ nguồn ─────────

    public string SourceHeader => Loc.T(IsUpdateMode ? "Patch.New" : "Build.Source");

    // ───────── Cách đóng gói ─────────

    /// <summary>macOS và Linux đóng gói bằng engine của ứng dụng. Trên Windows công cụ của Sony chạy thẳng nên vẫn là công tắc "Dùng SDK Sony" như trước.</summary>
    public static bool HasOwnEngine => !OperatingSystem.IsWindows();

    /// <summary>Bản update chỉ có một cách đóng gói nên không hỏi.</summary>
    public bool ShowEngineChoice => HasOwnEngine && !IsUpdateMode;

    public static bool ShowSonySdkSwitch => !HasOwnEngine;

    /// <summary>Lượt tạo gói này chạy bằng engine của ứng dụng. Các lựa chọn hiện ra là của SDK Sony vì hai bên nhận cùng một dự án.</summary>
    public bool NativeActive => HasOwnEngine && (UseSonySdk || IsUpdateMode);

    public string SdkOptionsTitle => Loc.T(HasOwnEngine ? "Advanced.NativeOptionsTitle" : "Advanced.SdkOptionsTitle");

    /// <summary>Các tuỳ chọn mờ đi thuộc về engine cũ.</summary>
    public string OldEngineNote => Loc.T(HasOwnEngine ? "Advanced.OldEngineNote" : "Advanced.SonySdkNote");

    /// <summary>Giữ dự án .gp5 và các tệp trung gian cạnh gói: SDK Sony và engine của ứng dụng đều làm được, trừ khi nguồn đã là một dự án .gp5.</summary>
    public bool ShowSdkKeepIntermediate => SdkActive && !(NativeActive && IsGp5Source);

    public string ReferenceName => !HasReferencePath ? Loc.T("Patch.NoBase") : ReferenceTitle.Length > 0 ? ReferenceTitle : Path.GetFileName(ReferencePackagePath.Trim());

    public string? ReferenceNeed => HasReferencePath && !IsReferenceBad ? null : Loc.T("Patch.Need");

    public string? ReferenceFile => HasReferencePath ? SourceFormats.NameOf(ReferencePackagePath) : null;

    public string? ReferenceProblem => IsReferenceBad ? ReferenceError : ShowPatchNeedsSdk && (!UseSonySdk || IsGp5Source) ? Loc.T("Patch.NeedsSdk") : null;

    public bool IsReferenceBad => HasReferencePath && HasReferenceError && !HasInstalledUpdates;

    public string? ReferenceKind => HasReferenceInfo ? ".pkg" : null;

    /// <summary>Tên và ảnh game của gói gốc, đọc từ chính gói; không đọc được thì thẻ hiện tên tệp.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReferenceName))]
    private string _referenceTitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultCover))]
    private Avalonia.Media.Imaging.Bitmap? _referenceIcon;

    /// <summary>Thư mục update thường không có ảnh: hộp kết quả mang ảnh của gói gốc.</summary>
    public Avalonia.Media.Imaging.Bitmap? ResultCover => IconImage ?? (IsUpdateMode ? ReferenceIcon : null);

    public bool HasResultCover => ResultCover != null;

    private async Task ReadReferenceCardAsync()
    {
        var path = ReferencePackagePath.Trim();
        ReferenceTitle = string.Empty;
        ReferenceIcon = null;
        if (!HasReferenceInfo && !(HasInstalledUpdates && HasReferencePath))
        {
            return;
        }

        try
        {
            var (title, icon) = await Task.Run(() =>
            {
                var package = Core.Ps5.PkgProbe.Read(path);
                using var stream = package.Icon is { Length: > 0 } png ? new MemoryStream(png) : null;
                return (package.DisplayName, stream == null ? null : Avalonia.Media.Imaging.Bitmap.DecodeToWidth(stream, 480));
            });
            if (path == ReferencePackagePath.Trim())
            {
                ReferenceTitle = title;
                ReferenceIcon = icon;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Reference: " + ex.Message);
        }
    }

    public bool HasTemporaryFolder => !string.IsNullOrWhiteSpace(TemporaryFolder);

    public bool ShowSdkPrescan => IsWindows && SdkActive;

    public bool CanPickShuffle => CompressionEnabled && !ShuffleAnalysis;

    /// <summary>Mức nén có sẵn: 0..3, hoặc -1 khi người dùng tự đặt ở phần Nâng cao.</summary>
    public int PresetIndex
    {
        get => PresetFast ? 0 : PresetBalanced ? 1 : PresetSmallest ? 2 : PresetMaximum ? 3 : -1;
        set
        {
            switch (value)
            {
                case 0:
                    PresetFast = true;
                    break;
                case 1:
                    PresetBalanced = true;
                    break;
                case 2:
                    PresetSmallest = true;
                    break;
                case 3:
                    PresetMaximum = true;
                    break;
            }
        }
    }

    /// <summary>Gõ hoặc dán đường dẫn thay cho hộp chọn tệp.</summary>
    [RelayCommand]
    private async Task TypeSourceAsync()
    {
        if (await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Step1.TypePath.Title"), Loc.T("Step1.SourceWatermark"), SourcePath, Loc.T("Common.Ok")) is { Length: > 0 } path)
        {
            SourcePath = path.Trim();
        }
    }

    [RelayCommand]
    private async Task TypeReferenceAsync()
    {
        if (await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Step1.TypePath.Title"), string.Empty, ReferencePackagePath, Loc.T("Common.Ok")) is { Length: > 0 } path)
        {
            ReferencePackagePath = path.Trim();
        }
    }

    // ───────── Cột kết quả ─────────

    /// <summary>Lượt tạo gói gần nhất là của trang Bản update; hai trang chung một khung nên phải nhớ kết quả thuộc về trang nào.</summary>
    private bool _jobIsUpdate;

    private bool _isJobPutAway;

    /// <summary>Có kết quả, và nó là của trang đang mở.</summary>
    public bool ShowsResult => HasResult && _jobIsUpdate == IsUpdateMode;

    /// <summary>Đổi giữa Tạo PKG và Bản update khi không có gì chạy: kết quả, các bước và lỗi của trang kia cất đi, quay lại trang đó thì hiện lại.</summary>
    private void PlaceJob()
    {
        if (IsBuilding || BuildJob == null)
        {
            return;
        }

        var isHere = _jobIsUpdate == IsUpdateMode;
        if (!isHere && BuildJob.IsShown)
        {
            _isJobPutAway = true;
            BuildJob.IsShown = false;
        }
        else if (isHere && _isJobPutAway)
        {
            _isJobPutAway = false;
            BuildJob.IsShown = true;
        }

        if (!isHere && StatusKind == StatusKind.Error)
        {
            ErrorBanner = null;
            SetStatus(StatusKind.Ready, "Status.Ready");
        }
    }

    /// <summary>Đổi nguồn: kết quả của game trước không còn nói về game đang chọn.</summary>
    private void ForgetJob()
    {
        if (IsBuilding || BuildJob == null)
        {
            return;
        }

        if (HasResult)
        {
            NoticeBanner = null;
        }

        ClearResult();
        DlcJob.Forget();
        ErrorBanner = null;
        SetStatus(StatusKind.Ready, "Status.Ready");
        _isJobPutAway = false;
        BuildJob.Clear();
    }

    /// <summary>Gói game đã xong mà một gói DLC hỏng thì lượt này là lỗi: thẻ nói lỗi trước, các gói tạo được vẫn cài được.</summary>
    public bool IsBuildDone => !IsBuilding && !ShowsNext && StatusKind != StatusKind.Error && ShowsResult;

    /// <summary>
    /// Đã quay lại tuỳ chọn: thẻ nói về cả bộ gói sắp tạo, tức tổng dung lượng dự kiến, chứ không giữ mãi con số của lượt hỏng hay lượt đã dừng. Gói game vừa xong với
    /// đúng những lựa chọn đang có thì vẫn là tổng thật của nó.
    /// </summary>
    private bool ShowsNext => !IsBuilding && BuildJob is { IsShown: false } && !(ShowsResult && StatusKind != StatusKind.Error && _madeFor == _estimatedFor && _madePlace == DlcPlace);

    /// <summary>Có gói để cài hoặc để mở thư mục, kể cả khi vài DLC khác bị hỏng.</summary>
    public bool HasNewPackages => !IsBuilding && ShowsResult;

    private bool IsBuildStopped => !IsBuilding && !ShowsNext && StatusKind == StatusKind.Canceled && _jobIsUpdate == IsUpdateMode;

    public bool IsBuildFailed => !IsBuilding && !ShowsNext && StatusKind == StatusKind.Error;

    public string ResultLabel => Loc.T(IsBuilding ? _jobIsUpdate ? "Build.Now.Update" : "Build.Now" : "Common.Result");

    /// <summary>Gói cần tối đa bao nhiêu chỗ, tính từ nguồn; 0 = chưa biết.</summary>
    [ObservableProperty] private long _estimatedBytes;

    public string ResultCaption => IsBuildDone ? DlcPackages.Count > 0 ? Loc.Count("Dlc.DoneWithGame", DlcPackages.Count) : Loc.T("Build.Done") : IsBuildFailed || IsBuildStopped ? StatusText : CannotEstimate ? string.Empty : Estimate != null ? Loc.T("Build.Expected") : IsEstimating ? Loc.T("Build.Estimating") : EstimatedBytes > 0 ? Loc.T("Build.AtMost") : string.Empty;

    /// <summary>Trước khi đóng: cỡ gói dự kiến; không đoán được thì là mức cao nhất có thể. Xong rồi: cỡ thật.</summary>
    public string ResultAmount => IsBuildDone ? Formatters.Size(_resultBytes) : IsBuildFailed || IsBuildStopped || CannotEstimate ? string.Empty : Estimate is { } estimate ? Formatters.Size(estimate.Bytes) : EstimatedBytes > 0 && !IsEstimating ? Formatters.Size(EstimatedBytes) : string.Empty;

    /// <summary>Thư mục update chỉ có tệp đã sửa: dung lượng của nó không nói được bản update sẽ lớn chừng nào.</summary>
    private bool CannotEstimate => IsUpdateMode && !HasParamJson;

    public string ResultNote => IsBuildDone && DlcPackages.Count > 0 ? Loc.T("Dlc.InstallOrder") : IsBuildDone ? string.Join("\n", new[] { ResultRatio, InstallsOnText }.Where(text => !string.IsNullOrEmpty(text))) : HasDiskInfo && !CannotEstimate && !(IsEstimating && Estimate == null) ? DiskSummary : string.Empty;

    /// <summary>"Nén và ghi gói, 412 MB/s".</summary>
    public string BuildLine => IsCanceling ? StatusText : Words.Join(_lastProgress is { DlcNumber: > 0 } dlc ? Loc.F("Dlc.Now", dlc.DlcNumber, dlc.DlcCount) : ReadBuild().Step, ThroughputText);

    /// <summary>"Gói đang có 13,1 GB, xong sẽ khoảng 152 GB": con số càng về cuối càng sát.</summary>
    private string? PackageSoFar
    {
        get
        {
            if (!IsBuilding || _lastProgress is not { WrittenBytes: > 0, TotalBytes: > 0 } now)
            {
                return null;
            }

            if (_jobIsUpdate || now.DoneBytes < now.TotalBytes / 50)
            {
                return Loc.F("Build.SoFar", Formatters.Size(now.WrittenBytes));
            }

            var ratio = PackageRatio ?? (double)now.WrittenBytes / now.DoneBytes;
            return Loc.F("Build.SoFarOf", Formatters.Size(now.WrittenBytes), Formatters.Size(now.WrittenBytes + (long)((now.TotalBytes - now.DoneBytes) * ratio)));
        }
    }

    private long _resultBytes;

    // ───────── Cài lên PS5 khi xong ─────────

    /// <summary>Tạo xong thì đưa gói sang trang Cài game và cài luôn. Tắt sẵn.</summary>
    public bool InstallWhenDone
    {
        get => _settings.InstallWhenDone;
        set
        {
            if (_settings.InstallWhenDone != value)
            {
                _settings.InstallWhenDone = value;
                SettingsService.Save(_settings);
                OnPropertyChanged(nameof(InstallWhenDone));
                Ps4.RaiseInstallWhenDone();
                Queue.RaiseInstallWhenDone();
            }
        }
    }

    /// <summary>Số luồng khi tải từ link web; link đang tải đổi theo ngay.</summary>
    public decimal? LinkConnections
    {
        get => _settings.LinkConnections;
        set
        {
            var wanted = (int)Math.Clamp(value ?? 1, 1, Core.Ps5.LinkDownloads.Most);
            if (_settings.LinkConnections != wanted)
            {
                _settings.LinkConnections = Core.Ps5.LinkDownloads.Connections = wanted;
                SettingsService.Save(_settings);
                OnPropertyChanged(nameof(LinkConnections));
                Install.RaiseLinkConnections();
            }
        }
    }

    [RelayCommand]
    private Task InstallResultAsync() => InstallPackagesAsync([ResultPath, .. DlcPackages]);

    /// <summary>Thêm các gói vào hàng cài và bắt đầu cài; chưa có PS5 nào thì chúng vẫn nằm sẵn trong hàng.</summary>
    internal async Task InstallPackagesAsync(IReadOnlyList<string> paths)
    {
        paths = paths.Where(File.Exists).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        await Install.AddPathsAsync(paths);
        if (Hub.HasConsole)
        {
            Install.StartFor(paths);
        }
        else
        {
            CurrentPage = AppPage.Install;
        }
    }

    /// <summary>Gọi khi một gói vừa tạo xong ở bất kỳ trang đóng gói nào.</summary>
    internal Task OfferInstallAsync(IReadOnlyList<string> paths) => InstallWhenDone ? InstallPackagesAsync(paths) : Task.CompletedTask;

    private void RaiseBuildPage(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OutputFolder) or nameof(ContentId) or nameof(Title) or nameof(SdkCompressionIndex) or nameof(KrakenLevel) or nameof(ImageModeIndex) or nameof(UseSonySdk))
        {
            RefreshReadyDlc();
        }

        RaiseSourceCard(e.PropertyName);
        RaiseQueueOptions(e.PropertyName);
        string[] names = e.PropertyName switch
        {
            nameof(IsUpdateMode) => [nameof(ShowsResult), nameof(IsBuildDone), nameof(HasNewPackages), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote), nameof(ShowEngineChoice), nameof(SourceHeader), nameof(ResultLabel), nameof(ResultCover), nameof(HasResultCover), nameof(ShowDlcSwitch), nameof(ShowDlcGroup), nameof(ShowDlcWarning), nameof(CanKeepDlcEmu), nameof(ShowsDlcJob), nameof(ShowsDlcPackages)],
            nameof(IsGp5Source) => [nameof(ShowDlcSwitch), nameof(ShowDlcGroup), nameof(ShowDlcWarning), nameof(CanKeepDlcEmu), nameof(ShowsDlcJob), nameof(ShowsDlcPackages)],
            nameof(HasDlcEmuWarning) => [nameof(ShowDlcGroup)],
            nameof(IconImage) or nameof(ReferenceIcon) => [nameof(ResultCover), nameof(HasResultCover)],
            nameof(ReferencePackagePath) or nameof(HasReferencePath) or nameof(HasInstalledUpdates) or nameof(ReferenceError) or nameof(HasReferenceError) or nameof(HasReferenceInfo) or nameof(ShowPatchNeedsSdk) => [nameof(InstalledProblem), nameof(ReferenceNeed), nameof(ReferenceFile), nameof(ReferenceProblem), nameof(IsReferenceBad), nameof(ReferenceKind), nameof(ReferenceName)],
            nameof(TemporaryFolder) => [nameof(HasTemporaryFolder)],
            nameof(SdkActive) => [nameof(ShowSdkPrescan), nameof(NativeActive), nameof(SdkOptionsTitle), nameof(ShowSdkKeepIntermediate)],
            nameof(CompressionEnabled) or nameof(ShuffleAnalysis) => [nameof(CanPickShuffle)],
            nameof(PresetFast) or nameof(PresetBalanced) or nameof(PresetSmallest) or nameof(PresetMaximum) or nameof(PresetCustom) => [nameof(PresetIndex)],
            nameof(IsBuilding) or nameof(HasResult) or nameof(StatusKind) or nameof(StatusText) => [nameof(ShowsResult), nameof(IsBuildDone), nameof(HasNewPackages), nameof(ShowsDlcPackages), nameof(IsBuildFailed), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote), nameof(BuildLine)],
            nameof(EstimatedBytes) or nameof(DiskSummary) or nameof(HasDiskInfo) or nameof(ResultRatio) => [nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote)],
            // Tên bước đọc từ lần báo tiến độ gần nhất, mà lần báo nào cũng đổi phần trăm.
            nameof(OverallPercent) or nameof(ThroughputText) => [nameof(BuildLine)],
            _ => [],
        };
        foreach (var name in names)
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }
}
