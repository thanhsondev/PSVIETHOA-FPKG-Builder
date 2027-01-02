using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>
/// Móc chạy tự động qua biến môi trường PSVIETHOA_*: mở thẳng một trang, điền sẵn nguồn, chụp màn hình rồi thoát. Chỉ dùng khi phát triển và làm tài liệu;
/// không đặt biến nào thì không có gì ở đây chạy.
/// </summary>
public partial class MainWindow
{
    private void RunDevHooks()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        // Chụp giao diện ra tệp PNG rồi thoát (phục vụ tài liệu/kiểm thử): PSVIETHOA_SCREENSHOT=/duong/dan.png
        var screenshotPath = Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT");
        if (!string.IsNullOrWhiteSpace(screenshotPath))
        {
            // Ảnh chụp không được bắt khung hình dở dang của hiệu ứng.
            Motion.Suppressed = true;
            // Không để chuột của người đang dùng máy lọt vào ảnh.
            Pages.IsHitTestVisible = Bar.IsHitTestVisible = false;
            _ = CaptureAndExitAsync(screenshotPath);
        }

        // Mở thẳng một trang khi khởi động (chụp màn hình/kiểm thử): PSVIETHOA_PAGE=Install|Console|Ps4Patch|… (tên AppPage,
        // tên cũ như Ftp, RemotePkg vẫn dùng được)
        if (AppPages.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_PAGE"), out var startPage))
        {
            vm.CurrentPage = startPage;
            Dispatcher.UIThread.Post(() =>
            {
                if (ViewModel != null)
                {
                    // Trang ZSTD: PSVIETHOA_ZSTD_SOURCE / _OUTPUT / _PATCH = đường dẫn (kèm PSVIETHOA_ZSTD_AUTOSTART=1 để chạy rồi chụp).
                    if (Environment.GetEnvironmentVariable("PSVIETHOA_ZSTD_SOURCE") is { Length: > 0 } zstdSource)
                    {
                        ViewModel.Zstd.SourcePath = zstdSource;
                    }

                    if (Environment.GetEnvironmentVariable("PSVIETHOA_ZSTD_OUTPUT") is { Length: > 0 } zstdOutput)
                    {
                        ViewModel.Zstd.OutputFolder = zstdOutput;
                    }

                    if (Environment.GetEnvironmentVariable("PSVIETHOA_ZSTD_PATCH") is { Length: > 0 } zstdPatch)
                    {
                        ViewModel.Zstd.PatchFolder = zstdPatch;
                    }

                    // Điền sẵn nguồn PS4 để chụp phần xem trước game: PSVIETHOA_PS4_SOURCE=/đường/dẫn, PSVIETHOA_PS4_BASE=/đường/dẫn
                    if (Environment.GetEnvironmentVariable("PSVIETHOA_PS4_SOURCE") is { Length: > 0 } ps4Source)
                    {
                        ViewModel.Ps4.SourcePath = ps4Source;
                    }

                    if (Environment.GetEnvironmentVariable("PSVIETHOA_PS4_BASE") is { Length: > 0 } ps4Base)
                    {
                        ViewModel.Ps4.BasePath = ps4Base;
                    }

                    if (Environment.GetEnvironmentVariable("PSVIETHOA_PS4_SFO") == "1")
                    {
                        ViewModel.Ps4.ShowSfoEditor = true;
                    }

                    // Thêm save vào hàng đợi Resign (chụp màn hình / kiểm thử): PSVIETHOA_SAVE_ADD=đường/dẫn1;đường/dẫn2
                    if (Environment.GetEnvironmentVariable("PSVIETHOA_SAVE_ADD") is { Length: > 0 } saves)
                    {
                        ViewModel.Save.AddPaths(saves.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    }

                    // Tự kết nối FTP (chụp màn hình / kiểm thử): PSVIETHOA_FTP_CONNECT=host:port; PSVIETHOA_FTP_UPLOAD=/đường/dẫn tải lên ngay
                    if (Environment.GetEnvironmentVariable("PSVIETHOA_FTP_CONNECT") is { Length: > 0 } ftp)
                    {
                        var parts = ftp.Split(':');
                        ViewModel.Ftp.Host = parts[0];
                        ViewModel.Ftp.Port = parts.Length > 1 ? parts[1] : "2121";
                        ViewModel.Ftp.EnsureLoaded();
                    ViewModel.Files.SwitchToOtherCommand.Execute(null);
                        _ = ConnectFtpForTestAsync(ViewModel.Ftp);
                    }
                }
            }, DispatcherPriority.Background);
        }

        // Trang Cài PKG: PSVIETHOA_INSTALL_ADD=tệp, thư mục hoặc liên kết, cách nhau bằng dấu ;, kèm PSVIETHOA_INSTALL_START=1 để bấm Cài.
        if (Environment.GetEnvironmentVariable("PSVIETHOA_INSTALL_ADD") is { Length: > 0 } packages)
        {
            DispatcherTimer.RunOnce(async () =>
            {
                var added = packages.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                await vm.Install.AddPathsAsync(added.Where(Path.Exists).ToList());
                await vm.Install.AddLinksAsync(string.Join('\n', added));
                if (Environment.GetEnvironmentVariable("PSVIETHOA_INSTALL_START") == "1")
                {
                    await vm.Install.InstallCommand.ExecuteAsync(null);
                }
            }, TimeSpan.FromSeconds(1));
        }

        // Chọn theme khi khởi động (chụp màn hình từng theme): PSVIETHOA_THEME=Default|Light|Dark (Default = theo hệ điều hành).
        if (ViewModel != null && Environment.GetEnvironmentVariable("PSVIETHOA_THEME") is { Length: > 0 } themeHook)
        {
            ViewModel.CurrentTheme = themeHook.Trim() is var name && string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase) ? ThemeManager.SystemKey : ThemeManager.Find(name).Key;
        }

        // Đổi ngôn ngữ lúc chạy trước khi chụp (kiểm thử binding {l:T}): PSVIETHOA_SWITCH_LANG=mã ngôn ngữ (en, vi, ko, ru…)
        var switchLanguage = Environment.GetEnvironmentVariable("PSVIETHOA_SWITCH_LANG");
        if (!string.IsNullOrWhiteSpace(switchLanguage) && ViewModel != null)
        {
            var target = switchLanguage.Trim().ToLowerInvariant();
            DispatcherTimer.RunOnce(() =>
            {
                ViewModel.PickLanguageCommand.Execute(ViewModel.Languages.FirstOrDefault(choice => choice.Code == target));
            }, TimeSpan.FromSeconds(1));
        }

        // Chế độ giải nén khi khởi động (chụp màn hình/kiểm thử): PSVIETHOA_MODE=extract, PSVIETHOA_EXTRACT_PKG=/duong/dan.pkg
        if (ViewModel != null && string.Equals(Environment.GetEnvironmentVariable("PSVIETHOA_MODE"), "extract", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.IsExtractMode = true;
        }

        // Khối bản vá khi khởi động (chụp màn hình/kiểm thử): PSVIETHOA_SOURCE=thư mục nguồn, PSVIETHOA_PATCH_REF=gói gốc .pkg
        var hookSource = Environment.GetEnvironmentVariable("PSVIETHOA_SOURCE");
        if (ViewModel != null && !string.IsNullOrWhiteSpace(hookSource))
        {
            ViewModel.SetSource(hookSource);
            if (Environment.GetEnvironmentVariable("PSVIETHOA_PAGE") is null && !ViewModel.IsPs5Page)
            {
                ViewModel.CurrentPage = AppPage.Ps5Build;
            }
        }

        var patchReference = Environment.GetEnvironmentVariable("PSVIETHOA_PATCH_REF");
        if (ViewModel != null && !string.IsNullOrWhiteSpace(patchReference))
        {
            ViewModel.IsUpdateMode = true;
            ViewModel.ReferencePackagePath = patchReference;
            // PSVIETHOA_PATCH_INSTALLED=các bản cập nhật đang có trên máy, ngăn bằng "|".
            ViewModel.InstalledUpdates = (Environment.GetEnvironmentVariable("PSVIETHOA_PATCH_INSTALLED") ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries);
            // PSVIETHOA_PATCH_BASE=thư mục game gốc (tuỳ chọn).
            ViewModel.PatchBaseFolder = Environment.GetEnvironmentVariable("PSVIETHOA_PATCH_BASE") ?? string.Empty;
        }

        // Tab Update khi khởi động (chụp màn hình/kiểm thử): PSVIETHOA_MODE=update, PSVIETHOA_UPDATE_KIND=0|1|2, PSVIETHOA_PATCH_BASE=thư mục game gốc
        if (ViewModel != null && string.Equals(Environment.GetEnvironmentVariable("PSVIETHOA_MODE"), "update", StringComparison.OrdinalIgnoreCase))
        {
            ViewModel.IsUpdateMode = true;
            ViewModel.PatchBaseFolder = Environment.GetEnvironmentVariable("PSVIETHOA_PATCH_BASE") ?? string.Empty;
            if (int.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_UPDATE_KIND"), out var kind) && kind is >= 0 and <= 2)
            {
                ViewModel.UpdateKind = kind;
            }
        }

        // PSVIETHOA_BUILD_START=<giây>: tự bấm nút tạo gói sau chừng đó giây (kiểm thử đầu-cuối tab Tạo gói / Tạo gói Update).
        if (ViewModel != null && double.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_BUILD_START"), System.Globalization.CultureInfo.InvariantCulture, out var startDelay))
        {
            var viewModel = ViewModel;
            DispatcherTimer.RunOnce(() =>
            {
                if (viewModel.BuildCommand.CanExecute(null))
                {
                    viewModel.BuildCommand.Execute(null);
                }
            }, TimeSpan.FromSeconds(Math.Clamp(startDelay, 1, 120)));
        }

        // Chế độ hàng chờ khi khởi động (chụp màn hình/kiểm thử): PSVIETHOA_MODE=queue, PSVIETHOA_QUEUE_ADD=nguồn1;nguồn2, PSVIETHOA_QUEUE_START=1
        if (ViewModel != null && (string.Equals(Environment.GetEnvironmentVariable("PSVIETHOA_MODE"), "queue", StringComparison.OrdinalIgnoreCase) || Environment.GetEnvironmentVariable("PSVIETHOA_QUEUE_ADD") is { Length: > 0 }))
        {
            ViewModel.IsQueueMode = true;
            var queueAdd = Environment.GetEnvironmentVariable("PSVIETHOA_QUEUE_ADD");
            if (!string.IsNullOrWhiteSpace(queueAdd))
            {
                var queueOwner = ViewModel;
                var autoStart = Environment.GetEnvironmentVariable("PSVIETHOA_QUEUE_START") == "1";
                DispatcherTimer.RunOnce(async () =>
                {
                    await queueOwner.Queue.AddPathsAsync(queueAdd.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    if (autoStart)
                    {
                        queueOwner.Queue.StartCommand.Execute(null);
                    }
                }, TimeSpan.FromMilliseconds(300));
            }
        }

        var extractPackage = Environment.GetEnvironmentVariable("PSVIETHOA_EXTRACT_PKG");
        if (ViewModel != null && !string.IsNullOrWhiteSpace(extractPackage))
        {
            ViewModel.IsExtractMode = true;
            ViewModel.Extraction.LoadPackage(extractPackage);
        }

        // Tự chạy một lần tạo gói, chụp màn hình giữa chừng và khi xong rồi thoát: PSVIETHOA_AUTOBUILD=/duong/dan/prefix
        var autoBuild = Environment.GetEnvironmentVariable("PSVIETHOA_AUTOBUILD");
        if (!string.IsNullOrWhiteSpace(autoBuild))
        {
            _ = AutoBuildAndExitAsync(autoBuild);
        }
    }

    private async Task AutoBuildAndExitAsync(string prefix)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            if (ViewModel == null)
            {
                return;
            }

            var build = ViewModel.BuildCommand.ExecuteAsync(null);
            await Task.Delay(TimeSpan.FromSeconds(2.2));
            Capture(prefix + "-building.png");
            await build;
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            Capture(prefix + "-done.png");

            // Cuộn cột phải xuống cuối: nhật ký phải còn chỗ và xem được khi khung kết quả đang hiện.
            this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(viewer => viewer.Name == "RightScroll")?.ScrollToEnd();
            await Task.Delay(TimeSpan.FromSeconds(0.6));
            Capture(prefix + "-done-log.png");
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }
        finally
        {
            _closeConfirmed = true;
            Close();
        }
    }

    private void Capture(string path)
    {
        var scrollHook = Environment.GetEnvironmentVariable("PSVIETHOA_SCROLL");

        // Cuộn vùng cuộn chính của trang đang mở (cột trái ở trang hai cột).
        var scroll = Pages.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(viewer => viewer.IsEffectivelyVisible && viewer.Extent.Height > viewer.Viewport.Height + 1);
        if (scrollHook == "end")
        {
            scroll?.ScrollToEnd();
            scroll?.UpdateLayout();
        }
        else if (scroll != null && double.TryParse(scrollHook, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var offset))
        {
            scroll.Offset = new Avalonia.Vector(0, offset);
            scroll.UpdateLayout();
        }

        // PSVIETHOA_SCREENSHOT_SCALE=<hệ số>: tỉ lệ ảnh chụp (mặc định = tỉ lệ màn hình). RenderTargetBitmap của Avalonia 11.3 vẽ sai
        // nội dung trong Border có BoxShadow khi DPI khác 96, nên ảnh cho tài liệu chụp ở 1× rồi phóng nếu cần.
        var scale = double.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT_SCALE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var requested) && requested > 0
            ? requested
            : RenderScaling <= 0 ? 1 : RenderScaling;
        var size = new Avalonia.PixelSize((int)(Bounds.Width * scale), (int)(Bounds.Height * scale));
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Avalonia.Vector(96 * scale, 96 * scale));
        bitmap.Render(this);
        bitmap.Save(path);
        CapturePopup(path, scale);
    }

