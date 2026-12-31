using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Kiểm thử toàn diện <see cref="ConsoleFiles"/> trên trình giả lập helper (dải cổng 19300–19344):
/// duyệt thư mục, liên kết tượng trưng, sao chép / di chuyển / xoá / phân quyền, hai ổ đĩa exFAT,
/// tìm kiếm, băm CRC32 + SHA256, tải lên / tải xuống nhiều kết nối, lọc tệp rác macOS, đổi tên an toàn cho Windows,
/// huỷ giữa chừng và tự nối lại sau khi mất kết nối ngắn.
/// </summary>
public sealed class ConsoleFilesTests
{
    [Fact]
    public void WindowsNames_KeepWholeEmojiAndAvoidDeviceStems()
    {
        Assert.Equal("a", HelperFtp.SanitizeWindowsSegment("a🐈", maxLength: 2));
        Assert.Equal("_con .txt", HelperFtp.SanitizeWindowsSegment("con .txt"));
    }

    [Fact]
    public async Task Download_AnotherWindowCreatesTargetDuringTransfer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var files = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: ((IPEndPoint)server.LocalEndpoint).Port));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var item = new ConsoleEntry("slot", "/data/slot", EntryKind.File, 3, null, 0, null, false);
            foreach (var conflict in new[] { ConflictChoice.Skip, ConflictChoice.KeepBoth })
            {
                var transfer = files.DownloadAsync([item], dir.FullName, conflict, null, timeout.Token);
                using var client = await server.AcceptTcpClientAsync(timeout.Token);
                using var reader = new StreamReader(client.GetStream());
                Assert.Equal("GET_BATCH\t1", await reader.ReadLineAsync(timeout.Token));
                Assert.Equal(item.Path, await reader.ReadLineAsync(timeout.Token));
                var target = Path.Combine(dir.FullName, "slot");
                File.WriteAllText(target, "old");
                await client.GetStream().WriteAsync("OK\nF\tpath=/data/slot\tsize=3\tmtime=1\nnewEND\n"u8.ToArray(), timeout.Token);
                var result = await transfer;
                Assert.Equal("old", File.ReadAllText(target));
                Assert.Empty(result.Failed);
                if (conflict == ConflictChoice.Skip)
                {
                    Assert.Equal((0L, 1L), (result.Files, result.Skipped));
                    File.Delete(target);
                }
                else
                {
                    Assert.Equal("new", File.ReadAllText(Path.Combine(dir.FullName, "slot (2)")));
                }
                Assert.Empty(dir.GetFiles("*.part"));
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task DownloadAsZip_RejectsLyingBatchSize()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var files = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: ((IPEndPoint)server.LocalEndpoint).Port));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var item = new ConsoleEntry("slot", "/data/slot", EntryKind.File, 3, null, 0, null, false);
            var zip = Path.Combine(dir.FullName, "lying.zip");
            var download = files.DownloadAsZipAsync([item], zip, compress: false, ct: timeout.Token);
            using var client = await server.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(client.GetStream());
            Assert.Equal("GET_BATCH\t1", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal(item.Path, await reader.ReadLineAsync(timeout.Token));
            await client.GetStream().WriteAsync("OK\nF\tpath=/data/slot\tsize=0\tmtime=1\nEND\n"u8.ToArray(), timeout.Token);

            await Assert.ThrowsAsync<InvalidDataException>(() => download);
            Assert.False(File.Exists(zip));
            Assert.Empty(Directory.GetFiles(dir.FullName, ".psvh-zip-*"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task DeleteJunk_ReportsPartialFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var helper = new HelperClient("127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port);
        var item = new JunkItem(JunkKind.Temporary, "/data/temp", 5, 2, "", "", null);
        var delete = helper.DeleteJunkAsync(item, timeout.Token);
        using (var client = await server.AcceptTcpClientAsync(timeout.Token))
        {
            using var reader = new StreamReader(client.GetStream());
            Assert.StartsWith("JUNK_DELETE\t", await reader.ReadLineAsync(timeout.Token));
            await client.GetStream().WriteAsync("OK\tfiles=1\tbytes=3\tfailed=1\n"u8.ToArray(), timeout.Token);
        }

        var error = await Assert.ThrowsAsync<IOException>(() => delete);
        Assert.Equal(Loc.F("Junk.DeleteFailed", item.Path), error.Message);
    }

    [Fact]
    public async Task Upload_CutBatchFailureDetailsCannotReportSuccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var files = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: ((IPEndPoint)server.LocalEndpoint).Port));
        var local = Path.GetTempFileName();
        try
        {
            var upload = files.UploadAsync([local], "/data", ConflictChoice.Replace, null, timeout.Token);
            using (var client = await server.AcceptTcpClientAsync(timeout.Token))
            {
                using var reader = new StreamReader(client.GetStream());
                Assert.StartsWith("PUT_BATCH\t", await reader.ReadLineAsync(timeout.Token));
                await client.GetStream().WriteAsync("OK\n"u8.ToArray(), timeout.Token);
                Assert.StartsWith("F\t", await reader.ReadLineAsync(timeout.Token));
                Assert.Equal("END", await reader.ReadLineAsync(timeout.Token));
                await client.GetStream().WriteAsync("OK\tfiles=0\tbytes=0\tskipped=0\tfailed=1\nFA"u8.ToArray(), timeout.Token);
            }

            await Assert.ThrowsAsync<InvalidDataException>(() => upload);
        }
        finally
        {
            File.Delete(local);
        }
    }

    [Fact]
    public async Task Transfer_SilentPeerTimesOutWithoutCancellingTheCaller()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(server.LocalEndpoint, timeout.Token);
        using var peer = await server.AcceptTcpClientAsync(timeout.Token);
        using var stream = new ConsoleFilesProtocol.TransferStream(socket, "127.0.0.1", TimeSpan.FromMilliseconds(80));
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(new byte[1], timeout.Token).AsTask());
        Assert.False(timeout.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_PartialTransferCleansUpBeforeReturning(bool upload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var files = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: ((IPEndPoint)server.LocalEndpoint).Port));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var local = Path.Combine(dir.FullName, "slot");
            var item = new ConsoleEntry("slot", "/data/slot", EntryKind.File, 1048576, null, 0, null, false);
            if (upload)
            {
                File.WriteAllBytes(local, new byte[item.Size]);
            }

            var transfer = upload
                ? files.UploadAsync([local], "/data", ConflictChoice.Replace, null, cancel.Token)
                : files.DownloadAsync([item], dir.FullName, ConflictChoice.Replace, null, cancel.Token);
            using var client = await server.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(client.GetStream());
            Assert.StartsWith(upload ? "PUT\t" : "GET\t", await reader.ReadLineAsync(timeout.Token));
            if (!upload)
            {
                await client.GetStream().WriteAsync("OK\tsize=1048576\tmtime=1\tsend=1048576\nstart"u8.ToArray(), timeout.Token);
                while (dir.GetFiles().Length == 0)
                {
                    await Task.Delay(10, timeout.Token);
                }
            }

            cancel.Cancel();
            if (upload)
            {
                var cleanup = server.AcceptTcpClientAsync(timeout.Token).AsTask();
                Assert.Same(cleanup, await Task.WhenAny(transfer, cleanup));
                using var cleaner = await cleanup;
                using var cleanupReader = new StreamReader(cleaner.GetStream());
                Assert.StartsWith("PUT_CLEAN\t/data/slot\t1048576\t", await cleanupReader.ReadLineAsync(timeout.Token));
                await cleaner.GetStream().WriteAsync("OK\n"u8.ToArray(), timeout.Token);
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer);
            Assert.Empty(dir.GetFiles("*.part"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task List_Stat_CreateFolder_Rename_AndSymlinks_WorkCorrectly()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        await files.CreateFolderAsync("/data/demo/nested/sub");
        await File.WriteAllBytesAsync(sim.HostPath("/data/demo/nested/hello.txt"), "xin chào"u8.ToArray());
        File.CreateSymbolicLink(sim.HostPath("/data/demo/nested/link_file"), "hello.txt");
        Directory.CreateSymbolicLink(sim.HostPath("/data/demo/nested/link_dir"), "sub");

        var entries = await files.ListAsync("/data/demo/nested");
        var byName = entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
        Assert.Equal(EntryKind.File, byName["hello.txt"].Kind);
        Assert.Equal(EntryKind.Folder, byName["sub"].Kind);
        Assert.Equal(EntryKind.Link, byName["link_file"].Kind);
        Assert.False(byName["link_file"].LinksToFolder);
        Assert.False(byName["link_file"].IsFolder);
        Assert.Equal("hello.txt", byName["link_file"].LinkTarget);
        Assert.Equal(EntryKind.Link, byName["link_dir"].Kind);
        Assert.True(byName["link_dir"].LinksToFolder);
        Assert.True(byName["link_dir"].IsFolder);

        var st = await files.StatAsync("/data/demo/nested/hello.txt");
        Assert.NotNull(st);
        Assert.Equal(Encoding.UTF8.GetByteCount("xin chào"), st.Size);
        Assert.Null(await files.StatAsync("/data/demo/nested/does-not-exist.txt"));

        await files.RenameAsync("/data/demo/nested/hello.txt", "chào bạn.txt");
        Assert.NotNull(await files.StatAsync("/data/demo/nested/chào bạn.txt"));
        Assert.Null(await files.StatAsync("/data/demo/nested/hello.txt"));

        // Đổi tên đè lên mục đã có hoặc tên sai bị từ chối.
        await File.WriteAllBytesAsync(sim.HostPath("/data/demo/nested/other.txt"), "x"u8.ToArray());
        var ex = await Assert.ThrowsAsync<HelperException>(() => files.RenameAsync("/data/demo/nested/chào bạn.txt", "other.txt"));
        Assert.Equal("exists", ex.Code);
        await Assert.ThrowsAsync<ArgumentException>(() => files.RenameAsync("/data/demo/nested/other.txt", "a/b"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.RenameAsync("/data/demo/nested/other.txt", ".."));
    }

    [Fact]
    public async Task Copy_Move_Delete_Chmod_Conflicts_TwoDrives_AndProtectedPaths()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string>
        {
            ["PSVH_USB_DEV"] = "1",
            ["PSVH_USB_EXFAT"] = "1",
        });
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        Directory.CreateDirectory(sim.HostPath("/data/ops/src/sub"));
        Directory.CreateDirectory(sim.HostPath("/data/ops/dst/sub"));
        await File.WriteAllTextAsync(sim.HostPath("/data/ops/src/sub/a.txt"), "new-a");
        await File.WriteAllTextAsync(sim.HostPath("/data/ops/src/sub/b.txt"), "new-b");
        await File.WriteAllTextAsync(sim.HostPath("/data/ops/dst/sub/a.txt"), "old-a");
        File.CreateSymbolicLink(sim.HostPath("/data/ops/src/sub/sym"), "a.txt");

        // Skip: trộn thư mục, giữ a.txt cũ, chép b.txt mới.
        var skipRes = await files.CopyAsync(["/data/ops/src/sub"], "/data/ops/dst", ConflictChoice.Skip, null, CancellationToken.None);
        Assert.Empty(skipRes.Failed);
        Assert.Equal(1, skipRes.Skipped);
        Assert.Equal("old-a", await File.ReadAllTextAsync(sim.HostPath("/data/ops/dst/sub/a.txt")));
        Assert.Equal("new-b", await File.ReadAllTextAsync(sim.HostPath("/data/ops/dst/sub/b.txt")));

        // Replace: thay a.txt cũ.
        var repRes = await files.CopyAsync(["/data/ops/src/sub"], "/data/ops/dst", ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Empty(repRes.Failed);
        Assert.Equal("new-a", await File.ReadAllTextAsync(sim.HostPath("/data/ops/dst/sub/a.txt")));

        // KeepBoth: tạo sub (2).
        var keepRes = await files.CopyAsync(["/data/ops/src/sub"], "/data/ops/dst", ConflictChoice.KeepBoth, null, CancellationToken.None);
        Assert.Empty(keepRes.Failed);
        Assert.Equal("new-a", await File.ReadAllTextAsync(sim.HostPath("/data/ops/dst/sub (2)/a.txt")));

        // Chép vào chính nó ghi nhận lỗi thân thiện.
        var selfRes = await files.CopyAsync(["/data/ops/src"], "/data/ops/src/sub", ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Single(selfRes.Failed);

        // Chép và di chuyển sang ổ USB exFAT: bỏ qua lỗi chmod/symlink mà không báo hỏng (liên kết không chuyển được vẫn giữ nguyên ở nguồn).
        var usbMove = await files.MoveAsync(["/data/ops/dst/sub (2)"], "/mnt/usb0", ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Empty(usbMove.Failed);
        Assert.Equal(1, usbMove.Skipped);
        Assert.False(File.Exists(sim.HostPath("/data/ops/dst/sub (2)/a.txt")));
        Assert.False(File.Exists(sim.HostPath("/data/ops/dst/sub (2)/b.txt")));
        Assert.Equal("new-a", await File.ReadAllTextAsync(sim.HostPath("/mnt/usb0/sub (2)/a.txt")));

        // Di chuyển thư mục chỉ chứa tệp thường sang ổ USB exFAT: chép xong xoá sạch thư mục nguồn.
        Directory.CreateDirectory(sim.HostPath("/data/ops/plain_move"));
        await File.WriteAllTextAsync(sim.HostPath("/data/ops/plain_move/f.txt"), "moved-to-usb");
        var plainMove = await files.MoveAsync(["/data/ops/plain_move"], "/mnt/usb0", ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Empty(plainMove.Failed);
        Assert.False(Directory.Exists(sim.HostPath("/data/ops/plain_move")));
        Assert.Equal("moved-to-usb", await File.ReadAllTextAsync(sim.HostPath("/mnt/usb0/plain_move/f.txt")));

        // Phân quyền đệ quy.
        var chmodRes = await files.SetPermissionsAsync(["/data/ops/dst/sub"], 0x1ED /* 0755 */, recursive: true, null, CancellationToken.None);
        Assert.Empty(chmodRes.Failed);
        var stA = await files.StatAsync("/data/ops/dst/sub/a.txt");
        Assert.Equal(0x1ED, stA!.Mode);

        // Xoá liên kết không xoá tệp nó trỏ tới; xoá gốc ổ / thư mục hệ thống bị chặn.
        var delLink = await files.DeleteAsync(["/data/ops/src/sub/sym", "/mnt/usb0", "/system/priv/keep.bin"], null, CancellationToken.None);
        Assert.Equal(2, delLink.Failed.Count);
        Assert.False(File.Exists(sim.HostPath("/data/ops/src/sub/sym")));
        Assert.True(File.Exists(sim.HostPath("/data/ops/src/sub/a.txt")));
        Assert.True(File.Exists(sim.HostPath("/system/priv/keep.bin")));
    }

    [Fact]
    public async Task Search_Hash_Existing_AndReadHead_WorkEndToEnd()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        var blob = new byte[2 * 1024 * 1024 + 55];
        new Random(123).NextBytes(blob);
        Directory.CreateDirectory(sim.HostPath("/data/sh"));
        await File.WriteAllBytesAsync(sim.HostPath("/data/sh/Hades Việt Hoá.pkg"), blob);

        // Hash: khớp hoàn toàn CRC32 + SHA256 và có báo tiến độ.
        var hashProgress = new List<double>();
        var hashes = await files.HashAsync("/data/sh/Hades Việt Hoá.pkg", new SyncProgress<double>(p => hashProgress.Add(p)), CancellationToken.None);
        Assert.Equal(ComputeCrc32Hex(blob), hashes.Crc32);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant(), hashes.Sha256);
        Assert.Contains(1.0, hashProgress);

        // ReadHead: đọc đúng 256 byte đầu.
        var head = await files.ReadHeadAsync("/data/sh/Hades Việt Hoá.pkg", 256);
        Assert.Equal(blob[..256], head);

        // Search không phân biệt hoa thường cả tiếng Việt và tìm mọi ổ (root = null).
        var viHits = new List<ConsoleEntry>();
        await foreach (var e in files.SearchAsync("/data/sh", "việt hoá"))
        {
            viHits.Add(e);
        }

        Assert.Single(viHits);
        Assert.Equal("Hades Việt Hoá.pkg", viHits[0].Name);

        var allPkgs = new List<ConsoleEntry>();
        await foreach (var e in files.SearchAsync(null, "*.pkg"))
        {
            allPkgs.Add(e);
        }

        Assert.Contains(allPkgs, e => e.Name == "Old Game.pkg");
        Assert.Contains(allPkgs, e => e.Name == "Big.pkg");
        Assert.Contains(allPkgs, e => e.Name == "Hades Việt Hoá.pkg");

        // Existing: kiểm tra 1.000 tên trong một lượt gọi.
        var names = Enumerable.Range(0, 1000).Select(i => $"miss_{i}.bin").Append("Hades Việt Hoá.pkg").ToList();
        var existing = await files.ExistingAsync("/data/sh", names);
        Assert.Equal(["Hades Việt Hoá.pkg"], existing);
    }

    [Fact]
    public async Task Upload_FiltersMacOsJunk_PreservesLocalFiles_AndBatches1500SmallFiles()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        await files.CreateFolderAsync("/data/up");

        var localSrc = sim.CreateLocalDir("upload-src");
        var packDir = Path.Combine(localSrc, "Gói tiếng Việt");
        Directory.CreateDirectory(Path.Combine(packDir, "empty_sub"));
        Directory.CreateDirectory(Path.Combine(packDir, "many"));

        // Tệp rác macOS tuyệt đối không được tải lên.
        await File.WriteAllBytesAsync(Path.Combine(packDir, ".DS_Store"), "junk"u8.ToArray());
        await File.WriteAllBytesAsync(Path.Combine(packDir, "._hidden"), "junk"u8.ToArray());
        await File.WriteAllBytesAsync(Path.Combine(packDir, "many", "._x"), "junk"u8.ToArray());

        // Tệp 0 byte + tệp lớn 3 MiB + 1.500 tệp nhỏ.
        await File.WriteAllBytesAsync(Path.Combine(packDir, "zero.bin"), []);
        var largeData = new byte[3 * 1024 * 1024 + 17];
        new Random(99).NextBytes(largeData);
        var largeLocal = Path.Combine(packDir, "big.bin");
        await File.WriteAllBytesAsync(largeLocal, largeData);
        var localBeforeHash = SHA256.HashData(largeData);
        var localBeforeTime = File.GetLastWriteTimeUtc(largeLocal);

        for (var i = 0; i < 1500; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(packDir, "many", $"f{i:D4}.txt"), $"val-{i}");
        }

        var reports = new ConcurrentQueue<FileJobProgress>();
        var res = await files.UploadAsync([packDir], "/data/up", ConflictChoice.Replace, new SyncProgress<FileJobProgress>(p => reports.Enqueue(p)), CancellationToken.None);

        Assert.Empty(res.Failed);
        Assert.Equal(1502, res.Files);
        Assert.Equal(largeData.Length + Enumerable.Range(0, 1500).Sum(i => $"val-{i}".Length), res.Bytes);

        // Kiểm tra rác macOS không xuất hiện trên PS5.
        Assert.False(File.Exists(sim.HostPath("/data/up/Gói tiếng Việt/.DS_Store")));
        Assert.False(File.Exists(sim.HostPath("/data/up/Gói tiếng Việt/._hidden")));
        Assert.False(File.Exists(sim.HostPath("/data/up/Gói tiếng Việt/many/._x")));

        // Kiểm tra thư mục rỗng, tệp 0 byte, tệp lớn và tệp nhỏ đều nguyên vẹn.
        Assert.True(Directory.Exists(sim.HostPath("/data/up/Gói tiếng Việt/empty_sub")));
        Assert.Equal(0, new FileInfo(sim.HostPath("/data/up/Gói tiếng Việt/zero.bin")).Length);
        Assert.Equal(largeData, await File.ReadAllBytesAsync(sim.HostPath("/data/up/Gói tiếng Việt/big.bin")));
        Assert.Equal("val-1499", await File.ReadAllTextAsync(sim.HostPath("/data/up/Gói tiếng Việt/many/f1499.txt")));

        // Tệp cục bộ tuyệt đối không bị thay đổi.
        Assert.Equal(localBeforeHash, SHA256.HashData(await File.ReadAllBytesAsync(largeLocal)));
        Assert.Equal(localBeforeTime, File.GetLastWriteTimeUtc(largeLocal));

        // Tải lại cùng thư mục với KeepBoth → tạo "Gói tiếng Việt (2)".
        var keepRes = await files.UploadAsync([packDir], "/data/up", ConflictChoice.KeepBoth, null, CancellationToken.None);
        Assert.Empty(keepRes.Failed);
        Assert.True(Directory.Exists(sim.HostPath("/data/up/Gói tiếng Việt (2)/empty_sub")));
        Assert.NotEmpty(reports);
    }

    [Fact]
    public async Task Download_ReplacePreservesBothNamesAfterSanitizing()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        var destination = sim.CreateLocalDir("local");
        Directory.CreateDirectory(sim.HostPath("/data/pair"));
        File.WriteAllText(sim.HostPath("/data/pair/a:b"), "one");
        File.WriteAllText(sim.HostPath("/data/pair/a?b"), "two");
        var result = await files.DownloadAsync(await files.ListAsync("/data/pair"), destination, ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Equal(2, result.Files);
        Assert.Equal(new[] { "one", "two" }, Directory.GetFiles(destination).Select(File.ReadAllText).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Download_MapsWindowsUnsafeNames_AndRespectsConflictChoices()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        Directory.CreateDirectory(sim.HostPath("/data/dl/tree/sub"));
        await File.WriteAllTextAsync(sim.HostPath("/data/dl/tree/a?b*c.txt"), "unsafe-name");
        await File.WriteAllTextAsync(sim.HostPath("/data/dl/tree/CON.txt"), "reserved-name");
        await File.WriteAllTextAsync(sim.HostPath("/data/dl/tree/sub/Tiếng Việt.txt"), "vi-content");
        var big = new byte[2 * 1024 * 1024 + 9];
        new Random(77).NextBytes(big);
        await File.WriteAllBytesAsync(sim.HostPath("/data/dl/tree/big.bin"), big);
        File.CreateSymbolicLink(sim.HostPath("/data/dl/tree/sym_skip"), "big.bin");

        var localDest = sim.CreateLocalDir("download-dst");
        var rootEntry = await files.StatAsync("/data/dl/tree");
        Assert.NotNull(rootEntry);

        var res = await files.DownloadAsync([rootEntry], localDest, ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Empty(res.Failed);
        Assert.Equal(4, res.Files);
        Assert.Equal(1, res.Skipped); // bỏ qua sym_skip
        Assert.Equal("unsafe-name", await File.ReadAllTextAsync(Path.Combine(localDest, "tree", "a_b_c.txt")));
        Assert.Equal("reserved-name", await File.ReadAllTextAsync(Path.Combine(localDest, "tree", "_CON.txt")));
        Assert.Equal("vi-content", await File.ReadAllTextAsync(Path.Combine(localDest, "tree", "sub", "Tiếng Việt.txt")));
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(localDest, "tree", "big.bin")));

        // Skip: không ghi đè tệp cục bộ đã sửa.
        var viLocal = Path.Combine(localDest, "tree", "sub", "Tiếng Việt.txt");
        await File.WriteAllTextAsync(viLocal, "local-kept");
        var skipRes = await files.DownloadAsync([rootEntry], localDest, ConflictChoice.Skip, null, CancellationToken.None);
        Assert.Equal(0, skipRes.Files);
        Assert.Equal("local-kept", await File.ReadAllTextAsync(viLocal));

        // KeepBoth: tạo thư mục "tree (2)".
        var keepRes = await files.DownloadAsync([rootEntry], localDest, ConflictChoice.KeepBoth, null, CancellationToken.None);
        Assert.Equal(4, keepRes.Files);
        Assert.Equal("vi-content", await File.ReadAllTextAsync(Path.Combine(localDest, "tree (2)", "sub", "Tiếng Việt.txt")));
    }

    [Fact]
    public async Task Cancel_StopsConsoleCopyJob_AndLeavesExistingTargetIntact()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string>
        {
            ["PSVH_COPY_DELAY_MS"] = "120",
        });
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        Directory.CreateDirectory(sim.HostPath("/data/c_src"));
        Directory.CreateDirectory(sim.HostPath("/data/c_dst"));
        await File.WriteAllBytesAsync(sim.HostPath("/data/c_src/huge.bin"), new byte[6 * 1024 * 1024]);
        await File.WriteAllTextAsync(sim.HostPath("/data/c_dst/huge.bin"), "ORIGINAL");

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<FileJobProgress>(p =>
        {
            if (!p.Scanning && p.Bytes > 0)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            files.CopyAsync(["/data/c_src/huge.bin"], "/data/c_dst", ConflictChoice.Replace, progress, cts.Token));

        await Task.Delay(250);
        Assert.Equal("ORIGINAL", await File.ReadAllTextAsync(sim.HostPath("/data/c_dst/huge.bin")));
        Assert.Empty(Directory.GetFiles(sim.HostPath("/data/c_dst"), "*.psvh-cp.*"));
    }

    [Fact]
    public async Task Upload_AutoResumesAfterTransientHelperCrash()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string>
        {
            ["PSVH_DIE_AT"] = "put_mid",
        });
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        await files.CreateFolderAsync("/data/resume");
        var localDir = sim.CreateLocalDir("resume-src");
        var localFile = Path.Combine(localDir, "movie.bin");
        var data = new byte[4 * 1024 * 1024 + 321];
        new Random(555).NextBytes(data);
        await File.WriteAllBytesAsync(localFile, data);

        // Chờ tiến trình giả lập chết giữa chừng (do PSVH_DIE_AT=put_mid), rồi khởi động lại sau 300 ms để kiểm tra tự nối lại.
        var initialProc = sim.CurrentProcess!;
        var restartTask = Task.Run(async () =>
        {
            await initialProc.WaitForExitAsync();
            await Task.Delay(300);
            await sim.StartProcessAsync(env: null);
        });

        var res = await files.UploadAsync([localFile], "/data/resume", ConflictChoice.Replace, null, CancellationToken.None);
        await restartTask;

        Assert.Empty(res.Failed);
        Assert.Equal(1, res.Files);
        Assert.Equal(data, await File.ReadAllBytesAsync(sim.HostPath("/data/resume/movie.bin")));
    }

    [Fact]
    public async Task NoSpace_ThrowsLocalizedErrorWithMissingSize_InBothLanguages()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync(new Dictionary<string, string>
        {
            ["PSVH_USB_DEV"] = "1",
            ["PSVH_USB_FREE"] = "65536",
        });
        if (sim is null)
        {
            return;
        }

        var files = new ConsoleFiles(sim.Link);
        await File.WriteAllBytesAsync(sim.HostPath("/data/too_big.bin"), new byte[300_000]);

        var prevLang = Loc.Current.Language;
        try
        {
            Loc.Current.SetLanguage(Loc.Vietnamese);
            var viEx = await Assert.ThrowsAsync<IOException>(() =>
                files.CopyAsync(["/data/too_big.bin"], "/mnt/usb0", ConflictChoice.Replace, null, CancellationToken.None));
            Assert.Contains("cần thêm", viEx.Message, StringComparison.OrdinalIgnoreCase);

            Loc.Current.SetLanguage(Loc.English);
            var enEx = await Assert.ThrowsAsync<IOException>(() =>
                files.CopyAsync(["/data/too_big.bin"], "/mnt/usb0", ConflictChoice.Replace, null, CancellationToken.None));
            Assert.Contains("more needed", enEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Loc.Current.SetLanguage(prevLang);
        }
    }

    private static string ComputeCrc32Hex(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1u) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return (crc ^ 0xFFFFFFFFu).ToString("x8");
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
