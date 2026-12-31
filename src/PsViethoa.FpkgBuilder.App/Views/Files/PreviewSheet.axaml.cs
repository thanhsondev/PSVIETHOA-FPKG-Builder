using System.Text;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Xem trước một ảnh hoặc tệp chữ. Tệp chữ dài chỉ đọc phần đầu. Esc hoặc phím cách thì đóng.</summary>
public sealed partial class PreviewSheet : SheetBody
{
    private readonly CancellationTokenSource _closed = new();

    public PreviewSheet()
    {
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => _closed.Cancel();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Space)
            {
                Close();
            }
        };
    }

    public static Task ShowAsync(Window owner, FileItem item, Func<CancellationToken, Task<byte[]>> read, Func<Exception, string> describe, bool isPartial)
    {
        var window = new PreviewSheet { Title = item.Name };
        _ = window.LoadAsync(item, read, describe, isPartial);
        return ShowAsync(owner, window);
    }

    private async Task LoadAsync(FileItem item, Func<CancellationToken, Task<byte[]>> read, Func<Exception, string> describe, bool isPartial)
    {
        try
        {
            var bytes = await read(_closed.Token);
            if (item.IsImage)
            {
                Picture.Source = await Task.Run(() =>
                {
                    using var stream = new MemoryStream(bytes);
                    return new Bitmap(stream);
                });
            }
            else
            {
                Body.Text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Replace('\0', '·');
                TextHost.IsVisible = true;
                PartialNote.IsVisible = isPartial;
            }

            State.IsVisible = false;
        }
        catch (Exception ex)
        {
            State.Text = item.IsImage && ex is ArgumentException or InvalidOperationException ? Loc.T("Files.Preview.BadImage") : describe(ex);
        }
    }
}
