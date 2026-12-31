using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Gói PS4 sẽ lớn chừng nào, đoán bằng cách nén thử một phần của thư mục game. Chỉ cho gói base và DLC: bản update và gói gộp còn tuỳ vào gói gốc.</summary>
public sealed partial class Ps4ViewModel
{
    private CancellationTokenSource? _estimateStop;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultCaption), nameof(ResultAmount))]
    private PackageEstimate? _estimate;

    /// <summary>"Đã xong 3,2 / 12,8 GB".</summary>
    [ObservableProperty] private string _packedText = string.Empty;

    private void ForgetEstimate()
    {
        _estimateStop?.Cancel();
        _estimateStop = null;
        Estimate = null;
    }

    private async Task EstimateAsync(string folder)
    {
        ForgetEstimate();
        var token = (_estimateStop = new CancellationTokenSource()).Token;
        try
        {
            var shown = new Progress<PackageEstimate>(estimate => Estimate = token.IsCancellationRequested || Estimate is { IsFinal: true } ? Estimate : estimate);
            var estimate = await Task.Run(() => PackageSizeEstimator.EstimatePs4(folder, ((IProgress<PackageEstimate>)shown).Report, token), token);
            if (!token.IsCancellationRequested)
            {
                Estimate = estimate;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugLog.Write("PS4 estimate: " + ex.Message);
        }
    }
}
