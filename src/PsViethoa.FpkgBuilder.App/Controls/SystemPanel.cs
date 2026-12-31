using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Nội dung thẻ máy tính ở cột phải các trang đóng gói (port từ PSVIETHOA STUDIO 2.1.0): một hàng như hàng Nhật ký, tên CPU ở trái, tải và nhiệt CPU ở phải, bên dưới là thanh tải; trên Windows
/// bấm vào hàng đó thì mở ra các ổ vật lý (chữ ổ, kiểu + model, nhiệt độ, % bận, tốc độ đọc/ghi). Thanh chuyển vàng rồi đỏ khi gần ngưỡng.
/// Windows: PDH + IOCTL, không cần quyền admin / driver. macOS / Linux: tên CPU và tải CPU, không có gì để mở ra nên hàng không bấm được.
/// <para>Tên CPU, nhiệt CPU, danh sách ổ ẩn được riêng (trong Cài đặt) và phần nào ẩn thì không đọc cảm biến của phần đó; danh sách ổ cao tối đa <see cref="MaxDiskRows"/> ổ rồi cuộn.</para>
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

    private sealed record DiskRow(TextBlock Name, TextBlock Temp, ProgressBar Busy, TextBlock Speed);

    // Brush dùng chung, đổi màu tại chỗ theo token của theme (Tokens.axaml / ThemeManager) nên mọi chữ / thanh cập nhật ngay.
    private readonly SolidColorBrush Ink = new(), Muted = new(), Faint = new(), Track = new(), Accent = new();
    private readonly SolidColorBrush Ok = new(), Warn = new(), Danger = new();
    private static readonly Lazy<(string Short, string Full)> Cpu = new(ReadCpuName);

    private readonly StackPanel _disks = new() { Margin = new Thickness(20, 0, 20, 12) };
    private readonly ScrollViewer _diskScroll;
    private readonly Row _head = new();
    private readonly ProgressBar _load;
    private readonly RelayCommand _toggle;
    private readonly Dictionary<int, DiskRow> _rows = [];
    private readonly DispatcherTimer _ui = new() { Interval = TimeSpan.FromSeconds(1) };
    private ISystemMonitor? _monitor;
    private string _diskKey = "", _tempSource = "?";
    private int _seen = -1;
    private bool _themeQueued;

    public SystemPanel()
    {
        IsVisible = SystemMonitors.Supported;
        Focusable = false;
        _toggle = new RelayCommand(() => Collapsed = !Collapsed);
        _load = NewBar(4, new Thickness(20, 0, 20, 16));
        _diskScroll = new ScrollViewer
        {
            Content = _disks,
            MaxHeight = MaxDiskRows * DiskRowHeight + 12,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        // Không có khung riêng: thẻ chứa nó đã là khung.
        Content = new StackPanel { Children = { _head, _load, _diskScroll } };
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

    /// <summary>Danh sách ổ gấp lại (bấm hàng tên CPU để đổi; lưu trong cài đặt).</summary>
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
        if (change.Property == CollapsedProperty)
        {
            Arrange();
        }
        else if (change.Property == ShowCpuNameProperty)
        {
            Texts();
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

    /// <summary>Ẩn / hiện các phần theo lựa chọn; không có ổ nào để xem thì hàng không bấm được.</summary>
    private void Arrange()
    {
        var disks = DisksVisible;
        _head.Command = disks ? _toggle : null;
        _head.Classes.Set("open", disks && !Collapsed);
        _diskScroll.IsVisible = disks && !Collapsed;
    }

    /// <summary>Đổi sáng / tối làm hàng chục token đổi liên tiếp: gom lại thành một lần đổi màu.</summary>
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
        Ink.Color = Token("IosInk", light ? "#0F172A" : "#F8FAFC");
        Muted.Color = Token("IosInk2", light ? "#64748B" : "#94A3B8");
        Faint.Color = Token("IosInk3", light ? "#94A3B8" : "#64748B");
        Accent.Color = Token("IosTint", light ? "#16A34A" : "#22C55E");
        Ok.Color = Accent.Color;
        Warn.Color = Token("IosWarn", light ? "#B45309" : "#FBBF24");
        Danger.Color = Token("IosRed", light ? "#DC2626" : "#F87171");
        Track.Color = Token("IosFill", light ? "#0E000000" : "#13FFFFFF");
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

    private void Texts()
    {
        var (name, full) = Cpu.Value;
        _head.Header = ShowCpuName && name.Length > 0 ? name : Loc.T("Computer.Title");
        _tip = Loc.F("Sys.CpuTip", full.Length > 0 ? full : "CPU", Environment.ProcessorCount);
        ToolTip.SetTip(_head, _tip);
        _tempSource = "?";
    }

    private string _tip = "";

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

        // Nhân Linux trên ARM thường không ghi tên chip: hiện kiến trúc thay cho hai chữ "CPU" chồng nhau.
        full = full.Trim() is { Length: > 0 } name ? name : RuntimeInformation.OSArchitecture.ToString().ToUpperInvariant();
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

    private IBrush Tone(double value, double warn, double danger) => value >= danger ? Danger : value >= warn ? Warn : Ok;

    private static string Rate(double bps) => bps >= 1024 * 1024 ? $"{bps / 1048576:0} MB/s" : bps >= 1024 ? $"{bps / 1024:0} KB/s" : "0";

    private void Update(SystemSample? s)
    {
        if (s == null)
        {
            (_head.Value, _load.Value) = ("CPU —", 0);
            return;
        }

        var tone = Tone(s.CpuPercent, 75, 92);
        var load = $"CPU {s.CpuPercent:0} %";
        if (TempVisible)
        {
            if (s.CpuTempSource != _tempSource)
            {
                _tempSource = s.CpuTempSource;
                ToolTip.SetTip(_head, _tip + "\n" + Loc.T(_tempSource switch
                {
                    "ASUS" => "Sys.TempAsus",
                    "ACPI" => "Sys.TempAcpi",
                    "ACPI-static" => "Sys.TempStatic",
                    _ => "Sys.TempNone"
                }));
            }

            if (s.CpuTempC is { } heat)
            {
                load += $", {heat} °C";
                tone = heat >= 95 ? Danger : heat >= 85 && ReferenceEquals(tone, Ok) ? Warn : tone;
            }
        }

        _head.Value = load;
        _load.Value = Math.Clamp(s.CpuPercent, 0, 100);
        _load.Foreground = tone;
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
            var name = new TextBlock { Text = d.Letters.Length > 0 ? d.Letters : Loc.F("Sys.Disk", d.Number), FontWeight = FontWeight.Bold, FontSize = 13.5, Foreground = Ink, Margin = new Thickness(0, 0, 6, 0) };
            var temp = new TextBlock { FontSize = 13.5, FontWeight = FontWeight.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
            var model = new TextBlock { Text = (d.Kind.Length > 0 ? d.Kind + ", " : "") + d.Model, FontSize = 13.5, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var title = new DockPanel { Margin = new Thickness(0, 6, 0, 2) };
            DockPanel.SetDock(name, Dock.Left);
            DockPanel.SetDock(temp, Dock.Right);
            title.Children.Add(name);
            title.Children.Add(temp);
            title.Children.Add(model);

            var busy = NewBar(4, default);
            busy.VerticalAlignment = VerticalAlignment.Center;
            var speed = new TextBlock { FontSize = 13, Foreground = Muted, Margin = new Thickness(8, 0, 0, 0) };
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
