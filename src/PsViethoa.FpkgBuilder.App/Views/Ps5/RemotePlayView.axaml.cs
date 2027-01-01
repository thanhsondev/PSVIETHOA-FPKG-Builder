using Avalonia;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Setup Remote Play: mã PIN ghép thiết bị, và mã tài khoản PSN của từng người dùng.</summary>
public sealed partial class RemotePlayView : UserControl
{
    public RemotePlayView()
    {
        InitializeComponent();
        foreach (var card in new Control[] { Calm, Live })
        {
            card.PropertyChanged += OnCardChanged;
        }
    }

    /// <summary>Thẻ đổi mặt thì mặt mới hiện dần, như thẻ của các việc đang chạy. Lúc trang vừa mở thì không: cả trang đang lớn ra.</summary>
    private void OnCardChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && sender is Control { IsVisible: true } card && IsLoaded)
        {
            Motion.FadeIn(card, Motion.Slow);
        }
    }
}
