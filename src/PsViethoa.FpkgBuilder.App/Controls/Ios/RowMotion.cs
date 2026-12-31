using System.Collections.Specialized;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Hàng tới và hàng đi trong một danh sách không ảo: RowMotion.IsOn="True" trên ItemsControl.
/// <para>
/// Hàng mới rõ dần và trồi lên, cách nhau 45 ms, chỉ năm hàng đầu; chỗ của nó mở ra êm. Hàng bị bỏ mờ đi tại chỗ trong lúc các hàng dưới trượt lên và thẻ co lại cùng nhịp. Danh sách bị thay cả lượt (lọc, sắp xếp, gỡ một game)
/// mà vẫn là những mục cũ thì từng mục trượt từ chỗ cũ sang chỗ mới. Danh sách đang khuất hoặc vừa mở trang thì không có gì chạy.
/// </para>
/// </summary>
public sealed class RowMotion : AvaloniaObject
{
    public static readonly AttachedProperty<bool> IsOnProperty = AvaloniaProperty.RegisterAttached<RowMotion, ItemsControl, bool>("IsOn");

    private static readonly AttachedProperty<Worker?> WorkerProperty = AvaloniaProperty.RegisterAttached<RowMotion, ItemsControl, Worker?>("Worker");

    static RowMotion() => IsOnProperty.Changed.AddClassHandler<ItemsControl>((list, change) =>
    {
        if (change.GetNewValue<bool>() && list.GetValue(WorkerProperty) == null)
        {
            list.SetValue(WorkerProperty, new Worker(list));
        }
    });

    public static bool GetIsOn(ItemsControl list) => list.GetValue(IsOnProperty);

    public static void SetIsOn(ItemsControl list, bool value) => list.SetValue(IsOnProperty, value);

    private sealed class Worker
    {
        private const double Step = 0.045;

        /// <summary>Đổi cả lượt mà mất nhiều hơn chừng này mục (gõ chữ vào ô tìm) thì các mục mất đi biến ngay, không để lại bóng.</summary>
        private const int MostGhosts = 3;

        private readonly ItemsControl _list;
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly List<Control> _arrived = [];
        private Dictionary<object, Rect>? _before;
        private CompositionContainerVisual? _ghosts;
        private long _attachedAt;

        public Worker(ItemsControl list)
        {
            _list = list;
            // Bộ dựng hàng của Avalonia chỉ bỏ hàng ở PostCollectionChanged, nên ở đây hàng sắp mất vẫn còn trên màn hình.
            list.ItemsView.CollectionChanged += OnChanging;
            list.ContainerPrepared += OnPrepared;
            list.LayoutUpdated += OnLaidOut;
            list.AttachedToVisualTree += (_, _) => _attachedAt = Environment.TickCount64;
            list.DetachedFromVisualTree += (_, _) =>
            {
                _ghosts = null;
                _before = null;
                _arrived.Clear();
            };
        }

        private bool IsLive => !MotionSettings.Suppressed && _attachedAt != 0 && Environment.TickCount64 - _attachedAt > 250 && _list.IsEffectivelyVisible;

        private void OnChanging(object? sender, NotifyCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Remove:
                    foreach (var item in e.OldItems!)
                    {
                        _seen.Remove(item!);
                    }

                    if (IsLive && _list.Bounds.Height > 0)
                    {
                        Leave(e.OldStartingIndex, e.OldItems.Count);
                    }

                    break;
                case NotifyCollectionChangedAction.Replace:
                    foreach (var item in e.OldItems!)
                    {
                        _seen.Remove(item!);
                    }

                    break;
                case NotifyCollectionChangedAction.Reset:
                    Shuffle();
                    break;
            }
        }

        private void Leave(int index, int count)
        {
            double height = 0;
            for (var i = index; i < index + count; i++)
            {
                if (_list.ContainerFromIndex(i) is { } row)
                {
                    Ghost(row);
                    height += row.Bounds.Height + row.Margin.Top + row.Margin.Bottom;
                }
            }

            // Giữ nguyên khoảng trống của hàng vừa mất rồi khép lại: bố cục không nhảy, các hàng dưới và mép thẻ đi cùng nhau.
            if (!MotionSettings.Moves || height <= 0)
            {
                return;
            }

            if (_list.ContainerFromIndex(index + count) is { } next)
            {
                Close(next, new Thickness(0, height, 0, 0));
            }
            else if (index > 0 && _list.ContainerFromIndex(index - 1) is { } last)
            {
                Close(last, new Thickness(0, 0, 0, height));
            }
        }

        private static void Close(Control row, Thickness extra)
        {
            row.Transitions = null;
            var now = row.Margin;
            row.Margin = new Thickness(now.Left, now.Top + extra.Top, now.Right, now.Bottom + extra.Bottom);
            row.Transitions = [new ThicknessTransition { Property = Layoutable.MarginProperty, Duration = TimeSpan.FromSeconds(Curves.Settle.Seconds), Easing = Curves.Settle.ToEasing(0) }];
            row.Margin = default;
        }

