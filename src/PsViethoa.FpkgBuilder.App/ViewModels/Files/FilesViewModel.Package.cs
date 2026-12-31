using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.Core.Ftp;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Xem và trích tệp bên trong một gói .pkg đang nằm trên máy: gói bất kỳ ở trang Tệp, và gói đã cài trên máy chỉ có máy chủ FTP thường (không cần helper).</summary>
public sealed partial class FilesViewModel
{
    private RemotePkgViewModel? _package;

    /// <summary>Trình đọc gói dùng chung với trang Game.</summary>
    public RemotePkgViewModel? Package
    {
        get => _package;
        init
        {
            _package = value;
            Ftp.OpenPackage = SeePackageAsync;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowManager))]
    private bool _showPackage;

    public bool ShowManager => !ShowPackage;

    public bool CanSeePackage => CanInstall && Package != null;

    [RelayCommand]
    private Task SeeSelectedPackageAsync() =>
        CanSeePackage && Active.Selected is [var item] && Hub.Current?.Link is { } link ? SeePackageAsync(link.Ftp, PackageAt(item.Path, item.Size)) : Task.CompletedTask;

    internal static RemoteGame PackageAt(string path, long size)
    {
        var slash = Math.Max(0, path.LastIndexOf('/'));
        return new RemoteGame { TitleId = string.Empty, Folder = path[..slash], PkgPath = path, PkgSize = size, Location = RemoteGame.InternalLocation, Title = path[(slash + 1)..] };
    }

    private async Task SeePackageAsync(FtpConnectionInfo connection, RemoteGame game)
    {
        if (Package is not { } package)
        {
            return;
        }

        ShowPackage = true;
        package.Cover = null;
        await package.OpenAsync(connection, game);
    }

    [RelayCommand]
    private void LeavePackage()
    {
        // Đang trích thì để chạy tiếp, dải hoạt động của cửa sổ vẫn theo dõi.
        if (Package is { IsBusy: false } package)
        {
            package.Close();
        }

        ShowPackage = false;
    }
}
