using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.Xmas;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Cỡ nút / chữ thanh bên (cửa sổ Giao diện).</summary>
public enum SidebarSizeMode
{
    Small,
    Medium,
    Large,
    Auto,
}

/// <summary>Kiểu danh sách công cụ trên thanh bên (cửa sổ Giao diện).</summary>
public enum SidebarLayoutMode
{
    /// <summary>Hai cột khi thanh bên đủ rộng, một cột khi kéo hẹp.</summary>
    Auto,

    /// <summary>Luôn lưới hai cột (như PSVIETHOA STUDIO).</summary>
    Grid,

    /// <summary>Luôn một cột, ô gọn.</summary>
    Single,

    /// <summary>Danh sách chi tiết như 3.0: biểu tượng, tên, dòng phụ, số thứ tự.</summary>
    List,
}

/// <summary>
/// Tuỳ chỉnh giao diện (cửa sổ Giao diện ở chân thanh bên): theme, cỡ và kiểu thanh bên, khung Hệ thống, hiệu ứng chuyển động và từng
/// hiệu ứng Giáng sinh. Mọi thay đổi áp dụng ngay và được lưu ngay; MainWindow.Xmas theo dõi các thuộc tính Giáng sinh để bật / tắt lớp hình.
/// </summary>
public partial class MainViewModel
{
    private bool _loadingAppearance;

    [ObservableProperty] private SidebarSizeMode _sidebarSizeMode = SidebarSizeMode.Medium;
    [ObservableProperty] private SidebarLayoutMode _sidebarLayoutMode = SidebarLayoutMode.List;
    [ObservableProperty] private bool _showSystemPanel = true;
    [ObservableProperty] private bool _systemPanelCollapsed;
    [ObservableProperty] private bool _systemPanelCpuName = true;
    [ObservableProperty] private bool _systemPanelCpuTemp = true;
    [ObservableProperty] private bool _systemPanelDisks = true;
    [ObservableProperty] private bool _animationsEnabled = true;

    [ObservableProperty] private bool _xmasTheme = true;
    [ObservableProperty] private bool _xmasSnow = true;
    [ObservableProperty] private bool _xmasLights = true;
    [ObservableProperty] private bool _xmasSleigh = true;
    [ObservableProperty] private bool _xmasScenes = true;
    [ObservableProperty] private bool _xmasSnowCaps = true;
    [ObservableProperty] private bool _xmasMusicOn;
    [ObservableProperty] private double _xmasVolume = 0.35;

    /// <summary>Khung Hệ thống: thanh bên mở rộng và người dùng không tắt (Windows đủ số liệu; macOS / Linux chỉ tải CPU).</summary>
    public bool ShowSystemHost => SystemPanelSupported && ShowSystemPanel && !IsSidebarCompact;

    public bool SystemPanelSupported => SystemMonitors.Supported;

    /// <summary>Nhiệt độ CPU và danh sách ổ chỉ có trên Windows.</summary>
    public bool SystemSensorsSupported => OperatingSystem.IsWindows();

    /// <summary>Nhạc nền chỉ có trên Windows (Media Foundation) và macOS (afplay).</summary>
    public bool MusicSupported => XmasMusic.Supported;

    /// <summary>Đã kéo đổi bề rộng thanh bên (nút "Bề rộng tự động" trong cửa sổ Giao diện).</summary>
    public bool HasCustomSidebarWidth => SidebarUserWidth != null;

    // ───── Theme (ThemeManager): theme gốc "Dark" là mặc định ─────

    [ObservableProperty] private string _currentTheme = ThemeManager.DarkKey;

    /// <summary>Theme tối dùng gần nhất — nút mặt trời / mặt trăng trả về theme này khi rời theme Sáng.</summary>
    private string _lastDarkTheme = ThemeManager.DarkKey;

    /// <summary>Đang đồng bộ IsDarkTheme từ CurrentTheme (không đổi ngược lại theme).</summary>
    private bool _syncingTheme;

    public bool IsViceCityTheme => CurrentTheme == ThemeManager.ViceCityKey;

