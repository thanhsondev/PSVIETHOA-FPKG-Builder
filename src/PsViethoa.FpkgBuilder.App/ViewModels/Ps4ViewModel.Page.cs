using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Những gì năm trang PS4 cần để hiện: thẻ nguồn, thẻ base, passcode bằng chữ, cột kết quả và các bước. Cách đóng gói không đổi.</summary>
public sealed partial class Ps4ViewModel
{
    private JobPanel? _job;

    /// <summary>Các bước và nhật ký; runner báo tên giai đoạn nên bước nào tới thì hiện bước đó.</summary>
    public JobPanel Job => _job ??= new JobPanel("ps4", this, () => new JobSnapshot(IsBusy, IsIdlePhase ? string.Empty : StepName(PhaseText), Percent, Failed && !_wasStopped, _wasStopped, InfoTitle, DetailText), VisibleLog)
    {
        CopyCommand = CopyLogCommand,
        ClearCommand = ClearLogCommand,
        ShownChanged = () =>
        {
            foreach (var name in new[] { nameof(ShowsFailure), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote) })
            {
                OnPropertyChanged(name);
            }
        },
    };

    /// <summary>Đã quay lại tuỳ chọn thì thẻ kết quả nói về gói sắp tạo, không giữ mãi lượt hỏng hay lượt đã dừng.</summary>
    public bool ShowsFailure => Failed && Job.IsShown;

    /// <summary>"Sẵn sàng", "Đang bắt đầu", "Hoàn tất", "Có lỗi" không phải một bước: bước đang chạy dở tự mang dấu xong hay lỗi.</summary>
    private bool IsIdlePhase => new[] { "Ps4.Status.Ready", "Ps4.Status.Starting", "Ps4.Phase.Done", "Ps4.Phase.Gp4Ready", "Ps4.Status.Failed", "Ps4.Status.Stopped", "Ps4.Status.StoppedLogOnly" }.Any(key => PhaseText == Loc.T(key));

    /// <summary>Đuôi có số ("(3/10)", "42%") đổi liên tục: bước chỉ mang phần chữ.</summary>
    internal static string StepName(string phase)
    {
        var end = phase.IndexOfAny(['(', '…', ':']);
        return (end > 3 ? phase[..end] : phase).TrimEnd('.', ' ');
    }

    private bool _wasStopped;

    /// <summary>Lượt đang chạy mà dừng thì gói làm dở bị xoá, chỉ còn nhật ký. Tác vụ xả và orbis-pub-cmd (Windows) giữ nguyên mọi tệp.</summary>
    private bool _keepsOnlyLog;

    public bool HasSourcePath => SourcePath.Trim().Length > 0;

    public bool HasBasePath => BasePath.Trim().Length > 0;

    /// <summary>Điều cần biết về trang này, luôn hiện dưới các thẻ nguồn (như dòng chữ đầu thẻ của giao diện cũ).</summary>
    public string ModeNote => Mode == Ps4Mode.Merge ? ModeHint + " " + Loc.T("Ps4.Merge.Rule") : ModeHint;

    private static string NameOf(string path) => Path.GetFileName(path.Trim().TrimEnd('/', '\\'));

    public string OptionsLabel => Loc.T(Mode switch { Ps4Mode.Extract => "Extract.TakeOut", Ps4Mode.Merge => "Ps4.Merged", _ => "Build.Package" });

    public string SfoText => IsSfoDirty ? SfoDirtyText : Loc.T("Ps4.Sfo.FromSource");

    /// <summary>Mở tấm sửa param.sfo; view gắn vào. Runner thấy lỗi trong param.sfo cũng gọi tới.</summary>
    public Action? ShowSfoSheet { get; set; }

    [RelayCommand]
    private void OpenSfo()
    {
        ShowSfoCommand.Execute(null);
        ShowSfoSheet?.Invoke();
    }

    // ───────── Passcode ─────────

    /// <summary>"Mặc định (32 số 0)" hoặc chính passcode đang dùng.</summary>
    /// <summary>Passcode tự đặt không được lưu ở đâu cả: quên là không mở lại được gói.</summary>
    public string? PasscodeNote => ShowRandomPass && Passcode != DefaultPasscode && string.IsNullOrEmpty(PasscodeError) ? Loc.T("Ps4.Passcode.Keep") : null;

    public string PasscodeText => Passcode == DefaultPasscode ? Loc.T("Ps4.Passcode.Default") : Passcode;

    public string PasscodeError => PasscodeValid ? string.Empty : Loc.T("Ps4.Passcode.Invalid");

    [RelayCommand]
    private void UseDefaultPasscode() => Passcode = DefaultPasscode;

    [RelayCommand]
    private async Task TypePasscodeAsync()
    {
        var text = await InputDialog.ShowAsync(_dialogs.Owner, PasscodeLabel, Loc.T("Ps4.Passcode.Hint"), Passcode == DefaultPasscode ? string.Empty : Passcode, Loc.T("Common.Ok"),
            value => System.Text.RegularExpressions.Regex.IsMatch(value, "^[0-9A-Za-z_-]{32}$") ? null : Loc.T("Ps4.Passcode.Invalid"));
        if (text != null)
        {
            Passcode = text;
        }
    }

    [RelayCommand]
    private async Task TypeSourceAsync()
    {
        if (await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Step1.TypePath.Title"), SourceWatermark, SourcePath, Loc.T("Common.Ok")) is { Length: > 0 } path)
        {
            SourcePath = path.Trim();
        }
    }

    [RelayCommand]
    private async Task TypeBaseAsync()
    {
        if (await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Step1.TypePath.Title"), Loc.T("Ps4.Base.Watermark"), BasePath, Loc.T("Common.Ok")) is { Length: > 0 } path)
        {
            BasePath = path.Trim();
        }
    }

    public string MetricsText => !IsBusy && !Succeeded && !Failed ? string.Empty
        : Words.Join(IsBusy && SpeedText.Any(char.IsDigit) ? SpeedText : null, IsBusy ? null : ElapsedText,
            IsBusy && EtaText.Any(char.IsDigit) ? Loc.F("Files.Left", EtaText) : null, IsBusy && Estimated ? Loc.T("Ps4.Estimated") : null);

    /// <summary>Đang xem trang khác với việc đang chạy thì nói rõ việc nào đang chạy.</summary>
    public string WorkStatus => ShowBusyBanner ? BusyText : PhaseText;

    // ───────── Cột kết quả ─────────

    public string ResultLabel => Loc.T(IsBusy ? "Ps4.Now." + (BusyMode ?? Mode) : "Common.Result");

    private long _packageBytes;

    public string ResultCaption => Succeeded || ShowsFailure ? StatusText : ExpectedBytes > 0 ? Loc.T("Build.Expected") : string.Empty;

    public string ResultAmount => Succeeded && _packageBytes > 0 ? Formatters.Size(_packageBytes) : !Succeeded && !ShowsFailure && ExpectedBytes > 0 ? Formatters.Size(ExpectedBytes) : string.Empty;

    private long ExpectedBytes => Mode is Ps4Mode.Base or Ps4Mode.Dlc ? Estimate?.Bytes ?? 0 : 0;

    public string ResultNote => Succeeded || ShowsFailure ? DetailText : OutputHint;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(OutputFolder) or nameof(SourcePath) or nameof(Mode) or nameof(IsBusy) or nameof(LastFolder) or nameof(LastPackage))
        {
            OpenResultCommand.NotifyCanExecuteChanged();
        }

        if (e.PropertyName == nameof(LastPackage))
        {
            _packageBytes = LastPackage.Length > 0 && File.Exists(LastPackage) ? new FileInfo(LastPackage).Length : 0;
        }

        string[] names = e.PropertyName switch
        {
            nameof(SourcePath) or nameof(InfoTitle) or nameof(InfoSubtitle) or nameof(HasIcon) => [nameof(HasSourcePath), .. CardProperties],
            nameof(BasePath) => [nameof(HasBasePath)],
            nameof(Mode) => [.. CardProperties, nameof(ModeNote), nameof(PasscodeNote), nameof(OptionsLabel), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote)],
            nameof(IsSfoDirty) or nameof(SfoDirtyText) => [nameof(SfoText)],
            nameof(SelectionSummary) => [nameof(SelectionText)],
            nameof(Passcode) => [nameof(PasscodeText), nameof(PasscodeError), nameof(PasscodeNote)],
            nameof(IsBusy) or nameof(BusyMode) or nameof(Succeeded) or nameof(Failed) or nameof(StatusText) or nameof(DetailText) or nameof(LastPackage) => [nameof(ShowsFailure), nameof(MetricsText), nameof(WorkStatus), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote)],
            nameof(Percent) or nameof(SpeedText) or nameof(ElapsedText) or nameof(EtaText) => [nameof(MetricsText)],
            nameof(PhaseText) => [nameof(WorkStatus)],
            _ => [],
        };
        foreach (var name in names)
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }
}
