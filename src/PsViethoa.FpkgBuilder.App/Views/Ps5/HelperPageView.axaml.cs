using Avalonia;
using Avalonia.Controls;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Các hàng về trang của helper trên PS5; nằm trong thẻ Máy của trang Máy PS5 và trong danh sách máy ở góc trên (ở đó kèm phiên bản).</summary>
public sealed partial class HelperPageView : UserControl
{
    public static readonly StyledProperty<bool> ShowVersionsProperty = AvaloniaProperty.Register<HelperPageView, bool>(nameof(ShowVersions));

    /// <summary>Lề trái phải của hàng.</summary>
    public static readonly StyledProperty<Thickness> PadProperty = AvaloniaProperty.Register<HelperPageView, Thickness>(nameof(Pad), new Thickness(20, 0));

    public static readonly StyledProperty<double> InsetProperty = AvaloniaProperty.Register<HelperPageView, double>(nameof(Inset), 20);

    /// <summary>Cạnh của mã QR; danh sách máy hẹp và thấp hơn nên dùng mã nhỏ hơn, vẫn đủ 3 px mỗi ô ở màn hình 100%.</summary>
    public static readonly StyledProperty<double> QrSizeProperty = AvaloniaProperty.Register<HelperPageView, double>(nameof(QrSize), 148);

    public HelperPageView() => InitializeComponent();

    public double QrSize { get => GetValue(QrSizeProperty); set => SetValue(QrSizeProperty, value); }

    public bool ShowVersions { get => GetValue(ShowVersionsProperty); set => SetValue(ShowVersionsProperty, value); }

    public Thickness Pad { get => GetValue(PadProperty); set => SetValue(PadProperty, value); }

    public double Inset { get => GetValue(InsetProperty); set => SetValue(InsetProperty, value); }
}
