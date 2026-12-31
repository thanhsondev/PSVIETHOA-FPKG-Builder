using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Trang PS4 PKG: kéo thả tệp .pkg / thư mục vào bất kỳ đâu (thả lên thẻ base thì vào base), phím ↑/↓ ở ô phiên bản tăng/giảm 0.01,
/// rời ô thì chuẩn hoá dạng NN.NN.
/// </summary>
public sealed partial class Ps4View : UserControl
{
    private readonly TextBox _versionBox;

    public Ps4View()
    {
        AvaloniaXamlLoader.Load(this);
        _versionBox = this.FindControl<TextBox>("VersionBox")!;
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => Classes.Set("dropping", false));
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(this, true);
        _versionBox.AddHandler(KeyDownEvent, OnVersionKeyDown, RoutingStrategies.Tunnel);
        _versionBox.LostFocus += (_, _) => ViewModel?.NormalizeVersion();
        DataContextChanged += (_, _) =>
        {
            if (ViewModel is not { } vm)
            {
                return;
            }

            vm.ShowSfoSheet = async () =>
            {
                await SheetBody.ShowAsync(this, new SfoSheet { DataContext = vm });
                vm.ShowSettingsCommand.Execute(null);
            };
        };
    }

    private Ps4ViewModel? ViewModel => DataContext as Ps4ViewModel;

    private void OnVersionKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel == null || e.Key is not (Key.Up or Key.Down))
        {
            return;
        }

        if (e.Key == Key.Up)
        {
            ViewModel.VersionUpCommand.Execute(null);
        }
        else
        {
            ViewModel.VersionDownCommand.Execute(null);
        }

        e.Handled = true;
    }

    private static string? FirstPath(DragEventArgs e) => e.DataTransfer.TryGetFiles()?.Select(item => item.TryGetLocalPath()).OfType<string>().FirstOrDefault();

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var ok = ViewModel is { IsBusy: false } && FirstPath(e) != null;
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        Classes.Set("dropping", ok);
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        Classes.Set("dropping", false);
        if (ViewModel == null || FirstPath(e) is not { } path)
        {
            return;
        }

        var toBase = e.Source is Visual visual && visual.FindAncestorOfType<Group>(includeSelf: true) is { Name: "BaseGroup" };
        _ = ViewModel.AcceptAsync(path, toBase);
    }
}
