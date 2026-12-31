using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Tệp: một hoặc hai khung, thanh kính của những gì đang chọn, menu chuột phải, menu Nơi và các phím tắt quen thuộc.</summary>
public sealed partial class FilesView : UserControl
{
    public FilesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        SearchBox.KeyDown += OnSearchKey;
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);
    }

    private FilesViewModel? Files => DataContext as FilesViewModel;

    private void Attach()
    {
        if (Files is not { } files)
        {
            return;
        }

        files.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(FilesViewModel.SearchHint):
                    FitSearch();
                    break;
                case nameof(FilesViewModel.IsReady):
                    ShowBar(files);
                    FocusActive();
                    break;
                case nameof(FilesViewModel.IsDual):
                    LayoutPanes(files.IsDual);
                    QueueFit();
                    break;
                case nameof(FilesViewModel.HasSelection) or nameof(FilesViewModel.HasClip) or nameof(FilesViewModel.UseHelper):
                    ShowBar(files);
                    QueueFit();
                    break;
                case nameof(FilesViewModel.CanInstall) or nameof(FilesViewModel.HasOne) or nameof(FilesViewModel.IsConsoleActive) or nameof(FilesViewModel.CanSendAcross):
                    QueueFit();
                    break;
            }
        };
        LayoutPanes(files.IsDual);
        ShowBar(files);
        SelectionBar.Margin = new Thickness(0, 0, 0, 26 + PageFrame.GetBottomInset(this));
        PinsButton.Flyout = PlacesMenu(PlacementMode.BottomEdgeAlignedLeft, () => Task.FromResult(files.Pins), path => files.OpenPlaceCommand.Execute(path),
            () => new MenuItem { Header = files.PinText, Command = files.TogglePinCommand });
        foreach (var (view, pane) in new (FilePaneView, Func<FilePane>)[] { (LeftPane, () => files.Left), (RightPane, () => files.Right) })
        {
            view.Recent = PlacesMenu(PlacementMode.BottomEdgeAlignedRight, () => Task.FromResult(files.Recents), path => pane().GoCommand.Execute(path));
            view.Places = PlacesMenu(PlacementMode.BottomEdgeAlignedLeft, async () =>
            {
                await files.ReadLocalDrivesAsync();
                return files.LocalDrives;
            }, path => pane().GoCommand.Execute(path));
        }

        SizeChanged += (_, e) =>
        {
            // Ô tìm rộng theo câu gợi ý khi cửa sổ còn chỗ, để tên trang không bị cắt.
            FitSearch();
            QueueFit();
        };
        LeftPane.ContextMenu = CreateMenu();
        RightPane.ContextMenu = CreateMenu();
        MoreButton.Click += (_, _) =>
        {
            var menu = CreateMenu();
            menu.Placement = PlacementMode.TopEdgeAlignedRight;
            menu.Open(MoreButton);
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusActive();
    }

    /// <summary>Mở trang mà chưa có gì mang tiêu điểm thì danh sách nhận, để phím mũi tên, Enter và Backspace dùng được ngay.</summary>
    private void FocusActive() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (Files is { IsReady: true, UseHelper: true } files && IsEffectivelyVisible && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null or TopLevel or ListBox)
        {
            (files.Active == files.Right ? RightPane : LeftPane).FocusList();
        }
    }, Avalonia.Threading.DispatcherPriority.Background);

    private bool _fitQueued;

    private void FitSearch()
    {
        var hint = new TextBlock { Text = Files?.SearchHint, FontSize = SearchBox.FontSize, FontFamily = SearchBox.FontFamily };
        hint.Measure(Size.Infinity);
        SearchCard.Width = Bounds.Width >= 1200 ? Math.Clamp(hint.DesiredSize.Width + 104, 226, 340) : 226;
    }

    private void QueueFit()
    {
        if (!_fitQueued)
        {
            _fitQueued = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _fitQueued = false;
                FitSelectionBar();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>Cửa sổ hẹp hay tên nút dài: các nút phụ của thanh chọn chỉ còn biểu tượng (tên ở chú thích).</summary>
    private void FitSelectionBar()
    {
        if (!SelectionBar.IsVisible || Bounds.Width <= 0)
        {
            return;
        }

        SelectionBar.Classes.Remove("tight");
        UpdateLayout();
        SelectionBar.Classes.Set("tight", SelectionBar.DesiredSize.Width > Bounds.Width - 80);
        UpdateLayout();
    }

    private void LayoutPanes(bool dual)
    {
        Panes.ColumnDefinitions[1].Width = dual ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void ShowBar(FilesViewModel files)
    {
        // Chỉ hiện thanh chọn khi trang đang mở được danh sách tệp của helper (không nổi đè lên màn hình kết nối).
        var show = files.UseHelper && files.IsReady && (files.HasSelection || files.HasClip);
        if (show == SelectionBar.IsVisible)
        {
            return;
        }

        SelectionBar.IsVisible = show;
        if (show)
        {
            QueueFit();
            Services.Motion.SlideUp(SelectionBar, 60);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PageFrame.BottomInsetProperty)
        {
            // Có việc đang chạy thu nhỏ ở đáy cửa sổ: thanh này nằm trên nó.
            SelectionBar.Margin = new Thickness(0, 0, 0, 26 + PageFrame.GetBottomInset(this));
        }
    }

    // ───────── Ghim, gần đây, ổ của máy tính ─────────

    /// <summary>Menu các chỗ mở nhanh; đọc lại mỗi lần mở.</summary>
    private static MenuFlyout PlacesMenu(PlacementMode placement, Func<Task<IReadOnlyList<FilePlace>>> read, Action<string> open, Func<MenuItem>? last = null)
    {
        var menu = new MenuFlyout { Placement = placement };
        menu.Opening += async (_, _) =>
        {
            menu.Items.Clear();
            foreach (var place in await read())
            {
                var item = new MenuItem { Header = place.Name, [ToolTip.TipProperty] = place.Path };
                item.Click += (_, _) => open(place.Path);
                menu.Items.Add(item);
            }

            if (menu.Items.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = Loc.T("Files.NoPlaces"), IsEnabled = false });
            }

            if (last?.Invoke() is { } extra)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(extra);
            }
        };
        return menu;
    }

    // ───────── Menu chuột phải ─────────

    private ContextMenu CreateMenu()
    {
        var menu = new ContextMenu();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            if (Files is not { } files)
            {
                return;
            }

            var pane = files.Active;
            var one = pane.Selected is [var only] ? only : null;
            if (pane.HasSelection)
            {
                Add("Files.Open", new Relay(() => _ = files.OpenItemAsync(pane, one!)), one != null, "Enter");
                Add("Files.ShowInFolder", files.ShowInFolderCommand, pane.IsSearching && one != null);
                Add(files.AcrossText, files.SendAcrossCommand, files.CanSendAcross, literal: true);
                Add("Files.Download", files.DownloadCommand, pane.IsConsole);
                Add("Files.Zip", files.DownloadZipCommand, pane.IsConsole);
                Add("Files.UnpackHere", files.UnpackCommand, files.CanUnpack);
                Add("Files.Install", files.InstallItemCommand, files.CanInstall);
                Add("GamesPage.Files", files.SeeSelectedPackageCommand, files.CanSeePackage);
                Add("Files.Game.Add", files.AddGameCommand, files.CanAddGame);
                Add("Payload.Send", files.SendPayloadCommand, files.CanSendPayload);
                Separator();
                Add("Files.Copy", files.CopyCommand, true, "Ctrl+C");
                Add("Files.Cut", files.CutCommand, pane.IsConsole, "Ctrl+X");
                Add("Files.CopyTo", files.CopyToCommand, pane.IsConsole);
                Add("Files.MoveTo", files.MoveToCommand, pane.IsConsole);
                Separator();
                Add("Files.Rename", files.RenameCommand, one != null, "F2");
                Add("Files.RenameMany", files.RenameManyCommand, files.CanRenameMany);
                Add("Files.NameFromGame", files.NameFromGameCommand, files.CanAddGame);
                Add("Files.Replace", files.ReplaceCommand, pane.IsConsole && one is { IsFolder: false });
                Add("Files.Preview", files.PreviewCommand, one is { CanPreview: true });
                Add("Files.Measure", files.MeasureCommand, pane.IsConsole && pane.Selected.Any(item => item.IsFolder));
                Add("Files.Checksum", files.PropertiesCommand, one is { IsFolder: false });
                Add("Files.Permissions", files.PermissionsCommand, pane.IsConsole);
                Add("Files.CopyPath", files.CopyPathCommand, true);
                Add("Files.Properties", files.PropertiesCommand, one != null, "Alt+Enter");
                Separator();
                Add("Common.Delete", files.DeleteCommand, pane.IsConsole, "Delete");
            }
            else
            {
                Add("Files.UploadFiles", files.UploadFilesCommand, pane.IsConsole);
                Add("Files.UploadFolder", files.UploadFolderCommand, pane.IsConsole);
                Add("Files.FromLink", files.AddFromLinkCommand, pane.IsConsole);
                Add("Files.NewFolder", files.NewFolderCommand, !pane.IsSearching, "Ctrl+Shift+N");
                Separator();
                Add(files.PasteText, files.PasteCommand, files is { HasClip: true, CanPaste: true }, "Ctrl+V", literal: true);
                Add(files.PinText, files.TogglePinCommand, pane.IsConsole, literal: true);
                Add("Files.Reveal", files.RevealCommand, !pane.IsConsole);
                var sort = new MenuItem { Header = Loc.T("Files.Sort") };
                foreach (var (key, by) in new[] { ("Files.Col.Name", FileSort.Name), ("Files.Col.Type", FileSort.Type), ("Files.Col.Size", FileSort.Size), ("Files.Col.Date", FileSort.Date) })
                {
                    sort.Items.Add(new MenuItem { Header = Loc.T(key), Command = pane.SortByCommand, CommandParameter = by });
                }

                menu.Items.Add(sort);
                Add("Files.SelectAll", new Relay(() => pane.Selection.SelectAll()), true, "Ctrl+A");
                Add("Files.Refresh", pane.RefreshCommand, true, "F5");
            }

            while (menu.Items is [.., Separator last])
            {
                menu.Items.Remove(last);
            }
        };
        return menu;

        void Add(string text, ICommand command, bool visible, string? gesture = null, bool literal = false)
        {
            if (visible)
            {
                if (OperatingSystem.IsMacOS())
                {
                    gesture = gesture?.Replace("Ctrl", "Cmd");
                }

                menu.Items.Add(new MenuItem { Header = literal ? text : Loc.T(text), Command = command, InputGesture = gesture != null ? KeyGesture.Parse(gesture) : null });
            }
        }

        void Separator()
        {
            if (menu.Items.Count > 0 && menu.Items[^1] is not Avalonia.Controls.Separator)
            {
                menu.Items.Add(new Separator());
            }
        }
    }

    private sealed class Relay(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => action();
    }

    private void Unselect_Click(object? sender, RoutedEventArgs e) => Files?.Active.Selection.Clear();

    private void RightComputer_Click(object? sender, RoutedEventArgs e)
    {
        if (Files is { } files)
        {
            files.RightIsConsole = false;
        }
    }

    // ───────── Phím ─────────

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Files?.FindCommand.Execute(null);
        }
        else if (e.Key == Key.Escape && Files is { } files)
        {
            e.Handled = true;
            files.Query = string.Empty;
            files.FindCommand.Execute(null);
            LeftPane.FocusList();
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (Files is not { IsReady: true, UseHelper: true } files || e.Source is TextBox)
        {
            return;
        }

        var pane = files.Active;
        var control = e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        ICommand? command = e.Key switch
        {
            Key.Enter when e.KeyModifiers.HasFlag(KeyModifiers.Alt) => files.PropertiesCommand,
            Key.Enter when pane.Selected is [var item] => new Relay(() => _ = files.OpenItemAsync(pane, item)),
            Key.Back => pane.UpCommand,
            Key.Up when e.KeyModifiers.HasFlag(KeyModifiers.Alt) => pane.UpCommand,
            Key.Left when e.KeyModifiers.HasFlag(KeyModifiers.Alt) => pane.BackCommand,
            Key.Right when e.KeyModifiers.HasFlag(KeyModifiers.Alt) => pane.ForwardCommand,
            Key.F2 => files.RenameCommand,
            Key.F5 => files.RefreshAllCommand,
            Key.R when control => files.RefreshAllCommand,
            Key.Delete => files.DeleteCommand,
            Key.C when control => files.CopyCommand,
            Key.X when control => files.CutCommand,
            Key.V when control => files.PasteCommand,
            Key.N when control && shift => files.NewFolderCommand,
            Key.L when control => pane.EditCommand,
            Key.F when control => new Relay(() => SearchBox.Focus()),
            Key.A when control => new Relay(() => pane.Selection.SelectAll()),
            Key.Escape when pane.HasSelection => new Relay(() => pane.Selection.Clear()),
            _ => null,
        };
        if (command != null)
        {
            e.Handled = true;
            command.Execute(null);
        }
    }
}
