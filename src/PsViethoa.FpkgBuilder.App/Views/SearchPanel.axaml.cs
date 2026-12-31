using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Tìm trang ở cả bốn vùng: gõ, mũi tên, Enter. Mỗi kết quả mang màu của vùng để không mở nhầm trang PS4 khi cần PS5.</summary>
public sealed partial class SearchPanel : UserControl
{
    private IInputElement? _before;

    public SearchPanel()
    {
        InitializeComponent();
        Scrim.PointerPressed += (_, _) => Close();
        Hits.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is PageHit hit)
            {
                ViewModel?.OpenHitCommand.Execute(hit);
            }
        };
        AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void Close()
    {
        if (ViewModel is { } vm)
        {
            vm.IsSearchOpen = false;
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                Close();
                break;
            case Key.Enter:
                vm.OpenHitCommand.Execute(null);
                break;
            case Key.Down or Key.Up when vm.SearchHits.Count > 0:
                vm.SearchIndex = (vm.SearchIndex + (e.Key == Key.Down ? 1 : vm.SearchHits.Count - 1)) % vm.SearchHits.Count;
                Hits.ScrollIntoView(vm.SearchIndex);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty)
        {
            return;
        }

        if (IsVisible)
        {
            _before = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            Dispatcher.UIThread.Post(() => Query.Focus(), DispatcherPriority.Loaded);
        }
        else
        {
            _before?.Focus();
            _before = null;
        }
    }
}
