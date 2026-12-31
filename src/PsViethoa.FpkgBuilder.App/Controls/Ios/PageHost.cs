using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Cách một trang tới hoặc đi.</summary>
public enum PageMotion
{
    None,
    Fade,

    /// <summary>Lớn ra từ khung của biểu tượng.</summary>
    Open,

    /// <summary>Thu về biểu tượng.</summary>
    Close,
}

/// <summary>
/// Chỗ đặt trang: mỗi lúc một trang, đổi trang có chuyển động.
/// <para>
/// Trang mới được gắn vào, bố cục và vẽ xong một khung hình trong lúc trang cũ vẫn đứng nguyên trên màn hình; rồi mới bắt đầu chuyển động. Trang mất 200 ms để tạo thì chuyển động bắt đầu sau 200 ms, nhưng trọn vẹn và không khựng. Thứ chuyển động là
/// ảnh của trang (<see cref="PageStage"/>); trang thật nhận chuột và bàn phím ngay từ đầu, và hiện ra khi ảnh tới nơi.
/// </para>
/// <para>
/// Mọi phép phóng đều quanh một điểm đứng yên. Phép biến "khung biểu tượng" thành "cả trang" cũng vậy, và điểm đó cho đúng đường đi của bản mẫu mà không cần dời. Đổi cỡ cửa sổ giữa chừng thì ảnh được kéo theo cỡ mới và chuyển động vẫn kết thúc đúng chỗ.
/// Gọi lại giữa chừng thì mọi thứ đi tiếp từ chỗ đang đứng, đúng vận tốc.
/// </para>
/// </summary>
public class PageHost : Control
{
    public static readonly DirectProperty<PageHost, Control?> ContentProperty = AvaloniaProperty.RegisterDirect<PageHost, Control?>(nameof(Content), h => h.Content, (h, v) => h.Content = v);

    private readonly PageStage _stage = new();
    private readonly Dictionary<Control, int> _pages = [];
    private int _lastPage;

    private Control? _content;

    /// <summary>Trang đang thấy trên màn hình; khác Content trong lúc trang mới còn đang được dựng.</summary>
    private Control? _shown;

    /// <summary>Trang vừa rời đi, còn gắn tới khi chuyển động xong để quay lại được ngay.</summary>
    private Control? _leaving;

    private AppTile? _ghost;
    private Rect _ghostAt;
    private AppTile? _hiddenTile;
    private bool _moving;
    private TaskCompletionSource? _running;
    private int _turn;

    public PageHost()
    {
        foreach (var layer in new[] { _stage.Bottom, _stage.Middle, _stage.Top })
        {
            VisualChildren.Add(layer);
        }
    }

    /// <summary>Trang đang mở. Gán thẳng thì đổi ngay, không chuyển động.</summary>
    public Control? Content
    {
        get => _content;
        set => _ = ShowAsync(value, PageMotion.None);
    }

