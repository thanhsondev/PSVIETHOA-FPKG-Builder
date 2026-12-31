using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Lún nhẹ ngay khi chuột chạm xuống, gắn được vào mọi thứ bấm được: PressScale.To="0.97". Kéo ra ngoài thì nhả, kéo vào lại thì lún tiếp, đúng như lúc nút còn nhận cú bấm hay không.
/// Phóng trên luồng dựng hình nên không đụng bố cục và không ảnh hưởng RenderTransform của control.
/// </summary>
public sealed class PressScale : AvaloniaObject
{
    public static readonly AttachedProperty<double> ToProperty = AvaloniaProperty.RegisterAttached<PressScale, Control, double>("To", 1);

    private static readonly ConditionalWeakTable<Control, State> States = [];

    static PressScale() => ToProperty.Changed.AddClassHandler<Control>((control, change) => Attach(control, control, change.GetNewValue<double>(), Curves.Press));

    public static double GetTo(Control control) => control.GetValue(ToProperty);

    public static void SetTo(Control control, double value) => control.SetValue(ToProperty, value);

    /// <summary>Nhấn vào <paramref name="trigger"/> thì <paramref name="target"/> lún.</summary>
    internal static void Attach(Control trigger, Control target, double to, Curve release)
    {
        if (States.TryGetValue(trigger, out var state))
        {
            state.Change(target, to, release);
        }
        else if (to is > 0 and < 1)
        {
            States.Add(trigger, new State(trigger, target, to, release));
        }
    }

    private sealed class State
    {
        private readonly Control _trigger;
        private Control _target;
        private double _to;
        private Curve _release;
        private bool _held;
        private bool _down;

        public State(Control trigger, Control target, double to, Curve release)
        {
            (_trigger, _target, _to, _release) = (trigger, target, to, release);

            // Nút tự xử lý và chặn sự kiện chuột, nên phải nghe cả sự kiện đã xử lý.
            trigger.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            trigger.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            trigger.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            trigger.AddHandler(InputElement.PointerCaptureLostEvent, OnLost, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
            trigger.DetachedFromVisualTree += (_, _) => _held = _down = false;
        }

        public void Change(Control target, double to, Curve release)
        {
            Press(false);
            (_target, _to, _release) = (target, to, release);
        }

        private void OnPressed(object? sender, PointerPressedEventArgs e)
        {
            // Nút nằm trong một thứ cũng bấm được (nút trong hàng): chỉ cái trong cùng lún.
            if (!_held && _to is > 0 and < 1 && _trigger.IsEffectivelyEnabled && e.GetCurrentPoint(_trigger).Properties.IsLeftButtonPressed && Innermost(e.Source as Visual) == _trigger)
            {
                _held = true;
                Press(true);
            }
        }

        private static Control? Innermost(Visual? source)
        {
            for (var visual = source; visual != null; visual = Avalonia.VisualTree.VisualExtensions.GetVisualParent(visual))
            {
                if (visual is Control control && States.TryGetValue(control, out var state) && state._to is > 0 and < 1)
                {
                    return control;
                }
            }

            return null;
        }

        private void OnMoved(object? sender, PointerEventArgs e)
        {
            if (_held)
            {
                Press(new Rect(_trigger.Bounds.Size).Inflate(10).Contains(e.GetPosition(_trigger)));
            }
        }

        private void OnReleased(object? sender, PointerReleasedEventArgs e) => Release();

        private void OnLost(object? sender, PointerCaptureLostEventArgs e) => Release();

        private void Release()
        {
            _held = false;
            Press(false);
        }

        private void Press(bool down)
        {
            if (_down == down)
            {
                return;
            }

            _down = down;
            if (MotionSettings.Moves || !down)
            {
                var center = new Point(_target.Bounds.Width / 2, _target.Bounds.Height / 2);
                var scale = down ? _to : 1;
                Choreo.Of(_target).Scale(scale, scale, center, MotionSettings.Moves ? down ? Curves.Press : _release : null);
            }
        }
    }
}
