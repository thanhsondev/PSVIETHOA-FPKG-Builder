using System.IO.Compression;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Core.Saves;

/// <summary>Loại mục trong hàng đợi resign, nhận theo nội dung tệp.</summary>
public enum SaveKind
{
    Folder,
    Zip,
    Ps5Encrypted,
    Ps4Key,
    Ps4Encrypted,
    ParamSfo,
    Other,
}

/// <summary>Thiết lập chung của một lượt resign.</summary>
/// <param name="UserId">Người nhận save trên PS5; 0 khi chưa chọn (chỉ cần cho save mã hoá và khi đưa lên máy).</param>
/// <param name="Console">PS5 có helper đang chạy; null khi chỉ sửa save đã giải mã trên máy tính.</param>
/// <param name="Install">Đưa luôn save lên PS5 cho người nhận.</param>
/// <param name="TitleId">Mã game mới cho save PS4 đã giải mã, null = giữ nguyên.</param>
public sealed record ResignOptions(ulong AccountId, uint UserId, ConsoleLink? Console, bool Install, string? TitleId);

/// <summary>Số mục resign thành công / thất bại.</summary>
public sealed record ResignCount(int Ok, int Fail);

/// <summary>Bị dừng giữa chừng, kèm số save đã làm xong trước lúc đó (đã đổi chủ thật, bản .bak ở cạnh).</summary>
public sealed class ResignStoppedException(ResignCount done, Exception inner, CancellationToken token) : OperationCanceledException(inner.Message, inner, token)
{
    public ResignCount Done { get; } = done;
}

/// <summary>
/// Resign save PS4 / PS5 mang từ ngoài vào — chuyển từ PSVIETHOA Save Resigner (Ngô Phi Phương). Save đã giải mã được sửa tại chỗ trên máy tính (param.sfo, có bản
/// .bak). Save còn mã hoá đi qua PSVIETHOA Helper trên PS5 (SaveResigner.Console.cs): máy mở, đổi chủ rồi mã hoá lại; tệp nguồn không bao giờ bị đổi.
/// </summary>
public static partial class SaveResigner
{
    private const int Ps4KeySize = 0x60;

    private static ReadOnlySpan<byte> SkMagic => "pfsSKKey"u8;

    /// <summary>Thư mục sao lưu save trên máy trước khi ghi đè (ứng dụng đặt theo thư mục dữ liệu của người dùng).</summary>
    public static string BackupRoot { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSVIETHOA", "SaveBackups");

    // ── Nhận loại ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Chuỗi hex đúng <paramref name="bytes"/> byte (bỏ "0x", chữ thường), null khi sai.</summary>
    public static string? NormalizeHex(string? value, int bytes)
    {
        var s = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (s.StartsWith("0x", StringComparison.Ordinal))
        {
            s = s[2..];
        }

        return s.Length == bytes * 2 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? s : null;
    }

    private static bool ReadAt(string path, long offset, Span<byte> buffer)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (f.Length < offset + buffer.Length)
            {
                return false;
            }

            f.Position = offset;
            f.ReadExactly(buffer);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    /// <summary>Ảnh save PS5 mã hoá: "pfsSKKey" ở 0x800.</summary>
    public static bool IsPs5Save(string path)
    {
        Span<byte> b = stackalloc byte[8];
        return File.Exists(path) && ReadAt(path, 0x800, b) && b.SequenceEqual(SkMagic);
    }

    /// <summary>Sealed key của save PS4: tệp 0x60 byte bắt đầu bằng "pfsSKKey".</summary>
    public static bool IsPs4SealedKey(string path)
    {
        Span<byte> b = stackalloc byte[8];
        return File.Exists(path) && SizeOf(path) == Ps4KeySize && ReadAt(path, 0, b) && b.SequenceEqual(SkMagic);
    }

    /// <summary>Ảnh save PS4 mã hoá (đi kèm tệp .bin sealed key).</summary>
    public static bool IsPs4EncryptedImage(string path)
    {
        if (!File.Exists(path) || path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || SizeOf(path) < 0x1000)
        {
            return false;
        }

        Span<byte> first = stackalloc byte[1];
        return ReadAt(path, 0, first) && first[0] == 1 && !IsPs5Save(path);
    }

    /// <summary>Tệp .bin sealed key đi kèm ảnh save PS4 (tên ảnh + ".bin", hoặc bỏ tiền tố "sdimg_").</summary>
    public static string? FindPs4KeyForImage(string image)
    {
        var folder = Path.GetDirectoryName(image) ?? ".";
        var name = Path.GetFileName(image);
        var candidates = new List<string> { name + ".bin" };
        if (name.StartsWith("sdimg_", StringComparison.Ordinal))
        {
            candidates.Add(name[6..] + ".bin");
        }

        return candidates.Select(c => Path.Combine(folder, c)).FirstOrDefault(IsPs4SealedKey);
    }

    public static SaveKind Classify(string path)
    {
        if (Directory.Exists(path))
        {
            return SaveKind.Folder;
        }

        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name.EndsWith(".zip", StringComparison.Ordinal))
        {
            return SaveKind.Zip;
        }

        if (IsPs5Save(path))
        {
            return SaveKind.Ps5Encrypted;
        }

        if (IsPs4SealedKey(path))
        {
            return SaveKind.Ps4Key;
        }

        if (IsPs4EncryptedImage(path))
        {
            return SaveKind.Ps4Encrypted;
        }

        return name == "param.sfo" ? SaveKind.ParamSfo : SaveKind.Other;
    }

