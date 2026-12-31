using Avalonia;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Viên kính của PS5 đang dùng trên thanh đầu cửa sổ. Bấm vào thì mở danh sách máy.</summary>
public sealed partial class ConsoleSwitch : UserControl
{
    /// <summary>Cửa sổ hẹp: chỉ còn chấm trạng thái.</summary>
    public static readonly StyledProperty<bool> IsCompactProperty = AvaloniaProperty.Register<ConsoleSwitch, bool>(nameof(IsCompact));

    private readonly Flyout _consoles = new() { Placement = PlacementMode.BottomEdgeAlignedRight, VerticalOffset = 8 };

    public ConsoleSwitch()
    {
        InitializeComponent();
        Open.Click += (_, _) => ShowConsoles();
    }

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCompactProperty)
        {
            Words.IsVisible = AddWords.IsVisible = !IsCompact;
        }
    }

    private static async Task RefreshAsync(ConsoleHub hub)
    {
        _ = hub.Page.RefreshAsync();
        await hub.RefreshAllAsync();
        await hub.Page.RefreshAsync();
    }

    /// <summary>Mở danh sách PS5; hỏi lại trạng thái mọi máy một lượt.</summary>
    internal Control? ShowConsoles()
    {
        if (DataContext is not ConsoleHub hub)
        {
            return null;
        }

        if (_consoles.Content == null)
        {
            _consoles.Content = new ConsoleListView { DataContext = hub };
            hub.Added += (_, _) => _consoles.Hide();
            hub.CurrentChanged += (_, _) => _consoles.Hide();
            hub.Page.Leaving += (_, _) => _consoles.Hide();
        }

        _ = RefreshAsync(hub);
        _consoles.ShowAt(Open);
        return _consoles.Content as Control;
    }
}
