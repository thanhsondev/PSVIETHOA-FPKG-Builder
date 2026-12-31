using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Lớp hộp thoại nằm ngay trong cửa sổ: nền tối đi, thẻ hiện ở giữa. Hộp thoại chồng lên nhau được, Esc là huỷ, Tab không ra khỏi thẻ, đóng xong thì tiêu điểm về
/// chỗ cũ. Cửa sổ nào không có lớp này (cửa sổ phụ) thì hộp thoại mở thành cửa sổ riêng.
/// </summary>
public sealed class DialogLayer : Panel
{
    public DialogLayer() => IsVisible = false;

    /// <summary>Có hộp thoại đang mở: phím tắt của trang phải đứng yên.</summary>
    public bool IsOpen => Children.Count > 0;

    /// <summary>Trả lời hộp thoại trên cùng thay cho chuột (móc PSVIETHOA_DO).</summary>
    internal void Answer(bool accept, string? text = null)
    {
        if (Children.LastOrDefault() is Panel { Children: [_, Controls.Ios.Card { Child: DialogCard card }] })
        {
            if (text != null && card.FindControl<TextBox>("ValueBox") is { } box)
            {
                box.Text = text;
            }

            if (accept)
            {
                card.Accept();
            }
            else
            {
                card.Cancel();
            }
        }
    }

    /// <summary>Hiện <paramref name="card"/> và đợi nó đóng.</summary>
    public static async Task ShowAsync(Window owner, DialogCard card)
    {
        if (owner is MainWindow { DialogHost: { } layer })
        {
            await layer.OpenAsync(card);
            return;
        }

        var window = new Window
        {
            Title = card.Title,
            Content = card,
            Width = card.CardWidth,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 720,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        card.Closed += window.Close;
        window.KeyDown += (_, e) => e.Handled = e.Key == Key.Escape && Cancel(card);
        window.Opened += (_, _) => card.FocusFirst();
        await window.ShowDialog(owner);
    }

    private static bool Cancel(DialogCard card)
    {
        card.Cancel();
        return true;
    }

    private async Task OpenAsync(DialogCard card)
    {
        var closed = new TaskCompletionSource();
        var before = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var scrim = new Border { [!Border.BackgroundProperty] = this.GetResourceObservable("IosScrim").ToBinding() };
        var frame = new Controls.Ios.Card
        {
            CornerRadius = new CornerRadius(28),
            [!Controls.Ios.Card.BackgroundProperty] = this.GetResourceObservable("IosGround").ToBinding(),
            [!Controls.Ios.Card.ShadowProperty] = this.GetResourceObservable("IosLiftShadow").ToBinding(),
            Width = card.CardWidth,
            MaxHeight = Math.Max(320, (TopLevel.GetTopLevel(this)?.ClientSize.Height ?? 720) - 80),
            Child = card,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var layer = new Panel { Children = { scrim, frame } };
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        layer.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = Cancel(card);
            }
        };
        card.Closed += () => closed.TrySetResult();
        Controls.Ios.PopupMotion.CloseAll();
        IsVisible = true;
        Children.Add(layer);
        Motion.FadeIn(scrim, Motion.Fast);
        Controls.Ios.PopupMotion.Open(frame, new Point(0.5, 0.5));
        Dispatcher.UIThread.Post(card.FocusFirst, DispatcherPriority.Loaded);

        await closed.Task;
        // Đóng thì nhường chuột ngay; thẻ mờ đi sau khi cửa sổ đã dùng lại được.
        layer.IsHitTestVisible = false;
        before?.Focus();
        await Motion.FadeOutAsync(layer, TimeSpan.FromMilliseconds(140));
        Children.Remove(layer);
        IsVisible = Children.Count > 0;
    }
}

/// <summary>Nội dung của một hộp thoại. Lớp con gọi <see cref="Close"/> khi xong.</summary>
public abstract class DialogCard : UserControl
{
    public string Title { get; init; } = string.Empty;

    public virtual double CardWidth => 460;

    public event Action? Closed;

    protected void Close() => Closed?.Invoke();

    /// <summary>Esc hoặc nút Huỷ.</summary>
    public virtual void Cancel() => Close();

    /// <summary>Nút chính của hộp thoại.</summary>
    public virtual void Accept() => Close();

    /// <summary>Đưa tiêu điểm vào nút hoặc ô đầu tiên nên có nó.</summary>
    public virtual void FocusFirst()
    {
    }
}
