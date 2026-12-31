using System.ComponentModel;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Các lựa chọn đóng gói như trang Hàng chờ hiện: cùng một bộ với trang Tạo PKG, nhưng không theo nguồn đang mở ở trang đó (dự án .gp5 khoá cách đóng gói của riêng nó).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Cách đóng gói người dùng đã chọn trên macOS và Linux: 0 = chuẩn SDK Sony (engine của ứng dụng), 1 = engine cũ.</summary>
    public int EngineChoice
    {
        get => UseSonySdk ? 0 : 1;
        set
        {
            if (value is 0 or 1)
            {
                UseSonySdk = value == 0;
            }
        }
    }

    public bool QueueSonySdk
    {
        get => UseSonySdk;
        set => UseSonySdk = value;
    }

    /// <summary>Engine cũ mới cho chọn DRM và playgo; cách kia luôn làm sẵn.</summary>
    public bool QueueUsesOldEngine => !UseSonySdk || (!HasOwnEngine && !SdkAvailable);

    public bool QueueDrm
    {
        get => !QueueUsesOldEngine || ForceStandardDrm;
        set
        {
            if (QueueUsesOldEngine)
            {
                ForceStandardDrm = value;
            }
        }
    }

    public bool QueueRemovePlayGo
    {
        get => !QueueUsesOldEngine || RemovePlayGoFiles;
        set
        {
            if (QueueUsesOldEngine)
            {
                RemovePlayGoFiles = value;
            }
        }
    }

    /// <summary>Mục hàng chờ lấy thiết lập ở đâu và gói của nó nằm ở đâu.</summary>
    public string QueueNote => Loc.T("Queue.SettingsNote") + " " + (AutoOutputFolder || string.IsNullOrWhiteSpace(OutputFolder) ? Loc.T("Queue.OutputBeside") : Loc.F("Queue.OutputTo", OutputFolder.Trim()));

    private static readonly string[] QueueOptions = [nameof(QueueNote), nameof(EngineChoice), nameof(QueueSonySdk), nameof(QueueUsesOldEngine), nameof(QueueDrm), nameof(QueueRemovePlayGo)];

    private void RaiseQueueOptions(string? changed)
    {
        if (changed is nameof(UseSonySdk) or nameof(SdkAvailable) or nameof(ForceStandardDrm) or nameof(RemovePlayGoFiles) or nameof(AutoOutputFolder) or nameof(OutputFolder))
        {
            foreach (var name in QueueOptions)
            {
                base.OnPropertyChanged(new PropertyChangedEventArgs(name));
            }
        }
    }
}
