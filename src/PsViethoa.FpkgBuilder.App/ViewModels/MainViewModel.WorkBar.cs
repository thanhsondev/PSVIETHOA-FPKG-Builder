using System.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Thanh việc và dòng tóm tắt nguồn của trang Tạo PKG / Tạo update, suy từ trạng thái sẵn có.</summary>
public sealed partial class MainViewModel
{
    public string BuildMetrics => IsBuilding ? Words.Join(PercentText, PackedText.Length > 0 ? PackedText : ElapsedText, ThroughputText, EtaText) : ElapsedText;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        RaiseBuildPage(e);
        switch (e.PropertyName)
        {
            case nameof(IsBuilding) or nameof(StatusKind) or nameof(PercentText) or nameof(ThroughputText) or nameof(PackedText) or nameof(ElapsedText) or nameof(EtaText) or nameof(OverallPercent):
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(BuildMetrics)));
                break;
            case nameof(HasSource) or nameof(SourceStats) or nameof(HasEboot) or nameof(HasParamJson) or nameof(IsExFatSource) or nameof(IsGp5Source) or nameof(IsScanning):
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(SourceLine)));
                base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(SourceFacts)));
                break;
        }
    }
}
