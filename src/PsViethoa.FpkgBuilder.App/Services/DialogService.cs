using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Một mục trong hộp hỏi nhiều mục: tên và lý do phải hỏi.</summary>
public sealed record DialogRow(string Title, string Detail);

/// <summary>Hộp thoại chọn tệp/thư mục, thông báo, clipboard và mở thư mục — đa nền tảng qua Avalonia.</summary>
public sealed class DialogService
{
    private readonly Window _owner;

    public DialogService(Window owner)
    {
        _owner = owner;
    }

    /// <summary>PSVIETHOA_PICK: đường dẫn (cách nhau bằng dấu chấm phẩy) thay cho hộp chọn tệp của hệ điều hành khi chạy bằng kịch bản.</summary>
    private static readonly string[] Scripted = (Environment.GetEnvironmentVariable("PSVIETHOA_PICK") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);

    public async Task<string?> PickFolderAsync(string title, string? initialDirectory)
    {
        if (Scripted.Length > 0)
        {
            return Scripted[0];
        }

        var provider = _owner.StorageProvider;
        if (!provider.CanPickFolder)
        {
            return null;
        }

        var options = new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetFolderAsync(provider, initialDirectory),
        };

        var result = await provider.OpenFolderPickerAsync(options);
        return result.Count > 0 ? result[0].TryGetLocalPath() : null;
    }

    /// <summary>Chọn nhiều thư mục một lúc (hệ điều hành không hỗ trợ thì trả về rỗng).</summary>
    public async Task<IReadOnlyList<string>> PickFoldersAsync(string title, string? initialDirectory)
    {
        if (Scripted.Length > 0)
        {
            return Scripted;
        }

        var provider = _owner.StorageProvider;
        if (!provider.CanPickFolder)
        {
            return Array.Empty<string>();
        }

        var result = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            SuggestedStartLocation = await TryGetFolderAsync(provider, initialDirectory),
        });
        return result.Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
    }

    /// <summary>Chọn nhiều tệp một lúc.</summary>
    public async Task<IReadOnlyList<string>> PickFilesAsync(string title, string? initialDirectory, params FilePickerFileType[] fileTypes)
    {
        if (Scripted.Length > 0)
        {
            return Scripted;
        }

        var provider = _owner.StorageProvider;
        if (!provider.CanOpen)
        {
            return Array.Empty<string>();
        }

        var result = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = fileTypes.Length > 0 ? fileTypes : null,
            SuggestedStartLocation = await TryGetFolderAsync(provider, initialDirectory),
        });
        return result.Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
    }

    /// <summary>Cửa sổ chủ của các hộp thoại (cho hộp thoại riêng của từng trang).</summary>
    public Window Owner => _owner;

    /// <summary>Bộ lọc "Gói PKG (*.pkg)" + "Mọi tệp" (nhãn theo ngôn ngữ đang dùng).</summary>
    public static FilePickerFileType[] PkgFiles =>
    [
        new FilePickerFileType(Loc.T("Extract.PkgFilter")) { Patterns = ["*.pkg"] },
        new FilePickerFileType(Loc.T("Pick.AllFiles")) { Patterns = ["*"] },
    ];

    /// <summary>Bộ lọc "param.sfo (*.sfo)" + "Mọi tệp".</summary>
    public static FilePickerFileType[] SfoFiles =>
    [
        new FilePickerFileType(Loc.T("Ps4.SfoEdit.Filter")) { Patterns = ["*.sfo", "param.sfo"] },
        new FilePickerFileType(Loc.T("Pick.AllFiles")) { Patterns = ["*"] },
    ];

    public async Task<string?> PickFileAsync(string title, string? initialDirectory, params FilePickerFileType[] fileTypes)
    {
        if (Scripted.Length > 0)
        {
            return Scripted[0];
        }

        var provider = _owner.StorageProvider;
        if (!provider.CanOpen)
        {
            return null;
        }

        var options = new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = fileTypes.Length > 0 ? fileTypes : null,
            SuggestedStartLocation = await TryGetFolderAsync(provider, initialDirectory),
        };

        var result = await provider.OpenFilePickerAsync(options);
        return result.Count > 0 ? result[0].TryGetLocalPath() : null;
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName, string defaultExtension, params FilePickerFileType[] fileTypes)
    {
        if (Scripted.Length > 0)
        {
            return Scripted[0];
        }

        var provider = _owner.StorageProvider;
        if (!provider.CanSave)
        {
            return null;
        }

        var options = new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = defaultExtension,
            ShowOverwritePrompt = true,
            FileTypeChoices = fileTypes.Length > 0 ? fileTypes : null,
        };

        var result = await provider.SaveFilePickerAsync(options);
        return result?.TryGetLocalPath();
    }

    /// <summary>Chữ trong bộ nhớ tạm, null khi không có chữ.</summary>
    public async Task<string?> GetClipboardAsync()
    {
        try
        {
            return Owner.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task SetClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(_owner)?.Clipboard;
        if (clipboard != null)
        {
            await clipboard.SetTextAsync(Core.Localization.Loc.Plain(text));
        }
    }

    public async Task<bool> OpenFolderAsync(string path)
    {
        if (Scripted.Length > 0)
        {
            // Chạy bằng kịch bản: không mở cửa sổ nào trên máy của người đang dùng.
            return true;
        }

        try
        {
            if (!System.IO.Directory.Exists(path))
            {
                return false;
            }

            // Trên macOS/Windows/Linux dùng lệnh hệ thống trước (Finder/Explorer/xdg-open) — ILauncher của Avalonia
            // không mở được thư mục trên macOS trong một số trường hợp; đường dẫn được truyền qua ArgumentList nên
            // khoảng trắng hay ký tự Unicode đều an toàn.
            if (TryOpenWithShell(path))
            {
                return true;
            }

            var launcher = TopLevel.GetTopLevel(_owner)?.Launcher;
            if (launcher != null)
            {
                return await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    /// <summary>Mở tệp/thư mục/URL bằng lệnh của hệ điều hành: open (macOS), explorer.exe (Windows), xdg-open (Linux).</summary>
    private static bool TryOpenWithShell(string target)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
            if (OperatingSystem.IsMacOS())
            {
                start.FileName = "/usr/bin/open";
                start.ArgumentList.Add(target);
            }
            else if (OperatingSystem.IsWindows())
            {
                start.FileName = "explorer.exe";
                start.ArgumentList.Add(target);
            }
            else
            {
                start.FileName = "xdg-open";
                start.ArgumentList.Add(target);
            }

            using var process = System.Diagnostics.Process.Start(start);
            if (process == null)
            {
                return false;
            }

            // "open"/xdg-open thoát ngay; explorer.exe có thể trả mã khác 0 dù đã mở — chỉ coi là thất bại khi không chạy được.
            if (!OperatingSystem.IsWindows() && process.WaitForExit(3000) && process.ExitCode != 0)
            {
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Mở một tệp bằng ứng dụng mặc định của hệ điều hành.</summary>
    public async Task<bool> OpenFileAsync(string path)
    {
        if (Scripted.Length > 0)
        {
            // Chạy bằng kịch bản: không mở cửa sổ nào trên máy của người đang dùng.
            return true;
        }

        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            if (TryOpenWithShell(path))
            {
                return true;
            }

            var launcher = TopLevel.GetTopLevel(_owner)?.Launcher;
            if (launcher != null)
            {
                return await launcher.LaunchFileInfoAsync(new FileInfo(path));
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    public async Task<bool> OpenUriAsync(string uri)
    {
        if (Scripted.Length > 0)
        {
            // Chạy bằng kịch bản: không mở cửa sổ nào trên máy của người đang dùng.
            return true;
        }

        try
        {
            var launcher = TopLevel.GetTopLevel(_owner)?.Launcher;
            if (launcher != null && await launcher.LaunchUriAsync(new Uri(uri)))
            {
                return true;
            }

            return TryOpenWithShell(uri);
        }
        catch (Exception)
        {
        }

        return false;
    }

    public Task ShowErrorAsync(string title, string message) =>
        MessageDialog.ShowAsync(_owner, title, message, MessageDialog.Kind.Error, Loc.T("Common.Close"), null);

    public Task ShowInfoAsync(string title, string message) =>
        MessageDialog.ShowAsync(_owner, title, message, MessageDialog.Kind.Info, Loc.T("Common.Close"), null);

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string? cancelLabel = null, bool destructive = false) =>
        MessageDialog.ShowAsync(_owner, title, message, destructive ? MessageDialog.Kind.Danger : MessageDialog.Kind.Question, confirmLabel, cancelLabel);

    /// <summary>
    /// Hỏi trước khi làm một việc với nhiều mục: mỗi mục một hàng tên + lý do. <paramref name="acknowledge"/> khác null thì phải đánh dấu câu đó mới bấm được
    /// nút làm (cho việc khó hoàn tác).
    /// </summary>
    public Task<bool> ConfirmListAsync(string title, string message, IReadOnlyList<DialogRow> rows, string confirmLabel, string cancelLabel, bool destructive = false, string? acknowledge = null) =>
        MessageDialog.ShowAsync(_owner, title, message, destructive ? MessageDialog.Kind.Danger : MessageDialog.Kind.Question, confirmLabel, cancelLabel, rows, acknowledge);

    /// <summary>Đang có hộp thoại mở trong cửa sổ chính.</summary>
    public bool IsAsking => _owner is Views.MainWindow { DialogHost.IsOpen: true };

    /// <summary>Xem một danh sách tên + lý do, chỉ có nút Đóng.</summary>
    public Task ShowListAsync(string title, IReadOnlyList<DialogRow> rows) =>
        MessageDialog.ShowAsync(_owner, title, string.Empty, MessageDialog.Kind.Info, Loc.T("Common.Close"), null, rows);

    /// <summary>
    /// Thư mục đích đang có tệp: tạo thư mục riêng <paramref name="newName"/> bên trong (nút chính, <see cref="OutputConflictChoice.KeepExisting"/>), ghi đè hay huỷ.
    /// </summary>
    public async Task<OutputConflictChoice> AskFolderConflictAsync(string folder, string newName)
    {
        var result = await MessageDialog.ShowChoiceAsync(_owner, Loc.T("Extract.OverwriteTitle"), Loc.F("Extract.OverwriteBody", folder, newName),
            Loc.T("Extract.NewFolder"), Loc.T("Conflict.Overwrite"), Loc.T("Common.Cancel"));
        return result switch
        {
            MessageDialog.ConfirmResult => OutputConflictChoice.KeepExisting,
            MessageDialog.AltResult => OutputConflictChoice.Overwrite,
            _ => OutputConflictChoice.Cancel,
        };
    }

    /// <summary>Hỏi cách xử lý khi thư mục xuất đã có gói cùng tên: ghi đè, giữ bản cũ (đổi tên nó) hoặc huỷ.</summary>
    public async Task<OutputConflictChoice> AskOutputConflictAsync(string title, string message, string overwriteLabel, string keepLabel, string cancelLabel)
    {
        var result = await MessageDialog.ShowChoiceAsync(_owner, title, message, overwriteLabel, keepLabel, cancelLabel);
        return result switch
        {
            MessageDialog.ConfirmResult => OutputConflictChoice.Overwrite,
            MessageDialog.AltResult => OutputConflictChoice.KeepExisting,
            _ => OutputConflictChoice.Cancel,
        };
    }

    /// <summary>
    /// Nơi hộp chọn mở ra: thư mục đang ghi trong ô. Chưa có trên đĩa ("…/game-pkg" chỉ được tạo lúc đóng gói) thì thư mục cha gần nhất
    /// có thật, để hộp mở ngay cạnh game chứ không phải ở chỗ dùng lần trước.
    /// </summary>
    private static string? NearestFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path.Trim()))
        {
            return null;
        }

        for (var at = path.Trim(); !string.IsNullOrEmpty(at) && at != "/"; at = System.IO.Path.GetDirectoryName(at))
        {
            if (System.IO.Directory.Exists(at))
            {
                return at;
            }
        }

        return null;
    }

    private static async Task<IStorageFolder?> TryGetFolderAsync(IStorageProvider provider, string? path)
    {
        try
        {
            return NearestFolder(path) is { } folder ? await provider.TryGetFolderFromPathAsync(folder) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
