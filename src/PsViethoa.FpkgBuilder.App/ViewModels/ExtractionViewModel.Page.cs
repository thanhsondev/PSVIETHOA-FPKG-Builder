using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Thanh việc, các thẻ bên phải và dòng tóm tắt gói của trang Giải nén PKG, suy từ trạng thái sẵn có.</summary>
public sealed partial class ExtractionViewModel
{
    /// <summary>Hỏi khung chính xem gói này có thuộc PS4 không; true = đã lo xong, đừng nạp ở đây.</summary>
    public Func<string, Task<bool>>? BelongsElsewhere { get; set; }

    /// <summary>Gói vừa thả vào trang.</summary>
    public async Task AcceptAsync(string path)
    {
        // Đang mở một bản update mà thả gói gốc của chính game đó vào: đó là phần còn thiếu, không phải gói mới để xem.
        if (NeedsBase && File.Exists(path) && _info?.ContentId is { Length: > 0 } update && await Task.Run(() => IsBaseOf(path, update)))
        {
            await UseBaseAsync([path]);
            return;
        }

        await OpenAsync(path);
    }

    /// <summary>Gói chọn bằng nút "Tệp…": đã bấm đổi gói thì luôn đổi. Bản 4.0.0 đoán gói gốc ở cả đây, nên đang mở bản update thì không sang gói khác được.</summary>
    private async Task OpenAsync(string path)
    {
        if (BelongsElsewhere is not { } check || !await check(path))
        {
            LoadPackage(path);
        }
    }

    public string MetricsText => IsExtracting ? Words.Join(ProgressText.Length > 0 ? ProgressText : PercentText, ElapsedText) : ElapsedText;

    public string DetailText => IsExtracting ? CurrentFile : IsExtractDone && HasResult ? ResultTitle : SublineText;

    public double WorkPercent => IsExtracting || StatusKind == StatusKind.Success ? ProgressPercent : 0;

    /// <summary>"Game, FIH debug, PLAINTEXT_NOAUTH": gói thuộc loại nào.</summary>
    public string MetaLine => Words.Join(CategoryChip, KindChip, ModeChip);

    private JobPanel? _job;

    /// <summary>Các bước và nhật ký của lượt giải nén.</summary>
    public JobPanel Job => _job ??= new JobPanel("ps5-extract", this, () => new JobSnapshot(IsExtracting, Loc.T("Job.Step.Extract"), ProgressPercent, StatusKind == StatusKind.Error, StatusKind == StatusKind.Canceled, PackageName, ErrorBanner), LogEntries, () => ["Job.Step.Extract"])
    {
        ClearCommand = ClearLogCommand,
        ShownChanged = () =>
        {
            foreach (var name in new[] { nameof(IsExtractFailed), nameof(ResultCaption), nameof(ResultAmount) })
            {
                OnPropertyChanged(name);
            }
        },
    };

    /// <summary>Đã quay lại tuỳ chọn sau một lượt hỏng hay đã dừng: thẻ kết quả nói về gói đang chọn.</summary>
    private bool IsBackAtOptions => _hasExtracted && !Job.IsShown;

    public bool HasFolderPlan => !string.IsNullOrEmpty(FolderPlanText);

    public string ShaText => HasSha ? Sha256! : Loc.T("Extract.NotComputed");

    [RelayCommand]
    private async Task TypePackageAsync()
    {
        if (await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Step1.TypePath.Title"), string.Empty, PackagePath, Loc.T("Common.Ok")) is { Length: > 0 } path)
        {
            PackagePath = path.Trim();
        }
    }

    /// <summary>Tấm chọn tệp và tấm thông tin gói; view gắn vào.</summary>
    public Action? ShowFilesSheet { get; set; }

    public Action? ShowInfoSheet { get; set; }

    [RelayCommand]
    private void OpenFiles() => ShowFilesSheet?.Invoke();

    [RelayCommand]
    private void OpenInfo() => ShowInfoSheet?.Invoke();

    // ───────── Cột kết quả ─────────

    public bool IsExtractDone => !IsExtracting && _hasExtracted && StatusKind == StatusKind.Success;

    public bool IsExtractFailed => !IsExtracting && !IsBackAtOptions && StatusKind == StatusKind.Error;

    private bool IsExtractStopped => !IsExtracting && !IsBackAtOptions && StatusKind == StatusKind.Canceled;

    private bool _hasExtracted;

    public string ResultLabel => Loc.T(IsExtracting ? "Extract.Now" : "Common.Result");

    public string ResultCaption => IsExtractDone || IsExtractFailed || IsExtractStopped ? HeadlineText : HasPackage && SelectedBytes > 0 ? Loc.T("Extract.After") : string.Empty;

    public string ResultAmount => HasPackage && SelectedBytes > 0 && !IsExtractFailed && !IsExtractStopped ? Formatters.Size(SelectedBytes) : string.Empty;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(IsBusy) or nameof(StatusKind) or nameof(IsExtracting) or nameof(PercentText) or nameof(ElapsedText) or nameof(CurrentFile) or nameof(SublineText) or nameof(ProgressPercent) or nameof(ProgressText) or nameof(ResultTitle) or nameof(HasResult):
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(MetricsText)));
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(DetailText)));
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(WorkPercent)));
                break;
            case nameof(KindChip) or nameof(ModeChip) or nameof(CategoryChip):
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(MetaLine)));
                break;
        }

        if (e.PropertyName == nameof(IsExtracting) && IsExtracting)
        {
            _hasExtracted = true;
        }

        string[] names = e.PropertyName switch
        {
            nameof(HasPackage) or nameof(MetaTitle) or nameof(MetaSubtitle) or nameof(MetaLine) or nameof(KindChip) or nameof(CategoryChip) => [.. PackageCard, nameof(ResultCaption), nameof(ResultAmount)],
            nameof(PackagePath) or nameof(LoadError) or nameof(IsLoading) or nameof(LoadingText) or nameof(CanExtract) or nameof(BlockedReason) or nameof(PackageNote) or nameof(UpdateBase) or nameof(Mismatch) or nameof(PackageChoices) or nameof(SelectionSummary) or nameof(SelectedCount) or nameof(HasSupplement) => PackageCard,
            nameof(FolderPlanText) => [nameof(HasFolderPlan)],
            nameof(Sha256) => [nameof(ShaText)],
            nameof(IsExtracting) or nameof(StatusKind) or nameof(HeadlineText) or nameof(SelectedBytes) => [nameof(IsExtractDone), nameof(IsExtractFailed), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount)],
            _ => [],
        };
        foreach (var name in names)
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }
}