    /// <summary>Bảng nổi và hộp thoại đang mở nằm ở cửa sổ riêng nên không có trong ảnh trên: lưu thành "tên-popup.png", "tên-dialog.png" cạnh ảnh chính.</summary>
    private void CapturePopup(string path, double scale)
    {
        void Save(Control root, string suffix)
        {
            var size = new Avalonia.PixelSize((int)(root.Bounds.Width * scale), (int)(root.Bounds.Height * scale));
            if (size.Width > 0 && size.Height > 0)
            {
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Avalonia.Vector(96 * scale, 96 * scale));
                bitmap.Render(root);
                bitmap.Save(Path.ChangeExtension(path, null) + suffix + ".png");
            }
        }

        if (_openPopup?.GetVisualRoot() is Control popup)
        {
            Save(popup, "-popup");
        }

        foreach (var dialog in OwnedWindows)
        {
            Save(dialog, "-dialog");
        }
    }

    private Control? _openPopup;

    private static async Task ConnectFtpForTestAsync(ViewModels.FtpViewModel ftp)
    {
        await ftp.ConnectCommand.ExecuteAsync(null);
        if (Environment.GetEnvironmentVariable("PSVIETHOA_FTP_LOCAL") is { Length: > 0 } local)
        {
            ftp.LoadLocal(local);
        }

        if (Environment.GetEnvironmentVariable("PSVIETHOA_FTP_REMOTE") is { Length: > 0 } remote)
        {
            await ftp.LoadRemoteAsync(remote);
        }

        if (Environment.GetEnvironmentVariable("PSVIETHOA_FTP_UPLOAD") is { Length: > 0 } upload)
        {
            ftp.UploadPaths(upload.Split(';'), null);
        }

        // PSVIETHOA_FTP_DOWNLOAD=/thư/mục/trên/ps5: tải cả thư mục về thư mục máy tính đang mở.
        if (Environment.GetEnvironmentVariable("PSVIETHOA_FTP_DOWNLOAD") is { Length: > 0 } download)
        {
            var name = Core.Ftp.Ps5Ftp.FileName(download);
            await ftp.DownloadRowsAsync([new ViewModels.FtpFileRow(name, download, true, 0, null, string.Empty)], null);
        }
    }

    private async Task CaptureAndExitAsync(string path)
    {
        try
        {
            // PSVIETHOA_SCREENSHOT_DELAY=<giây>: chờ lâu hơn để chụp lúc đang chạy (mặc định 2,5 s).
            var delay = double.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT_DELAY"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : 2.5;
            await Task.Delay(TimeSpan.FromSeconds(delay));

            // Chạy tác vụ của trang rồi chụp khi xong (ảnh "đóng gói thành công" cho tài liệu):
            // PSVIETHOA_PS4_AUTOSTART=1 (tác vụ PS4 của trang đang mở), PSVIETHOA_SAVE_START=1 (resign hàng đợi save).
            if (ViewModel != null && Environment.GetEnvironmentVariable("PSVIETHOA_PS4_AUTOSTART") == "1")
            {
                await ViewModel.Ps4.StartCommand.ExecuteAsync(null);
                await Task.Delay(TimeSpan.FromSeconds(1.5));
            }

            if (ViewModel != null && Environment.GetEnvironmentVariable("PSVIETHOA_ZSTD_AUTOSTART") == "1")
            {
                ViewModel.Zstd.SkipConfirm = true;
                await ViewModel.Zstd.StartCommand.ExecuteAsync(null);
                await Task.Delay(TimeSpan.FromSeconds(1.5));
            }

            if (ViewModel != null && Environment.GetEnvironmentVariable("PSVIETHOA_SAVE_START") == "1")
            {
                await ViewModel.Save.StartCommand.ExecuteAsync(null);
                await Task.Delay(TimeSpan.FromSeconds(1.5));
            }
            if (Environment.GetEnvironmentVariable("PSVIETHOA_SHOW_HELP") == "1" || Environment.GetEnvironmentVariable("PSVIETHOA_SHOW_APPEARANCE") == "1")
            {
                // Chụp cửa sổ Hướng dẫn (PSVIETHOA_SHOW_HELP) hoặc Cài đặt (PSVIETHOA_SHOW_APPEARANCE) thay vì cửa sổ chính.
                var appearance = Environment.GetEnvironmentVariable("PSVIETHOA_SHOW_APPEARANCE") == "1";
                SheetBody sheet = appearance ? new SettingsSheet() : new HelpSheet();
                sheet.DataContext = ViewModel;
                _ = SheetBody.ShowAsync(this, sheet);
                await Task.Delay(TimeSpan.FromSeconds(1.5));
                if (sheet.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll && Environment.GetEnvironmentVariable("PSVIETHOA_SCROLL") is { } sheetScroll)
                {
                    scroll.Offset = new Avalonia.Vector(0, sheetScroll == "end" ? double.MaxValue : double.TryParse(sheetScroll, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var to) ? to : 0);
                    await Task.Delay(300);
                }
            }

            // PSVIETHOA_DO=bước|bước|…: bấm nút, điền ô của các trang mà không cần chuột rồi mới chụp (xem RunStepsAsync).
            if (Environment.GetEnvironmentVariable("PSVIETHOA_DO") is { Length: > 0 } steps)
            {
                await RunStepsAsync(steps);
            }

            // PSVIETHOA_SHOW_CONSOLES=1: mở danh sách PS5 của thanh bên rồi mới chụp.
            if (Environment.GetEnvironmentVariable("PSVIETHOA_SHOW_CONSOLES") == "1")
            {
                _openPopup = ShowConsoles();
                await Task.Delay(TimeSpan.FromSeconds(1.5));
            }

            Capture(path);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }
        finally
        {
            _closeConfirmed = true;
            Close();
        }
    }

    /// <summary>Danh sách PS5 trên thanh kính.</summary>
    private Control? ShowConsoles() => Consoles.ShowConsoles();

    /// <summary>
    /// Chạy lần lượt các bước, đường dẫn tính từ MainViewModel: "Files.Active.RefreshCommand" bấm nút, "Files.Query=abc" điền ô, "Games.Games[0]" chọn phần tử,
    /// "Games.Selected=@Games.Games[0]" gán bằng một giá trị khác, "Lệnh(@đường dẫn)" bấm nút kèm tham số, "wait:2" đợi, "ok" / "cancel" trả lời hộp thoại, "say:chữ" điền ô của nó rồi đồng ý, "key:Ctrl+A" nhấn phím ở chỗ đang có tiêu điểm, "focus:Tên" đưa tiêu điểm tới, "click:Chữ" bấm nút có tên hay chữ đó, "where" in nó đang ở đâu, "more" mở mọi phần Nâng cao, "cut" in các chữ bị cắt hay đè lên nhau, "stale" in chữ tiếng Việt còn sót sau khi đổi ngôn ngữ,
    /// "until:đường dẫn" đợi tới khi đúng ("until:!đường dẫn": tới khi sai), "shot:tên" chụp thêm một ảnh, "close" đóng cửa sổ, "print:đường dẫn" in giá trị ra stderr.
    /// </summary>
    private async Task RunStepsAsync(string steps)
    {
        foreach (var step in steps.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (step.StartsWith("wait:", StringComparison.Ordinal))
                {
                    await Task.Delay(TimeSpan.FromSeconds(double.Parse(step[5..], System.Globalization.CultureInfo.InvariantCulture)));
                }
                else if (step.StartsWith("until:", StringComparison.Ordinal))
                {
                    var what = step[6..].TrimStart('!');
                    var wanted = step[6] != '!';
                    for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromMinutes(5) && (Follow(what) is true or string { Length: > 0 }) != wanted;)
                    {
                        await Task.Delay(100);
                    }
                }
                else if (step.StartsWith("shot:", StringComparison.Ordinal))
                {
                    Capture(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Environment.GetEnvironmentVariable("PSVIETHOA_SCREENSHOT"))!, step[5..] + ".png"));
                }
                else if (step == "close")
                {
                    Close();
                }
                else if (step is "ok" or "cancel")
                {
                    Dialogs.Answer(step == "ok");
                }
                else if (step.StartsWith("focus:", StringComparison.Ordinal))
                {
                    this.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(item => item.Name == step[6..] && item.IsEffectivelyVisible)?.Focus(Avalonia.Input.NavigationMethod.Tab);
                }
                else if (step == "more")
                {
                    foreach (var more in this.GetVisualDescendants().OfType<MoreRows>().ToList())
                    {
                        more.IsOpen = true;
                    }
                }
                else if (step == "stale")
                {
                    // Đổi ngôn ngữ xong mà còn chữ tiếng Việt: chỗ đó không nghe LanguageChanged.
                    foreach (var text in this.GetVisualDescendants().OfType<TextBlock>().Where(item => item.IsEffectivelyVisible && item.Text is { } words && words.Any(letter => "ăâđêôơưạảấầẩẫậắằẳẵặẹẻẽếềểễệỉịọỏốồổỗộớờởỡợụủứừửữựỳỵỷỹ".Contains(char.ToLowerInvariant(letter)))))
                    {
                        Console.Error.WriteLine($"STALE {ViewModel?.CurrentPage}: {text.Text?.ReplaceLineEndings(" ")} [{string.Join(" < ", text.GetVisualAncestors().OfType<Control>().Where(part => part.TemplatedParent == null).Take(2).Select(part => part.GetType().Name))}]");
                    }
                }
                else if (step == "cut")
                {
                    ReportCutTexts();
                }
                else if (step.StartsWith("click:", StringComparison.Ordinal))
                {
                    var wanted = step[6..];
                    var button = this.GetVisualDescendants().OfType<Button>().LastOrDefault(item => item.IsEffectivelyVisible && item.IsEffectivelyEnabled &&
                        (item.Name == wanted || item.Content is string text && text.StartsWith(wanted, StringComparison.Ordinal) || Avalonia.Automation.AutomationProperties.GetName(item) == wanted));
                    button?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    button?.Command?.Execute(button.CommandParameter);
                    button?.Flyout?.ShowAt(button);
                }
                else if (step == "where")
                {
                    var at = FocusManager?.GetFocusedElement() as Control;
                    Console.Error.WriteLine($"DO focus = {at?.GetType().Name} {at?.Name} {Avalonia.Automation.AutomationProperties.GetName(at ?? this)} {(at as ContentControl)?.Content as string}");
                }
                else if (step.StartsWith("key:", StringComparison.Ordinal))
                {
                    var gesture = Avalonia.Input.KeyGesture.Parse(step[4..]);
                    var target = FocusManager?.GetFocusedElement() as Avalonia.Interactivity.Interactive ?? this;
                    target.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = KeyDownEvent, Key = gesture.Key, KeyModifiers = gesture.KeyModifiers, Source = target });
                }
                else if (step.StartsWith("say:", StringComparison.Ordinal))
                {
                    Dialogs.Answer(true, step[4..]);
                }
                else if (step.StartsWith("print:", StringComparison.Ordinal))
                {
                    var value = Follow(step[6..]);
                    Console.Error.WriteLine($"DO {step[6..]} = {(value is System.Collections.IEnumerable list and not string ? string.Join(" ; ", list.Cast<object>()) : value)}");
                }
                else if (step.IndexOf('=') is > 0 and var equals && !step.Contains('('))
                {
                    var path = step[..equals];
                    var dot = path.LastIndexOf('.');
                    var owner = dot < 0 ? ViewModel : Follow(path[..dot]);
                    var property = owner!.GetType().GetProperty(path[(dot + 1)..])!;
                    var text = step[(equals + 1)..];
                    property.SetValue(owner, text.StartsWith('@') ? Follow(text[1..]) : property.PropertyType.IsEnum ? Enum.Parse(property.PropertyType, text)
                        : Convert.ChangeType(text, Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType, System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    var open = step.IndexOf('(');
                    var argument = open < 0 ? null : step[(open + 1)..^1];
                    switch (Follow(open < 0 ? step : step[..open]))
                    {
                        case Action action:
                            action();
                            break;
                        case System.Windows.Input.ICommand command:
                            command.Execute(argument is ['@', .. var from] ? Follow(from) : argument);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"DO {step}: {ex.GetBaseException().Message}");
            }

            await Task.Delay(150);
        }

        object? Follow(string path)
        {
            object? value = ViewModel;
            foreach (var part in path.Split('.'))
            {
                var bracket = part.IndexOf('[');
                var name = bracket < 0 ? part : part[..bracket];
                value = value!.GetType().GetProperty(name)!.GetValue(value);
                if (bracket >= 0)
                {
                    value = ((System.Collections.IEnumerable)value!).Cast<object>().ElementAt(int.Parse(part[(bracket + 1)..^1], System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            return value;
        }
    }

    /// <summary>Tìm chữ bị cắt "…", bị khung cắt mất hoặc đè lên nhau trên trang đang mở: dò mọi trang ở mọi ngôn ngữ mà không phải nhìn từng ảnh.</summary>
    private void ReportCutTexts()
    {
        // Nút, công tắc, ô nhập bị đẩy ra khỏi hàng của nó: chữ thì còn, mà bấm không tới.
        foreach (var part in this.GetVisualDescendants().OfType<Control>().Where(item => item is (Button or TextBox or NumericUpDown or ComboBox or Controls.Ios.PillBar) && item.Name != "PART_Whole"))
        {
            if (part.IsEffectivelyVisible && part.FindAncestorOfType<Row>() is { } row && part.TranslatePoint(new Avalonia.Point(part.Bounds.Width, 0), row) is { } edge && edge.X > row.Bounds.Width - 4)
            {
                Console.Error.WriteLine($"CUT {ViewModel?.CurrentPage} out of row by {edge.X - row.Bounds.Width + 20:0}: {part.GetType().Name} in {row.Header}");
            }
        }

        var seen = new List<(TextBlock Text, Avalonia.Rect Place)>();
        foreach (var text in this.GetVisualDescendants().OfType<TextBlock>().Where(item => item.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(item.Text) && item.GetSelfAndVisualAncestors().All(part => part.Opacity > 0.01)))
        {
            if (text.TextLayout is not { } layout)
            {
                continue;
            }

            var wide = layout.TextLines.Max(line => line.Width);
            if (Area(text, Math.Min(wide, text.Bounds.Width)) is not { } place)
            {
                continue;
            }

            var why = layout.TextLines.Any(line => line.HasCollapsed) && text.TextTrimming != PathTrimming.Instance && text.TextTrimming != Avalonia.Media.TextTrimming.PrefixCharacterEllipsis ? "trimmed"
                : wide > text.Bounds.Width + 1.5 ? "wide"
                : layout.Height > text.Bounds.Height + 3 ? "tall" : null;
            // Chiều ngang: khung nào cắt nội dung của nó cũng tính, trừ khung cuộn ngang.
            foreach (var frame in text.GetVisualAncestors().TakeWhile(part => part is not Window))
            {
                if (frame.ClipToBounds && Area(frame, frame.Bounds.Width) is { } edge && (place.X < edge.X - 1.5 || place.Right > edge.Right + 1.5))
                {
                    why ??= "clipped by " + frame.GetType().Name;
                }
            }

            if (place.Right > Bounds.Width + 1 || place.X < -1)
            {
                why ??= "outside";
            }

            if (why != null)
            {
                Console.Error.WriteLine($"CUT {ViewModel?.CurrentPage} {why}: {text.Text?.ReplaceLineEndings(" ")} [{string.Join(" < ", text.GetVisualAncestors().OfType<Control>().Where(part => part.TemplatedParent == null).Take(3).Select(part => part.GetType().Name + (part.Name is { Length: > 0 } name ? "#" + name : string.Empty)))}]");
            }

            foreach (var (other, taken) in seen)
            {
                var both = taken.Intersect(place);
                if (both.Width > 2 && both.Height > 5 && other.FindAncestorOfType<ScrollViewer>() == text.FindAncestorOfType<ScrollViewer>())
                {
                    Console.Error.WriteLine($"CUT {ViewModel?.CurrentPage} overlap: {text.Text?.ReplaceLineEndings(" ")} / {other.Text?.ReplaceLineEndings(" ")}");
                }
            }

            seen.Add((text, place));
        }

        // Ở trang tiếng Ả Rập gốc toạ độ của một phần tử nằm bên phải nó: lấy hai góc rồi xếp lại.
        Avalonia.Rect? Area(Visual part, double width) =>
            part.TranslatePoint(default, this) is { } from && part.TranslatePoint(new Avalonia.Point(width, part.Bounds.Height), this) is { } to
                ? new Avalonia.Rect(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y), Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y)) : null;
    }
}
