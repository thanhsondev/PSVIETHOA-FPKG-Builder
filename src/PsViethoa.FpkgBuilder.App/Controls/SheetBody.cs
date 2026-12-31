using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using PsViethoa.FpkgBuilder.App.Controls.Ios;
using PsViethoa.FpkgBuilder.App.Views;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>Ruột của một tấm trượt lên từ mép dưới: tên, nút đóng và nội dung cuộn được. Mở bằng <see cref="ShowAsync"/>; Esc hoặc bấm ra ngoài thì đóng.</summary>
public class SheetBody : UserControl
{
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<SheetBody, string?>(nameof(Title));

    /// <summary>Nút hay thanh chọn đứng cạnh nút đóng.</summary>
    public static readonly StyledProperty<object?> ToolsProperty = AvaloniaProperty.Register<SheetBody, object?>(nameof(Tools));

    /// <summary>Hàng nút đứng yên ở đáy tấm.</summary>
    public static readonly StyledProperty<object?> FooterProperty = AvaloniaProperty.Register<SheetBody, object?>(nameof(Footer));

    /// <summary>Nội dung vừa khít tấm và tự cuộn bên trong (danh sách dài), thay vì cả tấm cuộn.</summary>
    public static readonly StyledProperty<bool> IsFixedProperty = AvaloniaProperty.Register<SheetBody, bool>(nameof(IsFixed));

    private SheetHost? _host;

    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    public bool IsFixed
    {
        get => GetValue(IsFixedProperty);
        set => SetValue(IsFixedProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public object? Tools
    {
        get => GetValue(ToolsProperty);
        set => SetValue(ToolsProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(SheetBody);

    public static Task ShowAsync(Visual from, SheetBody body)
    {
        if (TopLevel.GetTopLevel(from) is not MainWindow { SheetLayer: { } host })
        {
            return Task.CompletedTask;
        }

        body._host = host;
        return host.ShowAsync(body);
    }

    public void Close() => _host?.Close();

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (e.NameScope.Find<Button>("PART_Close") is { } close)
        {
            close.Click += (_, _) => Close();
        }
    }
}
