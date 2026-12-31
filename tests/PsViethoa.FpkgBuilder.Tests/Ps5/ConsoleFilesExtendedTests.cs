using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using SharpCompress.Common;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Kiểm thử đầy đủ các tính năng mở rộng của trang Tệp:
/// 1. Tải thành một tệp ZIP (nén chọn lọc mức 1, UTF-8, thời gian, huỷ sạch, báo mục không đọc được)
/// 2. Giải nén kho lưu trữ nằm sẵn trên PS5 qua đọc theo dải có đọc trước (không tải trước cả kho)
/// 3. Truyền liên kết HTTP(S) bất kỳ thẳng vào thư mục PS5 (nối tiếp cả hai phía, chặn trang web)
/// 5. Đo dung lượng thư mục trên PS5 song song có giới hạn, trả dần từ lớn nhất xuống nhỏ nhất
/// 6. Thay thế nguyên tử một tệp trên PS5 giữ nguyên quyền truy cập
/// </summary>
public sealed class ConsoleFilesExtendedTests(ITestOutputHelper output)
{
    // ── 1. DownloadAsZipAsync ────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAsZip_StreamsSelectiveCompressionUtf8TimesEmptyDirsAndReportsUnreadable()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string root = "/data/zip_src";
        await files.CreateFolderAsync(root + "/Việt Nam/Trống");
        await files.CreateFolderAsync(root + "/media");

