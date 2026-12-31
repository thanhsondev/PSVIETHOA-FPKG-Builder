using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>Câu nói về nguồn nặng nhẹ ra sao.</summary>
public enum SourceTone
{
    /// <summary>Không dùng được, chưa có cách nào.</summary>
    Error,

    /// <summary>Không dùng được nhưng nút bên dưới giải quyết được.</summary>
    Plain,

    /// <summary>Vẫn dùng được, chỉ cần biết.</summary>
    Warn,
}

/// <summary>Một nút trên thẻ nguồn.</summary>
public sealed record SourceChoice(string Text, ICommand Command, object? Parameter = null);

/// <summary>
/// Thẻ nguồn dùng chung của các trang đóng gói. Chưa chọn gì: nói trang nhận những kiểu nào, và một nút riêng cho thư mục, một nút riêng cho tệp. Đã chọn: tên game, nó là kiểu gì, tên tệp,
/// rồi dải thông số. Không dùng được: vì sao, và nút đưa tới đúng chỗ. Khung hẹp thì các nút xuống dưới chữ.
/// </summary>
[PseudoClasses(":narrow")]
public sealed class SourceCard : TemplatedControl
{
    private const double NarrowWidth = 620;

    public static readonly StyledProperty<IImage?> CoverProperty = AvaloniaProperty.Register<SourceCard, IImage?>(nameof(Cover));

