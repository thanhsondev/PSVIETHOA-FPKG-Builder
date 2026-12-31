using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Nhận tệp / thư mục thả vào một trang. Trong lúc kéo qua, trang có lớp "dropping" để vùng thả sáng lên (Styles/Components.axaml).
/// </summary>
public static class DropFiles
{
    /// <param name="droppedText">Nhận cả chữ kéo từ trình duyệt (liên kết); null = trang chỉ nhận tệp.</param>
    public static void Attach(UserControl view, Func<IReadOnlyList<string>, bool> accept, Action<IReadOnlyList<string>> dropped, Action<string>? droppedText = null) =>
        Attach(view, accept, (paths, _) => dropped(paths), droppedText);

    /// <param name="dropped">Nhận thêm chỗ con trỏ đang đứng lúc thả, cho trang có nhiều ô nhận.</param>
    public static void Attach(UserControl view, Func<IReadOnlyList<string>, bool> accept, Action<IReadOnlyList<string>, Visual?> dropped, Action<string>? droppedText = null)
    {
        DragDrop.SetAllowDrop(view, true);
        void Over(object? sender, DragEventArgs e)
        {
            var ok = (Paths(e) is { Count: > 0 } paths && accept(paths)) || (droppedText != null && e.DataTransfer.Contains(DataFormat.Text));
            e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            view.Classes.Set("dropping", ok);
            e.Handled = true;
        }

        view.AddHandler(DragDrop.DragEnterEvent, Over);
        view.AddHandler(DragDrop.DragOverEvent, Over);
        view.AddHandler(DragDrop.DragLeaveEvent, (_, _) => view.Classes.Set("dropping", false));
        view.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            view.Classes.Set("dropping", false);
            e.Handled = true;
            if (Paths(e) is { Count: > 0 } paths && accept(paths))
            {
                dropped(paths, e.Source as Visual);
            }
            else if (droppedText != null && e.DataTransfer.TryGetText() is { } text)
            {
                droppedText(text);
            }
        });
    }

    private static List<string> Paths(DragEventArgs e) => e.DataTransfer.TryGetFiles()?.Select(item => item.TryGetLocalPath()).OfType<string>().ToList() ?? [];
}
