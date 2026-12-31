using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Tuỳ chỉnh giao diện trong Cài đặt: màu sáng hay tối, thẻ Máy tính này, chuyển động. Mọi thay đổi áp dụng ngay và được lưu ngay.
/// </summary>
public partial class MainViewModel
{
    private bool _loadingAppearance;

    [ObservableProperty] private bool _showSystemPanel;
    [ObservableProperty] private bool _systemPanelCollapsed;
    [ObservableProperty] private bool _systemPanelCpuName = true;
    [ObservableProperty] private bool _systemPanelCpuTemp = true;
    [ObservableProperty] private bool _systemPanelDisks = true;
    [ObservableProperty] private bool _animationsEnabled = true;

    /// <summary>Thông số máy tính (CPU, RAM, ổ) dưới thẻ kết quả của trang đóng gói; Windows đủ số liệu, macOS / Linux chỉ tải CPU.</summary>
    public bool ShowSystemHost => SystemPanelSupported && ShowSystemPanel;

    public bool SystemPanelSupported => SystemMonitors.Supported;

    /// <summary>Nhiệt độ CPU và danh sách ổ chỉ có trên Windows.</summary>
    public bool SystemSensorsSupported => OperatingSystem.IsWindows();

    // ───── Màu (ThemeManager): "Dark" là mặc định ─────

    [ObservableProperty] private string _currentTheme = ThemeManager.DarkKey;

    partial void OnCurrentThemeChanged(string value)
    {
        var theme = ThemeManager.Find(value);
        if (!string.Equals(value, theme.Key, StringComparison.Ordinal))
        {
            CurrentTheme = theme.Key;
            return;
        }

        ThemeManager.Apply(theme);
        OnPropertyChanged(nameof(ThemeIndex));
        if (!string.Equals(_settings.Theme, theme.Key, StringComparison.Ordinal))
        {
            _settings.Theme = theme.Key;
            SaveAppearance();
        }
    }

    /// <summary>Đọc lựa chọn đã lưu (gọi từ RestorePage, sau khi nạp cài đặt).</summary>
    private void LoadAppearance()
    {
        _loadingAppearance = true;
        try
        {
            ShowSystemPanel = _settings.ShowSystemPanel;
            SystemPanelCollapsed = _settings.SystemPanelCollapsed;
            SystemPanelCpuName = _settings.SystemPanelCpuName;
            SystemPanelCpuTemp = _settings.SystemPanelCpuTemp;
            SystemPanelDisks = _settings.SystemPanelDisks;
            AnimationsEnabled = _settings.Animations;
        }
        finally
        {
            _loadingAppearance = false;
        }

        ApplyMotion();
    }

    /// <summary>Lưu ngay (trừ lúc đang nạp) để tắt app đột ngột vẫn giữ lựa chọn.</summary>
    private void SaveAppearance()
    {
        if (!_loadingAppearance)
        {
            SettingsService.Save(_settings);
        }
    }

    /// <summary>Chế độ chụp màn hình tự động luôn tắt chuyển động (ảnh không bắt khung hình dở dang).</summary>
    private void ApplyMotion()
    {
        Motion.Suppressed = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"));
        Motion.SetUserReduced(!AnimationsEnabled);
        Controls.Ios.MotionSettings.UserReduceTransparency = _settings.ReduceTransparency;
        DebugLog.ToFile = _settings.DetailedLog;
        PkgInstaller.Diary = DebugLog.Write;
        PkgInstaller.BufferFolder = () => _suggestedTemporary == null ? TemporaryFolder : null;
    }

    partial void OnShowSystemPanelChanged(bool value)
    {
        _settings.ShowSystemPanel = value;
        OnPropertyChanged(nameof(ShowSystemHost));
        OnPropertyChanged(nameof(ShowSystemSensors));
        SaveAppearance();
    }

    partial void OnSystemPanelCollapsedChanged(bool value)
    {
        _settings.SystemPanelCollapsed = value;
        SaveAppearance();
    }

    partial void OnSystemPanelCpuNameChanged(bool value)
    {
        _settings.SystemPanelCpuName = value;
        SaveAppearance();
    }

    partial void OnSystemPanelCpuTempChanged(bool value)
    {
        _settings.SystemPanelCpuTemp = value;
        SaveAppearance();
    }

    partial void OnSystemPanelDisksChanged(bool value)
    {
        _settings.SystemPanelDisks = value;
        SaveAppearance();
    }

    partial void OnAnimationsEnabledChanged(bool value)
    {
        _settings.Animations = value;
        ApplyMotion();
        SaveAppearance();
    }

    /// <summary>Khôi phục mặc định: đúng như một tệp cài đặt mới (màu tối, thẻ Máy tính này bật, chuyển động bật).</summary>
    [RelayCommand]
    private void ResetAppearance()
    {
        CurrentTheme = ThemeManager.DarkKey;
        ShowSystemPanel = true;
        SystemPanelCollapsed = false;
        SystemPanelCpuName = true;
        SystemPanelCpuTemp = true;
        SystemPanelDisks = true;
        AnimationsEnabled = true;
        SettingsService.Save(_settings);
    }
}
