using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>"FPKG trên PS5" của bản 3.4.0 cho máy chủ FTP bất kỳ: dò gói đã cài rồi mở ra xem, hoặc mở thẳng một tệp .pkg.</summary>
public sealed partial class FtpViewModel
{
    /// <summary>Trang Tệp gắn vào: mở một gói bằng kết nối này.</summary>
    public Func<FtpConnectionInfo, RemoteGame, Task>? OpenPackage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScanText))]
    private string _scanText = string.Empty;

    public bool HasScanText => ScanText.Length > 0;

    /// <summary>Dò /user/app và các ổ ngoài, rồi cho chọn một game.</summary>
    [RelayCommand]
    private async Task FindPackagesAsync(CancellationToken ct)
    {
        if (_connection is not { } info)
        {
            return;
        }

        List<RemoteGame> games;
        try
        {
            var report = new Progress<string>(text => ScanText = FindPackagesCommand.IsRunning ? text : ScanText);
            games = await Task.Run(() => RemotePkgScanner.ScanAsync(info, report, ct), ct);
        }
        catch (Exception ex)
        {
            ScanText = ex is OperationCanceledException ? string.Empty : Loc.F("Ftp.Packages.Failed", ex.Message);
            return;
        }

        if (games.Count == 0)
        {
            ScanText = Loc.T("Ftp.Packages.None");
            return;
        }

        ScanText = string.Empty;
        var options = games.Select(game => new PickOption(game.DisplayTitle,
            Words.Join(game.TitleId, game.Version.Length > 0 ? Loc.F("Meta.Version", game.Version) : null, Formatters.Size(game.PkgSize), game.IsFake ? null : Loc.T("Remote.Files.Retail")), game.IsFake)).ToList();
        if (await PickDialog.ShowAsync(_dialogs.Owner, Loc.T("Ftp.Packages").TrimEnd('…', ' '), Loc.F("Ftp.Packages.Pick", info.Host), options, Loc.T("Ftp.Packages.Open")) is [var picked] && OpenPackage is { } open)
        {
            await open(info, games[picked]);
        }
    }

    /// <summary>Mở tệp .pkg đang chọn ở khung bên phải.</summary>
    [RelayCommand]
    private async Task SeePackageAsync()
    {
        if (_connection is { } info && SelectedRemote.FirstOrDefault(item => !item.IsParent) is { IsDirectory: false } row && Path.GetExtension(row.Name).ToLowerInvariant() is ".pkg" or ".fpkg" && OpenPackage is { } open)
        {
            await open(info, FilesViewModel.PackageAt(row.FullPath, row.Size));
        }
        else
        {
            ScanText = Loc.T("Ftp.Packages.PickPkg");
        }
    }
}
