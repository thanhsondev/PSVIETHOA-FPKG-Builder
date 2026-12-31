using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Mã QR của một địa chỉ. Luôn là ô tối trên nền trắng, cả ở giao diện tối: nhiều điện thoại không đọc mã đảo màu. Mỗi ô là số nguyên điểm ảnh của màn hình nên cạnh nào cũng sắc, và lề trắng rộng ít nhất bốn ô như chuẩn đòi.
/// </summary>
public sealed class QrView : Control
{
    /// <summary>Hình thì không lật theo hướng đọc.</summary>
    protected override bool BypassFlowDirectionPolicies => true;

    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<QrView, string?>(nameof(Text));

    private const int Quiet = 4;

    private static readonly IBrush Ink = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x14)).ToImmutable();

    private QrCode? _code;

    static QrView()
    {
        AffectsRender<QrView>(TextProperty);
        // 37 ô (bản 3 kể cả lề, vừa cho một địa chỉ IPv4) × 4 px: đầy khung ở màn hình 100%.
        WidthProperty.OverrideDefaultValue<QrView>(148);
        HeightProperty.OverrideDefaultValue<QrView>(148);
    }

    /// <summary>Tối đa 84 byte; trống hay dài hơn thì không vẽ gì.</summary>
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _code = Text is { Length: > 0 } text && System.Text.Encoding.UTF8.GetByteCount(text) <= QrCode.Longest ? QrCode.Encode(text) : null;
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_code is not { } code)
        {
            return;
        }

        var side = Math.Min(Bounds.Width, Bounds.Height);
        context.DrawRectangle(Brushes.White, null, new Rect(0, 0, side, side), 16, 16);
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var cell = Math.Max(1, Math.Floor(side * scale / (code.Size + (2 * Quiet)))) / scale;
        var edge = Math.Round((side - (code.Size * cell)) / 2 * scale) / scale;

        // Mỗi dãy ô liền nhau trên một hàng là một hình chữ nhật: không có khe giữa các ô.
        for (var y = 0; y < code.Size; y++)
        {
            for (var x = 0; x < code.Size; x++)
            {
                var from = x;
                while (x < code.Size && code[x, y])
                {
                    x++;
                }

                if (x > from)
                {
                    context.FillRectangle(Ink, new Rect(edge + (from * cell), edge + (y * cell), (x - from) * cell, cell));
                }
            }
        }
    }
}
