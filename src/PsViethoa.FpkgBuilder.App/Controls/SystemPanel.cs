using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Khung "Hệ thống" ở thanh bên (port từ PSVIETHOA STUDIO 2.1.0): tên CPU, tải CPU %, nhiệt CPU, rồi mỗi ổ vật lý một khối
/// (chữ ổ, kiểu + model, nhiệt độ, % bận, tốc độ đọc/ghi). Thanh chuyển vàng rồi đỏ khi gần ngưỡng; màu theo theme đang dùng.
/// Windows: PDH + IOCTL, không cần quyền admin / driver. macOS / Linux: tên CPU và tải CPU.
/// <para>Không để khung phình to: bấm tiêu đề để thu gọn còn một dòng; tên CPU, nhiệt CPU, danh sách ổ ẩn được riêng (cửa sổ Giao diện)
/// và phần nào ẩn thì không đọc cảm biến của phần đó; danh sách ổ cao tối đa <see cref="MaxDiskRows"/> ổ rồi cuộn.</para>
/// Bộ đọc chỉ chạy khi khung đang hiện và cửa sổ không thu nhỏ — tắt khung là dừng hẳn việc đọc cảm biến.
/// </summary>
public sealed class SystemPanel : UserControl
{
    public static readonly StyledProperty<bool> CollapsedProperty =
        AvaloniaProperty.Register<SystemPanel, bool>(nameof(Collapsed), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowCpuNameProperty = AvaloniaProperty.Register<SystemPanel, bool>(nameof(ShowCpuName), true);

    public static readonly StyledProperty<bool> ShowCpuTempProperty = AvaloniaProperty.Register<SystemPanel, bool>(nameof(ShowCpuTemp), true);

    public static readonly StyledProperty<bool> ShowDisksProperty = AvaloniaProperty.Register<SystemPanel, bool>(nameof(ShowDisks), true);

    /// <summary>Số ổ hiện tối đa trước khi danh sách cuộn.</summary>
    private const int MaxDiskRows = 3;

    private const double DiskRowHeight = 41;

    private sealed record Meter(TextBlock Value, ProgressBar Bar);

    private sealed record DiskRow(TextBlock Name, TextBlock Temp, ProgressBar Busy, TextBlock Speed);

    // Brush dùng chung, đổi màu tại chỗ theo token của theme (Tokens.axaml / ThemeManager) nên mọi chữ / thanh cập nhật ngay.
    private readonly SolidColorBrush Ink = new(), Muted = new(), Faint = new(), Track = new(), Accent = new(), CardBg = new(), CardLine = new();
    private readonly SolidColorBrush Ok = new(), Warn = new(), Danger = new();
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Menlo, monospace");
    private static readonly Lazy<(string Short, string Full)> Cpu = new(ReadCpuName);

    private readonly StackPanel _disks = new();
    private readonly ScrollViewer _diskScroll;
    private readonly TextBlock _title = new() { FontSize = 10.5, FontWeight = FontWeight.Bold, LetterSpacing = 0.8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _rate = new() { FontSize = 9.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _summary = new() { FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly PathIcon _chevron = new() { Width = 10, Height = 10, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _cpuName = new() { FontSize = 11, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 5) };
    private readonly TextBlock _cpuLabel = new(), _tempLabel = new();
    private readonly Meter _cpuLoad, _cpuTemp;
    private readonly StackPanel _loadBox, _tempBox;
    private readonly Grid _cpuRow;
    private readonly Border _head;
    private readonly Dictionary<int, DiskRow> _rows = [];
    private readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromSeconds(1) };
    private ISystemMonitor? _monitor;
    private string _diskKey = "", _tempSource = "?";
    private int _seen = -1;
    private bool _themeQueued;

    public SystemPanel()
    {
        _title.Foreground = Faint;
        _rate.Foreground = Faint;
        _summary.Foreground = Ink;
        _chevron.Foreground = Faint;
        _cpuName.Foreground = Muted;
        IsVisible = SystemMonitors.Supported;
        Focusable = false;

        // Tiêu đề bấm được: thu gọn / mở rộng.
        var headGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        Grid.SetColumn(_rate, 2);
        Grid.SetColumn(_summary, 2);
        Grid.SetColumn(_chevron, 3);
        _rate.HorizontalAlignment = HorizontalAlignment.Right;
        _summary.HorizontalAlignment = HorizontalAlignment.Right;
        headGrid.Children.Add(_title);
        headGrid.Children.Add(_rate);
        headGrid.Children.Add(_summary);
        headGrid.Children.Add(_chevron);
        _head = new Border { Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = headGrid, Padding = new Thickness(0, 1) };
        _head.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(_head).Properties.IsLeftButtonPressed)
            {
                Collapsed = !Collapsed;
                e.Handled = true;
            }
        };

        _cpuLoad = MakeMeter(_cpuLabel, out _loadBox);
        _cpuTemp = MakeMeter(_tempLabel, out _tempBox);
        _cpuRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,*"), Margin = new Thickness(0, 0, 0, 1) };
        Grid.SetColumn(_tempBox, 2);
        _cpuRow.Children.Add(_loadBox);
        _cpuRow.Children.Add(_tempBox);
        _diskScroll = new ScrollViewer
        {
            Content = _disks,
            MaxHeight = MaxDiskRows * DiskRowHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        Content = new Border
        {
            Background = CardBg,
            BorderBrush = CardLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 7, 10, 8),
            Child = new StackPanel { Spacing = 0, Children = { _head, _cpuName, _cpuRow, _diskScroll } }
        };
        ApplyTheme();
        Texts();
        Arrange();
        Loc.Current.LanguageChanged += (_, _) => Dispatcher.UIThread.Post(() => { Texts(); _diskKey = ""; });
        _ui.Tick += (_, _) => Pump();
        AttachedToVisualTree += (_, _) => { ApplyTheme(); _ui.Start(); Pump(); };
        DetachedFromVisualTree += (_, _) => { _ui.Stop(); StopMonitor(); };
        ActualThemeVariantChanged += (_, _) => QueueTheme();
        ResourcesChanged += (_, _) => QueueTheme();
    }

    /// <summary>Thu gọn còn một dòng tiêu đề + tóm tắt "CPU 30 % · 45 °C" (bấm tiêu đề để đổi; lưu trong cài đặt).</summary>
    public bool Collapsed
    {
        get => GetValue(CollapsedProperty);
        set => SetValue(CollapsedProperty, value);
    }

    public bool ShowCpuName
    {
        get => GetValue(ShowCpuNameProperty);
        set => SetValue(ShowCpuNameProperty, value);
    }

    public bool ShowCpuTemp
    {
        get => GetValue(ShowCpuTempProperty);
        set => SetValue(ShowCpuTempProperty, value);
    }

    public bool ShowDisks
    {
        get => GetValue(ShowDisksProperty);
        set => SetValue(ShowDisksProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CollapsedProperty || change.Property == ShowCpuNameProperty)
        {
            Arrange();
        }
        else if (change.Property == ShowCpuTempProperty || change.Property == ShowDisksProperty)
        {
            // Bộ đọc mới chỉ đọc những phần đang hiện (tắt nhiệt / ổ là không còn truy vấn cảm biến đó).
            StopMonitor();
            _diskKey = "";
            Arrange();
            if (IsAttached)
            {
                Pump();
            }
        }
    }

    private bool IsAttached => TopLevel.GetTopLevel(this) != null;

    private bool TempVisible => ShowCpuTemp && (_monitor?.HasCpuTemp ?? OperatingSystem.IsWindows());

    private bool DisksVisible => ShowDisks && (_monitor?.HasDisks ?? OperatingSystem.IsWindows());

    /// <summary>Ẩn / hiện các phần theo lựa chọn; ô nhiệt ẩn thì thanh tải CPU chiếm cả hàng.</summary>
    private void Arrange()
    {
        var open = !Collapsed;
        _cpuName.IsVisible = open && ShowCpuName;
        _cpuRow.IsVisible = open;
        _tempBox.IsVisible = TempVisible;
        Grid.SetColumnSpan(_loadBox, TempVisible ? 1 : 3);
        _diskScroll.IsVisible = open && DisksVisible;
        _rate.IsVisible = open;
        _summary.IsVisible = !open;
        _chevron.Data = Application.Current?.FindResource(open ? "IconChevronDown" : "IconChevronRight") as Geometry;
        _head.Margin = new Thickness(0, 0, 0, open ? 2 : 0);
    }

    /// <summary>Một theme tự vẽ (Vice City, Giáng sinh…) đổi hàng chục token liên tiếp: gom lại thành một lần đổi màu.</summary>
    private void QueueTheme()
    {
        if (_themeQueued)
        {
            return;
        }

        _themeQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _themeQueued = false;
            ApplyTheme();
        }, DispatcherPriority.Background);
    }

    private void ApplyTheme()
    {
        var light = ActualThemeVariant == ThemeVariant.Light;
        Ink.Color = Token("FgBrush", light ? "#0F172A" : "#F8FAFC");
        Muted.Color = Token("FgMutedBrush", light ? "#64748B" : "#94A3B8");
        Faint.Color = Token("FgFaintBrush", light ? "#94A3B8" : "#64748B");
        Accent.Color = Token("AccentBrush", light ? "#16A34A" : "#22C55E");
        Ok.Color = Accent.Color;
        Warn.Color = Token("WarningBrush", light ? "#B45309" : "#FBBF24");
        Danger.Color = Token("DangerBrush", light ? "#DC2626" : "#F87171");
        var border = Token("BorderBrush", light ? "#D9E0EA" : "#334155");
        CardLine.Color = border;
        Track.Color = WithAlpha(border, 0x80);
        CardBg.Color = WithAlpha(Token("CardBrush", light ? "#FFFFFF" : "#1B2336"), 0xCC);
    }

    private Color Token(string key, string fallback)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var value))
        {
            if (value is ISolidColorBrush brush) return brush.Color;
            if (value is Color color) return color;
        }

        return Color.Parse(fallback);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private void Texts()
    {
        _title.Text = Loc.T("Sys.Title");
        _rate.Text = Loc.T("Sys.Rate");
        _cpuLabel.Text = "CPU";
        _tempLabel.Text = Loc.T("Sys.CpuTemp");
        var (shortName, full) = Cpu.Value;
        _cpuName.Text = shortName.Length > 0 ? shortName : "CPU · " + Loc.F("Sys.Threads", Environment.ProcessorCount);
        ToolTip.SetTip(_cpuName, Loc.F("Sys.CpuTip", full.Length > 0 ? full : "CPU", Environment.ProcessorCount));
        ToolTip.SetTip(_loadBox, Loc.T("Sys.CpuLoadTip"));
        ToolTip.SetTip(_head, Loc.T("Sys.CollapseTip"));
        _tempSource = "?";
    }

    /// <summary>Mỗi giây: bật bộ đọc khi khung hiện, tắt hẳn khi khung ẩn / cửa sổ thu nhỏ, rồi vẽ số liệu mới (nếu có).</summary>
    private void Pump()
    {
        var run = SystemMonitors.Supported && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is not Window { WindowState: WindowState.Minimized };
        if (!run)
        {
            StopMonitor();
            return;
        }

        if (_monitor == null)
        {
            _monitor = SystemMonitors.Create(ShowCpuTemp, ShowDisks);
            _seen = -1;
            Arrange();
        }

        if (_monitor == null || _monitor.Version == _seen)
        {
            return;
        }

        _seen = _monitor.Version;
        Update(_monitor.Latest);
    }

    private void StopMonitor()
    {
        _monitor?.Dispose();
        _monitor = null;
    }

    /// <summary>Tên CPU (Windows: registry; macOS: sysctl machdep.cpu.brand_string; Linux: /proc/cpuinfo), gọn lại: bỏ (R)/(TM)/"CPU @ x GHz".</summary>
    private static (string Short, string Full) ReadCpuName()
    {
        var full = "";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                full = key?.GetValue("ProcessorNameString") as string ?? "";
            }
            else if (OperatingSystem.IsMacOS())
            {
                full = MacSysctl("machdep.cpu.brand_string");
            }
            else if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                full = File.ReadLines("/proc/cpuinfo")
                    .Select(line => line.Split(':', 2))
                    .FirstOrDefault(parts => parts.Length == 2 && parts[0].Trim() is "model name" or "Model")?[1] ?? "";
            }
        }
        catch (Exception)
        {
        }

        full = full.Trim();
        if (full.Length == 0) return ("", "");
        var s = Regex.Replace(full, @"\((R|TM|tm|r)\)|®|™", "");
        s = Regex.Replace(s, @"\s+(CPU\s*)?@\s*[\d.]+\s*GHz", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+(\d+-Core|\w+-Core)\s+Processor$|\s+Processor$|\s+CPU$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s{2,}", " ").Trim();
        return (s, full);
    }

    private static string MacSysctl(string name)
    {
        nint length = 0;
        if (sysctlbyname(name, null, ref length, IntPtr.Zero, 0) != 0 || length <= 1 || length > 4096) return "";
        var buffer = new byte[length];
        if (sysctlbyname(name, buffer, ref length, IntPtr.Zero, 0) != 0) return "";
        return Encoding.UTF8.GetString(buffer, 0, (int)Math.Min(length, buffer.Length)).TrimEnd('\0');
    }

    [DllImport("libc")]
    private static extern int sysctlbyname(string name, byte[]? oldp, ref nint oldlenp, IntPtr newp, nint newlen);

    private Meter MakeMeter(TextBlock label, out StackPanel box)
    {
        label.FontSize = 9.5;
        label.FontWeight = FontWeight.Bold;
        label.Foreground = Faint;
        label.VerticalAlignment = VerticalAlignment.Center;
        var value = new TextBlock { Text = "—", FontFamily = Mono, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Right };
        var grid = new Grid();
        grid.Children.Add(label);
        grid.Children.Add(value);
        box = new StackPanel { Children = { grid, NewBar(5, new Thickness(0, 3, 0, 0)) } };
        return new Meter(value, (ProgressBar)box.Children[1]);
    }

    /// <summary>Thanh mảnh: MinWidth = 0 để hai thanh đặt cạnh nhau không tràn khỏi cột hẹp của thanh bên (Fluent đặt sẵn bề rộng tối thiểu cho ProgressBar).</summary>
    private ProgressBar NewBar(double height, Thickness margin) => new()
    {
        Height = height,
        MinHeight = height,
        MinWidth = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Minimum = 0,
        Maximum = 100,
        Margin = margin,
        Background = Track,
        Foreground = Ok,
        CornerRadius = new CornerRadius(height / 2),
    };

    private void Set(Meter m, string text, double percent, IBrush tone)
    {
        if (m.Value.Text != text) m.Value.Text = text;
        m.Bar.Value = Math.Clamp(percent, 0, 100);
        m.Bar.Foreground = tone;
        m.Value.Foreground = ReferenceEquals(tone, Ok) ? Ink : tone;
    }

    private IBrush Tone(double value, double warn, double danger) => value >= danger ? Danger : value >= warn ? Warn : Ok;

    private static string Rate(double bps) => bps >= 1024 * 1024 ? $"{bps / 1048576:0} MB/s" : bps >= 1024 ? $"{bps / 1024:0} KB/s" : "0";

    private void Update(SystemSample? s)
    {
        if (s == null)
        {
            Set(_cpuLoad, "—", 0, Ok);
            Set(_cpuTemp, "—", 0, Ok);
            _summary.Text = "CPU —";
            return;
        }

        Set(_cpuLoad, $"{s.CpuPercent:0} %", s.CpuPercent, Tone(s.CpuPercent, 75, 92));
        var cpuTone = Tone(s.CpuPercent, 75, 92);
        _summary.Text = TempVisible && s.CpuTempC is { } summaryTemp ? $"CPU {s.CpuPercent:0} % · {summaryTemp} °C" : $"CPU {s.CpuPercent:0} %";
        _summary.Foreground = ReferenceEquals(cpuTone, Ok) ? Ink : cpuTone;
        if (TempVisible)
        {
            if (s.CpuTempSource != _tempSource)
            {
                _tempSource = s.CpuTempSource;
                ToolTip.SetTip(_tempBox, Loc.T(_tempSource switch
                {
                    "ASUS" => "Sys.TempAsus",
                    "ACPI" => "Sys.TempAcpi",
                    "ACPI-static" => "Sys.TempStatic",
                    _ => "Sys.TempNone"
                }));
            }

            if (s.CpuTempC is { } ct) Set(_cpuTemp, $"{ct} °C", ct, Tone(ct, 85, 95));
            else Set(_cpuTemp, "—", 0, Ok);
        }

        if (!DisksVisible)
        {
            return;
        }

        // Ổ có chữ (C:, D:…) lên trước theo chữ cái; ổ không gắn chữ xuống cuối.
        var disks = s.Disks.OrderBy(d => d.Letters.Length == 0).ThenBy(d => d.Letters, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Number).ToList();
        var key = string.Join(",", disks.Select(d => $"{d.Number}:{d.Letters}:{d.Model}"));
        if (key != _diskKey)
        {
            _diskKey = key;
            Rebuild(disks);
        }

        foreach (var d in disks)
        {
            if (!_rows.TryGetValue(d.Number, out var r)) continue;
            var warn = d.WarnC ?? 70;
            var tempText = d.TempC is { } t ? $"{t} °C" : "— °C";
            if (r.Temp.Text != tempText) r.Temp.Text = tempText;
            r.Temp.Foreground = d.TempC is { } tc ? (tc >= warn ? Danger : tc >= warn - 8 ? Warn : Ink) : Faint;
            r.Busy.Value = d.BusyPercent;
            r.Busy.Foreground = d.BusyPercent >= 95 ? Warn : Ok;
            var active = d.ReadBps + d.WriteBps > 1024 * 1024;
            var text = $"{d.BusyPercent,3:0}%  ↓{Rate(d.ReadBps)} ↑{Rate(d.WriteBps)}";
            if (r.Speed.Text != text) r.Speed.Text = text;
            r.Speed.Foreground = active ? Accent : Muted;
            r.Name.Foreground = active ? Accent : Ink;
        }
    }

    private void Rebuild(IReadOnlyList<DiskSample> disks)
    {
        _disks.Children.Clear();
        _rows.Clear();
        foreach (var d in disks)
        {
            var name = new TextBlock { Text = d.Letters.Length > 0 ? d.Letters : Loc.F("Sys.Disk", d.Number), FontFamily = Mono, FontWeight = FontWeight.Bold, FontSize = 11.5, Foreground = Ink, Margin = new Thickness(0, 0, 6, 0) };
            var temp = new TextBlock { FontFamily = Mono, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
            var model = new TextBlock { Text = (d.Kind.Length > 0 ? d.Kind + " · " : "") + d.Model, FontSize = 10.5, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var title = new DockPanel { Margin = new Thickness(0, 6, 0, 2) };
            DockPanel.SetDock(name, Dock.Left);
            DockPanel.SetDock(temp, Dock.Right);
            title.Children.Add(name);
            title.Children.Add(temp);
            title.Children.Add(model);

            var busy = NewBar(4, default);
            busy.VerticalAlignment = VerticalAlignment.Center;
            var speed = new TextBlock { FontFamily = Mono, FontSize = 10, Foreground = Muted, Margin = new Thickness(8, 0, 0, 0) };
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(speed, 1);
            line.Children.Add(busy);
            line.Children.Add(speed);
            var block = new StackPanel { Children = { title, line } };
            ToolTip.SetTip(block, Loc.F("Sys.DiskTip", d.Number, d.Model, d.Kind.Length > 0 ? "(" + d.Kind + ")" : "",
                d.WarnC is { } w ? Loc.F("Sys.DiskWarn", w) : ""));
            _disks.Children.Add(block);
            _rows[d.Number] = new DiskRow(name, temp, busy, speed);
        }
    }
}
