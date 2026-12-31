using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Thả nhầm đồ PS4 vào trang PS5 (hay ngược lại): nói một câu và mời mở đúng trang, thay vì báo lỗi khó hiểu của bộ đóng gói.</summary>
public sealed partial class MainViewModel
{
    /// <summary>Resign save đã giải mã: chạy ngay trên máy tính.</summary>
    [RelayCommand]
    private void OpenSaveResign() => CurrentPage = AppPage.SaveResign;

    /// <summary>Máy chủ FTP bất kỳ, không cần helper.</summary>
    [RelayCommand]
    private void OpenOtherServer()
    {
        CurrentPage = AppPage.Files;
        Files.SwitchToOtherCommand.Execute(null);
    }

    /// <summary>Nguồn vừa chọn hoặc thả vào trang Tạo PKG / Tạo update của PS5.</summary>
    public async Task AcceptSourceAsync(string path)
    {
        // Chọn nhầm tệp (gói đã đóng, tệp nén) thì chính thẻ nguồn nói và mời mở đúng chỗ; chỉ thư mục game của máy kia mới cần hỏi.
        if (File.Exists(path) || !await BelongsElsewhereAsync(path, SavePlatform.Ps5))
        {
            SetSource(path);
        }
    }

    /// <summary>Tạo PKG cho trang Cài PKG, cùng thiết lập với Hàng chờ (trang Tạo PKG). Nhật ký vào chung nhật ký tạo gói.</summary>
    private async Task<string> BuildForInstallAsync(QueueItemViewModel game, IProgress<Core.Models.BuildProgress> progress, CancellationToken ct)
    {
        var request = CreateQueueRequest(game);
        var outcome = await Task.Run(() => _engine.BuildAsync(request, Enqueue, progress, ct, _ => false, _ => Core.Services.OutputConflictChoice.KeepExisting), ct);
        return outcome.OutputPath;
    }

    /// <summary>true khi thứ này thuộc máy kia: đã hỏi, và đã mở trang đúng nếu người dùng muốn. Trang hiện tại không làm gì thêm.</summary>
    private async Task<bool> BelongsElsewhereAsync(string path, SavePlatform pageIsFor)
    {
        var found = await Task.Run(() => ContentPlatform.Detect(path));
        if (found == null || found == pageIsFor)
        {
            return false;
        }

        var isPackage = File.Exists(path);
        var target = (found, isPackage) switch
        {
            (SavePlatform.Ps4, true) => AppPage.Ps4Extract,
            (SavePlatform.Ps4, false) => AppPage.Ps4Base,
            (_, true) => AppPage.Ps5Extract,
            _ => AppPage.Ps5Build,
        };
        var platform = found == SavePlatform.Ps4 ? "PS4" : "PS5";
        var open = await _dialogs.ConfirmAsync(
            Loc.F(isPackage ? "Platform.IsPackage" : "Platform.IsFolder", platform),
            Loc.F("Platform.Offer", Loc.T(isPackage ? "Nav.Ps5Extract" : "Nav.Ps5Build"), platform),
            Loc.T("Platform.Open"),
            Loc.T("Common.Cancel"));
        if (!open)
        {
            return true;
        }

        CurrentPage = target;
        switch (target)
        {
            case AppPage.Ps5Extract when !Extraction.IsBusy:
                Extraction.LoadPackage(path);
                break;
            case AppPage.Ps5Build when !IsBuilding:
                SetSource(path);
                break;
            case AppPage.Ps4Extract or AppPage.Ps4Base:
                Ps4.DropPath(path, toBase: false);
                break;
        }

        return true;
    }
}
