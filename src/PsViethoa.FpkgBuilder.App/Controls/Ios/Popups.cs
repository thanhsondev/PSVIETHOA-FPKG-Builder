using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Menu và khung nổi: nở ra từ góc nằm sát nút đã mở nó (0,94 → 1), đóng thì mờ đi. Gọi <see cref="Hook"/> một lần khi khởi động, thay cho Motion.HookPopups.
/// </summary>
public static class PopupMotion
{
    private static bool _hooked;
    private static readonly List<FlyoutPresenter> Shown = [];

    public static void Hook()
    {
        if (_hooked)
        {
            return;
        }

        _hooked = true;
        FlyoutPresenter.LoadedEvent.AddClassHandler<FlyoutPresenter>((presenter, _) =>
        {
            Shown.Add(presenter);
            Open(presenter, OriginOf(presenter));
        });
        FlyoutPresenter.UnloadedEvent.AddClassHandler<FlyoutPresenter>((presenter, _) => Shown.Remove(presenter));
        MenuFlyoutPresenter.LoadedEvent.AddClassHandler<MenuFlyoutPresenter>((presenter, _) => Open(presenter, OriginOf(presenter)));
        ContextMenu.LoadedEvent.AddClassHandler<ContextMenu>((menu, _) => Open(menu, default));
    }

    /// <summary>Đóng mọi khung nổi đang mở. Hộp thoại và tấm nằm trong cửa sổ, khung nổi nằm trên cửa sổ: để nguyên thì nó che mất câu hỏi.</summary>
    public static void CloseAll()
    {
        foreach (var presenter in Shown.ToArray())
        {
            if (presenter.FindLogicalAncestorOfType<Popup>() is { } popup)
            {
                popup.IsOpen = false;
            }
        }
    }

    /// <summary>Nở từ điểm <paramref name="origin"/> (0..1 theo hai chiều).</summary>
    public static void Open(Control target, Point origin)
    {
        if (MotionSettings.Suppressed)
        {
            return;
        }

        var motion = Choreo.Of(target).Fade(0, null).Fade(1, MotionSettings.ReduceMotion ? Curves.Fade : Curves.MenuIn);
        if (MotionSettings.Moves)
        {
            var center = new Point(target.Bounds.Width * origin.X, target.Bounds.Height * origin.Y);
            motion.Scale(0.94, 0.94, center, null).Scale(1, 1, center, Curves.MenuGrow);
        }
    }

    /// <summary>Mờ đi rồi mới đóng. Dùng cho khung nổi do ứng dụng tự đóng; bấm ra ngoài thì hệ thống đóng ngay.</summary>
    public static void Close(PopupFlyoutBase flyout, Control presenter)
    {
        if (MotionSettings.Suppressed)
        {
            flyout.Hide();
            return;
        }

        Choreo.Of(presenter).Fade(0, Curves.MenuOut);
        DispatcherTimer.RunOnce(flyout.Hide, TimeSpan.FromSeconds(Curves.MenuOut.Seconds));
    }

    private static Point OriginOf(Control presenter)
    {
        var placement = (presenter.FindLogicalAncestorOfType<Popup>()?.Placement ?? PlacementMode.Bottom).ToString();
        var x = placement.EndsWith("Left", StringComparison.Ordinal) || placement.StartsWith("Right", StringComparison.Ordinal) ? 0
            : placement.EndsWith("Right", StringComparison.Ordinal) || placement.StartsWith("Left", StringComparison.Ordinal) ? 1 : 0.5;
        var y = placement.StartsWith("Top", StringComparison.Ordinal) || placement.EndsWith("AlignedBottom", StringComparison.Ordinal) ? 1 : 0;
        return new Point(x, y);
    }
}

/// <summary>Thanh cuộn chỉ hiện trong lúc cuộn hay khi rê chuột vào nó, rồi mờ đi: đặt lớp giả <c>:scrolling</c> trong 0,9 giây sau lần cuộn cuối.</summary>
public sealed class ScrollFade : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsEnabledProperty = AvaloniaProperty.RegisterAttached<ScrollFade, ScrollBar, bool>("IsEnabled");

    private static readonly AttachedProperty<DispatcherTimer?> TimerProperty = AvaloniaProperty.RegisterAttached<ScrollFade, ScrollBar, DispatcherTimer?>("Timer");

    static ScrollFade() => RangeBase.ValueProperty.Changed.AddClassHandler<ScrollBar>((bar, _) =>
    {
        if (GetIsEnabled(bar))
        {
            Show(bar);
        }
    });

    public static bool GetIsEnabled(ScrollBar bar) => bar.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(ScrollBar bar, bool value) => bar.SetValue(IsEnabledProperty, value);

    private static void Show(ScrollBar bar)
    {
        ((IPseudoClasses)bar.Classes).Set(":scrolling", true);
        var timer = bar.GetValue(TimerProperty);
        if (timer == null)
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                ((IPseudoClasses)bar.Classes).Set(":scrolling", false);
            };
            bar.SetValue(TimerProperty, timer);
        }

        timer.Stop();
        timer.Start();
    }
}