    public static readonly StyledProperty<bool> IsPs4Property = AvaloniaProperty.Register<SourceCard, bool>(nameof(IsPs4));

    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(Title));

    public static readonly StyledProperty<bool> IsWarningProperty = AvaloniaProperty.Register<SourceCard, bool>(nameof(IsWarning));

    public static readonly StyledProperty<string?> NeedProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(Need));

    public static readonly StyledProperty<IEnumerable<string>?> AcceptsProperty = AvaloniaProperty.Register<SourceCard, IEnumerable<string>?>(nameof(Accepts));

    public static readonly StyledProperty<string?> KindProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(Kind));

    public static readonly StyledProperty<string?> FileNameProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(FileName));

    public static readonly StyledProperty<string?> FilePathProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(FilePath));

    public static readonly StyledProperty<string?> LineProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(Line));

    public static readonly StyledProperty<IReadOnlyList<SourceFact>?> FactsProperty = AvaloniaProperty.Register<SourceCard, IReadOnlyList<SourceFact>?>(nameof(Facts));

    public static readonly StyledProperty<string?> ProblemProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(Problem));

    public static readonly StyledProperty<SourceTone> ToneProperty = AvaloniaProperty.Register<SourceCard, SourceTone>(nameof(Tone));

    public static readonly StyledProperty<string?> FixTextProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(FixText));

    public static readonly StyledProperty<ICommand?> FixCommandProperty = AvaloniaProperty.Register<SourceCard, ICommand?>(nameof(FixCommand));

    public static readonly StyledProperty<bool> IsReadingProperty = AvaloniaProperty.Register<SourceCard, bool>(nameof(IsReading));

    public static readonly StyledProperty<ICommand?> FolderCommandProperty = AvaloniaProperty.Register<SourceCard, ICommand?>(nameof(FolderCommand));

    public static readonly StyledProperty<ICommand?> FileCommandProperty = AvaloniaProperty.Register<SourceCard, ICommand?>(nameof(FileCommand));

    public static readonly StyledProperty<FlyoutBase?> MenuProperty = AvaloniaProperty.Register<SourceCard, FlyoutBase?>(nameof(Menu));

    public static readonly StyledProperty<string?> NoteProperty = AvaloniaProperty.Register<SourceCard, string?>(nameof(Note));

    public static readonly StyledProperty<IEnumerable<SourceChoice>?> ChoicesProperty = AvaloniaProperty.Register<SourceCard, IEnumerable<SourceChoice>?>(nameof(Choices));

    public static readonly StyledProperty<IReadOnlyList<GuideRow>?> GuideProperty = AvaloniaProperty.Register<SourceCard, IReadOnlyList<GuideRow>?>(nameof(Guide));

    public static readonly StyledProperty<object?> ExtraProperty = AvaloniaProperty.Register<SourceCard, object?>(nameof(Extra));

    public IImage? Cover { get => GetValue(CoverProperty); set => SetValue(CoverProperty, value); }

    public bool IsPs4 { get => GetValue(IsPs4Property); set => SetValue(IsPs4Property, value); }

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public bool IsWarning { get => GetValue(IsWarningProperty); set => SetValue(IsWarningProperty, value); }

    /// <summary>Trang này cần đúng thứ gì ("Thư mục có eboot.bin, hoặc thư mục cha chứa image0").</summary>
    public string? Need { get => GetValue(NeedProperty); set => SetValue(NeedProperty, value); }

    /// <summary>Các kiểu trang nhận, hiện thành thẻ nhỏ khi chưa chọn gì.</summary>
    public IEnumerable<string>? Accepts { get => GetValue(AcceptsProperty); set => SetValue(AcceptsProperty, value); }

    /// <summary>Kiểu của thứ đang chọn ("Ảnh .exfat").</summary>
    public string? Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }

    public string? FileName { get => GetValue(FileNameProperty); set => SetValue(FileNameProperty, value); }

    /// <summary>Đường dẫn đầy đủ, hiện khi rê chuột vào tên tệp.</summary>
    public string? FilePath { get => GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }

    /// <summary>Điều đáng nói thêm về nguồn mà không phải thông số.</summary>
    public string? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }

    /// <summary>Dải thông số dưới tên game: Content ID, phiên bản, SDK, số tệp, dung lượng.</summary>
    public IReadOnlyList<SourceFact>? Facts { get => GetValue(FactsProperty); set => SetValue(FactsProperty, value); }

    public string? Problem { get => GetValue(ProblemProperty); set => SetValue(ProblemProperty, value); }

    public SourceTone Tone { get => GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    /// <summary>Nút giải quyết đúng chỗ sai ("Mở ở Giải nén", "Dùng CUSA12345-base").</summary>
    public string? FixText { get => GetValue(FixTextProperty); set => SetValue(FixTextProperty, value); }

    public ICommand? FixCommand { get => GetValue(FixCommandProperty); set => SetValue(FixCommandProperty, value); }

    public bool IsReading { get => GetValue(IsReadingProperty); set => SetValue(IsReadingProperty, value); }

    /// <summary>Không nhận thư mục thì để trống, nút "Thư mục…" không hiện.</summary>
    public ICommand? FolderCommand { get => GetValue(FolderCommandProperty); set => SetValue(FolderCommandProperty, value); }

    public ICommand? FileCommand { get => GetValue(FileCommandProperty); set => SetValue(FileCommandProperty, value); }

    /// <summary>Những cách chọn ít dùng: gõ đường dẫn, gần đây…</summary>
    public FlyoutBase? Menu { get => GetValue(MenuProperty); set => SetValue(MenuProperty, value); }

    /// <summary>Ứng dụng vừa tự làm gì thay người dùng ("Đã lấy CUSA12345-base trong thư mục bạn chọn").</summary>
    public string? Note { get => GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    /// <summary>Tìm thấy vài thư mục hợp: mỗi cái một nút.</summary>
    public IEnumerable<SourceChoice>? Choices { get => GetValue(ChoicesProperty); set => SetValue(ChoicesProperty, value); }

    /// <summary>Hình cây thư mục mở từ "Chọn thư mục nào?".</summary>
    public IReadOnlyList<GuideRow>? Guide { get => GetValue(GuideProperty); set => SetValue(GuideProperty, value); }

    /// <summary>Thứ riêng của trang, nằm dưới các dòng chữ.</summary>
    public object? Extra { get => GetValue(ExtraProperty); set => SetValue(ExtraProperty, value); }

    private TextBlock? _problem;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _problem = e.NameScope.Find<TextBlock>("PART_Problem");
        ShowTone();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ToneProperty)
        {
            ShowTone();
        }
    }

    /// <summary>Màu chữ của ứng dụng đi theo class (red, warn): đặt ở kiểu của khuôn thì class "s" đè mất.</summary>
    private void ShowTone()
    {
        _problem?.Classes.Set("red", Tone == SourceTone.Error);
        _problem?.Classes.Set("warn", Tone == SourceTone.Warn);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        PseudoClasses.Set(":narrow", availableSize.Width < NarrowWidth);
        return base.MeasureOverride(availableSize);
    }
}