    // ───── RadioButton hai chiều (giống LanguageVi / LanguageEn) ─────

    public bool ThemeDark { get => CurrentTheme == ThemeManager.DarkKey; set { if (value) CurrentTheme = ThemeManager.DarkKey; } }

    public bool ThemeLight { get => CurrentTheme == ThemeManager.LightKey; set { if (value) CurrentTheme = ThemeManager.LightKey; } }

    public bool ThemeViceCity { get => CurrentTheme == ThemeManager.ViceCityKey; set { if (value) CurrentTheme = ThemeManager.ViceCityKey; } }

    // ───── Hộp chọn giao diện lần đầu: Mặc định / Sáng / Giáng sinh / Vice City ─────

    /// <summary>Chưa chọn theme lần nào (bỏ qua khi chạy chụp màn hình tự động).</summary>
    public bool NeedsThemeChoice => !_settings.ThemeChosen && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"));

    public bool ChoiceDefault { get => ThemeDark && !XmasTheme; set { if (value) PickTheme("Default"); } }

    public bool ChoiceLight { get => ThemeLight; set { if (value) PickTheme("Light"); } }

    public bool ChoiceXmas { get => ThemeDark && XmasTheme; set { if (value) PickTheme("Xmas"); } }

    public bool ChoiceViceCity { get => ThemeViceCity; set { if (value) PickTheme("ViceCity"); } }

    /// <summary>Áp ngay (cửa sổ chính phía sau là bản xem trước). Giáng sinh = theme gốc + hiệu ứng Noel.</summary>
    public void PickTheme(string choice)
    {
        switch (choice)
        {
            case "Light":
                XmasTheme = false;
                CurrentTheme = ThemeManager.LightKey;
                break;
            case "Xmas":
                CurrentTheme = ThemeManager.DarkKey;
                XmasTheme = true;
                break;
            case "ViceCity":
                CurrentTheme = ThemeManager.ViceCityKey;
                break;
            default:
                XmasTheme = false;
                CurrentTheme = ThemeManager.DarkKey;
                break;
        }

        NotifyThemeChoices();
    }

    /// <summary>
    /// Mở hộp chọn lần đầu: theme gốc được chọn sẵn. Theme Sáng / Vice City đã lưu từ trước thì giữ; Giáng sinh tự bật từ bản 3.2 (chưa ai
    /// chọn) nên về theme gốc.
    /// </summary>
    public void PrepareThemeChoice()
    {
        if (ThemeDark)
        {
            PickTheme("Default");
        }
    }

    public void ConfirmThemeChoice()
    {
        _settings.ThemeChosen = true;
        SettingsService.Save(_settings);
        OnPropertyChanged(nameof(NeedsThemeChoice));
    }

    // ───── Thông báo khi mở app ─────

    /// <summary>1 = cảnh báo virus trên bản macOS (3.4.0). Có thông báo mới thì tăng số này để hiện lại.</summary>
    public const int SecurityNoticeRevision = 1;

    /// <summary>Hiện mỗi lần mở app, trên mọi hệ điều hành, tới khi bấm "Không hiển thị lại" (bỏ qua khi chạy chụp màn hình tự động).</summary>
    public bool NeedsSecurityNotice =>
        _settings.SecurityNoticeRevision < SecurityNoticeRevision &&
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"));

    /// <summary>Nút "Không hiển thị lại".</summary>
    public void DismissSecurityNotice()
    {
        if (_settings.SecurityNoticeRevision < SecurityNoticeRevision)
        {
            _settings.SecurityNoticeRevision = SecurityNoticeRevision;
            SettingsService.Save(_settings);
        }
    }

    private void NotifyThemeChoices()
    {
        OnPropertyChanged(nameof(ChoiceDefault));
        OnPropertyChanged(nameof(ChoiceLight));
        OnPropertyChanged(nameof(ChoiceXmas));
        OnPropertyChanged(nameof(ChoiceViceCity));
    }

