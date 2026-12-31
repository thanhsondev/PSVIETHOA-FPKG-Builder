using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Một khung của trang Tệp: phím tắt, nháy đúp, nút trên hàng và kéo thả (từ ngoài vào, giữa hai khung, vào một thư mục trong danh sách).</summary>
public sealed partial class FilePaneView : UserControl
{
    private const double DragDistance = 6;

    /// <summary>Đang kéo từ khung nào: việc kéo chỉ diễn ra trong cửa sổ này.</summary>
    private static readonly DataFormat<string> PaneFormat = DataFormat.CreateStringApplicationFormat("psviethoa-files");
    private static FilePane? _dragged;

    private PointerPressedEventArgs? _pressed;
    private Point _pressedAt;
    private ListBoxItem? _dropRow;

    /// <summary>Hẹp hơn mức này (hai cột trong cửa sổ nhỏ) thì tên tệp cần chỗ hơn là ngày.</summary>
    private const double NarrowWidth = 480;

    public FilePaneView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < NarrowWidth);
        List.AddHandler(DoubleTappedEvent, OnDoubleTapped);
        List.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, (_, _) => _pressed = null, RoutingStrategies.Tunnel);
        List.AddHandler(Button.ClickEvent, OnRowButton);
        AllBox.Click += (_, _) => AllBox.IsChecked = Pane?.AllSelected;
        AddHandler(GotFocusEvent, (_, _) => Activate());
        AddHandler(PointerPressedEvent, (_, _) => Activate(), RoutingStrategies.Tunnel);
        PathArea.PointerPressed += (_, e) =>
        {
            // Bấm vào chỗ trống của đường dẫn là để gõ.
            if (Pane is { IsEditing: false } pane && e.Source is not Button)
            {
                pane.EditCommand.Execute(null);
            }
        };
        PathBox.KeyDown += OnPathKey;
        List.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        List.PropertyChanged += (_, e) =>
        {
            // Mở thư mục khác thì hàng đang mang tiêu điểm biến mất: danh sách giữ lấy để đi tiếp bằng bàn phím.
            if (e.Property == ItemsControl.ItemsSourceProperty && Files is { } files && files.Active == Pane)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsEffectivelyVisible && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null or TopLevel)
                    {
                        FocusList();
                    }
                }, DispatcherPriority.Background);
            }
        };
        PathBox.LostFocus += (_, _) => Pane?.CancelEditCommand.Execute(null);
        PathBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && PathBox.IsVisible)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    PathBox.Focus();
                    PathBox.SelectAll();
                }, DispatcherPriority.Loaded);
            }
        };
        CrumbScroll.PropertyChanged += (_, e) =>
        {
            // Đường dẫn dài: luôn thấy thư mục đang đứng.
            if (e.Property == ScrollViewer.ExtentProperty)
            {
                CrumbScroll.Offset = new Vector(Math.Max(0, CrumbScroll.Extent.Width - CrumbScroll.Viewport.Width), 0);
            }
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDrop(null, false));
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private FilePane? Pane => DataContext as FilePane;

    private FilesViewModel? Files => this.FindAncestorOfType<FilesView>()?.DataContext as FilesViewModel;

    /// <summary>Chữ trên nút Nơi (ổ và chỗ trống, hoặc "Máy tính này").</summary>
    public static readonly StyledProperty<string?> PlaceProperty = AvaloniaProperty.Register<FilePaneView, string?>(nameof(Place));

    public string? Place
    {
        get => GetValue(PlaceProperty);
        set => SetValue(PlaceProperty, value);
    }

    /// <summary>Danh sách ổ, ghim, gần đây hoặc các ổ của máy tính: do trang Tệp đưa vào.</summary>
    public static readonly StyledProperty<FlyoutBase?> PlacesProperty = AvaloniaProperty.Register<FilePaneView, FlyoutBase?>(nameof(Places));

    public FlyoutBase? Places
    {
        get => GetValue(PlacesProperty);
        set => SetValue(PlacesProperty, value);
    }

    /// <summary>Menu "Gần đây" ở cuối đường dẫn.</summary>
    public FlyoutBase? Recent
    {
        get => RecentButton.Flyout;
        set => RecentButton.Flyout = value;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlaceProperty)
        {
            PlaceText.Text = Place;
        }
        else if (change.Property == PlacesProperty)
        {
            PlaceButton.Flyout = Places;
        }
    }

    private void Activate()
    {
        if (Pane is { } pane)
        {
            Files?.Activate(pane);
        }
    }

    private void OnPathKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Pane?.ApplyEditCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            Pane?.CancelEditCommand.Execute(null);
        }
        else
        {
            return;
        }

        e.Handled = true;
        FocusList();
    }

    private static FileItem? ItemAt(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FileItem;

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Pane is { } pane && ItemAt(e.Source) is { } item && (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) == null && (e.Source as Visual)?.FindAncestorOfType<CheckBox>(includeSelf: true) == null)
        {
            _ = Files?.OpenItemAsync(pane, item);
        }
    }


    // ───────── Kéo thả ─────────

    /// <summary>Nút hiện khi rê chuột vào hàng: làm ngay với đúng hàng đó, không cần chọn trước.</summary>
    private void OnRowButton(object? sender, RoutedEventArgs e)
    {
        if (Files is not { } files || e.Source is not Button { Tag: string action } button || button.DataContext is not FileItem item)
        {
            return;
        }

        e.Handled = true;
        Activate();
        System.Windows.Input.ICommand? command = action switch
        {
            "download" => files.DownloadCommand,
            "install" => files.InstallItemCommand,
            "unpack" => files.UnpackCommand,
            "send" => files.SendPayloadCommand,
            "rename" => files.RenameCommand,
            "properties" => files.PropertiesCommand,
            "delete" => files.DeleteCommand,
            _ => null,
        };
        command?.Execute(item);
    }

    /// <summary>Bàn phím dùng được ngay khi mở trang: phím mũi tên đi từ hàng đang chọn, chưa chọn gì thì từ hàng đầu.</summary>
    public void FocusList()
    {
        if (Pane is not { Selection.SelectedIndex: >= 0 and var index } || List.ContainerFromIndex(index) is not { } row || !row.Focus())
        {
            List.Focus();
        }
    }

    private void OnListKey(object? sender, KeyEventArgs e)
    {
        // Danh sách tự giữ tiêu điểm (chưa hàng nào): mũi tên đầu tiên chọn một hàng.
        if (!ReferenceEquals(e.Source, List) || Pane is not { Items.Count: > 0 } pane || e.Key is not (Key.Down or Key.Up or Key.Home or Key.End))
        {
            return;
        }

        e.Handled = true;
        pane.Selection.SelectedIndex = e.Key is Key.End or Key.Up ? pane.Items.Count - 1 : 0;
        List.ScrollIntoView(pane.Selection.SelectedIndex);
        FocusList();
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        var point = e.GetCurrentPoint(this);
        if (Pane is not { } pane || ItemAt(e.Source) is not { } item)
        {
            return;
        }

        if (point.Properties.IsRightButtonPressed && !pane.Selected.Contains(item) && pane.Items is { } items)
        {
            // Chuột phải vào hàng chưa chọn: menu nói về hàng đó.
            pane.Selection.Clear();
            pane.Selection.Select(items.ToList().IndexOf(item));
        }
        else if (point.Properties.IsLeftButtonPressed && e.KeyModifiers == KeyModifiers.None && (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) == null
                 && (e.Source as Visual)?.FindAncestorOfType<CheckBox>(includeSelf: true) == null)
        {
            _pressed = e;
            _pressedAt = e.GetPosition(this);
            // Bấm giữ một hàng trong nhóm đang chọn là để kéo cả nhóm: đừng bỏ chọn các hàng kia.
            e.Handled = pane.SelectedCount > 1 && pane.Selected.Contains(item) && e.ClickCount == 1;
        }
    }

    private async void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } pressed || Pane is not { HasSelection: true } pane)
        {
            return;
        }

        var moved = e.GetPosition(this) - _pressedAt;
        if (Math.Abs(moved.X) < DragDistance && Math.Abs(moved.Y) < DragDistance)
        {
            return;
        }

        _pressed = null;
        _dragged = pane;
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(PaneFormat, "files"));
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            Services.DebugLog.Write("Drag: " + ex.Message);
        }
        finally
        {
            _dragged = null;
        }
    }

    /// <summary>Thả vào đâu: thư mục đang trỏ trong danh sách, không thì thư mục đang mở.</summary>
    private (string Folder, ListBoxItem? Row)? TargetOf(DragEventArgs e)
    {
        if (Pane is not { } pane)
        {
            return null;
        }

        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (row?.DataContext is FileItem { IsFolder: true } folder && _dragged?.Selected.Contains(folder) != true)
        {
            return (folder.Path, row);
        }

        // Thả lên một đoạn của đường dẫn thì chép vào thư mục đó.
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is { Tag: string crumb } && crumb.StartsWith('/'))
        {
            return (crumb, null);
        }

        return pane.IsSearching || _dragged == pane ? null : (pane.Path, null);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var inside = _dragged != null && e.DataTransfer.Contains(PaneFormat);
        var target = TargetOf(e);
        var ok = target != null && Pane is { } pane && (inside ? pane.IsConsole || _dragged!.IsConsole : pane.IsConsole && e.DataTransfer.Contains(DataFormat.File));
        e.DragEffects = !ok ? DragDropEffects.None : inside && _dragged!.IsConsole && Pane!.IsConsole ? DragDropEffects.Move : DragDropEffects.Copy;
        if (ok)
        {
            DropText.Text = Core.Localization.Loc.F("Files.DropInto", target!.Value.Folder);
        }

        ShowDrop(ok ? target!.Value.Row : null, ok);
    }

    private void ShowDrop(ListBoxItem? row, bool on)
    {
        Classes.Set("dropping", on && row == null);
        if (_dropRow != row)
        {
            _dropRow?.Classes.Remove("droprow");
            row?.Classes.Add("droprow");
            _dropRow = row;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var target = TargetOf(e);
        ShowDrop(null, false);
        if (target is not { } place || Pane is not { } pane || Files is not { } files)
        {
            return;
        }

        if (_dragged is { } from && e.DataTransfer.Contains(PaneFormat))
        {
            _ = files.DropAsync(from, pane, place.Folder);
        }
        else if (e.DataTransfer.TryGetFiles() is { } dropped)
        {
            _ = files.UploadAsync(dropped.Select(item => item.TryGetLocalPath()).OfType<string>().ToList(), pane, place.Folder);
        }
    }
}