    /// <summary>
    /// Đổi trang. <paramref name="from"/> là biểu tượng đã mở trang (với <see cref="PageMotion.Open"/>) hoặc sẽ nhận lại nó (với <see cref="PageMotion.Close"/>, nằm trong trang mới). Task xong khi chuyển động xong hoặc bị lần đổi sau cắt ngang.
    /// </summary>
    public async Task ShowAsync(Control? page, PageMotion motion, Visual? from = null)
    {
        if (ReferenceEquals(page, _content))
        {
            await (_running?.Task ?? Task.CompletedTask);
            return;
        }

        var turn = ++_turn;
        _running?.TrySetResult();
        var done = _running = new TaskCompletionSource();
        var waiting = ReferenceEquals(_content, _shown) ? null : _content;
        var old = _shown;
        var hadFocus = old is { IsKeyboardFocusWithin: true };
        from = (from as AppIcon)?.Tile ?? from;
        SetAndRaise(ContentProperty, ref _content, page);

        // Trang của lần trước chưa kịp hiện thì bỏ luôn.
        if (waiting != null && !ReferenceEquals(waiting, _leaving))
        {
            Drop(waiting, page);
        }

        if (motion == PageMotion.None || page == null || !this.IsAttachedToVisualTree() || MotionSettings.Suppressed)
        {
            _shown = page;
            Drop(_leaving, page);
            Drop(old, page);
            Put(page);
            Settle();
            done.TrySetResult();
            return;
        }

        if (ReferenceEquals(page, old))
        {
            // Quay lại trong lúc trang kia còn đang được dựng: chưa có gì chuyển động cả.
            Settle();
            done.TrySetResult();
            return;
        }

        // Khung của biểu tượng phải đo trước: khi mở thì trang có nó sắp rời màn hình.
        var area = motion == PageMotion.Open ? RectOf(from) : null;
        var returning = _moving && ReferenceEquals(_leaving, page);
        if (!returning)
        {
            Drop(_leaving, page);
            _leaving = null;
            Put(page);
            page.ZIndex = 3;
            if (old != null)
            {
                old.ZIndex = 1;
            }

            UpdateLayout();
            if (motion == PageMotion.Close && from is AppTile { } tile)
            {
                // Biểu tượng bay riêng, nên không có mặt trong ảnh của trang.
                HideTile(tile);
            }

            Choreo.Of(page).Fade(1, null);
            _stage.Arm(IdOf(old), IdOf(page));
            await Choreo.Of(_stage.Top).ShownAsync();
            if (turn != _turn)
            {
                return;
            }
        }

        _shown = page;
        _leaving = old;
        _moving = true;
        page.ClearValue(IsHitTestVisibleProperty);
        if (old != null)
        {
            old.IsHitTestVisible = false;
            Choreo.Of(old).Fade(0, null);
        }

        Choreo.Of(page).Fade(0, null);
        DropGhost();
        var seconds = MotionSettings.ReduceMotion ? CrossFade(page) : motion switch
        {
            PageMotion.Open when area is { } rect => Open(page, rect, (from as AppTile)?.Copy(false)),
            PageMotion.Close => Close(page, old, from, returning),
            _ => Rise(page),
        };
        MoveFocus(hadFocus, motion, from);
        await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(seconds)), done.Task);
        if (turn == _turn)
        {
            Settle();
            done.TrySetResult();
        }
    }

    private static readonly (double, double, double) Rest = (1, 1, 1);

    /// <summary>Chỉ mờ dần: trang mới hiện lên, trang cũ biến ngay.</summary>
    private double CrossFade(Control page)
    {
        _stage.Go(new StageMove(IdOf(page), (1, 1, 0), Rest, default, Curves.Fade, Curves.Fade));
        return Curves.Fade.Seconds;
    }

    /// <summary>Hiện dần, trồi lên 10 px và từ 0,992 lên 1.</summary>
    private double Rise(Control page)
    {
        const double scale = 0.992, lift = 10;

        // Điểm đứng yên nằm dưới trang một đoạn sao cho tâm trang bắt đầu thấp hơn đúng 10 px.
        var still = new Point(Bounds.Width / 2, (Bounds.Height / 2) + (lift / (1 - scale)));
        _stage.Go(new StageMove(IdOf(page), (scale, scale, 0), Rest, still, Curves.Settle, Curves.Settle));
        return Curves.Settle.Seconds;
    }

    private double Open(Control page, Rect rect, AppTile? tile)
    {
        var (still, x, y) = Fixed(rect);
        _stage.Go(new StageMove(IdOf(page), (x, y, 0), Rest, still, Curves.Open, Curves.OpenFade));
        if (tile != null)
        {
            ShowGhost(tile, rect);
            Choreo.Of(tile).Scale(6, 6, new Point(rect.Width / 2, rect.Height / 2), Curves.Dissolve).Fade(0, Curves.Dissolve);
        }

        return Curves.Open.Seconds;
    }

    private double Close(Control page, Control? old, Visual? icon, bool returning)
    {
        const double scale = 1.035, iconScale = 3.4;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var moves = new List<StageMove> { new(IdOf(page), (scale, scale, 0), Rest, center, Curves.Close, Curves.Close) };
        if (RectOf(icon) is { } rect)
        {
            if (old != null)
            {
                // Trang cũ thu về phía biểu tượng và tan nhanh; còn đang lớn dở thì quay lại từ đúng chỗ đó.
                var (still, x, y) = Fixed(rect);
                moves.Add(new StageMove(IdOf(old), returning ? null : Rest, (x, y, 0), still, Curves.Close, Curves.Leave));
            }

            if (!returning && icon is AppTile tile)
            {
                var ghost = tile.Copy(true);
                ShowGhost(ghost, rect);
                var middle = new Point(rect.Width / 2, rect.Height / 2);
                Choreo.Of(ghost).Scale(iconScale, iconScale, middle, null).Fade(0, null).Scale(1, 1, middle, Curves.Close).Fade(1, Curves.Close);
            }
        }

        _stage.Go([.. moves]);
        return Curves.Close.Seconds;
    }

    /// <summary>Phép phóng quanh một điểm đứng yên biến cả trang thành khung <paramref name="rect"/>.</summary>
    private (Point Still, double X, double Y) Fixed(Rect rect)
    {
        var x = Math.Clamp(rect.Width / Math.Max(1, Bounds.Width), 0.01, 0.99);
        var y = Math.Clamp(rect.Height / Math.Max(1, Bounds.Height), 0.01, 0.99);
        return (new Point(rect.X / (1 - x), rect.Y / (1 - y)), x, y);
    }

    private Rect? RectOf(Visual? visual) =>
        visual is { Bounds: { Width: > 0, Height: > 0 } bounds } && visual.TransformToVisual(this) is { } matrix ? new Rect(bounds.Size).TransformToAABB(matrix) : null;

    /// <summary>Tiêu điểm bàn phím đang ở trang cũ: đóng thì trả về biểu tượng, mở thì đưa vào trang mới. Không cướp tiêu điểm đang ở chỗ khác.</summary>
    private void MoveFocus(bool hadFocus, PageMotion motion, Visual? from)
    {
        if (!hadFocus)
        {
            return;
        }

        if (motion == PageMotion.Close && from?.FindAncestorOfType<AppIcon>(true) is { } icon)
        {
            icon.Focus(NavigationMethod.Directional);
        }
        else if (_content is { } page && KeyboardNavigationHandler.GetNext(page, NavigationDirection.Next) is InputElement next && page.IsVisualAncestorOf(next))
        {
            next.Focus();
        }
    }

    /// <summary>Mọi thứ về chỗ nghỉ: trang thật hiện ra, ảnh và trang cũ được bỏ.</summary>
    private void Settle()
    {
        _moving = false;
        Drop(_leaving, _shown);
        _leaving = null;
        DropGhost();
        HideTile(null);
        if (_shown is { } page)
        {
            page.ClearValue(IsHitTestVisibleProperty);
            page.ClearValue(ZIndexProperty);
            page.ZIndex = 1;
            Choreo.Of(page).Fade(1, null);
        }

        _stage.Clear();
    }

    private void HideTile(AppTile? tile)
    {
        if (_hiddenTile is { } before && !ReferenceEquals(before, tile))
        {
            Choreo.Of(before).Fade(1, null);
        }

        _hiddenTile = tile;
        if (tile != null)
        {
            Choreo.Of(tile).Scale(1, 1, default, null).Fade(0, null);
        }
    }

    private int IdOf(Control? page)
    {
        if (page == null)
        {
            return 0;
        }

        if (!_pages.TryGetValue(page, out var id))
        {
            _pages[page] = id = ++_lastPage;
        }

        return id;
    }

    private void Put(Control? page)
    {
        if (page != null && page.GetVisualParent() != this)
        {
            LogicalChildren.Add(page);
            VisualChildren.Add(page);
            InvalidateMeasure();
        }
    }

    private void Drop(Control? page, Control? keep)
    {
        if (page != null && !ReferenceEquals(page, keep) && page.GetVisualParent() == this)
        {
            VisualChildren.Remove(page);
            LogicalChildren.Remove(page);
            _pages.Remove(page);
            page.ClearValue(IsHitTestVisibleProperty);
            page.ClearValue(ZIndexProperty);
        }
    }

    private void ShowGhost(AppTile ghost, Rect at)
    {
        (_ghost, _ghostAt) = (ghost, at);
        ghost.ZIndex = 5;
        LogicalChildren.Add(ghost);
        VisualChildren.Add(ghost);
        InvalidateMeasure();
        InvalidateArrange();
        UpdateLayout();
    }

    private void DropGhost()
    {
        if (_ghost is { } ghost)
        {
            _ghost = null;
            VisualChildren.Remove(ghost);
            LogicalChildren.Remove(ghost);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = default(Size);
        foreach (var child in VisualChildren.OfType<Control>())
        {
            child.Measure(ReferenceEquals(child, _ghost) ? _ghostAt.Size : availableSize);
            if (ReferenceEquals(child, _content))
            {
                size = child.DesiredSize;
            }
        }

        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in VisualChildren.OfType<Control>())
        {
            child.Arrange(ReferenceEquals(child, _ghost) ? _ghostAt : new Rect(finalSize));
        }

        return finalSize;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _turn++;
        _shown = _content;
        Settle();
        _running?.TrySetResult();
    }
}