        var hostRoot = sim.HostPath(root);
        var textPayload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("PSVIETHOA compressible text line 0123456789\n", 400)));
        var pkgPayload = RandomNumberGenerator.GetBytes(1_400_000); // > 1 MiB (đi qua GET, không nén)
        var pngPayload = RandomNumberGenerator.GetBytes(40_000);    // < 1 MiB (đi qua GET_BATCH, không nén)
        var exfatPayload = RandomNumberGenerator.GetBytes(64_000);  // không nén
        var mp4Payload = RandomNumberGenerator.GetBytes(32_000);    // media, không nén

        var expectedUtc = new DateTime(2025, 6, 15, 10, 20, 30, DateTimeKind.Utc);
        var textHost = Path.Combine(hostRoot, "Việt Nam", "ghi chú.txt");
        var pkgHost = Path.Combine(hostRoot, "game.pkg");
        var pngHost = Path.Combine(hostRoot, "media", "ảnh.png");
        var exfatHost = Path.Combine(hostRoot, "media", "disk.exfat");
        var mp4Host = Path.Combine(hostRoot, "media", "clip.mp4");
        var unreadableHost = Path.Combine(hostRoot, "locked.txt");

        await File.WriteAllBytesAsync(textHost, textPayload);
        await File.WriteAllBytesAsync(pkgHost, pkgPayload);
        await File.WriteAllBytesAsync(pngHost, pngPayload);
        await File.WriteAllBytesAsync(exfatHost, exfatPayload);
        await File.WriteAllBytesAsync(mp4Host, mp4Payload);
        await File.WriteAllTextAsync(unreadableHost, "secret");

        foreach (var p in new[] { textHost, pkgHost, pngHost, exfatHost, mp4Host })
        {
            File.SetLastWriteTimeUtc(p, expectedUtc);
        }

        // Tạo liên kết tượng trưng phải bị bỏ qua và tệp không có quyền đọc (chỉ áp dụng khi không chạy root).
        var symlinkHost = Path.Combine(hostRoot, "link_to_text");
        File.CreateSymbolicLink(symlinkHost, textHost);

        var testUnreadable = !OperatingSystem.IsWindows() && Environment.UserName != "root";
        if (!OperatingSystem.IsWindows() && testUnreadable)
        {
            File.SetUnixFileMode(unreadableHost, UnixFileMode.None);
        }

        try
        {
            var listed = await files.ListAsync("/data");
            var srcFolder = listed.Single(e => e.Name == "zip_src");
            var outDir = sim.CreateLocalDir("zip_out");
            var zipPath = Path.Combine(outDir, "bundle.zip");

            var progressEvents = new List<FileJobProgress>();
            var result = await files.DownloadAsZipAsync(
                [srcFolder],
                zipPath,
                compress: true,
                progress: new SynchronousProgress<FileJobProgress>(p => progressEvents.Add(p)));

            Assert.True(File.Exists(zipPath));
            Assert.Empty(Directory.GetFiles(outDir, ".psvh-zip-*"));
            Assert.Equal(1, result.Skipped); // symlink bị bỏ qua
            if (testUnreadable)
            {
                Assert.Single(result.Failed);
                Assert.Contains("locked.txt", result.Failed[0].Item);
                Assert.Equal(5, result.Files);
            }
            else
            {
                Assert.Empty(result.Failed);
                Assert.Equal(6, result.Files);
            }

            Assert.NotEmpty(progressEvents);

            // Kiểm tra nội dung ZIP: tên UTF-8, thư mục trống, phương thức nén chọn lọc (Deflate cho .txt, Store cho .pkg/.exfat/.png/.mp4), mtime.
            using var zipFs = File.OpenRead(zipPath);
            using var zip = new ZipArchive(zipFs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);

            var txtEntry = zip.GetEntry("zip_src/Việt Nam/ghi chú.txt");
            Assert.NotNull(txtEntry);
            Assert.True(txtEntry!.CompressedLength < txtEntry.Length / 4, "Văn bản phải được nén nhẹ bằng Deflate mức 1.");
            Assert.InRange(Math.Abs((txtEntry.LastWriteTime.UtcDateTime - expectedUtc).TotalSeconds), 0, 2);
            Assert.Equal(textPayload, ReadEntryBytes(txtEntry));

            foreach (var (entryName, payload) in new[]
            {
                ("zip_src/game.pkg", pkgPayload),
                ("zip_src/media/ảnh.png", pngPayload),
                ("zip_src/media/disk.exfat", exfatPayload),
                ("zip_src/media/clip.mp4", mp4Payload),
            })
            {
                var e = zip.GetEntry(entryName);
                Assert.NotNull(e);
                Assert.Equal(payload.Length, e!.Length);
                Assert.Equal(payload.Length, e.CompressedLength); // Stored (không nén)
                Assert.Equal(payload, ReadEntryBytes(e));
            }

            // Thư mục trống được giữ nguyên.
            Assert.NotNull(zip.GetEntry("zip_src/Việt Nam/Trống/"));

            // Tệp không đọc được không xuất hiện thành mục rỗng trong ZIP.
            if (testUnreadable)
            {
                Assert.Null(zip.GetEntry("zip_src/locked.txt"));
            }

            // Kiểm tra chế độ compress = false: ngay cả .txt cũng được lưu không nén (Stored).
            var storedZipPath = Path.Combine(outDir, "stored.zip");
            var txtConsoleEntry = (await files.ListAsync(root + "/Việt Nam")).Single(e => e.Name == "ghi chú.txt");
            var storedRes = await files.DownloadAsZipAsync([txtConsoleEntry], storedZipPath, compress: false);
            Assert.Equal(1, storedRes.Files);
            using var storedZip = ZipFile.OpenRead(storedZipPath);
            var storedTxt = storedZip.GetEntry("ghi chú.txt");
            Assert.NotNull(storedTxt);
            Assert.Equal(storedTxt!.Length, storedTxt.CompressedLength);
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && testUnreadable && File.Exists(unreadableHost))
            {
                File.SetUnixFileMode(unreadableHost, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public async Task DownloadAsZip_CancelLeavesNoZipOrPartBehind()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string dir = "/data/zip_cancel";
        await files.CreateFolderAsync(dir);
        var hostDir = sim.HostPath(dir);
        var big = RandomNumberGenerator.GetBytes(6 * 1024 * 1024);
        for (var i = 0; i < 4; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(hostDir, $"part{i}.pkg"), big);
        }

        var entries = await files.ListAsync(dir);
        var outDir = sim.CreateLocalDir("zip_cancel_out");
        var zipPath = Path.Combine(outDir, "aborted.zip");

        // Giới hạn 8 MB/s để việc huỷ chắc chắn xảy ra ngay giữa luồng truyền 24 MiB.
        await using var proxy = new ThrottledTcpProxy(sim.ControlPort, bytesPerSecondPerDirection: 8L * 1024 * 1024);
        var throttledFiles = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: proxy.Port));

        using var cts = new CancellationTokenSource();
        var progress = new SynchronousProgress<FileJobProgress>(p =>
        {
            if (!p.Scanning && p.Bytes > 0)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => throttledFiles.DownloadAsZipAsync(entries, zipPath, compress: false, progress: progress, ct: cts.Token));

        Assert.False(File.Exists(zipPath));
        Assert.Empty(Directory.GetFiles(outDir, ".psvh-zip-*"));
    }

    // ── 2. Unpack archive lying on PS5 ───────────────────────────────────────

    [Fact]
    public async Task RemoteArchive_InspectReadsOnlyHeadersAndUnpackSupportsZip7zTarZstSplitPasswordsSafetyAndCancel()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string archiveDir = "/data/remote_archives";
        await files.CreateFolderAsync(archiveDir);
        var hostArchiveDir = sim.HostPath(archiveDir);

        // 2a. Kho ZIP lớn (~6 MiB): kiểm tra InspectRemote chỉ kéo phần tiêu đề/Central Directory chứ không kéo cả 6 MiB.
        var bigData1 = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var bigData2 = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        var smallText = "Xin chào PS5 — tiếng Việt NFC!"u8.ToArray();
        var zipHost = Path.Combine(hostArchiveDir, "big_bundle.zip");
        ArchiveFixtures.CreateZip(zipHost,
        [
            ("GamePack/data1.bin", bigData1, Stored: true),
            ("GamePack/data2.bin", bigData2, Stored: true),
            ("GamePack/ghi_chu.txt", smallText, Stored: false),
            ("__MACOSX/GamePack/._ghi_chu.txt", "junk"u8.ToArray(), Stored: true),
        ]);

        const string remoteZip = archiveDir + "/big_bundle.zip";
        var zipLength = new FileInfo(zipHost).Length;
        Assert.True(zipLength > 6 * 1024 * 1024);

        // Đo lượng byte thực sự kéo qua RemoteConsoleFileStream khi mở & đọc Central Directory.
        await using (var probeStream = await RemoteConsoleFileStream.OpenAsync(files, remoteZip, CancellationToken.None))
        {
            using var za = SharpCompress.Archives.Zip.ZipArchive.OpenArchive(probeStream);
            var count = za.Entries.Count();
            Assert.Equal(4, count);
            Assert.True(probeStream.BytesDownloaded < 512 * 1024, $"Chỉ nên kéo tiêu đề/Central Directory, nhưng đã kéo {probeStream.BytesDownloaded} bytes.");
        }

        var summary = await files.InspectRemoteArchiveAsync(remoteZip);
        Assert.Equal(ArchiveFormat.Zip, summary.Format);
        Assert.Equal("GamePack", summary.SingleTopFolder);
        Assert.Equal(3, summary.EntryCount);
        Assert.Equal(bigData1.Length + bigData2.Length + smallText.Length, summary.UnpackedSize);

        // Giải nén trực tiếp sang thư mục khác trên PS5 (không tạo bản tải về trên máy tính).
        const string destZip = "/data/unpacked_zip";
        var progressList = new List<FileJobProgress>();
        var res = await files.UnpackRemoteArchiveAsync(
            remoteZip,
            destZip,
            ConflictChoice.Replace,
            progress: new SynchronousProgress<FileJobProgress>(p => progressList.Add(p)));

        Assert.Empty(res.Failed);
        Assert.Equal(3, res.Files);
        Assert.NotEmpty(progressList);
        Assert.Equal(bigData1, await File.ReadAllBytesAsync(sim.HostPath(destZip + "/GamePack/data1.bin")));
        Assert.Equal(bigData2, await File.ReadAllBytesAsync(sim.HostPath(destZip + "/GamePack/data2.bin")));
        Assert.Equal(smallText, await File.ReadAllBytesAsync(sim.HostPath(destZip + "/GamePack/ghi_chu.txt")));
        Assert.False(Directory.Exists(sim.HostPath(destZip + "/__MACOSX")));

        // Kiểm tra ConflictChoice.Skip giữ nguyên tệp cũ.
        await File.WriteAllTextAsync(sim.HostPath(destZip + "/GamePack/ghi_chu.txt"), "KEEP_OLD");
        var skipRes = await files.UnpackRemoteArchiveAsync(remoteZip, destZip, ConflictChoice.Skip);
        Assert.Equal(3, skipRes.Skipped);
        Assert.Equal("KEEP_OLD", await File.ReadAllTextAsync(sim.HostPath(destZip + "/GamePack/ghi_chu.txt")));

        // 2b. Kiểm tra chặn path traversal trước khi ghi bất kỳ byte nào.
        var evilZipHost = Path.Combine(hostArchiveDir, "evil.zip");
        ArchiveFixtures.CreateRawZip(evilZipHost,
        [
            ("../escape.txt"u8.ToArray(), "boom"u8.ToArray(), 0u, 0, null),
        ]);
        await Assert.ThrowsAsync<ArchiveUnsafePathException>(
            () => files.UnpackRemoteArchiveAsync(archiveDir + "/evil.zip", "/data/unpacked_evil", ConflictChoice.Replace));
        Assert.False(File.Exists(sim.HostPath("/data/escape.txt")));

        // 2c. Kho .tar.zst và .gz đơn tệp trên PS5.
        var tarZstHost = Path.Combine(hostArchiveDir, "pack.tar.zst");
        ArchiveFixtures.CreateTar(tarZstHost, [("sub/a.txt", "hello zst"u8.ToArray()), ("sub/b.bin", RandomNumberGenerator.GetBytes(1_200_000))], CompressionType.ZStandard);
        var tarRes = await files.UnpackRemoteArchiveAsync(archiveDir + "/pack.tar.zst", "/data/unpacked_tar", ConflictChoice.Replace);
        Assert.Equal(2, tarRes.Files);
        Assert.Equal("hello zst", await File.ReadAllTextAsync(sim.HostPath("/data/unpacked_tar/sub/a.txt")));

        var gzHost = Path.Combine(hostArchiveDir, "note.txt.gz");
        ArchiveFixtures.CreateSingleCompressed(gzHost, "single gzip body"u8.ToArray());
        var gzRes = await files.UnpackRemoteArchiveAsync(archiveDir + "/note.txt.gz", "/data/unpacked_gz", ConflictChoice.Replace);
        Assert.Equal(1, gzRes.Files);
        Assert.Equal("single gzip body", await File.ReadAllTextAsync(sim.HostPath("/data/unpacked_gz/note.txt")));

        // 2d. Kho chia mảnh (.zip.001 + .zip.002) trên PS5.
        var splitSrc = Path.Combine(sim.CreateLocalDir("split_tmp"), "split.zip");
        var splitPayload = RandomNumberGenerator.GetBytes(200_000);
        ArchiveFixtures.CreateZip(splitSrc, [("payload.bin", splitPayload, Stored: true)]);
        var parts = ArchiveFixtures.SplitIntoNumberedVolumes(splitSrc, 90_000);
        foreach (var part in parts)
        {
            File.Copy(part, Path.Combine(hostArchiveDir, Path.GetFileName(part)), overwrite: true);
        }

        var splitRes = await files.UnpackRemoteArchiveAsync(archiveDir + "/split.zip.001", "/data/unpacked_split", ConflictChoice.Replace);
        Assert.Equal(1, splitRes.Files);
        Assert.Equal(splitPayload, await File.ReadAllBytesAsync(sim.HostPath("/data/unpacked_split/split/payload.bin")));

        // 2e. Mật khẩu (nếu máy có công cụ 7z/7zz như các test kho cục bộ).
        if (ArchiveFixtures.Has7zCli)
        {
            var enc7zHost = Path.Combine(hostArchiveDir, "secret.7z");
            ArchiveFixtures.Create7z(enc7zHost, [("sec/data.txt", "top secret"u8.ToArray())], password: "pw123", encryptHeaders: true, solid: true);
            const string remoteEnc = archiveDir + "/secret.7z";

            var encSummary = await files.InspectRemoteArchiveAsync(remoteEnc);
            Assert.True(encSummary.NeedsPassword);

            await Assert.ThrowsAsync<ArchivePasswordException>(() => files.UnpackRemoteArchiveAsync(remoteEnc, "/data/unpacked_sec", ConflictChoice.Replace));
            var wrongEx = await Assert.ThrowsAsync<ArchivePasswordException>(
                () => files.UnpackRemoteArchiveAsync(remoteEnc, "/data/unpacked_sec", ConflictChoice.Replace, new ArchiveUnpackOptions(Password: "wrong")));
            Assert.True(wrongEx.PasswordWasProvided);

            var okRes = await files.UnpackRemoteArchiveAsync(remoteEnc, "/data/unpacked_sec", ConflictChoice.Replace, new ArchiveUnpackOptions(Password: "pw123"));
            Assert.Equal(1, okRes.Files);
            Assert.Equal("top secret", await File.ReadAllTextAsync(sim.HostPath("/data/unpacked_sec/sec/data.txt")));
        }

        // 2f. Huỷ giữa chừng dừng nhanh và không để sót tệp .psvh-part.*.
        await using (var proxy = new ThrottledTcpProxy(sim.ControlPort, bytesPerSecondPerDirection: 6L * 1024 * 1024))
        {
            var throttledFiles = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: proxy.Port));
            using var cancelCts = new CancellationTokenSource();
            var cancelProg = new SynchronousProgress<FileJobProgress>(p =>
            {
                if (!p.Scanning && p.Bytes > 0)
                {
                    cancelCts.Cancel();
                }
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => throttledFiles.UnpackRemoteArchiveAsync(remoteZip, "/data/unpacked_cancel", ConflictChoice.Replace, progress: cancelProg, ct: cancelCts.Token));
        }

        if (Directory.Exists(sim.HostPath("/data/unpacked_cancel")))
        {
            Assert.Empty(Directory.GetFiles(sim.HostPath("/data/unpacked_cancel"), "*.psvh-part.*", SearchOption.AllDirectories));
        }
    }

    // ── 3. UploadFromLinkAsync ───────────────────────────────────────────────

    [Fact]
    public async Task UploadFromLink_StreamsAnyFileSanitizesNameForwardsCaughtLinkAndBlocksWebPages()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string dest = "/data/from_link";

        // 3a. Tệp bất kỳ (nhỏ < 4 KiB, không phải .pkg) kèm tên từ Content-Disposition có ký tự nguy hiểm.
        var jsonPayload = Encoding.UTF8.GetBytes("{\"title\":\"PPSA01234\",\"cheats\":[1,2,3]}");
        await using (var server = new TestLinkHttpServer(jsonPayload))
        {
            server.Answer = _ => new TestLinkHttpServer.Reply(
                Status: 206,
                Extra: "Content-Disposition: attachment; filename=\"../../my:cheat*.json\"\r\n");

            var res = await files.UploadFromLinkAsync(server.Url + "/api/get?id=42", dest, ConflictChoice.Replace);
            Assert.False(res.Skipped);
            Assert.Equal(jsonPayload.Length, res.Bytes);
            Assert.DoesNotContain("..", res.FileName);
            Assert.DoesNotContain(":", res.FileName);
            Assert.DoesNotContain("*", res.FileName);
            Assert.EndsWith(".json", res.FileName);
            Assert.Equal(jsonPayload, await File.ReadAllBytesAsync(sim.HostPath(res.RemotePath)));
        }

        // 3b. CaughtLink kèm Cookie, Referer, User-Agent + tên từ đường dẫn URL + tệp XML hợp lệ không bị chặn nhầm thành HTML.
        var xmlPayload = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><Patch><Item>ok</Item></Patch>");
        await using (var server = new TestLinkHttpServer(xmlPayload))
        {
            var sawCookie = false;
            var sawUa = false;
            server.Answer = req =>
            {
                sawCookie = req.Headers.TryGetValue("Cookie", out var c) && c == "sid=abc123";
                sawUa = req.Headers.TryGetValue("User-Agent", out var u) && u == "CustomBrowser/9.0";
                return new TestLinkHttpServer.Reply(Status: 206);
            };

            var caught = new CaughtLink(
                Url: server.Url + "/patches/game_patch.xml",
                Headers: new Dictionary<string, string>
                {
                    ["Cookie"] = "sid=abc123",
                    ["User-Agent"] = "CustomBrowser/9.0",
                    ["Referer"] = server.Url + "/page",
                });

            var res = await files.UploadFromLinkAsync(caught, dest, ConflictChoice.Replace);
            Assert.True(sawCookie);
            Assert.True(sawUa);
            Assert.Equal("game_patch.xml", res.FileName);
            Assert.Equal(xmlPayload, await File.ReadAllBytesAsync(sim.HostPath(res.RemotePath)));

            // ConflictChoice.Skip
            var skipped = await files.UploadFromLinkAsync(caught, dest, ConflictChoice.Skip);
            Assert.True(skipped.Skipped);
            Assert.Equal(0, skipped.Bytes);

            // ConflictChoice.KeepBoth
            var kept = await files.UploadFromLinkAsync(caught, dest, ConflictChoice.KeepBoth);
            Assert.False(kept.Skipped);
            Assert.NotEqual(res.RemotePath, kept.RemotePath);
            Assert.Equal(xmlPayload, await File.ReadAllBytesAsync(sim.HostPath(kept.RemotePath)));
        }

        // 3c. Máy chủ trả 200 OK (không hỗ trợ Range) với tệp nhị phân có Content-Length.
        var binPayload = RandomNumberGenerator.GetBytes(120_000);
        await using (var server = new TestLinkHttpServer(binPayload))
        {
            server.Answer = _ => new TestLinkHttpServer.Reply(Status: 200);
            var res = await files.UploadFromLinkAsync(server.Url + "/firmware.bin", dest, ConflictChoice.Replace);
            Assert.Equal("firmware.bin", res.FileName);
            Assert.Equal(binPayload, await File.ReadAllBytesAsync(sim.HostPath(res.RemotePath)));
        }

        // 3d. Trang web thay vì tệp (cả text/html 200, text/html 206 lẫn application/octet-stream ngụy trang HTML) đều phải báo lỗi rõ ràng.
        await using (var server = new TestLinkHttpServer("<!DOCTYPE html><html><body>Not a file</body></html>"u8.ToArray()))
        {
            server.Answer = _ => new TestLinkHttpServer.Reply(Status: 200, Page: "<!DOCTYPE html><html><body>Welcome page</body></html>");
            var ex1 = await Assert.ThrowsAsync<InvalidDataException>(
                () => files.UploadFromLinkAsync(server.Url + "/fake1.bin", dest, ConflictChoice.Replace));
            Assert.Equal(Loc.T("Install.LinkPage"), ex1.Message);
            Assert.False(File.Exists(sim.HostPath(dest + "/fake1.bin")));

            server.Answer = _ => new TestLinkHttpServer.Reply(Status: 206); // body bắt đầu bằng <!DOCTYPE html> dù không có Content-Type text/html
            var ex2 = await Assert.ThrowsAsync<InvalidDataException>(
                () => files.UploadFromLinkAsync(server.Url + "/fake2.bin", dest, ConflictChoice.Replace));
            Assert.Equal(Loc.T("Install.LinkPage"), ex2.Message);
            Assert.False(File.Exists(sim.HostPath(dest + "/fake2.bin")));
        }
    }

    [Fact]
    public async Task UploadFromLink_ResumesAfterHttpCutAndAfterPs5Cut()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string dest = "/data/link_resume";
        var payload = RandomNumberGenerator.GetBytes(3_200_000); // ~3.2 MiB (> 3 lần chunk 1 MiB)

        // 1. Đứt kết nối phía HTTP giữa chừng -> PkgLinkHttp tự nối tiếp đúng byte còn thiếu.
        await using (var server = new TestLinkHttpServer(payload))
        {
            var dropsLeft = 2;
            server.Answer = req =>
            {
                if (req.Start > 0 && Interlocked.Decrement(ref dropsLeft) >= 0)
                {
                    return new TestLinkHttpServer.Reply(Status: 206, DropAfter: 100_000);
                }

                return new TestLinkHttpServer.Reply(Status: 206);
            };

            var res = await files.UploadFromLinkAsync(server.Url + "/http_cut.bin", dest, ConflictChoice.Replace);
            Assert.Equal(payload.Length, res.Bytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(sim.HostPath(res.RemotePath)));
        }

        // 2. Đứt kết nối phía PS5 giữa chừng (giả lập helper khởi động lại giữa lúc PUT) -> nối tiếp từ offset đã ghi trên PS5.
        await using (var server = new TestLinkHttpServer(payload))
        {
            var killedOnce = 0;
            var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new SynchronousProgress<FileJobProgress>(p =>
            {
                if (!p.Scanning && p.Bytes >= 1_200_000 && Interlocked.CompareExchange(ref killedOnce, 1, 0) == 0)
                {
                    _ = Task.Run(async () =>
                    {
                        sim.KillNow();
                        await Task.Delay(250);
                        await sim.StartProcessAsync();
                        restarted.TrySetResult();
                    });
                }
            });

            var res = await files.UploadFromLinkAsync(server.Url + "/ps5_cut.bin", dest, ConflictChoice.Replace, progress: progress);
            await restarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(payload.Length, res.Bytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(sim.HostPath(res.RemotePath)));
        }
    }

    [Fact]
    public async Task RemoteArchive_TruncatedGzipDoesNotPublishPartialData()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string archiveDir = "/data/truncated_remote";
        await files.CreateFolderAsync(archiveDir);
        var gzipPath = Path.Combine(sim.HostPath(archiveDir), "note.txt.gz");
        ArchiveFixtures.CreateSingleCompressed(gzipPath, "truncated gzip payload"u8.ToArray());
        using (var stream = File.OpenWrite(gzipPath))
        {
            stream.SetLength(stream.Length / 2);
        }

        await Assert.ThrowsAsync<ArchiveCorruptException>(() =>
            files.UnpackRemoteArchiveAsync(archiveDir + "/note.txt.gz", archiveDir + "/out", ConflictChoice.Replace));
        Assert.False(File.Exists(sim.HostPath(archiveDir + "/out/note.txt")));
    }

    [Fact]
    public async Task RemoteArchive_KeepsCaseDistinctTopFoldersSeparate()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        const string remote = "/data/case_distinct.zip";
        ArchiveFixtures.CreateZip(sim.HostPath(remote),
        [
            ("Game/a", new byte[] { 1 }, Stored: true),
            ("game/a", new byte[] { 2 }, Stored: true),
        ]);

        var summary = await new ConsoleFiles(sim.Link).InspectRemoteArchiveAsync(remote);
        Assert.Null(summary.SingleTopFolder);
    }

    [Theory]
    [InlineData("game.part10000.rar")]
    [InlineData("game.z10000")]
    public async Task RemoteArchive_SparseVolumesLimitMissingNames(string leaf)
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        const string dir = "/data/sparse_volumes";
        await new ConsoleFiles(sim.Link).CreateFolderAsync(dir);
        File.WriteAllBytes(sim.HostPath(dir + "/" + leaf), []);
        var set = await ArchiveInspector.ResolveRemoteVolumesAsync(
            new ConsoleFiles(sim.Link), dir + "/" + leaf, CancellationToken.None);
        Assert.InRange(set.MissingParts.Count, 1, 256);
    }

    [Fact]
    public async Task UploadFromLink_NonRangeResumesPastInitialProbe()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string dest = "/data/non_range_resume";
        var payload = RandomNumberGenerator.GetBytes(200_000);
        const long mtime = 1_704_167_025; // 2024-01-02T01:23:45Z
        var part = sim.HostPath(dest + $"/.resume.bin.psvh-part.{payload.Length}.{mtime}");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        await File.WriteAllBytesAsync(part, payload[..8192]);

        await using var server = new TestLinkHttpServer(payload);
        server.Answer = _ => new TestLinkHttpServer.Reply(
            Status: 200,
            Extra: "Last-Modified: Tue, 02 Jan 2024 01:23:45 GMT\r\n");

        var result = await files.UploadFromLinkAsync(server.Url + "/resume.bin", dest, ConflictChoice.Replace);
        Assert.Equal(payload.Length, result.Bytes);
        Assert.Equal(payload, await File.ReadAllBytesAsync(sim.HostPath(result.RemotePath)));
    }

    // ── 5. MeasureFolderSpaceAsync ───────────────────────────────────────────

    [Fact]
    public async Task MeasureFolderSpace_StreamsBiggestFirstAndSupportsCancel()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string root = "/data/space_test";
        await files.CreateFolderAsync(root + "/small_dir");
        await files.CreateFolderAsync(root + "/big_dir/nested");
        await files.CreateFolderAsync(root + "/mid_dir");

        var host = sim.HostPath(root);
        await File.WriteAllBytesAsync(Path.Combine(host, "loose_file.bin"), new byte[150_000]);
        await File.WriteAllBytesAsync(Path.Combine(host, "small_dir", "a.bin"), new byte[10_000]);
        await File.WriteAllBytesAsync(Path.Combine(host, "mid_dir", "b.bin"), new byte[300_000]);
        await File.WriteAllBytesAsync(Path.Combine(host, "big_dir", "c1.bin"), new byte[400_000]);
        await File.WriteAllBytesAsync(Path.Combine(host, "big_dir", "nested", "c2.bin"), new byte[500_000]);

        var snapshots = new List<FolderSpaceSnapshot>();
        await foreach (var snap in files.MeasureFolderSpaceAsync(root, maxConcurrency: 3))
        {
            snapshots.Add(snap);
            // Mọi ảnh chụp trả về đều phải sắp xếp giảm dần từ lớn nhất xuống nhỏ nhất.
            for (var i = 1; i < snap.Entries.Count; i++)
            {
                Assert.True(snap.Entries[i - 1].Bytes >= snap.Entries[i].Bytes);
            }
        }

        Assert.True(snapshots.Count >= 2);
        var last = snapshots[^1];
        Assert.True(last.IsComplete);
        Assert.Equal(4, last.TotalCount);
        Assert.Equal(4, last.MeasuredCount);
        Assert.Equal(1_360_000, last.TotalBytes);

        Assert.Equal(["big_dir", "mid_dir", "loose_file.bin", "small_dir"], last.Entries.Select(e => e.Entry.Name).ToArray());
        Assert.Equal(900_000, last.Entries[0].Bytes);
        Assert.Equal(2, last.Entries[0].Files);
        Assert.Equal(1, last.Entries[0].Folders);

        // Kiểm tra huỷ sớm vòng lặp.
        using var cts = new CancellationTokenSource();
        var gotBeforeCancel = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in files.MeasureFolderSpaceAsync(root, maxConcurrency: 2, ct: cts.Token))
            {
                gotBeforeCancel++;
                await cts.CancelAsync();
            }
        });
        Assert.Equal(1, gotBeforeCancel);
    }

    // ── 6. ReplaceFileAsync ──────────────────────────────────────────────────

    [Fact]
    public async Task ReplaceFile_PreservesPermissionsAndIsAllOrNothing()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        const string dir = "/data/replace_test";
        await files.CreateFolderAsync(dir);

        var remoteFile = dir + "/target.elf";
        var hostFile = sim.HostPath(remoteFile);
        var originalBytes = "ORIGINAL_BYTES_12345"u8.ToArray();
        await File.WriteAllBytesAsync(hostFile, originalBytes);

        // Đặt quyền đặc biệt 0o751 (và sau đó thử cả 0o444 chỉ đọc).
        await files.SetPermissionsAsync([remoteFile], 0x1E9 /* 0o751 */, recursive: false, progress: null, CancellationToken.None);
        var before = await files.StatAsync(remoteFile);
        Assert.NotNull(before);
        Assert.Equal(0x1E9, before!.Mode);

        var localDir = sim.CreateLocalDir("replace_local");
        var replacementLocal = Path.Combine(localDir, "new.elf");
        var replacementBytes = RandomNumberGenerator.GetBytes(1_500_000);
        await File.WriteAllBytesAsync(replacementLocal, replacementBytes);

        var updated = await files.ReplaceFileAsync(replacementLocal, remoteFile);
        Assert.Equal(replacementBytes.Length, updated.Size);
        Assert.Equal(0x1E9, updated.Mode); // giữ nguyên 0o751
        Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(hostFile));

        // Thử thay một tệp đang có quyền 0o444 (chỉ đọc) -> vẫn thay nguyên tử và giữ nguyên 0o444.
        await files.SetPermissionsAsync([remoteFile], 0x124 /* 0o444 */, recursive: false, progress: null, CancellationToken.None);
        var secondLocal = Path.Combine(localDir, "second.elf");
        var secondBytes = "SECOND_VERSION_READONLY"u8.ToArray();
        await File.WriteAllBytesAsync(secondLocal, secondBytes);

        var updatedRo = await files.ReplaceFileAsync(secondLocal, remoteFile);
        Assert.Equal(secondBytes.Length, updatedRo.Size);
        Assert.Equal(0x124, updatedRo.Mode);
        Assert.Equal(secondBytes, await File.ReadAllBytesAsync(hostFile));

        // Tất cả hoặc không gì cả: tệp đích không tồn tại -> HelperException("missing").
        var missingEx = await Assert.ThrowsAsync<HelperException>(() => files.ReplaceFileAsync(secondLocal, dir + "/nope.bin"));
        Assert.Equal("missing", missingEx.Code);

        // Đích là thư mục -> HelperException("is_dir").
        var dirEx = await Assert.ThrowsAsync<HelperException>(() => files.ReplaceFileAsync(secondLocal, dir));
        Assert.Equal("is_dir", dirEx.Code);

        // Đích thuộc vùng hệ thống bảo vệ -> HelperException("protected"), tệp gốc giữ nguyên.
        var protEx = await Assert.ThrowsAsync<HelperException>(() => files.ReplaceFileAsync(secondLocal, "/system/priv/keep.bin"));
        Assert.Equal("protected", protEx.Code);
        Assert.Equal("sys"u8.ToArray(), await File.ReadAllBytesAsync(sim.HostPath("/system/priv/keep.bin")));

        // Huỷ giữa chừng khi thay tệp lớn: tệp gốc còn nguyên 100%, không còn .psvh-part.*.
        var hugeLocal = Path.Combine(localDir, "huge.bin");
        await File.WriteAllBytesAsync(hugeLocal, RandomNumberGenerator.GetBytes(8 * 1024 * 1024));
        await using (var proxy = new ThrottledTcpProxy(sim.ControlPort, bytesPerSecondPerDirection: 6L * 1024 * 1024))
        {
            var throttledFiles = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: proxy.Port));
            using var cts = new CancellationTokenSource();
            var cancelProg = new SynchronousProgress<FileJobProgress>(p =>
            {
                if (p.Bytes > 0)
                {
                    cts.Cancel();
                }
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => throttledFiles.ReplaceFileAsync(hugeLocal, remoteFile, progress: cancelProg, ct: cts.Token));
        }

        Assert.Equal(secondBytes, await File.ReadAllBytesAsync(hostFile));
        Assert.Equal(0x124, (await files.StatAsync(remoteFile))!.Mode);
        Assert.Empty(Directory.GetFiles(sim.HostPath(dir), "*.psvh-part.*"));
    }

    // ── Benchmark: tốc độ giải nén trực tiếp trên mạng 60 MB/s so với tải về trước ──

    [Fact]
    public async Task RemoteArchive_BenchmarkAt60MBps_StreamsFasterThanDownloadFirst()
    {
        using var sim = await FilesExtendedSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        // Tạo kho ZIP 24 MiB không nén (mô phỏng kho chứa tệp game/pkg trên PS5).
        const int totalBytes = 24 * 1024 * 1024;
        var chunkA = RandomNumberGenerator.GetBytes(12 * 1024 * 1024);
        var chunkB = RandomNumberGenerator.GetBytes(12 * 1024 * 1024);
        var hostDir = sim.HostPath("/data/bench");
        Directory.CreateDirectory(hostDir);
        var zipHost = Path.Combine(hostDir, "bench.zip");
        ArchiveFixtures.CreateZip(zipHost,
        [
            ("BenchGame/partA.bin", chunkA, Stored: true),
            ("BenchGame/partB.bin", chunkB, Stored: true),
        ]);

        // Dựng cầu TCP giới hạn đúng 60 MB/s mỗi chiều (song công 60 MB/s xuống + 60 MB/s lên) tới helper giả lập.
        await using var proxy = new ThrottledTcpProxy(sim.ControlPort, bytesPerSecondPerDirection: 60L * 1024 * 1024);
        var throttledLink = new ConsoleLink("127.0.0.1", controlPort: proxy.Port);
        var throttledFiles = new ConsoleFiles(throttledLink);

        // Máy đang bận việc khác thì một lần đo có thể lệch: nhiều nhất ba lượt, một lượt nhanh hơn là đủ. Nội dung thì lượt nào cũng phải đúng.
        var measured = new List<string>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            // Cách 1: Giải nén trực tiếp qua mạng (đọc theo dải + đọc trước + ghi ngược đồng thời).
            var swStream = Stopwatch.StartNew();
            var streamRes = await throttledFiles.UnpackRemoteArchiveAsync("/data/bench/bench.zip", "/data/bench_out_stream", ConflictChoice.Replace);
            swStream.Stop();
            Assert.Equal(2, streamRes.Files);
            Assert.Equal(totalBytes, streamRes.Bytes);

            // Cách 2: Tải toàn bộ kho về ổ máy tính trước, sau đó mới giải nén đẩy ngược lên PS5.
            var localScratch = sim.CreateLocalDir($"bench_dl{attempt}");
            var zipEntry = (await throttledFiles.StatAsync("/data/bench/bench.zip"))!;
            var swDownloadFirst = Stopwatch.StartNew();
            var dlRes = await throttledFiles.DownloadAsync([zipEntry], localScratch, ConflictChoice.Replace, progress: null, CancellationToken.None);
            Assert.Equal(1, dlRes.Files);
            var upRes = await ArchiveUnpacker.UnpackToConsoleAsync(throttledFiles, Path.Combine(localScratch, "bench.zip"), "/data/bench_out_dl", ConflictChoice.Replace);
            swDownloadFirst.Stop();
            Assert.Equal(2, upRes.Files);

            // Trên đường song công 60 MB/s, giải nén trực tiếp không tốn ổ máy tính và nhanh hơn tải về trước vì hai chiều chạy chồng lên nhau.
            measured.Add($"streaming {swStream.ElapsedMilliseconds} ms, download-first {swDownloadFirst.ElapsedMilliseconds} ms");
            output.WriteLine(measured[^1]);
            if (swStream.Elapsed < swDownloadFirst.Elapsed)
            {
                return;
            }
        }

        Assert.Fail("Streaming unpack should beat download-first at 60 MB/s full-duplex: " + string.Join("; ", measured));
    }

    // ── Helpers nội bộ cho test ──────────────────────────────────────────────

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>Máy chủ HTTP cục bộ trong dải cổng 20260–20299 phục vụ test Feature 3.</summary>
    private sealed class TestLinkHttpServer : IAsyncDisposable
    {
        internal sealed record Request(string Path, long? Start, long? Last, Dictionary<string, string> Headers);

        internal sealed record Reply(
            int Status = 206,
            string? Location = null,
            string? Page = null,
            int? DropAfter = null,
            string ETag = "v1",
            string Modified = "Tue, 02 Jan 2024 01:23:45 GMT",
            string Extra = "");

        private readonly byte[] _data;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly ConcurrentBag<Task> _clients = [];

        public TestLinkHttpServer(byte[] data)
        {
            _data = data;
            for (var port = 20299; ; port--)
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    _listener.Start();
                    Url = $"http://127.0.0.1:{port}";
                    break;
                }
                catch (SocketException) when (port > 20260)
                {
                    _listener.Stop();
                }
            }

            _loop = AcceptLoopAsync(_stop.Token);
        }

        public string Url { get; }

        public Func<Request, Reply> Answer { get; set; } = _ => new Reply();

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _clients.Add(HandleClientAsync(client, ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    if (await reader.ReadLineAsync(ct) is not { } reqLine)
                    {
                        return;
                    }

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 } h)
                    {
                        var idx = h.IndexOf(':');
                        if (idx > 0)
                        {
                            headers[h[..idx].Trim()] = h[(idx + 1)..].Trim();
                        }
                    }

                    long? start = null;
                    long? last = null;
                    if (headers.TryGetValue("Range", out var rangeText) && RangeHeaderValue.TryParse(rangeText, out var parsed) && parsed.Ranges.FirstOrDefault() is { } r)
                    {
                        start = r.From;
                        last = r.To;
                    }

                    var path = reqLine.Split(' ')[1];
                    var reply = Answer(new Request(path, start, last, headers));
                    await SendReplyAsync(stream, start ?? 0, last ?? (_data.LongLength - 1), reply, ct);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                }
            }
        }

        private async Task SendReplyAsync(NetworkStream stream, long reqStart, long reqLast, Reply reply, CancellationToken ct)
        {
            var size = _data.LongLength;
            var start = reply.Status == 206 ? reqStart : 0;
            var end = reply.Status == 206 ? Math.Min(reqLast + 1, size) : reply.Status == 200 ? size : 0;
            var pageBytes = reply.Page is null ? null : Encoding.UTF8.GetBytes(reply.Page);
            var length = pageBytes?.Length ?? Math.Max(0, end - start);

            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {reply.Status} Test\r\nConnection: close\r\nContent-Length: {length}\r\n");
            if (pageBytes is not null)
            {
                sb.Append("Content-Type: text/html; charset=UTF-8\r\n");
            }

            if (reply.Location is not null)
            {
                sb.Append("Location: ").Append(reply.Location).Append("\r\n");
            }

            if (reply.Status == 206)
            {
                sb.Append(CultureInfo.InvariantCulture, $"Content-Range: bytes {start}-{Math.Max(start, end - 1)}/{size}\r\n");
                sb.Append("ETag: \"").Append(reply.ETag).Append("\"\r\nLast-Modified: ").Append(reply.Modified).Append("\r\n");
            }

            sb.Append(reply.Extra).Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);

            if (pageBytes is not null)
            {
                await stream.WriteAsync(pageBytes, ct);
                return;
            }

            var sendEnd = Math.Min(end, start + (reply.DropAfter ?? length));
            for (var pos = start; pos < sendEnd;)
            {
                var take = (int)Math.Min(64 * 1024, sendEnd - pos);
                await stream.WriteAsync(_data.AsMemory((int)pos, take), ct);
                pos += take;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch
            {
            }

            await Task.WhenAll(_clients);
            _stop.Dispose();
        }
    }

    /// <summary>Cầu TCP giới hạn băng thông từng chiều (mô phỏng đường truyền song công 60 MB/s tới PS5) trong dải cổng 20260–20299.</summary>
    private sealed class ThrottledTcpProxy : IAsyncDisposable
    {
        private readonly int _targetPort;
        private readonly long _ratePerDirection;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly ConcurrentBag<Task> _sessions = [];

        public ThrottledTcpProxy(int targetPort, long bytesPerSecondPerDirection)
        {
            _targetPort = targetPort;
            _ratePerDirection = bytesPerSecondPerDirection;
            for (var port = 20279; ; port--)
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    _listener.Start();
                    Port = port;
                    break;
                }
                catch (SocketException) when (port > 20260)
                {
                    _listener.Stop();
                }
            }

            _loop = AcceptAsync(_stop.Token);
        }

        public int Port { get; }

        private async Task AcceptAsync(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _sessions.Add(RelayAsync(client, ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        private async Task RelayAsync(TcpClient incoming, CancellationToken ct)
        {
            using (incoming)
            using (var upstream = new TcpClient())
            {
                try
                {
                    incoming.NoDelay = true;
                    upstream.NoDelay = true;
                    await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, ct);
                    using var a = incoming.GetStream();
                    using var b = upstream.GetStream();

                    var up = PumpAsync(a, b, _ratePerDirection, ct);
                    var down = PumpAsync(b, a, _ratePerDirection, ct);
                    await Task.WhenAll(up, down);
                }
                catch
                {
                }
            }
        }

        private static async Task PumpAsync(NetworkStream src, NetworkStream dst, long rate, CancellationToken ct)
        {
            var buf = new byte[128 * 1024];
            var sw = Stopwatch.StartNew();
            long sent = 0;
            try
            {
                while (true)
                {
                    var n = await src.ReadAsync(buf, ct);
                    if (n == 0)
                    {
                        try
                        {
                            dst.Socket.Shutdown(SocketShutdown.Send);
                        }
                        catch
                        {
                        }

                        break;
                    }

                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    sent += n;
                    var expectedSeconds = (double)sent / rate;
                    var aheadMs = (expectedSeconds - sw.Elapsed.TotalSeconds) * 1000.0;
                    if (aheadMs >= 2.0)
                    {
                        await Task.Delay((int)aheadMs, ct);
                    }
                }
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch
            {
            }

            await Task.WhenAll(_sessions);
            _stop.Dispose();
        }
    }
}
