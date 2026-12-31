using System.ComponentModel;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Một vùng đóng gói (PS5, PS5 ZSTD hoặc PS4): thanh chọn nhỏ và trang của mục đang chọn. Đổi mục thì nội dung trượt 26 px từ phía ô nền vừa trượt tới.
/// </summary>
public sealed partial class PackView : UserControl
{
    private readonly MainViewModel _vm = null!;
    private readonly NavZone _zone = null!;
    private readonly Dictionary<string, Control> _pages = [];
    private int _index = -1;

    public PackView() => InitializeComponent();

    public PackView(MainViewModel vm, NavZone zone) : this()
    {
        _vm = vm;
        _zone = zone;
        DataContext = vm;
        Switch.Bind(ItemsControl.ItemsSourceProperty, new Avalonia.Data.Binding(nameof(NavZone.VisibleItems)) { Source = zone });
        Switch.SelectionChanged += (_, _) =>
        {
            if (Switch.SelectedItem is NavItem item && _zone.Contains(_vm.CurrentPage))
            {
                _vm.CurrentItem = item;
            }
        };
        vm.PropertyChanged += OnChanged;
        ShowCurrent();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentItem) && _zone.Contains(_vm.CurrentPage))
        {
            ShowCurrent();
        }
    }

    private void ShowCurrent()
    {
        if (_vm.CurrentItem is not { } item)
        {
            return;
        }

        var index = _zone.Items.ToList().IndexOf(item);
        Switch.SelectedItem = item;
        var (key, create) = PageOf(_vm.CurrentPage);
        if (!_pages.TryGetValue(key, out var page))
        {
            page = create();
            _pages[key] = page;
            Host.Children.Add(page);
        }

        foreach (var other in _pages.Values)
        {
            other.IsVisible = other == page;
        }

        if (index != _index)
        {
            Scroll.ToTop();
            if (_index >= 0 && !_vm.FromKeyboard)
            {
                Motion.Slide(Host, index > _index ? 26 : -26);
            }
        }

        _index = index;
    }

    /// <summary>Tạo PKG và Bản update dùng chung một trang, năm việc PS4 dùng chung một trang, ba việc ZSTD dùng chung một trang.</summary>
    private (string Key, Func<Control> Create) PageOf(AppPage page) => page switch
    {
        AppPage.Ps5Extract => ("Extract", () => new ExtractionView { DataContext = _vm.Extraction }),
        AppPage.Ps5Queue => ("Queue", () => new QueueView { DataContext = _vm.Queue }),
        AppPage.ZstdPack or AppPage.ZstdUnpack or AppPage.ZstdPatch => ("Zstd", () => new ZstdView { DataContext = _vm.Zstd }),
        AppPage.Ps4Extract or AppPage.Ps4Base or AppPage.Ps4Patch or AppPage.Ps4Dlc or AppPage.Ps4Merge => ("Ps4", () => new Ps4View { DataContext = _vm.Ps4 }),
        _ => ("Build", () => new BuildView { DataContext = _vm }),
    };
}
