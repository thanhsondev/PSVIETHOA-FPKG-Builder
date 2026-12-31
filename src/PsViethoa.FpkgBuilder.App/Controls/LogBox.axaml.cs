using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Nhật ký dùng chung: chỉ cảnh báo và lỗi, tìm, chép, lưu; menu chuột phải có tự cuộn và xoá. Đang ở dòng cuối thì đi theo dòng mới, người đọc đã cuộn lên thì để yên.
/// Nhiều dòng tới dồn dập gộp thành một lần cuộn ở mức Background: cuộn ngay trong sự kiện thêm dòng có thể làm danh sách ảo hoá cuộn sai.
/// </summary>
public sealed partial class LogBox : UserControl
{
    public static readonly StyledProperty<IEnumerable?> EntriesProperty = AvaloniaProperty.Register<LogBox, IEnumerable?>(nameof(Entries));

    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<LogBox, string?>(nameof(Title));

    public static readonly StyledProperty<bool> AutoScrollProperty = AvaloniaProperty.Register<LogBox, bool>(nameof(AutoScroll), true, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<ICommand?> CopyCommandProperty = AvaloniaProperty.Register<LogBox, ICommand?>(nameof(CopyCommand));

    public static readonly StyledProperty<ICommand?> SaveCommandProperty = AvaloniaProperty.Register<LogBox, ICommand?>(nameof(SaveCommand));

    public static readonly StyledProperty<ICommand?> ClearCommandProperty = AvaloniaProperty.Register<LogBox, ICommand?>(nameof(ClearCommand));

    private readonly ObservableCollection<LogEntry> _filtered = [];
    private INotifyCollectionChanged? _hooked;
    private bool _scrollQueued;
    private bool _isSeen;

    public LogBox()
    {
        InitializeComponent();
        EffectiveViewportChanged += OnViewportChanged;
        // Cuộn nhật ký chỉ cuộn trong khung này, không kéo cả trang theo.
        AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        ProblemsButton.IsCheckedChanged += (_, _) => ApplyFilter();
        FilterBox.TextChanged += (_, _) => ApplyFilter();
        FilterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ToggleFind();
            }
        };
        FindButton.Click += (_, _) => ToggleFind();
        CopyButton.Click += (_, _) => Copy(Visible());
        SaveButton.Click += (_, _) => SaveCommand?.Execute(null);
        SaveButton.IsVisible = ClearItem.IsVisible = false;
        AutoItem.IsChecked = AutoScroll;
        List.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
            {
                e.Handled = true;
                CopySelected_Click(null, e);
            }
        };
    }

    public IEnumerable? Entries
    {
        get => GetValue(EntriesProperty);
        set => SetValue(EntriesProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public bool AutoScroll
    {
        get => GetValue(AutoScrollProperty);
        set => SetValue(AutoScrollProperty, value);
    }

    /// <summary>Chép cả nhật ký (trang tự quyết kèm gì); null thì chép các dòng đang thấy.</summary>
    public ICommand? CopyCommand
    {
        get => GetValue(CopyCommandProperty);
        set => SetValue(CopyCommandProperty, value);
    }

    public ICommand? SaveCommand
    {
        get => GetValue(SaveCommandProperty);
        set => SetValue(SaveCommandProperty, value);
    }

    public ICommand? ClearCommand
    {
        get => GetValue(ClearCommandProperty);
        set => SetValue(ClearCommandProperty, value);
    }

    private bool IsFiltering => ProblemsButton.IsChecked == true || (FilterBox.Text?.Trim().Length ?? 0) > 0;

    /// <summary>Chỉ nghe nhật ký khi đang nằm trên màn hình: nhật ký của một việc sống lâu hơn tấm đang xem nó, nghe mãi thì mỗi tấm đã đóng vẫn xử lý từng dòng mới.</summary>
    private void Hook(bool listen)
    {
        if (_hooked != null)
        {
            _hooked.CollectionChanged -= OnEntriesChanged;
        }

        _hooked = listen ? Entries as INotifyCollectionChanged : null;
        if (_hooked != null)
        {
            _hooked.CollectionChanged += OnEntriesChanged;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Hook(true);
        ApplyFilter();
    }

    /// <summary>Dòng thêm vào lúc ô đang bị giấu thì không cuộn được: hiện lại thì xuống cuối.</summary>
    private void OnViewportChanged(object? sender, Avalonia.Layout.EffectiveViewportChangedEventArgs e)
    {
        var isSeen = e.EffectiveViewport.Height > 0;
        if (isSeen && !_isSeen)
        {
            QueueScroll(force: true);
        }

        _isSeen = isSeen;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Hook(false);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EntriesProperty)
        {
            Hook(this.IsAttachedToVisualTree());
            ApplyFilter();
        }
        else if (change.Property == SaveCommandProperty)
        {
            SaveButton.IsVisible = SaveCommand != null;
        }
        else if (change.Property == ClearCommandProperty)
        {
            ClearItem.IsVisible = ClearCommand != null;
        }
        else if (change.Property == AutoScrollProperty)
        {
            AutoItem.IsChecked = AutoScroll;
        }
        else if (change.Property == TitleProperty && Title is { Length: > 0 } title)
        {
            TitleText.Text = title;
        }
    }

    private void ToggleFind()
    {
        FilterBox.IsVisible = !FilterBox.IsVisible;
        FilterBox.Text = string.Empty;
        if (FilterBox.IsVisible)
        {
            FilterBox.Focus();
        }
    }

    private bool Matches(LogEntry entry) => (ProblemsButton.IsChecked != true || entry.IsWarning || entry.IsError)
        && (FilterBox.Text?.Trim() is not { Length: > 0 } text || entry.Message.Contains(text, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>Không lọc thì hiện thẳng danh sách gốc (hàng chục nghìn dòng, không chép lại); có lọc thì hiện bản đã lọc.</summary>
    private void ApplyFilter()
    {
        if (IsFiltering)
        {
            _filtered.Clear();
            foreach (var entry in (Entries?.OfType<LogEntry>() ?? []).Where(Matches))
            {
                _filtered.Add(entry);
            }

            List.ItemsSource = _filtered;
        }
        else
        {
            List.ItemsSource = Entries;
        }

        ShowEmpty();
        QueueScroll(force: true);
    }

    private void ShowEmpty()
    {
        // Hỏi thẳng danh sách gốc: ListBox có thể chưa kịp đếm dòng vừa thêm, và chữ "trống" nằm đè lên dòng đầu tiên.
        EmptyText.IsVisible = !(List.ItemsSource?.Cast<object>().Any() ?? false);
        EmptyText.Text = Loc.T(IsFiltering ? "Log.NoMatch" : "Log.Empty");
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsFiltering)
        {
            if (e is { Action: NotifyCollectionChangedAction.Add, NewItems: { } added })
            {
                foreach (var entry in added.OfType<LogEntry>().Where(Matches))
                {
                    _filtered.Add(entry);
                }
            }
            else
            {
                ApplyFilter();
            }
        }

        if (EmptyText.IsVisible || e.Action != NotifyCollectionChangedAction.Add)
        {
            ShowEmpty();
        }

        QueueScroll(force: false);
    }

    private void QueueScroll(bool force)
    {
        if (_scrollQueued || !AutoScroll || !(force || IsAtEnd()))
        {
            return;
        }

        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            try
            {
                if (List.ItemCount > 0)
                {
                    List.ScrollIntoView(List.ItemCount - 1);
                }
            }
            catch (Exception ex)
            {
                DebugLog.Write("Log scroll: " + ex.Message);
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>Đang đọc ở cuối nhật ký (còn cách đáy dưới ba dòng).</summary>
    private bool IsAtEnd() => List.Scroll is not ScrollViewer scroll || scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 60;

    private IEnumerable<LogEntry> Visible() => List.ItemsSource?.OfType<LogEntry>() ?? [];

    private async void Copy(IEnumerable<LogEntry> entries)
    {
        if (CopyCommand is { } copy && !IsFiltering)
        {
            copy.Execute(null);
        }
        else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(Core.Localization.Loc.Plain(string.Join(Environment.NewLine, entries.Select(entry => entry.TimeText + " " + entry.Message))));
        }
    }

    private async void CopySelected_Click(object? sender, RoutedEventArgs e)
    {
        var picked = List.SelectedItems?.OfType<LogEntry>().OrderBy(entry => entry.Time).ToList() ?? [];
        if (picked.Count == 0)
        {
            Copy(Visible());
        }
        else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(Core.Localization.Loc.Plain(string.Join(Environment.NewLine, picked.Select(entry => entry.TimeText + " " + entry.Message))));
        }
    }

    private void Auto_Click(object? sender, RoutedEventArgs e) => AutoScroll = !AutoScroll;

    private void Clear_Click(object? sender, RoutedEventArgs e) => ClearCommand?.Execute(null);
}