    partial void OnCurrentThemeChanged(string value)
    {
        var theme = ThemeManager.Find(value);
        if (!string.Equals(value, theme.Key, StringComparison.Ordinal))
        {
            CurrentTheme = theme.Key;
            return;
        }

        if (theme.IsDark)
        {
            _lastDarkTheme = theme.Key;
        }

        // Tắt Giáng sinh TRƯỚC khi gắn bảng màu: Giáng sinh trả màu gốc cho các brush nó đã đổi.
        if (theme.ExcludesXmas && XmasTheme)
        {
            XmasTheme = false;
        }

        ThemeManager.Apply(theme);
        _syncingTheme = true;
        try
        {
            IsDarkTheme = theme.IsDark;
        }
        finally
        {
            _syncingTheme = false;
        }

        OnPropertyChanged(nameof(ThemeDark));
        OnPropertyChanged(nameof(ThemeLight));
        OnPropertyChanged(nameof(ThemeViceCity));
        OnPropertyChanged(nameof(IsViceCityTheme));
        NotifyThemeChoices();
        if (!string.Equals(_settings.Theme, theme.Key, StringComparison.Ordinal))
        {
            _settings.Theme = theme.Key;
            SaveAppearance();
        }
    }

    public bool SizeSmall { get => SidebarSizeMode == SidebarSizeMode.Small; set { if (value) SidebarSizeMode = SidebarSizeMode.Small; } }

    public bool SizeMedium { get => SidebarSizeMode == SidebarSizeMode.Medium; set { if (value) SidebarSizeMode = SidebarSizeMode.Medium; } }

    public bool SizeLarge { get => SidebarSizeMode == SidebarSizeMode.Large; set { if (value) SidebarSizeMode = SidebarSizeMode.Large; } }

    public bool SizeAuto { get => SidebarSizeMode == SidebarSizeMode.Auto; set { if (value) SidebarSizeMode = SidebarSizeMode.Auto; } }

    public bool LayoutAuto { get => SidebarLayoutMode == SidebarLayoutMode.Auto; set { if (value) SidebarLayoutMode = SidebarLayoutMode.Auto; } }

    public bool LayoutGrid { get => SidebarLayoutMode == SidebarLayoutMode.Grid; set { if (value) SidebarLayoutMode = SidebarLayoutMode.Grid; } }

    public bool LayoutSingle { get => SidebarLayoutMode == SidebarLayoutMode.Single; set { if (value) SidebarLayoutMode = SidebarLayoutMode.Single; } }

    public bool LayoutList { get => SidebarLayoutMode == SidebarLayoutMode.List; set { if (value) SidebarLayoutMode = SidebarLayoutMode.List; } }

