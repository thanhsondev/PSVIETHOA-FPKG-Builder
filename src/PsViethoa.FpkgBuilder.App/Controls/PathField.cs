using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Ô nhập đường dẫn. Lúc không gõ thì hiện gọn ở giữa ("/Users/…/game-pkg") vì phần cuối mới là thứ cần nhìn, trỏ chuột vào thì hiện đủ; bấm vào là cả đường dẫn với con trỏ ở cuối.
/// Có <see cref="PickCommand"/> thì bấm chuột trái là mở hộp chọn; muốn gõ hay dán thì tới ô bằng phím Tab hoặc bấm chuột phải.
/// </summary>
public sealed class PathField : TextBox
{
    private readonly TextBlock _short = new() { TextTrimming = PathTrimming.Instance, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };

    public static readonly StyledProperty<ICommand?> PickCommandProperty = AvaloniaProperty.Register<PathField, ICommand?>(nameof(PickCommand));

    private ScrollViewer? _editor;

    public ICommand? PickCommand
    {
        get => GetValue(PickCommandProperty);
        set => SetValue(PickCommandProperty, value);
    }

    public PathField()
    {
        // Bấm chuột: ô nhận tiêu điểm trước rồi mới đặt con trỏ vào chỗ bấm, mà chỗ đó tính theo chữ chưa rút gọn.
        AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        ToolTip.SetShowOnDisabled(this, true);
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    private bool _isEntering;
    private bool _isPicking;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        (_short.Parent as Panel)?.Children.Remove(_short);
        _editor = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
        if (_editor?.Parent is Grid grid)
        {
            Grid.SetColumn(_short, Grid.GetColumn(_editor));
            grid.Children.Add(_short);
        }

        Refresh();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PickCommandProperty)
        {
            Cursor = PickCommand == null ? null : new Cursor(StandardCursorType.Hand);
        }

        if (change.Property == TextProperty || change.Property == IsFocusedProperty || change.Property == TextAlignmentProperty)
        {
            Refresh();
        }
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        _isEntering = e.NavigationMethod == NavigationMethod.Pointer;
        if (e.NavigationMethod != NavigationMethod.Tab)
        {
            Dispatcher.UIThread.Post(MoveToEnd, DispatcherPriority.Input);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        // Chính cú bấm này vừa đưa tiêu điểm vào ô (tiêu điểm tới trước sự kiện bấm): đó là bấm để chọn, không phải để gõ.
        if (PickCommand != null && _isEntering && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _isPicking = true;
            Refresh();
            e.Handled = true;
            return;
        }

        base.OnPointerPressed(e);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isPicking)
        {
            _isPicking = _isEntering = false;
            TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
            Refresh();
            if (new Rect(Bounds.Size).Contains(e.GetPosition(this)) && PickCommand is { } pick && pick.CanExecute(null))
            {
                pick.Execute(null);
            }

            return;
        }

        if (_isEntering)
        {
            _isEntering = false;
            // Kéo để chọn ngay từ lần bấm đầu thì giữ phần đã chọn.
            if (SelectionStart == SelectionEnd)
            {
                MoveToEnd();
            }
        }
    }

    private void MoveToEnd()
    {
        if (IsFocused)
        {
            SelectionStart = SelectionEnd = CaretIndex = Text?.Length ?? 0;
        }
    }

    private void Refresh()
    {
        var isResting = (!IsFocused || _isPicking) && !string.IsNullOrEmpty(Text);
        _short.Text = Text;
        _short.TextAlignment = TextAlignment;
        _short.IsVisible = isResting;
        ToolTip.SetTip(this, string.IsNullOrEmpty(Text) ? null : Text);
        if (_editor != null)
        {
            _editor.Opacity = isResting ? 0 : 1;
        }
    }
}