        private void Shuffle()
        {
            var now = new HashSet<object>(_list.ItemsView.OfType<object>(), ReferenceEqualityComparer.Instance);
            if (IsLive && _list.ItemsPanelRoot is { } panel)
            {
                var before = new Dictionary<object, Rect>(ReferenceEqualityComparer.Instance);
                var gone = new List<Control>();
                foreach (var row in panel.Children)
                {
                    if (row.DataContext is { } item && row.Bounds.Width > 0)
                    {
                        before[item] = row.Bounds;
                        if (!now.Contains(item))
                        {
                            gone.Add(row);
                        }
                    }
                }

                // Không còn mục cũ nào = danh sách khác hẳn (đọc lại từ máy): hiện thẳng.
                if (before.Keys.Any(now.Contains))
                {
                    _before = before;
                    if (gone.Count <= MostGhosts)
                    {
                        gone.ForEach(Ghost);
                    }
                }
            }

            if (_before == null)
            {
                _seen.UnionWith(now);
            }

            _seen.IntersectWith(now);
        }

        private void OnPrepared(object? sender, ContainerPreparedEventArgs e)
        {
            if (_list.ItemsView.ElementAtOrDefault(e.Index) is not { } item || !_seen.Add(item) || !IsLive)
            {
                return;
            }

            var row = e.Container;
            Choreo.Of(row).Fade(0, null);
            _arrived.Add(row);
            if (_before == null && MotionSettings.Moves && _list.Bounds.Height > 0 && _list.ItemCount > 1)
            {
                row.Measure(new Size(_list.Bounds.Width, double.PositiveInfinity));
                if (row.DesiredSize.Height > 0)
                {
                    Close(row, new Thickness(0, 0, 0, -row.DesiredSize.Height));
                }
            }
        }

        private void OnLaidOut(object? sender, EventArgs e)
        {
            if (_before is { } before)
            {
                _before = null;
                foreach (var row in _list.ItemsPanelRoot?.Children ?? [])
                {
                    if (MotionSettings.Moves && row.DataContext is { } item && before.TryGetValue(item, out var old) && old.Position != row.Bounds.Position)
                    {
                        Choreo.Of(row).Move(old.X - row.Bounds.X, old.Y - row.Bounds.Y, null).Move(0, 0, Curves.Settle);
                    }
                }
            }

            if (_arrived.Count == 0)
            {
                return;
            }

            for (var i = 0; i < _arrived.Count; i++)
            {
                var motion = Choreo.Of(_arrived[i]);
                // Chỗ mở ra trước một nhịp rồi chữ mới hiện, để hàng không ló ra ngoài mép thẻ.
                var delay = 0.06 + (Step * Math.Min(i, 4));
                if (MotionSettings.Moves)
                {
                    motion.Move(0, 10, null).Move(0, 0, Curves.Settle, delay);
                }

                motion.Fade(1, MotionSettings.Moves ? Curves.Settle : Curves.Fade, delay);
            }

            _arrived.Clear();
        }

        /// <summary>Ảnh của hàng sắp mất, nằm đúng chỗ cũ và mờ đi trên luồng dựng hình.</summary>
        private void Ghost(Control row)
        {
            if (ElementComposition.GetElementVisual(_list) is not { } root || TopLevel.GetTopLevel(_list) is not { } window || row.TranslatePoint(default, _list) is not { } place || row.Bounds is not { Width: > 0, Height: > 0 } bounds)
            {
                return;
            }

            var scale = window.RenderScaling;
            var picture = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(bounds.Width * scale), (int)Math.Ceiling(bounds.Height * scale)), new Vector(96 * scale, 96 * scale));
            picture.Render(row);
            var compositor = root.Compositor;
            if (_ghosts == null)
            {
                _ghosts = compositor.CreateContainerVisual();
                _ghosts.ClipToBounds = false;
                ElementComposition.SetElementChildVisual(_list, _ghosts);
            }

            var layer = _ghosts;
            var ghost = compositor.CreateCustomVisual(new Picture(picture));
            ghost.Size = new Vector(bounds.Width, bounds.Height);
            ghost.Offset = new Vector3D(place.X, place.Y, 0);
            layer.Children.Add(ghost);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = TimeSpan.FromSeconds(Curves.Leave.Seconds);
            fade.InsertKeyFrame(0, 1);
            fade.InsertKeyFrame(1, 0, Curves.Leave.ToEasing(0));
            ghost.StartAnimation(nameof(ghost.Opacity), fade);
            DispatcherTimer.RunOnce(() =>
            {
                layer.Children.Remove(ghost);
                ghost.SendHandlerMessage(Picture.ReleaseMessage.Instance);
            }, TimeSpan.FromSeconds(Curves.Leave.Seconds + 0.05));
        }
    }

    private sealed class Picture(Bitmap bitmap) : CompositionCustomVisualHandler
    {
        private Bitmap? _bitmap = bitmap;

        public override void OnMessage(object message)
        {
            if (message is ReleaseMessage)
            {
                _bitmap?.Dispose();
                _bitmap = null;
            }
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (_bitmap is { } image)
            {
                context.DrawBitmap(image, new Rect(0, 0, image.PixelSize.Width, image.PixelSize.Height), new Rect(0, 0, EffectiveSize.X, EffectiveSize.Y));
            }
        }

        internal sealed record ReleaseMessage
        {
            internal static readonly ReleaseMessage Instance = new();
        }
    }
}
