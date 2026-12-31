using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.ViewModels.Files;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Những việc lớn hơn chép và xoá: tải về thành ZIP, giải nén tệp nén nằm trên PS5, tải một link thẳng vào thư mục, đổi tên nhiều mục, thay tệp, đo chỗ.</summary>
public sealed partial class FilesViewModel
{
    // ───────── Tải về thành ZIP ─────────

    [RelayCommand]
    private async Task DownloadZipAsync()
    {
        var items = Active.Selected.Where(item => item.Remote != null).ToList();
        if (items.Count == 0 || !Active.IsConsole)
        {
            return;
        }

        var name = items.Count == 1 ? items[0].Name : System.IO.Path.GetFileName(Active.Path) is { Length: > 0 } folder ? folder : "PS5";
        if (await Dialogs.SaveFileAsync(Loc.T("Files.Zip"), name + ".zip", "zip", new Avalonia.Platform.Storage.FilePickerFileType("ZIP") { Patterns = ["*.zip"] }) is not { } path)
        {
            return;
        }

        var entries = items.Select(item => item.Remote!).ToList();
        Enqueue(Loc.F("Files.Job.Zip", System.IO.Path.GetFileName(path)), (files, progress, ct) => files.DownloadAsZipAsync(entries, path, compress: true, progress, ct));
    }

    // ───────── Giải nén trên PS5 ─────────

    public bool CanUnpack => HasOne && Active is { IsConsole: true, Selected: [{ IsFolder: false } item] } && ArchiveInspector.IsArchivePath(item.Name);

