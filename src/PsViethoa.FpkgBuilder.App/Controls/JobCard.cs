using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>
/// Cột kết quả của mọi trang làm việc. Rảnh: hộp game, một con số lớn, nút chính. Đang chạy: mặt số trên nền ảnh bìa nhoè thế chỗ, có nút dừng. Xong: con số thật và
/// những việc làm tiếp được (<see cref="ContentControl.Content"/>).
/// </summary>
[PseudoClasses(":running", ":done", ":failed", ":number")]
public class JobCard : ContentControl
{
    public static readonly StyledProperty<IImage?> CoverProperty = AvaloniaProperty.Register<JobCard, IImage?>(nameof(Cover));
    public static readonly StyledProperty<bool> IsPs4Property = AvaloniaProperty.Register<JobCard, bool>(nameof(IsPs4));
    public static readonly StyledProperty<bool> HasGameProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(HasGame), true);
    public static readonly StyledProperty<bool> ShowCaseProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(ShowCase), true);
    public static readonly StyledProperty<bool> IsEnabledStartProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(IsEnabledStart), true);
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Title));
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Caption));
    public static readonly StyledProperty<string?> AmountProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Amount));
    public static readonly StyledProperty<string?> NoteProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Note));
    public static readonly StyledProperty<string?> StartTextProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(StartText));
    public static readonly StyledProperty<ICommand?> StartCommandProperty = AvaloniaProperty.Register<JobCard, ICommand?>(nameof(StartCommand));
    public static readonly StyledProperty<bool> IsRunningProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(IsRunning));
    public static readonly StyledProperty<bool> IsDoneProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(IsDone));
    public static readonly StyledProperty<bool> IsFailedProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(IsFailed));
    public static readonly StyledProperty<double> PercentProperty = AvaloniaProperty.Register<JobCard, double>(nameof(Percent));
    public static readonly StyledProperty<string?> LineProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Line));
    public static readonly StyledProperty<string?> PackedProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Packed));
    public static readonly StyledProperty<string?> DetailProperty = AvaloniaProperty.Register<JobCard, string?>(nameof(Detail));
    public static readonly StyledProperty<ICommand?> StopCommandProperty = AvaloniaProperty.Register<JobCard, ICommand?>(nameof(StopCommand));
    public static readonly StyledProperty<bool> CanStopProperty = AvaloniaProperty.Register<JobCard, bool>(nameof(CanStop), true);
    public static readonly DirectProperty<JobCard, string> NumberProperty = AvaloniaProperty.RegisterDirect<JobCard, string>(nameof(Number), card => card.Number);
    public static readonly DirectProperty<JobCard, string> UnitProperty = AvaloniaProperty.RegisterDirect<JobCard, string>(nameof(Unit), card => card.Unit);
    public static readonly DirectProperty<JobCard, double> RatioProperty = AvaloniaProperty.RegisterDirect<JobCard, double>(nameof(Ratio), card => card.Ratio);
    public static readonly DirectProperty<JobCard, string> PercentTextProperty = AvaloniaProperty.RegisterDirect<JobCard, string>(nameof(PercentText), card => card.PercentText);
    public static readonly DirectProperty<JobCard, string> PlatformProperty = AvaloniaProperty.RegisterDirect<JobCard, string>(nameof(Platform), card => card.Platform);

    public IImage? Cover { get => GetValue(CoverProperty); set => SetValue(CoverProperty, value); }

    public bool IsPs4 { get => GetValue(IsPs4Property); set => SetValue(IsPs4Property, value); }

    /// <summary>Chưa chọn gì thì hộp chỉ là nét viền.</summary>
    public bool HasGame { get => GetValue(HasGameProperty); set => SetValue(HasGameProperty, value); }

    /// <summary>Việc không gắn với một game thì không có hộp.</summary>
    public bool ShowCase { get => GetValue(ShowCaseProperty); set => SetValue(ShowCaseProperty, value); }

    /// <summary>Nút chính bấm được, khi điều kiện nằm ngoài lệnh.</summary>
    public bool IsEnabledStart { get => GetValue(IsEnabledStartProperty); set => SetValue(IsEnabledStartProperty, value); }

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    /// <summary>"Dự kiến", "Một gói duy nhất": nói con số bên dưới là gì.</summary>
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    /// <summary>"41.6 GB": số vẽ lớn, đơn vị vẽ nhỏ cạnh nó.</summary>
    public string? Amount { get => GetValue(AmountProperty); set => SetValue(AmountProperty, value); }

    public string? Note { get => GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    public string? StartText { get => GetValue(StartTextProperty); set => SetValue(StartTextProperty, value); }

    public ICommand? StartCommand { get => GetValue(StartCommandProperty); set => SetValue(StartCommandProperty, value); }

    public bool IsRunning { get => GetValue(IsRunningProperty); set => SetValue(IsRunningProperty, value); }

    public bool IsDone { get => GetValue(IsDoneProperty); set => SetValue(IsDoneProperty, value); }

    public bool IsFailed { get => GetValue(IsFailedProperty); set => SetValue(IsFailedProperty, value); }

    /// <summary>0..100.</summary>
    public double Percent { get => GetValue(PercentProperty); set => SetValue(PercentProperty, value); }

    /// <summary>Đang làm gì, nhanh bao nhiêu.</summary>
    public string? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }

    /// <summary>"Đã gói 18,4 / 204 GB".</summary>
    public string? Packed { get => GetValue(PackedProperty); set => SetValue(PackedProperty, value); }

    /// <summary>Còn bao lâu.</summary>
    public string? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    public ICommand? StopCommand { get => GetValue(StopCommandProperty); set => SetValue(StopCommandProperty, value); }

    public bool CanStop { get => GetValue(CanStopProperty); set => SetValue(CanStopProperty, value); }

    private string _number = string.Empty, _unit = string.Empty, _percentText = "0", _platform = "PS5";
    private double _ratio;

    public string Number { get => _number; private set => SetAndRaise(NumberProperty, ref _number, value); }

    public string Unit { get => _unit; private set => SetAndRaise(UnitProperty, ref _unit, value); }

    public double Ratio { get => _ratio; private set => SetAndRaise(RatioProperty, ref _ratio, value); }

    public string PercentText { get => _percentText; private set => SetAndRaise(PercentTextProperty, ref _percentText, value); }

    public string Platform { get => _platform; private set => SetAndRaise(PlatformProperty, ref _platform, value); }

    private Control? _idle, _running;
    private Ios.GameCase? _case;
    private Button? _stop;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _idle = e.NameScope.Find<Control>("PART_Idle");
        _running = e.NameScope.Find<Control>("PART_Running");
        if (e.NameScope.Find<Button>("PART_Stop") is { } stop)
        {
            // Đặt thẳng: kiểu chung của nút tròn (40 px) mạnh hơn giá trị viết trong khuôn.
            stop.Width = stop.Height = 46;
            _stop = stop;
        }

        if (_running != null)
        {
            // Hai mặt của thẻ cao khác nhau: cùng nằm sát mép trên thì đổi mặt không có gì nhảy.
            _running.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        }

        _case = e.NameScope.Find<Ios.GameCase>("PART_Case");
        if (_case != null)
        {
            _case.Width = 196;
        }

        _case?.Bind(Ios.GameCase.TitleProperty, this.GetObservable(TitleProperty));
    }

    private CancellationTokenSource? _finishing;

    private static void Show(Control? part)
    {
        if (part != null)
        {
            Motion.FadeIn(part, Motion.Slow);
        }
    }

    private async void Finish()
    {
        if (IsRunning || _finishing != null)
        {
            return;
        }

        if (IsDone && Motion.Moves && IsEffectivelyVisible && _running is { IsVisible: true } running && _idle is { } idle && running.GetVisualDescendants().OfType<Ios.TickDial>().FirstOrDefault() is { Parent: Panel face } dial)
        {
            var stop = _finishing = new CancellationTokenSource();
            try
            {
                await CelebrateAsync(running, idle, dial, face, stop.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                DebugLog.Write("JobCard: " + ex.Message);
            }

            if (_finishing == stop)
            {
                _finishing = null;
            }

            return;
        }

        PseudoClasses.Set(":running", false);
        Show(_idle);
    }

    /// <summary>Việc vừa xong, đúng một lần: vệt sáng chạy quanh mặt số, con số tan thành dấu xong, rồi hộp game ngả lên và một vệt sáng quét qua nó.</summary>
    private async Task CelebrateAsync(Control running, Control idle, Ios.TickDial dial, Panel face, CancellationToken stop)
    {
        var digits = face.Children.FirstOrDefault(child => child != dial);
        var check = new Ios.Glyph { Data = this.TryFindResource("IosIconCheck", out var shape) ? shape as Geometry : null, Width = 84, Height = 84, Stroke = 1.5, Foreground = Brushes.White, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        try
        {
            SetCurrentValue(PercentProperty, 100d);
            dial.IsComplete = true;
            await Task.Delay(520, stop);
            if (digits != null)
            {
                Ios.Choreo.Of(digits).Fade(0, Ios.Curves.Leave);
            }

            if (_stop != null)
            {
                Ios.Choreo.Of(_stop).Fade(0, Ios.Curves.Leave);
            }

            face.Children.Add(check);
            var middle = new Point(42, 42);
            Ios.Choreo.Of(check).Fade(0, null).Scale(0.55, 0.55, middle, null).Fade(1, Ios.Curves.Leave, 0.08).Scale(1, 1, middle, Ios.Curves.Rise, 0.08);
            await Task.Delay(900, stop);

            // Thẻ nghỉ hiện ra bên dưới, mặt số tan đi trên nó.
            running.IsVisible = true;
            PseudoClasses.Set(":running", false);
            running.ZIndex = 1;
            Ios.Choreo.Of(running).Fade(0, Ios.Curves.Dissolve);
            if (_case is { } box && ShowCase)
            {
                var foot = new Point(box.Width / 2, box.Width * 1.25);
                Ios.Choreo.Of(box).Move(0, 26, null).Rotate(-9, foot, null).Move(0, 0, Ios.Curves.Fan).Rotate(0, foot, Ios.Curves.Fan);
                await Task.Delay(260, stop);
                box.Shine(TimeSpan.FromMilliseconds(780));
            }

            await Task.Delay(320, stop);
        }
        finally
        {
            dial.IsComplete = false;
            face.Children.Remove(check);
            if (digits != null)
            {
                Ios.Choreo.Of(digits).Fade(1, null);
            }

            if (_stop != null)
            {
                Ios.Choreo.Of(_stop).Fade(1, null);
            }

            running.ClearValue(IsVisibleProperty);
            running.ClearValue(ZIndexProperty);
            Ios.Choreo.Of(running).Fade(1, null);
            PseudoClasses.Set(":running", IsRunning);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AmountProperty)
        {
            var text = Amount?.Trim() ?? string.Empty;
            var space = text.LastIndexOf(' ');
            Number = space > 0 ? text[..space] : text;
            Unit = space > 0 ? text[(space + 1)..] : string.Empty;
            PseudoClasses.Set(":number", text.Length > 0);
        }
        else if (change.Property == PercentProperty)
        {
            Ratio = Math.Clamp(Percent / 100, 0, 1);
            PercentText = Math.Floor(Math.Clamp(Percent, 0, 100)).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (change.Property == IsPs4Property)
        {
            Platform = IsPs4 ? "PS4" : "PS5";
        }
        else if (change.Property == IsRunningProperty)
        {
            _finishing?.Cancel();
            _finishing = null;
            if (IsRunning)
            {
                PseudoClasses.Set(":running", true);
                Show(_running);
            }
            else
            {
                // IsDone có thể tới sau IsRunning trong cùng một lượt: đợi đủ rồi mới biết là xong hay bị dừng.
                Avalonia.Threading.Dispatcher.UIThread.Post(Finish, Avalonia.Threading.DispatcherPriority.Loaded);
            }
        }
        else if (change.Property == IsDoneProperty)
        {
            PseudoClasses.Set(":done", IsDone);
        }
        else if (change.Property == IsFailedProperty)
        {
            PseudoClasses.Set(":failed", IsFailed);
        }
    }
}
