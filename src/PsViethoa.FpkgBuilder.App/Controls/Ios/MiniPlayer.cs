using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>Việc đang chạy, thu nhỏ ở đáy cửa sổ: hộp game, tên, trạng thái, vòng tiến độ. Là một nút: bấm (hoặc Enter) thì chạy Command. Mở thì trồi lên từ mép dưới, đóng thì tụt xuống.</summary>
[TemplatePart("PART_Case", typeof(GameCase))]
public class MiniPlayer : Button
{
    public static readonly StyledProperty<IImage?> CoverProperty = AvaloniaProperty.Register<MiniPlayer, IImage?>(nameof(Cover));
    public static readonly StyledProperty<string?> PlatformProperty = AvaloniaProperty.Register<MiniPlayer, string?>(nameof(Platform), "PS5");
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<MiniPlayer, string?>(nameof(Title));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MiniPlayer, string?>(nameof(Text));
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<MiniPlayer, double>(nameof(Value));
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<MiniPlayer, bool>(nameof(IsOpen));

    /// <summary>Quãng trồi lên (bản mẫu: translate(-50%, 120px)).</summary>
    private const double Hidden = 120;

    private GameCase? _case;
    private int _turn;

    static MiniPlayer() => IsVisibleProperty.OverrideDefaultValue<MiniPlayer>(false);

    public IImage? Cover { get => GetValue(CoverProperty); set => SetValue(CoverProperty, value); }

    /// <summary>"PS5" hoặc "PS4": màu dải trên của hộp.</summary>
    public string? Platform { get => GetValue(PlatformProperty); set => SetValue(PlatformProperty, value); }

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>0..1.</summary>
    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _case = e.NameScope.Find<GameCase>("PART_Case");
        UpdateCase();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
        {
            Slide(IsOpen);
        }
        else if (change.Property == PlatformProperty)
        {
            UpdateCase();
        }
    }

    private void UpdateCase()
    {
        if (_case != null)
        {
            _case.IsPs4 = Platform == "PS4";
        }
    }

    private void Slide(bool open)
    {
        var turn = ++_turn;
        IsHitTestVisible = open;
        if (open)
        {
            var hidden = !IsVisible;
            SetCurrentValue(IsVisibleProperty, true);
            if (MotionSettings.Suppressed || TopLevel.GetTopLevel(this) == null)
            {
                return;
            }

            UpdateLayout();
            var motion = Choreo.Of(this);
            if (MotionSettings.ReduceMotion)
            {
                if (hidden)
                {
                    motion.Fade(0, null);
                }

                motion.Move(0, 0, null).Fade(1, Curves.Fade);
                return;
            }

            if (hidden)
            {
                motion.Move(0, Hidden, null);
            }

            motion.Fade(1, null).Move(0, 0, Curves.Rise);
            return;
        }

        if (MotionSettings.Suppressed || !IsVisible)
        {
            SetCurrentValue(IsVisibleProperty, false);
            return;
        }

        // Tụt xuống không nảy: ra khỏi màn hình thì không có gì để lắng lại.
        var seconds = MotionSettings.ReduceMotion ? Curves.Fade.Seconds : Curves.Settle.Seconds;
        _ = MotionSettings.ReduceMotion ? Choreo.Of(this).Fade(0, Curves.Fade) : Choreo.Of(this).Move(0, Hidden, Curves.Settle);
        DispatcherTimer.RunOnce(() =>
        {
            if (turn == _turn)
            {
                SetCurrentValue(IsVisibleProperty, false);
            }
        }, TimeSpan.FromSeconds(seconds));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(MiniPlayer owner) : ButtonAutomationPeer(owner)
    {
        protected override string? GetNameCore() => AutomationProperties.GetName(owner) is { Length: > 0 } name ? name : string.Join(", ", new[] { owner.Title, owner.Text }.Where(t => !string.IsNullOrEmpty(t)));
    }
}
