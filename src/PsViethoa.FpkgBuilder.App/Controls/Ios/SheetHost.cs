using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Lớp phủ cả cửa sổ để mở tấm trượt từ mép dưới. Đặt cuối cùng trong khung cửa sổ, trên mọi thứ khác. Cửa sổ phía sau tối đi 40%; Esc, bấm ra ngoài hoặc <see cref="Close"/> thì tấm trượt xuống. Mở tấm khác khi đang có tấm thì tấm
/// cũ nhường chỗ. Tiêu điểm bàn phím ở trong tấm cho tới khi đóng, rồi về chỗ cũ.
/// </summary>
public class SheetHost : Panel
{
    public static readonly DirectProperty<SheetHost, bool> IsOpenProperty = AvaloniaProperty.RegisterDirect<SheetHost, bool>(nameof(IsOpen), h => h.IsOpen);
    public static readonly StyledProperty<IBrush?> ScrimProperty = AvaloniaProperty.Register<SheetHost, IBrush?>(nameof(Scrim));

    private readonly Border _scrim = new();
    private Border? _sheet;
    private TaskCompletionSource? _closed;
    private IInputElement? _focusBefore;
    private TopLevel? _root;
    private bool _isOpen;
    private int _turn;

    public SheetHost()
    {
        IsVisible = false;
        _scrim.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Close();
        };
        _scrim.Bind(Border.BackgroundProperty, this.GetObservable(ScrimProperty));
        Bind(ScrimProperty, this.GetResourceObservable("IosScrim").ToBinding());
        Children.Add(_scrim);
    }

    public bool IsOpen => _isOpen;

    public IBrush? Scrim { get => GetValue(ScrimProperty); set => SetValue(ScrimProperty, value); }

    /// <summary>Mở tấm; Task xong ngay khi tấm được đóng (không chờ nó trượt xuống xong).</summary>
    public async Task ShowAsync(Control content)
    {
        var turn = ++_turn;
        _closed?.TrySetResult();
        var closed = _closed = new TaskCompletionSource();
        if (_sheet is { } old)
        {
            Take(old);
        }

        if (!_isOpen)
        {
            _focusBefore = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        }

        var sheet = _sheet = new Border
        {
            Child = content,
            ClipToBounds = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(40, 40),
            CornerRadius = new CornerRadius(28),
            Focusable = true,
        };
        sheet.Classes.Add("sheet");
        sheet.Bind(Border.BackgroundProperty, this.GetResourceObservable("IosGround"));
        sheet.Bind(Border.BoxShadowProperty, this.GetResourceObservable("IosLiftShadow"));
        KeyboardNavigation.SetTabNavigation(sheet, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetControlTypeOverride(sheet, AutomationControlType.Window);
        var fresh = !IsVisible;
        PopupMotion.CloseAll();
        IsVisible = true;
        Children.Add(sheet);
        SetAndRaise(IsOpenProperty, ref _isOpen, true);
        if (!MotionSettings.Suppressed)
        {
            // Tấm được dựng và vẽ thử xong rồi mới trượt lên, như trang của PageHost.
            Choreo.Of(sheet).Fade(0.004, null);
            if (fresh)
            {
                Choreo.Of(_scrim).Fade(0, null);
            }

            UpdateLayout();
            await Choreo.Of(sheet).ShownAsync();
            if (turn == _turn && _isOpen)
            {
                Choreo.Of(_scrim).Fade(1, Curves.Close);
                if (MotionSettings.ReduceMotion)
                {
                    Choreo.Of(sheet).Fade(1, Curves.Fade);
                }
                else
                {
                    Choreo.Of(sheet).Move(0, Below(sheet), null).Fade(1, null).Move(0, 0, Curves.Close);
                }
            }
        }

        if (turn == _turn && _isOpen && !sheet.IsKeyboardFocusWithin)
        {
            sheet.Focus();
        }

        await closed.Task;
    }

    public async void Close()
    {
        if (!_isOpen || _sheet is not { } sheet)
        {
            return;
        }

        var turn = ++_turn;
        SetAndRaise(IsOpenProperty, ref _isOpen, false);
        IsHitTestVisible = false;
        (_focusBefore as InputElement)?.Focus();
        _focusBefore = null;
        _closed?.TrySetResult();
        if (!MotionSettings.Suppressed)
        {
            Choreo.Of(_scrim).Fade(0, Curves.Close);
            if (MotionSettings.ReduceMotion)
            {
                Choreo.Of(sheet).Fade(0, Curves.Fade);
            }
            else
            {
                Choreo.Of(sheet).Move(0, Below(sheet), Curves.Close);
            }

            await Task.Delay(TimeSpan.FromSeconds(Curves.Close.Seconds));
        }

        IsHitTestVisible = true;
        if (turn == _turn)
        {
            Take(sheet);
            _sheet = null;
            IsVisible = false;
        }
    }

    /// <summary>Quãng đưa tấm ra khỏi mép dưới.</summary>
    private double Below(Control sheet) => Math.Max(1, Bounds.Height - sheet.Bounds.Y + 40);

    private void Take(Border sheet)
    {
        Children.Remove(sheet);
        sheet.Child = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _root = TopLevel.GetTopLevel(this);
        _root?.AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Bubble);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _root?.RemoveHandler(KeyDownEvent, OnRootKeyDown);
        _root = null;
    }

    private void OnRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (_isOpen && e is { Key: Key.Escape, Handled: false })
        {
            e.Handled = true;
            Close();
        }
    }
}