    private sealed record Job(SaveKind Kind, string Path, string? Key = null);

    private static bool BackupHasPrimary(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("sdimg_sce_bu_", StringComparison.OrdinalIgnoreCase) && IsPs5Save(Path.Combine(Path.GetDirectoryName(path)!, "sdimg_" + name[13..]));
    }

    private static List<Job> DiscoverJobs(string root)
    {
        IEnumerable<string> files = File.Exists(root)
            ? [root]
            : Directory.Exists(root)
                ? SaveFiles.Walk(root, d =>
                {
                    var n = Path.GetFileName(d);
                    // Bỏ qua kết quả của lần chạy trước khi quét thư mục cha.
                    return !n.StartsWith('.') && !n.EndsWith("_dec", StringComparison.Ordinal)
                        && !System.Text.RegularExpressions.Regex.IsMatch(n, @"_resigned(?: \([0-9a-f]+\))?\z");
                })
                : Array.Empty<string>();
        var jobs = new List<Job>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file).ToLowerInvariant();
            if (name.EndsWith(".bin", StringComparison.Ordinal) && IsPs4SealedKey(file))
            {
                continue;
            }

            if (IsPs5Save(file) && !BackupHasPrimary(file))
            {
                jobs.Add(new Job(SaveKind.Ps5Encrypted, file));
            }
            else if (IsPs4EncryptedImage(file))
            {
                jobs.Add(new Job(SaveKind.Ps4Encrypted, file, FindPs4KeyForImage(file)));
            }
            else if (name == "param.sfo")
            {
                jobs.Add(new Job(SaveKind.ParamSfo, file));
            }
        }

        return jobs;
    }

    /// <summary>Mục cần tới PS5: save còn mã hoá, hoặc save nào cũng vậy khi sẽ đưa lên máy.</summary>
    public static bool NeedsConsole(string path, bool install)
    {
        var kind = Classify(path);
        if (kind is SaveKind.Ps4Encrypted or SaveKind.Ps5Encrypted)
        {
            return true;
        }

        if (kind is not (SaveKind.Folder or SaveKind.ParamSfo or SaveKind.Zip))
        {
            return false;
        }

        try
        {
            return install || (kind == SaveKind.Zip ? ZipHasEncrypted(path) : DiscoverJobs(path).Any(j => j.Kind is SaveKind.Ps4Encrypted or SaveKind.Ps5Encrypted));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>ZIP có ảnh save mã hoá (đọc vài byte đầu của từng mục, không giải nén ra đĩa).</summary>
    private static bool ZipHasEncrypted(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                if (entry.Length < 0x808 || entry.FullName.EndsWith('/'))
                {
                    continue;
                }

                using var stream = entry.Open();
                var head = new byte[0x808];
                stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (head.AsSpan(0x800, 8).SequenceEqual(SkMagic) || (head[0] == 1 && !entry.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }

        return false;
    }

    // ── ZIP ────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Giải nén ZIP an toàn: bỏ mục có đường dẫn tuyệt đối hoặc "..", không ghi ra ngoài thư mục đích.</summary>
    public static bool SafeExtractZip(string zipPath, string destination) => SafeExtractZip(zipPath, destination, CancellationToken.None);

    private static bool SafeExtractZip(string zipPath, string destination, CancellationToken ct)
    {
        ZipArchive archive;
        try
        {
            archive = ZipFile.OpenRead(zipPath);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return false;
        }

        using (archive)
        {
            var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');
                if (name.StartsWith('/') || name.Split('/').Contains("..") || HelperFtp.IsAppleDouble(name))
                {
                    continue;
                }

                try
                {
                    var target = Path.GetFullPath(Path.Combine(root, name));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (name.EndsWith('/'))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: false);
                    if (new FileInfo(target).Length != entry.Length)
                    {
                        return false;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException)
                {
                    // Không nạp thư mục giải nén thiếu tệp lên máy, vì nó sẽ thay toàn bộ nội dung save.
                    return false;
                }
            }
        }

        return true;
    }

    private static void ZipDirectory(string source, string zipPath, CompressionLevel level, CancellationToken ct, Func<string, bool>? include = null)
    {
        var temp = zipPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (include is not null && !include(file))
                    {
                        continue;
                    }

                    zip.CreateEntryFromFile(file, Path.GetRelativePath(source, file).Replace(Path.DirectorySeparatorChar, '/'), level);
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temp, zipPath, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static string NewTempDirectory(string prefix) => Directory.CreateTempSubdirectory("psviethoa_" + prefix).FullName;

    private static void TryDelete(string? path)
    {
        try
        {
            if (path == null)
            {
                return;
            }

            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool PatchSfo(string sfo, ResignOptions o, string? titleId, bool backup, Action<string> log) =>
        SaveSfo.ProcessPath(sfo, o.AccountId, titleId, backup, log);

    private static bool IsPathWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative is not (".." or ".")
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static string UniqueZipPath(string root, string baseName)
    {
        for (var i = 1; i < 10_000; i++)
        {
            var suffix = i == 1 ? string.Empty : $" ({i})";
            var candidate = Path.Combine(root, baseName + suffix + ".zip");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(root, baseName + " (" + Guid.NewGuid().ToString("N") + ").zip");
    }

    /// <summary>Nhận ra PS4 / PS5 (mã hoá hay đã giải mã) và resign một mục của hàng đợi. Lỗi của từng save được ghi vào nhật ký và đếm, không dừng các save khác.</summary>
    public static async Task<ResignCount> ProcessAnyAsync(string path, ResignOptions o, Action<string> log, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(path) && IsPs4SealedKey(path))
        {
            log("    [*] " + Loc.F("Resign.SkipKeyFile", Path.GetFileName(path)));
            return new ResignCount(0, 0);
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            log("[!] " + Loc.F("Resign.NotExists", path));
            return new ResignCount(0, 1);
        }

        string? temp = null;
        try
        {
            var scan = path;
            if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                temp = NewTempDirectory("any_");
                if (!SafeExtractZip(path, temp, ct))
                {
                    log("[!] " + Loc.T("Resign.ZipUnreadable"));
                    return new ResignCount(0, 1);
                }

                scan = temp;
            }

            var jobs = DiscoverJobs(scan);
            if (jobs.Count == 0)
            {
                log("[!] " + Loc.F("Resign.NotRecognized", path));
                return new ResignCount(0, 1);
            }

            if (!o.Install && jobs.All(j => j.Kind == SaveKind.ParamSfo))
            {
                TryDelete(temp);
                temp = null;
                return Ps4ProcessPath(path, o, log, ct);
            }

            var (ok, fail) = (0, 0);
            var outputFolder = Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            var plainZipJobs = new List<Job>();
            foreach (var job in jobs)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (job.Kind == SaveKind.ParamSfo)
                    {
                        // Save đã giải mã: sửa tại chỗ khi người dùng chọn thư mục; ZIP luôn giữ nguyên nguồn và chỉ sửa bản tạm để công bố / đưa lên máy.
                        if (temp == null && !PatchSfo(job.Path, o, o.TitleId, true, log))
                        {
                            fail++;
                            continue;
                        }

                        if (temp is not null && !o.Install)
                        {
                            if (!PatchSfo(job.Path, o, o.TitleId, false, log))
                            {
                                fail++;
                                continue;
                            }

                            plainZipJobs.Add(job);
                        }

                        if (o.Install)
                        {
                            await PutPlainSaveAsync(Path.GetDirectoryName(Path.GetDirectoryName(job.Path)!)!, o, log, ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await ResignEncryptedAsync(job, o, outputFolder, log, ct).ConfigureAwait(false);
                    }

                    ok++;
                }
                catch (OperationCanceledException ex)
                {
                    // Save đã giải mã trong một ZIP mới chỉ được sửa ở bản tạm: chưa công bố thì chưa tính.
                    throw new ResignStoppedException(new ResignCount(ok - plainZipJobs.Count, fail), ex, ct);
                }
                catch (Exception ex)
                {
                    fail++;
                    log($"[!] {Path.GetFileName(job.Path)}: {ex.Message}");
                }
            }

            // ZIP có cả save giải mã và ảnh mã hoá: giữ kết quả giải mã trong một ZIP
            // cạnh các thư mục ảnh đã resign, với nguyên đường dẫn tương đối trong ZIP.
            // Không công bố ZIP nếu việc nén bị lỗi, để không đếm thành công một kết quả chưa có.
            if (temp is not null && !o.Install && plainZipJobs.Count > 0)
            {
                try
                {
                    var roots = plainZipJobs
                        .Select(j => Path.GetDirectoryName(Path.GetDirectoryName(j.Path)!)!)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    var outZip = UniqueZipPath(outputFolder, Path.GetFileNameWithoutExtension(path) + "_resigned");
                    ZipDirectory(temp, outZip, CompressionLevel.Optimal, ct, file => roots.Any(root => IsPathWithin(file, root)));
                    log("[OK] " + Loc.F("Resign.ZipDone", outZip));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ok -= plainZipJobs.Count;
                    fail += plainZipJobs.Count;
                    log("[!] " + Loc.T("Resign.ZipUnreadable"));
                }
            }

            return new ResignCount(ok, fail);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static ResignCount Ps4ProcessPath(string path, ResignOptions o, Action<string> log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int ok = 0;
        int fail = 0;
        if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            log("[*] " + Loc.F("Resign.Unzipping", Path.GetFileName(path)));
            var temp = NewTempDirectory("ps4z_");
            try
            {
                if (!SafeExtractZip(path, temp, ct))
                {
                    log("[!] " + Loc.F("Resign.ZipUnreadablePath", path));
                    return new ResignCount(0, 1);
                }

                var sfos = SaveFiles.Walk(temp).Where(f => Path.GetFileName(f).Equals("param.sfo", StringComparison.OrdinalIgnoreCase)).ToList();
                if (sfos.Count == 0)
                {
                    log("[!] " + Loc.T("Resign.ZipNoSfoAny"));
                    return new ResignCount(0, 1);
                }

                foreach (var sfo in sfos)
                {
                    ct.ThrowIfCancellationRequested();
                    if (PatchSfo(sfo, o, o.TitleId, false, log))
                    {
                        ok++;
                    }
                    else
                    {
                        fail++;
                    }
                }

                var outZip = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "_resigned.zip");
                if (ok == 0)
                {
                    return new ResignCount(0, fail);
                }

                ZipDirectory(temp, outZip, CompressionLevel.Optimal, ct);
                log("[OK] " + Loc.F("Resign.ZipDone", outZip));
            }
            finally
            {
                TryDelete(temp);
            }

            return new ResignCount(ok, fail);
        }

        if (File.Exists(path))
        {
            if (Path.GetFileName(path).Equals("param.sfo", StringComparison.OrdinalIgnoreCase))
            {
                return PatchSfo(path, o, o.TitleId, true, log) ? new ResignCount(1, 0) : new ResignCount(0, 1);
            }

            log("[!] " + Loc.F("Resign.SkipNotSfo", Path.GetFileName(path)));
            return new ResignCount(0, 1);
        }

        if (!Directory.Exists(path))
        {
            log("[!] " + Loc.F("Resign.NotExists", path));
            return new ResignCount(0, 1);
        }

        var list = SaveFiles.Walk(path).Where(f => Path.GetFileName(f).Equals("param.sfo", StringComparison.OrdinalIgnoreCase)).ToList();
        if (list.Count == 0)
        {
            log("[!] " + Loc.F("Resign.NoSfoIn", path));
            return new ResignCount(0, 1);
        }

        foreach (var sfo in list)
        {
            if (ct.IsCancellationRequested)
            {
                throw new ResignStoppedException(new ResignCount(ok, fail), new OperationCanceledException(ct), ct);
            }

            if (PatchSfo(sfo, o, o.TitleId, true, log))
            {
                ok++;
            }
            else
            {
                fail++;
            }
        }

        return new ResignCount(ok, fail);
    }
}
