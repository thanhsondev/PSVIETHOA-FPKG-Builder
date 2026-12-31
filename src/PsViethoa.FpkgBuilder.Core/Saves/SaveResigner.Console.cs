using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Core.Saves;

/// <summary>Phần resign cần tới PS5: save còn mã hoá, và đưa save lên máy. Mọi thứ đi qua PSVIETHOA Helper.</summary>
public static partial class SaveResigner
{
    private static ConsoleLink ConsoleFor(ResignOptions o)
    {
        if (o.Console is not { } link)
        {
            throw new InvalidOperationException(Loc.T("Resign.NeedConsole"));
        }

        return o.UserId != 0 ? link : throw new InvalidOperationException(Loc.T("Resign.NeedUser"));
    }

    /// <summary>
    /// Save còn mã hoá: tải bản sao lên inbox, để PS5 mở và đổi chủ, rồi đặt vào thư mục save của người nhận (có sao lưu save cũ) hoặc tải bản đã đổi chủ về cạnh
    /// tệp nguồn.
    /// </summary>
    private static async Task ResignEncryptedAsync(Job job, ResignOptions o, string outputFolder, Action<string> log, CancellationToken ct)
    {
        var link = ConsoleFor(o);
        var ps4 = job.Kind == SaveKind.Ps4Encrypted;
        if (ps4 && job.Key is null)
        {
            throw new IOException(Loc.T("Resign.MissingBin"));
        }

        log("    [*] " + Loc.F("Resign.Uploading", Path.GetFileName(job.Path)));
        using var ftp = await HelperFtp.ConnectAsync(link, disableSelf: true, ct).ConfigureAwait(false);
        var name = "rs" + Guid.NewGuid().ToString("N");
        var (image, key) = ($"{HelperFtp.InboxDir}/sdimg_{name}", $"{HelperFtp.InboxDir}/{name}.bin");
        try
        {
            async Task UploadAsync(string from, string to)
            {
                await using var file = File.OpenRead(from);
                await ftp.UploadAsync(file, to, 0, null, ct).ConfigureAwait(false);
            }

            await UploadAsync(job.Path, image).ConfigureAwait(false);
            if (ps4)
            {
                await UploadAsync(job.Key!, key).ConfigureAwait(false);
            }

            var owner = await link.Client.SetSaveOwnerAsync(image, o.AccountId, o.UserId, ct).ConfigureAwait(false);
            if (o.Install)
            {
                var platform = ps4 ? SavePlatform.Ps4 : SavePlatform.Ps5;
                var folder = $"/user/home/{o.UserId:x8}/{(ps4 ? "savedata" : "savedata_prospero")}/{owner.TitleId}";
                var target = $"{folder}/sdimg_{owner.DirectoryName}";
                await BackUpAsync(link, o.UserId, platform, owner.TitleId, log, ct).ConfigureAwait(false);
                // Sau khi thay ảnh thật phải chờ đăng ký xong để game tìm thấy nó.
                ct.ThrowIfCancellationRequested();
                await link.Client.PutSaveAsync(
                    new InboxFile(image, target, new FileInfo(job.Path).Length),
                    ps4 ? new InboxFile(key, $"{folder}/{owner.DirectoryName}.bin", new FileInfo(job.Key!).Length) : null,
                    CancellationToken.None).ConfigureAwait(false);
                // Đặt vào chỗ rồi mới đổi chủ lần nữa: lần này máy thêm save vào danh sách của người dùng.
                await link.Client.SetSaveOwnerAsync(target, o.AccountId, o.UserId, CancellationToken.None).ConfigureAwait(false);
                log("    [OK] " + Loc.F("Resign.PutOnConsole", Title(owner), owner.DirectoryName));
                return;
            }

            // Chỉ công bố thư mục sau khi nhận đủ cả ảnh lẫn khoá, không trộn với kết quả lần trước.
            var output = HelperFtp.UniqueDirectoryPath(outputFolder, Path.GetFileNameWithoutExtension(job.Path) + "_resigned");
            var staging = Directory.CreateDirectory(Path.Combine(outputFolder, "." + name)).FullName;
            try
            {
                await DownloadAsync(ftp, image, Path.Combine(staging, "sdimg_" + owner.DirectoryName), ct).ConfigureAwait(false);
                if (ps4)
                {
                    await DownloadAsync(ftp, key, Path.Combine(staging, owner.DirectoryName + ".bin"), ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
            }
            finally
            {
                TryDelete(staging);
            }

            log("    [OK] " + Loc.F("Resign.SavedTo", output));
        }
        finally
        {
            await RemoveAsync(ftp, image).ConfigureAwait(false);
            if (ps4)
            {
                await RemoveAsync(ftp, key).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Save đã giải mã đưa lên PS5: máy không tự tạo được ảnh save mới từ tệp rời, nên nội dung được thay vào save cùng tên mà người nhận đã có; máy mã hoá lại. Save cũ
    /// được sao lưu trước, chủ của save giữ nguyên là người nhận.
    /// </summary>
    private static async Task PutPlainSaveAsync(string content, ResignOptions o, Action<string> log, CancellationToken ct)
    {
        var link = ConsoleFor(o);
        var sfo = await File.ReadAllBytesAsync(Path.Combine(content, "sce_sys", "param.sfo"), ct).ConfigureAwait(false);
        var fields = SaveSfo.Parse(sfo);
        var (title, part) = (SaveSfo.ReadString(sfo, fields, "TITLE_ID") ?? string.Empty, SaveSfo.ReadString(sfo, fields, "SAVEDATA_DIRECTORY") ?? string.Empty);
        var users = await link.Client.UsersAsync(ct).ConfigureAwait(false);
        var user = users.FirstOrDefault(u => u.Id == o.UserId) ?? throw new InvalidOperationException(Loc.T("Resign.NeedUser"));
        var target = (await link.Client.SavesAsync(o.UserId, ct).ConfigureAwait(false)).FirstOrDefault(s => s.TitleId == title && s.Parts.Contains(part))
                     ?? throw new InvalidOperationException(Loc.F("Resign.NoSaveYet", title, part));
        log("    [*] " + Loc.F("Resign.Importing", target.DisplayName, part));
        await new SaveVault(BackupRoot).ImportFolderAsync(link, content, target, part, user, null, ct).ConfigureAwait(false);
        log("    [OK] " + Loc.F("Resign.PutOnConsole", target.DisplayName, part));
    }

    private static async Task BackUpAsync(ConsoleLink link, uint userId, SavePlatform platform, string titleId, Action<string> log, CancellationToken ct)
    {
        var old = (await link.Client.SavesAsync(userId, ct).ConfigureAwait(false)).FirstOrDefault(s => s.Platform == platform && s.TitleId == titleId);
        if (old is null)
        {
            return;
        }

        var user = (await link.Client.UsersAsync(ct).ConfigureAwait(false)).First(u => u.Id == userId);
        var backup = await new SaveVault(BackupRoot).BackupAsync(link, old, user, BackupReason.BeforeChange, null, ct).ConfigureAwait(false);
        log("    [*] " + Loc.F("Resign.BackedUp", backup.File));
    }

    private static string Title(SaveOwner owner) => owner.MainTitle.Length > 0 ? owner.MainTitle : owner.TitleId;

    private static async Task DownloadAsync(Ftp.Ps5Ftp ftp, string from, string to, CancellationToken ct)
    {
        var size = await ftp.GetSizeAsync(from, ct).ConfigureAwait(false);
        await using var file = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await HelperFtp.DownloadCheckedAsync(ftp, from, size, file, null, ct).ConfigureAwait(false);
    }

    private static async Task RemoveAsync(Ftp.Ps5Ftp ftp, string path)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ftp.DeleteFileAsync(path, limit.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Đã được đặt vào chỗ, hoặc mất kết nối: trang Dọn dẹp thấy tệp còn sót trong inbox.
        }
    }
}
