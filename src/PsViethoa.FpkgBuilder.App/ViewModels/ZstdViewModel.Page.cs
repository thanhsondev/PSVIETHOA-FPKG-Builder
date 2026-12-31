using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Những gì ba trang ZSTD cần để hiện: thẻ game, mức nén theo thanh chọn, cột kết quả và các bước.</summary>
public sealed partial class ZstdViewModel
{
    private JobPanel? _job;
    private string _doneAmount = string.Empty;
    private string _doneNote = string.Empty;

    public JobPanel Job => _job ??= new JobPanel("ps5-zstd", this, () => new JobSnapshot(IsBusy && !IsPlanning, new[] { "Zstd.Core.Done", "Zstd.Ui.Failed", "Zstd.Ui.Stopped" }.Any(key => PhaseText == Loc.T(key)) ? string.Empty : Ps4ViewModel.StepName(PhaseText), Percent, Failed, _wasStopped, InfoTitle, DetailText), VisibleLog)
    {
        CopyCommand = CopyLogCommand,
        ClearCommand = ClearLogCommand,
        ShownChanged = () =>
        {
            foreach (var name in new[] { nameof(ShowsFailure), nameof(ResultCaption), nameof(ResultAmount) })
            {
                OnPropertyChanged(name);
            }
        },
    };

    /// <summary>Đã quay lại tuỳ chọn thì thẻ kết quả nói về game đang chọn, không giữ mãi lượt hỏng.</summary>
    public bool ShowsFailure => Failed && Job.IsShown;

    public bool HasSourcePath => SourcePath.Trim().Length > 0;

    public string OptionsLabel => Loc.T("Nav.Zstd" + Mode);

    public bool HasPreview => PreviewText.Trim().Length > 0;

    /// <summary>Bốn mức có sẵn của thanh chọn; -1 khi mức nén đặt tay ở phần Nâng cao.</summary>
    public int PresetIndex
    {
        get => Array.IndexOf(PresetLevels, Level);
        set
        {
            if (value >= 0 && value < PresetLevels.Length)
            {
                Level = PresetLevels[value];
            }
        }
    }

    [RelayCommand]
    private async Task TypeSourceAsync()
    {
        if (await InputDialog.ShowAsync(_dialogs.Owner, Loc.T("Step1.TypePath.Title"), Loc.T("Zstd.Ui.Source.Watermark"), SourcePath, Loc.T("Common.Ok")) is { Length: > 0 } path)
        {
            SourcePath = path.Trim();
            SuggestOutput();
        }
    }

    public string MetricsText => !IsBusy && !Succeeded && !Failed ? string.Empty
        : Words.Join(IsBusy && SpeedText.Any(char.IsDigit) ? SpeedText : null, IsBusy ? null : ElapsedText,
            IsBusy && RemainingText.Any(char.IsDigit) ? Loc.F("Files.Left", RemainingText) : null, !IsBusy && ProcessedText.Any(char.IsDigit) ? ProcessedText : null,
            RatioText.Any(char.IsDigit) ? RatioLabel.ToLower(System.Globalization.CultureInfo.CurrentCulture) + " " + RatioText : null);

    public string ResultLabel => Loc.T(IsBusy ? "Zstd.Ui.Phase." + JobMode : "Common.Result");

    public string ResultCaption => Succeeded ? Loc.T("Zstd.Ui.Result.Done." + JobMode) : ShowsFailure ? StatusText : Info is { Packed: false } && IsPack ? Loc.T("Zstd.Ui.GameSize") : string.Empty;

    /// <summary>Dung lượng thư mục game trước khi đóng: con số biết chắc, không đoán dung lượng sau khi nén.</summary>
    public string ResultAmount => Succeeded ? _doneAmount : !Succeeded && !ShowsFailure && IsPack && Info is { Packed: false } info && info.Loose.Count > 0 ? Formatters.Size(info.Loose.Sum(file => file.Size)) : string.Empty;

    public string ResultNote => Succeeded ? _doneNote : string.Empty;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(OutputFolder) or nameof(SourcePath) or nameof(Mode) or nameof(IsBusy) or nameof(LastFolder))
        {
            OpenResultCommand.NotifyCanExecuteChanged();
        }

        string[] names = e.PropertyName switch
        {
            nameof(SourcePath) => [nameof(HasSourcePath), .. SourceCardNames],
            nameof(Mismatch) or nameof(SourceChoices) or nameof(SourceNote) or nameof(IsInspecting) or nameof(InfoBadge) or nameof(InfoWarn) or nameof(InfoOk) or nameof(InfoTitle) or nameof(InfoRuntime) => SourceCardNames,
            nameof(PreviewText) => [nameof(HasPreview)],
            nameof(Level) => [nameof(PresetIndex)],
            nameof(Mode) => [.. SourceCardNames, nameof(OptionsLabel), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount)],
            nameof(IsBusy) or nameof(Succeeded) or nameof(Failed) or nameof(StatusText) or nameof(Info) => [nameof(ShowsFailure), .. SourceCardNames, nameof(MetricsText), nameof(ResultLabel), nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote)],
            nameof(Percent) or nameof(SpeedText) or nameof(ElapsedText) or nameof(RemainingText) => [nameof(MetricsText)],
            _ => [],
        };
        foreach (var name in names)
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }
}