    /// <summary>Giải nén một tệp nén đang nằm trên PS5 ra ngay thư mục đang mở, không kéo nó về máy tính. Có mật khẩu thì hỏi.</summary>
    [RelayCommand]
    private async Task UnpackAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item?.Remote == null)
        {
            return;
        }

        var folder = Active.IsSearching ? FilePaths.Parent(item.Path) : Active.Path;
        string? password = null;
        var needsPassword = false;
        if (!await RunAsync(Loc.F("Files.Unpack.Reading", item.Name), async (_, ct) =>
            {
                var files = await ConnectAsync();
                needsPassword = (await Task.Run(() => files.InspectRemoteArchiveAsync(item.Path, ct: ct), ct)).NeedsPassword;
            }))
        {
            return;
        }

        if (needsPassword)
        {
            password = await InputDialog.ShowAsync(Dialogs.Owner, Loc.F("Files.Unpack.Password", item.Name), string.Empty, string.Empty, Loc.T("InstallPage.Unlock"), isPassword: true);
            if (string.IsNullOrEmpty(password))
            {
                return;
            }
        }

        Enqueue(Loc.F("Files.Job.Unpack", item.Name), (files, progress, ct) => files.UnpackRemoteArchiveAsync(item.Path, folder, ConflictChoice.KeepBoth, new ArchiveUnpackOptions(password), progress, ct));
    }

    // ───────── Từ một link ─────────

    /// <summary>Tải một link thẳng vào thư mục đang mở, không ghi ra ổ máy tính. Link có thể mang khoá riêng nên chỉ tên máy chủ được nhắc tới.</summary>
    [RelayCommand]
    private async Task AddFromLinkAsync()
    {
        var pane = TargetPane;
        var pasted = (await Dialogs.GetClipboardAsync())?.Trim() ?? string.Empty;
        if (await InputDialog.ShowAsync(Dialogs.Owner, Loc.T("Files.FromLink"), Loc.F("Files.FromLink.Text", pane.Path), PkgProbe.IsLink(pasted) ? pasted : string.Empty, Loc.T("Common.Add"),
                text => PkgProbe.IsLink(text) ? null : Loc.T("InstallPage.LinkBad")) is not { } link)
        {
            return;
        }

        var folder = pane.Path;
        Enqueue(Loc.F("Files.Job.Link", new Uri(link).Host), async (files, progress, ct) =>
        {
            var result = await files.UploadFromLinkAsync(link, folder, ConflictChoice.KeepBoth, null, progress, ct);
            return new FileJobResult(result.Skipped ? 0 : 1, result.Bytes, result.Skipped ? 1 : 0, []);
        });
    }

    // ───────── Đổi tên nhiều mục ─────────

    public bool CanRenameMany => Active is { IsConsole: true, IsSearching: false } && Active.SelectedCount > 1;

    [RelayCommand]
    private async Task RenameManyAsync()
    {
        var pane = Active;
        var entries = (pane.HasSelection ? pane.Selected : pane.Items).Where(item => item.Remote != null).Select(item => item.Remote!).ToList();
        if (entries.Count == 0 || !pane.IsConsole || pane.IsSearching)
        {
            return;
        }

        var rename = new RenameViewModel(entries, pane.Items.Select(item => item.Name).ToList());
        if (await RenameSheet.ShowAsync(Dialogs.Owner, rename) is { ChangeCount: > 0, HasErrors: false } plan)
        {
            var folder = pane.Path;
            Enqueue(Loc.F("Files.Job.RenameMany", plan.ChangeCount), (files, progress, ct) => files.ApplyRenamePlanAsync(folder, plan, progress, ct));
        }
    }

    // ───────── Thay tệp ─────────

    /// <summary>Thay nội dung một tệp bằng tệp trên máy tính, giữ nguyên tên và chỗ. Tệp cũ còn nguyên tới khi tệp mới chép xong.</summary>
    [RelayCommand]
    private async Task ReplaceAsync(FileItem? item)
    {
        item ??= Active.Selected is [var only] ? only : null;
        if (item is not { IsFolder: false, Remote: not null } || await Dialogs.PickFilesAsync(Loc.F("Files.Replace.Pick", item.Name), null) is not [var local, ..]
            || !await Dialogs.ConfirmAsync(Loc.F("Files.Replace.Ask", item.Name), Loc.F("Files.Replace.Text", System.IO.Path.GetFileName(local)), Loc.T("Files.Replace.Yes"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        Enqueue(Loc.F("Files.Job.Replace", item.Name), async (files, progress, ct) =>
        {
            var entry = await files.ReplaceFileAsync(local, item.Path, progress, ct);
            return new FileJobResult(1, entry.Size, 0, []);
        });
    }

    // ───────── Đo dung lượng ─────────

    /// <summary>Đo các thư mục đang chọn; không chọn gì thì đo mọi thứ ở đây rồi xếp cái lớn nhất lên đầu. Số hiện dần khi đo xong từng thư mục.</summary>
    [RelayCommand]
    private async Task MeasureAsync()
    {
        var pane = Active;
        if (!pane.IsConsole)
        {
            return;
        }

        if (pane.HasSelection || pane.IsSearching)
        {
            var folders = pane.Selected.Where(item => item is { IsFolder: true, Remote: not null }).ToList();
            await RunAsync(Loc.F("Files.Measuring.Many", folders.Count), async (link, ct) =>
            {
                foreach (var folder in folders)
                {
                    folder.Measured = (await Task.Run(() => link.Client.MeasureAsync(folder.Path, ct), ct)).Bytes;
                }
            });
            return;
        }

        var place = pane.Path;
        var rows = pane.Items.Where(item => item.IsFolder).ToDictionary(item => item.Path);
        if (await RunAsync(Loc.F("Files.Measuring.Many", rows.Count), async (_, ct) =>
            {
                var files = await ConnectAsync();
                await foreach (var snapshot in files.MeasureFolderSpaceAsync(place, ct: ct))
                {
                    foreach (var usage in snapshot.Entries)
                    {
                        if (usage.Error == null && rows.TryGetValue(usage.Entry.Path, out var row))
                        {
                            row.Measured = usage.Bytes;
                        }
                    }
                }
            }) && pane.Path == place)
        {
            pane.SortBiggest();
        }
    }
}
