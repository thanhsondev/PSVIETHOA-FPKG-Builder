using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Trang Cài PKG: thả tệp, thư mục hay liên kết vào bất cứ đâu; Ctrl/Cmd V dán liên kết hoặc tệp. Hàng mới đáp nhẹ xuống danh sách.</summary>
public sealed partial class InstallView : UserControl
{
    public InstallView()
    {
        InitializeComponent();
        DropFiles.Attach(this, InstallViewModel.Accepts, paths => _ = Page?.AddPathsAsync(paths), text => _ = Page?.AddTextAsync(text));
        foreach (var box in new[] { LinkBox, EmptyLinkBox })
        {
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    Page?.AddLinkCommand.Execute(null);
                }
            };
            box.PastingFromClipboard += OnPasting;
        }

        AddHandler(KeyDownEvent, OnKey);
        // Thanh dán link rộng 640 như bản mẫu; tiếng nào câu gợi ý và ba nút dài hơn thì thanh nới ra cho vừa.
        LinkBar.LayoutUpdated += (_, _) => FitLinkBar();
        // Kéo tệp trên cửa sổ hay rê chuột vào vùng trống: ba hộp xoè rộng ra.
        Classes.CollectionChanged += (_, _) => Fan.IsOpen = Classes.Contains("dropping");
    }

    private InstallViewModel? Page => DataContext as InstallViewModel;

    private (string? Hint, double Used, double Page) _fitted;

    private void FitLinkBar()
    {
        // Phần còn lại của thanh sau biểu tượng, ba nút và các khoảng cách; không đổi khi thanh đổi bề rộng.
        var rest = LinkBar.Bounds.Width - EmptyLinkBox.Bounds.Width;
        // Tính cả bề rộng trang: thu nhỏ cửa sổ sau khi thanh đã nới thì thanh phải thu theo.
        var now = (EmptyLinkBox.Watermark, Math.Round(rest), Math.Round(Bounds.Width));
        if (EmptyLinkBox.Bounds.Width <= 0 || _fitted == now)
        {
            return;
        }

        _fitted = now;
        using var hint = new Avalonia.Media.TextFormatting.TextLayout(EmptyLinkBox.Watermark ?? string.Empty, new Avalonia.Media.Typeface(EmptyLinkBox.FontFamily, EmptyLinkBox.FontStyle, EmptyLinkBox.FontWeight), EmptyLinkBox.FontSize, null, letterSpacing: EmptyLinkBox.LetterSpacing);
        LinkBar.Width = Math.Clamp(Math.Ceiling(rest + hint.Width + 14), 640, Math.Max(640, Bounds.Width - 60));
    }

    /// <summary>Dán vào ô link: là liên kết (một hay nhiều dòng) thì thêm luôn, không phải bấm gì nữa.</summary>
    private async void OnPasting(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Page is not { } page || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            if (await clipboard.TryGetTextAsync() is { } text)
            {
                await page.AddTextAsync(text);
            }
        }
        catch (Exception ex)
        {
            // Bảng nhớ tạm đang bị ứng dụng khác giữ (hay gặp trên Windows): coi như chưa dán.
            DebugLog.Write("Paste: " + ex.Message);
        }
    }

    private async void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || !(e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)) || e.Source is TextBox || Page is not { } page || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        e.Handled = true;
        try
        {
            if (await clipboard.TryGetFilesAsync() is { Length: > 0 } files)
            {
                await page.AddPathsAsync(files.Select(file => file.TryGetLocalPath()).OfType<string>().ToList());
            }
            else if (await clipboard.TryGetTextAsync() is { } text)
            {
                await page.AddTextAsync(text);
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Paste: " + ex.Message);
        }
    }
}
