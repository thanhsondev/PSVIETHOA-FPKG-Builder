using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Gói sẽ lớn chừng nào: nén thử một phần của nguồn ngay khi chọn game, và lại một lần nữa khi đổi mức nén. Bản update thì không đoán: cỡ của nó tuỳ vào chỗ khác với gói gốc.</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _estimateStop;
    private (string Source, long Bytes, int Level, string Without) _estimatedFor;

    /// <summary>Gói đang hiện ở thẻ kết quả được tạo với những lựa chọn nào.</summary>
    private (string Source, long Bytes, int Level, string Without) _madeFor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultCaption), nameof(ResultAmount))]
    private PackageEstimate? _estimate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultCaption), nameof(ResultAmount), nameof(ResultNote))]
    private bool _isEstimating;

    /// <summary>Gói nhỏ bằng mấy phần nguồn; null khi chưa đoán được.</summary>
    private double? PackageRatio => Estimate is { SourceBytes: > 0 } estimate ? (double)estimate.Bytes / estimate.SourceBytes : null;

    private int PackageLevel => SdkActive ? SdkLevelFromIndex(SdkCompressionIndex) ?? BuildRequest.SonyDefaultCompressionLevel : CompressionEnabled ? Math.Max(1, (int)Math.Round(KrakenLevel)) : 0;

    /// <summary>Gọi khi nguồn hay mức nén có thể đã đổi; không đổi gì thì không làm lại.</summary>
    private void RefreshEstimate()
    {
        var without = DlcLeftOut();
        var wanted = HasSource && _sourceBytes > 0 && !IsUpdateMode ? (SourcePath.Trim(), _sourceBytes, PackageLevel, string.Join('|', without)) : (string.Empty, 0L, 0, string.Empty);
        if (wanted == _estimatedFor || IsBuilding)
        {
            return;
        }

        _estimatedFor = wanted;
        // Đổi lựa chọn sau khi tạo xong: con số của gói cũ không còn nói về lượt sắp tới.
        OnPropertyChanged(nameof(IsBuildDone));
        OnPropertyChanged(nameof(ResultNote));
        _estimateStop?.Cancel();
        _estimateStop = null;
        Estimate = null;
        IsEstimating = wanted.Item1.Length > 0;
        if (IsEstimating)
        {
            _ = EstimateAsync(wanted.Item1, wanted.Item3, without, (_estimateStop = new CancellationTokenSource()).Token);
        }
    }

    private async Task EstimateAsync(string source, int level, IReadOnlyCollection<string> without, CancellationToken token)
    {
        try
        {
            var shown = new Progress<PackageEstimate>(estimate => Show(estimate));
            Show(await Task.Run(() => PackageSizeEstimator.Estimate(source, level, ((IProgress<PackageEstimate>)shown).Report, token, without), token));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // Nguồn hỏng thì các bước kiểm tra khác nói rõ hơn; ở đây chỉ là không đoán được, thẻ kết quả hiện mức cao nhất như trước.
            DebugLog.Write("Estimate: " + ex.Message);
        }

        if (!token.IsCancellationRequested)
        {
            IsEstimating = false;
            RefreshDiskInfo();
        }

        void Show(PackageEstimate? estimate)
        {
            if (!token.IsCancellationRequested && estimate != null && Estimate is not { IsFinal: true })
            {
                // Chỗ trống cần có đi theo cỡ gói.
                Estimate = estimate;
                RefreshDiskInfo();
            }
        }
    }
}
