using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Thanh bên: logo, các nhóm theo hệ máy và nút ở chân (ngôn ngữ, theme, cập nhật, hướng dẫn, thu gọn).</summary>
public sealed partial class SidebarView : UserControl
{
    public SidebarView()
    {
        AvaloniaXamlLoader.Load(this);
        if (OperatingSystem.IsMacOS())
        {
            // Phím tắt hiện theo hệ: macOS dùng ⌘K (Ctrl+K vẫn chạy).
            this.FindControl<TextBlock>("SearchShortcut")!.Text = "⌘K";
        }

        this.FindControl<Button>("HelpButton")!.Click += (_, _) => (TopLevel.GetTopLevel(this) as MainWindow)?.ShowHelp();
        this.FindControl<Button>("AppearanceButton")!.Click += (_, _) => (TopLevel.GetTopLevel(this) as MainWindow)?.ShowAppearance();
        var search = this.FindControl<TextBox>("NavSearch")!;
        search.KeyDown += (_, e) =>
        {
            if (DataContext is not ViewModels.MainViewModel vm)
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                vm.OpenFirstNavMatchCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                vm.ClearNavFilterCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    // ───────── Giáng sinh (MainWindow.Xmas điều khiển) ─────────

    internal Button XmasToggleButton => this.FindControl<Button>("XmasToggle")!;

    internal Button MusicToggleButton => this.FindControl<Button>("MusicToggle")!;

    internal Slider MusicVolumeSlider => this.FindControl<Slider>("MusicVolume")!;

    internal Border VillageHostBorder => this.FindControl<Border>("VillageHost")!;

    internal ScrollViewer NavScrollViewer => this.FindControl<ScrollViewer>("NavScroll")!;

    private IBrush? _rootBackground, _rootBorder, _glowFill, _logoGlowFill;
    private bool _festive, _festiveDay, _viceCity, _light;

    /// <summary>
    /// Bật/tắt trang trí của thanh bên: mũ Noel, lời chúc và nền. Theme tối (<paramref name="day"/> = false): xanh thông hơi trong để thấy
    /// nền rặng thông phía sau. Theme sáng: thanh bên sáng theo trang ("ngày tuyết" — lớp xmasday, style trong Shell.axaml). Tắt thì trả
    /// lại dải màu gốc (thanh bên luôn tối).
    /// </summary>
    internal void SetFestive(bool on, bool day, bool snowCaps = true)
    {
        _festive = on;
        _festiveDay = on && day;
        Classes.Set("xmas", on);
        Classes.Set("xmasday", on && day);
        Classes.Set("xmascaps", on && snowCaps);   // tuyết đọng trên nút (tắt được trong cửa sổ Giao diện)
        this.FindControl<Control>("Hat")!.IsVisible = on;
        this.FindControl<TextBlock>("XmasGreeting")!.IsVisible = on;
        ApplyLook();
    }

    /// <summary>
    /// Theo theme của app: Vice City = nền đêm tím, quầng sáng hồng neon / cam hoàng hôn, logo PSVH màu Vice City (lớp vicecity); Sáng =
    /// thanh bên sáng theo trang (lớp lightside). Style trong Shell.axaml.
    /// </summary>
    internal void SetTheme(bool viceCity, bool light)
    {
        _viceCity = viceCity;
        _light = light;
        Classes.Set("vicecity", viceCity);
        ApplyLook();
    }

    /// <summary>Một chỗ quyết định nền thanh bên: Giáng sinh, Vice City, Sáng hoặc dải màu gốc (ghi nhớ một lần từ XAML).</summary>
    private void ApplyLook()
    {
        var root = this.FindControl<Border>("SidebarRoot")!;
        var glow = this.FindControl<Avalonia.Controls.Shapes.Ellipse>("SidebarGlow")!;
        var logoGlow = this.FindControl<Avalonia.Controls.Shapes.Ellipse>("LogoGlow")!;
        _rootBackground ??= root.Background;
        _rootBorder ??= root.BorderBrush;
        _glowFill ??= glow.Fill;
        _logoGlowFill ??= logoGlow.Fill;

        if (_festive)
        {
            root.Background = new SolidColorBrush(Color.Parse(_festiveDay ? "#D9F4FAF7" : "#B80C2216"));
            root.BorderBrush = new SolidColorBrush(Color.Parse(_festiveDay ? "#C9DFD3" : "#1E3D2B"));
        }
        else if (_viceCity)
        {
            root.Background = new LinearGradientBrush
            {
                StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
                EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#221039"), 0), new GradientStop(Color.Parse("#150A26"), 0.5), new GradientStop(Color.Parse("#0E0619"), 1) },
            };
            root.BorderBrush = new SolidColorBrush(Color.Parse("#3A1F52"));
        }
        else if (_light)
        {
            root.Background = new LinearGradientBrush
            {
                StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
                EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#FFFFFF"), 0), new GradientStop(Color.Parse("#F1F5F9"), 1) },
            };
            root.BorderBrush = new SolidColorBrush(Color.Parse("#D9E0EA"));
        }
        else
        {
            root.Background = _rootBackground;
            root.BorderBrush = _rootBorder;
        }

        Classes.Set("lightside", _light && !_festive);
        glow.IsVisible = !_festive && !_light;
        glow.Fill = _viceCity ? Radial("#66FF4D9D", "#22FFA94D", "#00FFA94D") : _glowFill;
        logoGlow.Fill = _viceCity ? Radial("#80FF4D9D", "#33FF7A59", "#00FF7A59") : _logoGlowFill;
    }

    private static RadialGradientBrush Radial(string center, string middle, string edge) => new()
    {
        GradientStops = { new GradientStop(Color.Parse(center), 0), new GradientStop(Color.Parse(middle), 0.55), new GradientStop(Color.Parse(edge), 1) },
    };

    /// <summary>Ctrl+K: đưa con trỏ vào ô tìm công cụ.</summary>
    public void FocusSearch()
    {
        var search = this.FindControl<TextBox>("NavSearch");
        search?.Focus();
        search?.SelectAll();
    }
}
