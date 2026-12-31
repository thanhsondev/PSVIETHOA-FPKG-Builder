using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls.Ios;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Tấm Cài đặt: màu theo thanh chọn, độ trong của kính, nhật ký và gói nhật ký để gửi.</summary>
public sealed partial class MainViewModel
{
    private static readonly string[] ThemeKeys = [ThemeManager.SystemKey, ThemeManager.LightKey, ThemeManager.DarkKey];

    public int ThemeIndex
    {
        get => Array.IndexOf(ThemeKeys, CurrentTheme);
        set
        {
            if (value >= 0 && value < ThemeKeys.Length)
            {
                CurrentTheme = ThemeKeys[value];
            }
        }
    }

    /// <summary>Kính mờ thật; tắt thì các thanh nổi có nền đặc.</summary>
    public bool GlassEnabled
    {
        get => !_settings.ReduceTransparency;
        set
        {
            if (_settings.ReduceTransparency == value)
            {
                _settings.ReduceTransparency = !value;
                MotionSettings.UserReduceTransparency = !value;
                SaveAppearance();
                OnPropertyChanged(nameof(GlassEnabled));
            }
        }
    }

    /// <summary>Nhiệt độ và danh sách ổ của máy tính chỉ đọc được trên Windows.</summary>
    public bool ShowSystemSensors => ShowSystemPanel && SystemSensorsSupported;

    /// <summary>Mở trang ủng hộ nhóm bằng trình duyệt mặc định: tiếng Việt → psviethoa.com/donate, tiếng khác → Ko-fi.</summary>
    [RelayCommand]
    private Task OpenDonate() => _dialogs.OpenUriAsync(Loc.Current.Language == Loc.Vietnamese ? AppInfo.DonateUrlVi : AppInfo.KofiUrl);

    // ───────── Nhật ký ─────────

    public bool DetailedLog
    {
        get => _settings.DetailedLog;
        set
        {
            if (_settings.DetailedLog != value)
            {
                _settings.DetailedLog = value;
                DebugLog.ToFile = value;
                SaveAppearance();
                OnPropertyChanged(nameof(DetailedLog));
                DebugLog.Write("App " + AppInfo.Version + " " + AppInfo.PlatformLabel);
            }
        }
    }

    [RelayCommand]
    private Task OpenLogFolderAsync() => _dialogs.OpenFolderAsync(SettingsService.Directory);

    [ObservableProperty] private string _bundleText = string.Empty;

    /// <summary>Một tệp .zip gồm mọi nhật ký đã che mã tài khoản, link và địa chỉ, để người dùng gửi cho người giúp.</summary>
    [RelayCommand]
    private async Task BundleLogsAsync()
    {
        if (await _dialogs.SaveFileAsync(Loc.T("Settings.Bundle"), $"PSVIETHOA-logs-{DateTime.Now:yyyyMMdd-HHmm}.zip", "zip") is not { } target)
        {
            return;
        }

        BundleText = Loc.T("Settings.Bundling");
        try
        {
            var helper = await ReadHelperLogAsync();
            await Task.Run(() => LogBundle.Write(target, helper));
            BundleText = Path.GetFileName(target);
            await _dialogs.OpenFolderAsync(Path.GetDirectoryName(target) ?? target);
        }
        catch (Exception ex)
        {
            BundleText = ex.Message;
        }
    }

    /// <summary>helper.log trên PS5 đang nối; không nối được thì gói vẫn làm, chỉ thiếu tệp này.</summary>
    private async Task<string?> ReadHelperLogAsync()
    {
        if (Hub.Current?.Dot != DotKind.Ok)
        {
            return null;
        }

        try
        {
            var link = Hub.Current.Link;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var bytes = await Task.Run(() => new ConsoleFiles(link).ReadHeadAsync("/data/psviethoa/helper/helper.log", 2 * 1024 * 1024, stop.Token), stop.Token);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            DebugLog.Write("helper.log: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Cửa sổ mở tấm Hướng dẫn.</summary>
    public Action? OpenHelp { get; set; }

    [RelayCommand]
    private void ShowHelp() => OpenHelp?.Invoke();
}