    /// <summary>Đọc lựa chọn đã lưu (gọi từ RestorePage, sau khi nạp cài đặt).</summary>
    private void LoadAppearance()
    {
        _loadingAppearance = true;
        try
        {
            SidebarSizeMode = Enum.TryParse<SidebarSizeMode>(_settings.SidebarSize, true, out var size) && Enum.IsDefined(size) ? size : SidebarSizeMode.Medium;
            SidebarLayoutMode = Enum.TryParse<SidebarLayoutMode>(_settings.SidebarLayout, true, out var layout) && Enum.IsDefined(layout) ? layout : SidebarLayoutMode.List;
            ShowSystemPanel = _settings.ShowSystemPanel;
            SystemPanelCollapsed = _settings.SystemPanelCollapsed;
            SystemPanelCpuName = _settings.SystemPanelCpuName;
            SystemPanelCpuTemp = _settings.SystemPanelCpuTemp;
            SystemPanelDisks = _settings.SystemPanelDisks;
            AnimationsEnabled = _settings.Animations;
            XmasTheme = _settings.XmasTheme && !ThemeManager.Find(CurrentTheme).ExcludesXmas;
            XmasSnow = _settings.XmasSnow;
            XmasLights = _settings.XmasLights;
            XmasSleigh = _settings.XmasSleigh;
            XmasScenes = _settings.XmasScenes;
            XmasSnowCaps = _settings.XmasSnowCaps;
            XmasMusicOn = _settings.XmasMusic;
            XmasVolume = Math.Clamp(_settings.XmasVolume, 0, 1);
        }
        finally
        {
            _loadingAppearance = false;
        }

        UpdateSidebarScale();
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
    private void ApplyMotion() =>
        Motion.Suppressed = !AnimationsEnabled || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"));

    partial void OnSidebarSizeModeChanged(SidebarSizeMode value)
    {
        _settings.SidebarSize = value.ToString();
        UpdateSidebarScale();
        OnPropertyChanged(nameof(SizeSmall));
        OnPropertyChanged(nameof(SizeMedium));
        OnPropertyChanged(nameof(SizeLarge));
        OnPropertyChanged(nameof(SizeAuto));
        SaveAppearance();
    }

    partial void OnSidebarLayoutModeChanged(SidebarLayoutMode value)
    {
        _settings.SidebarLayout = value.ToString();
        UpdateNavColumns();
        OnPropertyChanged(nameof(LayoutAuto));
        OnPropertyChanged(nameof(LayoutGrid));
        OnPropertyChanged(nameof(LayoutSingle));
        OnPropertyChanged(nameof(LayoutList));
        SaveAppearance();
    }

    partial void OnShowSystemPanelChanged(bool value)
    {
        _settings.ShowSystemPanel = value;
        OnPropertyChanged(nameof(ShowSystemHost));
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

    partial void OnXmasThemeChanged(bool value)
    {
        // Bật Noel khi đang ở Vice City: về theme gốc trước (gỡ bảng màu Vice City) rồi lớp Giáng sinh mới đổi màu.
        if (value && ThemeManager.Find(CurrentTheme).ExcludesXmas)
        {
            CurrentTheme = ThemeManager.DarkKey;
        }

        _settings.XmasTheme = value;
        NotifyThemeChoices();
        SaveAppearance();
    }

    partial void OnXmasSnowChanged(bool value)
    {
        _settings.XmasSnow = value;
        SaveAppearance();
    }

    partial void OnXmasLightsChanged(bool value)
    {
        _settings.XmasLights = value;
        SaveAppearance();
    }

    partial void OnXmasSleighChanged(bool value)
    {
        _settings.XmasSleigh = value;
        SaveAppearance();
    }

    partial void OnXmasScenesChanged(bool value)
    {
        _settings.XmasScenes = value;
        SaveAppearance();
    }

    partial void OnXmasSnowCapsChanged(bool value)
    {
        _settings.XmasSnowCaps = value;
        SaveAppearance();
    }

    partial void OnXmasMusicOnChanged(bool value)
    {
        _settings.XmasMusic = value;
        SaveAppearance();
    }

    /// <summary>Âm lượng: MainWindow.Xmas đổi âm lượng đang phát và lưu (gom các lần kéo thanh trượt).</summary>
    partial void OnXmasVolumeChanged(double value) => _settings.XmasVolume = Math.Round(Math.Clamp(value, 0, 1), 2);

    /// <summary>Nút "Bề rộng tự động" trong cửa sổ Giao diện (giống nháy đúp mép phải thanh bên).</summary>
    [RelayCommand]
    private void AutoSidebarWidth() => ResetSidebarWidth();

    /// <summary>Khôi phục mặc định: theme gốc, thanh bên cỡ Vừa / kiểu Chi tiết (như 3.0) / bề rộng tự động, mọi hiệu ứng bật, nhạc nền tắt.</summary>
    [RelayCommand]
    private void ResetAppearance()
    {
        CurrentTheme = ThemeManager.DarkKey;
        SidebarSizeMode = SidebarSizeMode.Medium;
        SidebarLayoutMode = SidebarLayoutMode.List;
        ResetSidebarWidth();
        ShowSystemPanel = true;
        SystemPanelCollapsed = false;
        SystemPanelCpuName = true;
        SystemPanelCpuTemp = true;
        SystemPanelDisks = true;
        AnimationsEnabled = true;
        XmasTheme = true;
        XmasSnow = true;
        XmasLights = true;
        XmasSleigh = true;
        XmasScenes = true;
        XmasSnowCaps = true;
        XmasMusicOn = false;
        SettingsService.Save(_settings);
    }
}
