using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Kiểm thử <see cref="SaveVault"/> trực tiếp trên bộ giả lập helper: sao lưu, khôi phục, hoàn tác khi lỗi,
/// đổi chủ sang người dùng thứ hai, xuất sạch dấu vết tài khoản, nhập tròn vòng và lọc tệp rác trong <see cref="SaveVault.List"/>.
/// </summary>
public sealed class SaveVaultTests
{
    [Fact]
    public async Task Backup_RequiresThePs4Key()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault"));
        var user = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(user.Id)).Single(s => s.TitleId == "CUSA00123");
        File.Delete(sim.HostPath(save.Path + "/GAME.bin"));
        await Assert.ThrowsAnyAsync<IOException>(() =>
            vault.BackupAsync(sim.Link, save, user, BackupReason.Manual, null, CancellationToken.None));
        Assert.Empty(vault.List());
    }

    [Fact]
    public async Task Restore_WhenRegisteringANewSlotFailsTheOldSlotIsStillListed()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault"));
        var user = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(user.Id)).Single(s => s.TitleId == "PPSA07777");
        await sim.Link.Client.SetSaveOwnerAsync(save.ImagePath("AUTOSAVE"), user.AccountId, user.Id);
        var backup = await vault.BackupAsync(sim.Link, save, user, BackupReason.Manual, null, CancellationToken.None);
        using (var zip = ZipFile.Open(backup.File, ZipArchiveMode.Update))
        {
            // Đổi tên mục trong ZIP nhưng không đổi tên bên trong ảnh, helper sẽ từ chối khi đặt chủ.
            var meta = zip.GetEntry("backup.json")!;
            string json;
            using (var reader = new StreamReader(meta.Open()))
            {
                json = reader.ReadToEnd();
            }

            meta.Delete();
            using (var writer = new StreamWriter(zip.CreateEntry("backup.json").Open()))
            {
                writer.Write(json.Replace("AUTOSAVE", "NEW_SLOT"));
            }

            var entry = zip.GetEntry("sdimg_AUTOSAVE")!;
            using (var source = entry.Open())
            using (var output = zip.CreateEntry("sdimg_NEW_SLOT").Open())
            {
                source.CopyTo(output);
            }
            entry.Delete();
        }

        await Assert.ThrowsAsync<IOException>(() => vault.RestoreAsync(sim.Link, backup, user, null, CancellationToken.None));
        Assert.True(File.Exists(sim.HostPath(save.ImagePath("AUTOSAVE"))));
        Assert.False(File.Exists(sim.HostPath(save.ImagePath("NEW_SLOT"))));
        Assert.Contains("PPSA07777/AUTOSAVE", sim.Savedata("1a2b3c4d", "SELECT title_id, dir_name FROM savedata"));
    }

    [Fact]
    public async Task Restore_IncompletePartsListCannotEraseAnExistingSlot()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault"));
        var user = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(user.Id)).Single(s => s.TitleId == "PPSA01234");
        var backup = await vault.BackupAsync(sim.Link, save, user, BackupReason.Manual, null, CancellationToken.None);
        using (var zip = ZipFile.Open(backup.File, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("backup.json")!;
            System.Text.Json.Nodes.JsonNode meta;
            using (var content = entry.Open())
            {
                meta = System.Text.Json.Nodes.JsonNode.Parse(content)!;
            }

            meta["files"]!.AsArray().RemoveAt(0);
            entry.Delete();
            using var stream = zip.CreateEntry("backup.json").Open();
            JsonSerializer.Serialize(stream, meta);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => vault.RestoreAsync(sim.Link, backup, user, null, CancellationToken.None));
        Assert.All(backup.Parts, p => Assert.True(File.Exists(sim.HostPath(save.ImagePath(p)))));
        Assert.Single(vault.List());
    }

    [Theory]
    [InlineData("PPSA07777", false)]
    [InlineData("PPSA01234", true)]
    public async Task Import_RefusesEmptyOrMismatchedExportBeforeTouchingTheSave(string titleId, bool withData)
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault"));
        var user = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(user.Id)).Single(s => s.TitleId == "PPSA07777");
        var path = Path.Combine(sim.ScratchDir, "slot.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            if (withData)
            {
                using var data = zip.CreateEntry("AUTOSAVE/save.bin").Open();
                data.WriteByte(42);
            }

            using var meta = zip.CreateEntry("export.json").Open();
            JsonSerializer.Serialize(meta, new { format = 1, titleId, platform = "Ps5", parts = new[] { "AUTOSAVE" } });
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => vault.ImportAsync(sim.Link, path, save, user, null, CancellationToken.None));
        Assert.Empty(vault.List());
    }

    [Fact]
    public async Task Backup_ChangeOnConsole_Restore_ProducesByteIdenticalFiles_AndSkipsSceBu()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vaultDir = sim.CreateSubDir("vault");
        var vault = new SaveVault(vaultDir);

        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var saves = await sim.Link.Client.SavesAsync(u1.Id);
        var target = saves.Single(s => s.TitleId == "PPSA01234" && s.Platform == SavePlatform.Ps5);

        var slot0Host = sim.HostPath(target.ImagePath("SLOT0"));
        var sdmemHost = sim.HostPath(target.ImagePath("sce_sdmemory"));
        var sceBuHost = sim.HostPath(target.Path + "/sdimg_sce_bu_SLOT0");

        var origSlot0 = await File.ReadAllBytesAsync(slot0Host);
        var origSdmem = await File.ReadAllBytesAsync(sdmemHost);
        var origSceBu = await File.ReadAllBytesAsync(sceBuHost);

        var reports = new List<CopyProgress>();
        var progress = new SyncProgress<CopyProgress>(p => reports.Add(p));

        var backup = await vault.BackupAsync(sim.Link, target, u1, BackupReason.Manual, progress, CancellationToken.None);

        Assert.True(File.Exists(backup.File));
        Assert.Equal("PPSA01234", backup.TitleId);
        Assert.Equal(u1.Id, backup.UserId);
        Assert.Equal(u1.AccountId, backup.AccountId);
        Assert.Equal(BackupReason.Manual, backup.Reason);
        Assert.Contains("SLOT0", backup.Parts);
        Assert.Contains("sce_sdmemory", backup.Parts);
        Assert.DoesNotContain(backup.Parts, p => p.StartsWith("sce_bu_", StringComparison.Ordinal));
        Assert.NotEmpty(reports);
        Assert.Equal(backup.Size, reports[^1].Bytes);

        // Kiểm tra cấu trúc .zip: không bao giờ chứa sdimg_sce_bu_*, có backup.json đủ trường và SHA-256.
        using (var zip = ZipFile.OpenRead(backup.File))
        {
            Assert.NotNull(zip.GetEntry("backup.json"));
            Assert.NotNull(zip.GetEntry("sdimg_SLOT0"));
            Assert.NotNull(zip.GetEntry("sdimg_sce_sdmemory"));
            Assert.Null(zip.GetEntry("sdimg_sce_bu_SLOT0"));
        }

        // Kiểm tra tên tệp hợp lệ trên Windows (kể cả game có dấu ':' trong tên).
        var colonGame = saves.Single(s => s.TitleId == "PPSA07777");
        var colonBackup = await vault.BackupAsync(sim.Link, colonGame, u1, BackupReason.Manual, null, CancellationToken.None);
        var relPath = Path.GetRelativePath(vaultDir, colonBackup.File);
        Assert.DoesNotContain(relPath, c => "<>:\"|?*".Contains(c));

        // Sửa nội dung trên máy và thêm một phần thừa để kiểm tra khôi phục đưa về đúng tập phần của bản sao lưu.
        var tampered = (byte[])origSlot0.Clone();
        tampered[0x1010] ^= 0xFF;
        await File.WriteAllBytesAsync(slot0Host, tampered);
        var extraPartHost = sim.HostPath(target.Path + "/sdimg_EXTRA");
        await File.WriteAllBytesAsync(extraPartHost, origSlot0);
        // Sửa nhẹ sdimg_sce_bu_SLOT0 để chắc chắn khôi phục không chạm tới nó.
        var modifiedSceBu = (byte[])origSceBu.Clone();
        modifiedSceBu[16] = 0xAB;
        await File.WriteAllBytesAsync(sceBuHost, modifiedSceBu);

        await vault.RestoreAsync(sim.Link, backup, u1, null, CancellationToken.None);

        Assert.Equal(origSlot0, await File.ReadAllBytesAsync(slot0Host));
        Assert.Equal(origSdmem, await File.ReadAllBytesAsync(sdmemHost));
        Assert.False(File.Exists(extraPartHost));
        Assert.Equal(modifiedSceBu, await File.ReadAllBytesAsync(sceBuHost));

        // Trước khi khôi phục phải tạo bản sao lưu tự động BeforeChange có chứa cả phần EXTRA trước khi xoá.
        var listed = vault.List();
        var autoBackup = listed.Single(b => b.TitleId == "PPSA01234" && b.Reason == BackupReason.BeforeChange);
        Assert.Contains("EXTRA", autoBackup.Parts);
    }

    [Fact]
    public async Task Ps4Save_BackupAndRestore_PreservesImageAndKeyBin()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-ps4"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var saves = await sim.Link.Client.SavesAsync(u1.Id);
        var ps4Save = saves.Single(s => s.TitleId == "CUSA00123" && s.Platform == SavePlatform.Ps4);

        var imgHost = sim.HostPath(ps4Save.ImagePath("GAME"));
        var keyHost = sim.HostPath(ps4Save.Path + "/GAME.bin");
        var origImg = await File.ReadAllBytesAsync(imgHost);
        var origKey = await File.ReadAllBytesAsync(keyHost);

        var backup = await vault.BackupAsync(sim.Link, ps4Save, u1, BackupReason.Manual, null, CancellationToken.None);
        using (var zip = ZipFile.OpenRead(backup.File))
        {
            Assert.NotNull(zip.GetEntry("sdimg_GAME"));
            Assert.NotNull(zip.GetEntry("GAME.bin"));
        }

        var mutatedKey = (byte[])origKey.Clone();
        mutatedKey[0] ^= 0x55;
        await File.WriteAllBytesAsync(keyHost, mutatedKey);

        await vault.RestoreAsync(sim.Link, backup, u1, null, CancellationToken.None);
        Assert.Equal(origImg, await File.ReadAllBytesAsync(imgHost));
        Assert.Equal(origKey, await File.ReadAllBytesAsync(keyHost));
    }

    [Fact]
    public async Task RunningGame_RefusedForRestoreAndImport()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-running"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var saves = await sim.Link.Client.SavesAsync(u1.Id);
        var ppsa = saves.Single(s => s.TitleId == "PPSA01234");
        var backup = await vault.BackupAsync(sim.Link, ppsa, u1, BackupReason.Manual, null, CancellationToken.None);
        var exportZip = Path.Combine(sim.CreateSubDir("exports"), "ppsa.zip");
        await vault.ExportAsync(sim.Link, ppsa, exportZip, null, CancellationToken.None);

        await sim.Link.Client.LaunchAsync("PPSA01234");
        try
        {
            var exRestore = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                vault.RestoreAsync(sim.Link, backup, u1, null, CancellationToken.None));
            Assert.Contains("PPSA01234", exRestore.Message);

            var exImport = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                vault.ImportAsync(sim.Link, exportZip, ppsa, u1, null, CancellationToken.None));
            Assert.Contains("PPSA01234", exImport.Message);
        }
        finally
        {
            await sim.Link.Client.CloseGameAsync();
        }
    }

    [Fact]
    public async Task FailureInTheMiddle_RemovesInboxAfterFirstPart_RestoresOldState()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-rollback"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var target = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA01234");

        // Tạo bản sao lưu A (nội dung gốc), rồi đổi nội dung trên máy sang trạng thái B.
        var backupA = await vault.BackupAsync(sim.Link, target, u1, BackupReason.Manual, null, CancellationToken.None);

        var slot0Host = sim.HostPath(target.ImagePath("SLOT0"));
        var sdmemHost = sim.HostPath(target.ImagePath("sce_sdmemory"));
        var stateBSlot0 = await File.ReadAllBytesAsync(slot0Host);
        var stateBSdmem = await File.ReadAllBytesAsync(sdmemHost);
        stateBSlot0[0x1018] ^= 0x33;
        stateBSdmem[0x1018] ^= 0x77;
        await File.WriteAllBytesAsync(slot0Host, stateBSlot0);
        await File.WriteAllBytesAsync(sdmemHost, stateBSdmem);

        // Khi tệp đầu (sdimg_SLOT0) đã vào chỗ và tiến độ chuyển sang tệp thứ hai (sdimg_sce_sdmemory), xoá thư mục inbox để gây lỗi giữa chừng.
        var inboxHost = sim.HostPath("/data/psviethoa/helper/inbox");
        var injected = false;
        var sabotage = new SyncProgress<CopyProgress>(p =>
        {
            if (!injected && p.File == "sdimg_sce_sdmemory")
            {
                injected = true;
                if (Directory.Exists(inboxHost))
                {
                    Directory.Delete(inboxHost, recursive: true);
                }
            }
        });

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            vault.RestoreAsync(sim.Link, backupA, u1, sabotage, CancellationToken.None));

        Assert.True(injected);
        // Lỗi phải báo rõ đã hoàn tác từ bản sao lưu tự động, và cả hai tệp trên máy phải về đúng trạng thái B.
        Assert.NotNull(ex.InnerException);
        Assert.Equal(stateBSlot0, await File.ReadAllBytesAsync(slot0Host));
        Assert.Equal(stateBSdmem, await File.ReadAllBytesAsync(sdmemHost));
    }

    [Fact]
    public async Task FailureInTheMiddle_SimulatorStopped_ReportsBackupLocation()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-kill"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var target = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA01234");
        var backup = await vault.BackupAsync(sim.Link, target, u1, BackupReason.Manual, null, CancellationToken.None);

        var killed = false;
        var sabotage = new SyncProgress<CopyProgress>(p =>
        {
            if (!killed && p.File == "sdimg_sce_sdmemory")
            {
                killed = true;
                sim.KillNow();
            }
        });

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            vault.RestoreAsync(sim.Link, backup, u1, sabotage, CancellationToken.None));

        Assert.True(killed);
        var autoBackup = vault.List().Single(b => b.Reason == BackupReason.BeforeChange);
        Assert.Contains(autoBackup.File, ex.Message);
    }

    [Fact]
    public async Task RestoreToSecondUser_AndCopyToUser_ChangesOwner()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-owner"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var u2Raw = users.Single(u => u.Id == 0x2b3c4d5e);

        // Kích hoạt mã tài khoản cho Player 2 để SAVE_OWNER set ghi được chủ mới.
        const ulong u2Account = 0x2222333344445555UL;
        await sim.Link.Client.SetAccountAsync(u2Raw.Id, u2Account);
        var u2 = u2Raw with { AccountId = u2Account };

        var u1Save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA01234");
        var backup = await vault.BackupAsync(sim.Link, u1Save, u1, BackupReason.Manual, null, CancellationToken.None);

        await vault.RestoreAsync(sim.Link, backup, u2, null, CancellationToken.None);

        var u2Slot0 = $"/user/home/{u2.IdHex}/savedata_prospero/PPSA01234/sdimg_SLOT0";
        var u2Sdmem = $"/user/home/{u2.IdHex}/savedata_prospero/PPSA01234/sdimg_sce_sdmemory";
        var ownerSlot0 = await sim.Link.Client.SaveOwnerAsync(u2Slot0);
        var ownerSdmem = await sim.Link.Client.SaveOwnerAsync(u2Sdmem);

        Assert.Equal(u2.Id, ownerSlot0.UserId);
        Assert.Equal(u2Account, ownerSlot0.AccountId);
        Assert.Equal(u2.Id, ownerSdmem.UserId);
        Assert.Equal(u2Account, ownerSdmem.AccountId);

        // Kiểm tra thêm CopyToUserAsync với game PPSA07777 sang Player 2.
        var u1Other = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA07777");
        await vault.CopyToUserAsync(sim.Link, u1Other, u1, u2, null, CancellationToken.None);
        var ownerOther = await sim.Link.Client.SaveOwnerAsync($"/user/home/{u2.IdHex}/savedata_prospero/PPSA07777/sdimg_AUTOSAVE");
        Assert.Equal(u2.Id, ownerOther.UserId);
        Assert.Equal(u2Account, ownerOther.AccountId);
    }

    /// <summary>Game tìm save theo savedata.db: save đã bị xoá trên máy rồi khôi phục thì phải có lại dòng của nó, kể cả khi vẫn là người dùng cũ.</summary>
    [Fact]
    public async Task Restore_AfterTheSaveWasDeletedOnTheConsole_ListsItAgain()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-deleted"));
        var u1 = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA04444");
        Assert.Equal("Harbor Lights", save.DisplayName);
        Assert.EndsWith("/PPSA04444/SAVEDATA0_icon0.png", save.IconPath);
        var backup = await vault.BackupAsync(sim.Link, save, u1, BackupReason.Manual, null, CancellationToken.None);

        Directory.Delete(sim.HostPath(save.Path), recursive: true);
        sim.Savedata("1a2b3c4d", "DELETE FROM savedata WHERE title_id='PPSA04444'");
        await vault.RestoreAsync(sim.Link, backup, u1, null, CancellationToken.None);

        Assert.Equal(["PPSA04444/SAVEDATA0", "PPSA04444/sce_sdmemory"], sim.Savedata("1a2b3c4d", "SELECT title_id, dir_name FROM savedata WHERE title_id='PPSA04444' ORDER BY dir_name"));
        var owner = await sim.Link.Client.SaveOwnerAsync(save.ImagePath("SAVEDATA0"));
        Assert.Equal((u1.Id, u1.AccountId), (owner.UserId, owner.AccountId));
    }

    /// <summary>Người dùng chưa kích hoạt: save của chính họ mang mã tài khoản 0, nên bản chép sang cũng vậy.</summary>
    [Fact]
    public async Task CopyToAUserWithoutAnAccount_WritesAccountZero()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-zero"));
        var users = await sim.Link.Client.UsersAsync();
        var (u1, u2) = (users.Single(u => u.Id == 0x1a2b3c4d), users.Single(u => u.Id == 0x2b3c4d5e));
        Assert.Equal(0UL, u2.AccountId);
        await vault.CopyToUserAsync(sim.Link, (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA07777"), u1, u2, null, CancellationToken.None);

        var owner = await sim.Link.Client.SaveOwnerAsync($"/user/home/{u2.IdHex}/savedata_prospero/PPSA07777/sdimg_AUTOSAVE");
        Assert.Equal((u2.Id, 0UL), (owner.UserId, owner.AccountId));
        Assert.Contains("PPSA07777/AUTOSAVE", sim.Savedata("2b3c4d5e", "SELECT title_id, dir_name FROM savedata"));
    }

    /// <summary>Save PS4 đi cùng khoá .bin và có danh sách riêng trên máy: xoá rồi khôi phục, và chép sang người dùng khác, đều như save PS5.</summary>
    [Fact]
    public async Task Ps4Save_ComesBackAfterDeletion_AndCanBeCopiedToAnotherUser()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-ps4"));
        var users = await sim.Link.Client.UsersAsync();
        var (u1, u2) = (users.Single(u => u.Id == 0x1a2b3c4d), users.Single(u => u.Id == 0x2b3c4d5e));
        var save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.Platform == SavePlatform.Ps4);
        var key = await File.ReadAllBytesAsync(sim.HostPath(save.Path + "/GAME.bin"));
        var backup = await vault.BackupAsync(sim.Link, save, u1, BackupReason.Manual, null, CancellationToken.None);

        Directory.Delete(sim.HostPath(save.Path), recursive: true);
        await vault.RestoreAsync(sim.Link, backup, u1, null, CancellationToken.None);
        Assert.Equal(key, await File.ReadAllBytesAsync(sim.HostPath(save.Path + "/GAME.bin")));
        Assert.Equal(["CUSA00123/GAME"], sim.Savedata("1a2b3c4d", "SELECT title_id, dir_name FROM savedata", ps4: true));

        await vault.CopyToUserAsync(sim.Link, save, u1, u2, null, CancellationToken.None);
        var copy = (await sim.Link.Client.SavesAsync(u2.Id)).Single(s => s.Platform == SavePlatform.Ps4);
        var owner = await sim.Link.Client.SaveOwnerAsync(copy.ImagePath("GAME"));
        Assert.Equal((u2.Id, 0UL), (owner.UserId, owner.AccountId));
        Assert.Equal(["CUSA00123/GAME"], sim.Savedata("2b3c4d5e", "SELECT title_id, dir_name FROM savedata", ps4: true));
    }

    /// <summary>Game ghi save đúng lúc đang chép: bản sao nửa cũ nửa mới không bao giờ được giữ.</summary>
    [Fact]
    public async Task Backup_TakenWhileTheGameSaves_IsTakenAgain()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var dir = sim.CreateSubDir("vault-busy");
        var vault = new SaveVault(dir);
        var u1 = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA07777");
        var image = sim.HostPath(save.ImagePath("AUTOSAVE"));
        var stamp = DateTime.UtcNow.AddHours(-1);
        void GameSaves() => File.SetLastWriteTimeUtc(image, stamp = stamp.AddSeconds(5));

        var once = false;
        var backup = await vault.BackupAsync(sim.Link, save, u1, BackupReason.Manual, new SyncProgress<CopyProgress>(_ =>
        {
            if (!once)
            {
                once = true;
                GameSaves();
            }
        }), CancellationToken.None);
        Assert.True(once);
        Assert.Equal([backup.File], Directory.GetFiles(dir, "*", SearchOption.AllDirectories));

        await Assert.ThrowsAnyAsync<IOException>(() => vault.BackupAsync(sim.Link, save, u1, BackupReason.Manual, new SyncProgress<CopyProgress>(_ => GameSaves()), CancellationToken.None));
        Assert.Equal([backup.File], Directory.GetFiles(dir, "*", SearchOption.AllDirectories));
    }

    /// <summary>Nhập save hỏng giữa chừng: save thật không bị ghi lần nào.</summary>
    [Fact]
    public async Task Import_Cancelled_LeavesTheRealSaveUntouched()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-import-cancel"));
        var u1 = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA07777");
        var zip = Path.Combine(sim.ScratchDir, "export.zip");
        await vault.ExportAsync(sim.Link, save, zip, null, CancellationToken.None);
        var image = sim.HostPath(save.ImagePath("AUTOSAVE"));
        var (before, inode) = (await File.ReadAllBytesAsync(image), File.GetLastWriteTimeUtc(image));

        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vault.ImportAsync(sim.Link, zip, save, u1, new SyncProgress<CopyProgress>(p =>
        {
            if (p.File.EndsWith("save.bin", StringComparison.Ordinal))
            {
                cancel.Cancel();
            }
        }), cancel.Token));

        Assert.Equal(before, await File.ReadAllBytesAsync(image));
        Assert.Equal(inode, File.GetLastWriteTimeUtc(image));
        Assert.Null(await sim.Link.Client.OpenedSaveAsync());
    }

    [Fact]
    public async Task Restore_WhenTargetHasNoFolderAndCannotCreate_SurfacesNoFolderMessage()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-nofolder"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var u2 = users.Single(u => u.Id == 0x2b3c4d5e) with { AccountId = 0x2222333344445555UL };
        await sim.Link.Client.SetAccountAsync(u2.Id, u2.AccountId);

        var u1Save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA07777");
        var backup = await vault.BackupAsync(sim.Link, u1Save, u1, BackupReason.Manual, null, CancellationToken.None);

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var u2SaveRoot = sim.HostPath($"/user/home/{u2.IdHex}/savedata_prospero");
        File.SetUnixFileMode(u2SaveRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        try
        {
            var ex = await Assert.ThrowsAsync<HelperException>(() =>
                vault.RestoreAsync(sim.Link, backup, u2, null, CancellationToken.None));
            Assert.Equal("no_folder", ex.Code);
        }
        finally
        {
            File.SetUnixFileMode(u2SaveRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
    }

    [Fact]
    public async Task Export_RemovesAccountIdUserIdAndUserMark_AndLeavesSaveClosed()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-export"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA01234");

        var zipPath = Path.Combine(sim.CreateSubDir("out"), "astro-export.zip");
        await vault.ExportAsync(sim.Link, save, zipPath, null, CancellationToken.None);

        Assert.Null(await sim.Link.Client.OpenedSaveAsync());
        Assert.True(File.Exists(zipPath));

        using var zip = ZipFile.OpenRead(zipPath);
        var metaEntry = zip.GetEntry("export.json");
        Assert.NotNull(metaEntry);
        var metaJson = new StreamReader(metaEntry!.Open(), Encoding.UTF8).ReadToEnd();
        // Không chứa mã tài khoản hay mã người dùng ở bất kỳ dạng nào trong export.json.
        Assert.DoesNotContain(u1.AccountHex, metaJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(u1.AccountId.ToString(), metaJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(u1.IdHex, metaJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("account", metaJson, StringComparison.OrdinalIgnoreCase);

        var sfoEntry = zip.GetEntry("SLOT0/sce_sys/param.sfo");
        Assert.NotNull(sfoEntry);
        using var ms = new MemoryStream();
        sfoEntry!.Open().CopyTo(ms);
        var sfoBytes = ms.ToArray();

        // Đọc các trường trong param.sfo đã xoá dấu vết: ACCOUNT_ID, PARAMS+4 (uid), PARAMS+8..40 (user mark) phải toàn 0.
        AssertSfoScrubbed(sfoBytes);
    }

    [Fact]
    public async Task ExportImportRoundTrip_ChangesContent_DeletesStaleFiles_KeepsOwnerAndKeystone()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-roundtrip"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var u2 = users.Single(u => u.Id == 0x2b3c4d5e);

        // Chèn thêm sce_sys/keystone và một tệp cũ vào save của Player 2 để kiểm tra keystone được giữ còn tệp thừa bị xoá.
        var u2Save = (await sim.Link.Client.SavesAsync(u2.Id)).Single(s => s.TitleId == "PPSA01234");
        var keystoneBytes = Encoding.UTF8.GetBytes("KEYSTONE-OWNER-SECRET-99");
        var openSeed = await sim.Link.Client.OpenSaveAsync(u2Save.ImagePath("SLOT0"), readOnly: false);
        using (var ftp = await sim.ConnectFtpAsync())
        {
            await ftp.WriteAllBytesAsync(openSeed.MountPath + "/sce_sys/keystone", keystoneBytes);
            await ftp.WriteAllBytesAsync(openSeed.MountPath + "/old-stale.dat", Encoding.UTF8.GetBytes("stale"));
        }

        await sim.Link.Client.CloseSaveAsync();

        var ownerBefore = await sim.Link.Client.SaveOwnerAsync(u2Save.ImagePath("SLOT0"));

        // Xuất save của U2 rồi sửa nội dung trong .zip xuất.
        var exportZip = Path.Combine(sim.CreateSubDir("export-rt"), "slot0.zip");
        await vault.ExportAsync(sim.Link, u2Save, exportZip, null, CancellationToken.None);

        var editedZip = Path.Combine(sim.CreateSubDir("export-rt"), "slot0-edited.zip");
        var newProgress = Encoding.UTF8.GetBytes("level=99\ncoins=12345\n");
        var extraNested = Encoding.UTF8.GetBytes("nested-content");
        using (var src = ZipFile.OpenRead(exportZip))
        using (var dst = ZipFile.Open(editedZip, ZipArchiveMode.Create))
        {
            foreach (var entry in src.Entries)
            {
                if (entry.FullName is "SLOT0/old-stale.dat" or "SLOT0/progress.dat")
                {
                    continue;
                }

                var copy = dst.CreateEntry(entry.FullName);
                using var s = entry.Open();
                using var d = copy.Open();
                s.CopyTo(d);
            }

            using (var s = dst.CreateEntry("SLOT0/progress.dat").Open())
            {
                s.Write(newProgress);
            }

            using (var s = dst.CreateEntry("SLOT0/nested/data.bin").Open())
            {
                s.Write(extraNested);
            }

            // Cố tình thay đổi keystone trong gói xuất: ImportAsync PHẢI bỏ qua và giữ keystone gốc trên máy.
            using (var s = dst.CreateEntry("SLOT0/sce_sys/keystone").Open())
            {
                s.Write(Encoding.UTF8.GetBytes("FAKE-KEYSTONE"));
            }
        }

        await vault.ImportAsync(sim.Link, editedZip, u2Save, u2, null, CancellationToken.None);
        Assert.Null(await sim.Link.Client.OpenedSaveAsync());

        // Chủ save không đổi.
        var ownerAfter = await sim.Link.Client.SaveOwnerAsync(u2Save.ImagePath("SLOT0"));
        Assert.Equal(ownerBefore.AccountId, ownerAfter.AccountId);
        Assert.Equal(ownerBefore.UserId, ownerAfter.UserId);

        // Kiểm tra nội dung giải mã thực tế sau khi nhập.
        var opened = await sim.Link.Client.OpenSaveAsync(u2Save.ImagePath("SLOT0"), readOnly: true);
        try
        {
            using var ftp = await sim.ConnectFtpAsync();
            Assert.Equal(newProgress, await ftp.ReadAllBytesAsync(opened.MountPath + "/progress.dat"));
            Assert.Equal(extraNested, await ftp.ReadAllBytesAsync(opened.MountPath + "/nested/data.bin"));
            Assert.Equal(keystoneBytes, await ftp.ReadAllBytesAsync(opened.MountPath + "/sce_sys/keystone"));
            var rootEntries = await ftp.ListAsync(opened.MountPath);
            Assert.DoesNotContain(rootEntries, e => e.Name == "old-stale.dat");
        }
        finally
        {
            await sim.Link.Client.CloseSaveAsync();
        }
    }

    [Fact]
    public async Task Import_MissingPart_AndPathTraversal_AndTooSmallSave_AreRejectedSafely()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vault = new SaveVault(sim.CreateSubDir("vault-import-guards"));
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var u2 = users.Single(u => u.Id == 0x2b3c4d5e);

        var u1Save = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA01234");
        var u2Save = (await sim.Link.Client.SavesAsync(u2.Id)).Single(s => s.TitleId == "PPSA01234");

        // 1. Gói xuất của U1 có 2 phần (SLOT0, sce_sdmemory); U2 chỉ có SLOT0 → phải từ chối và nêu rõ tên phần thiếu.
        var u1Export = Path.Combine(sim.CreateSubDir("imp-missing"), "u1.zip");
        await vault.ExportAsync(sim.Link, u1Save, u1Export, null, CancellationToken.None);
        var missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            vault.ImportAsync(sim.Link, u1Export, u2Save, u2, null, CancellationToken.None));
        Assert.Contains("sce_sdmemory", missingEx.Message);

        // 2. Chống path traversal trong .zip.
        var traversalZip = Path.Combine(sim.CreateSubDir("imp-traversal"), "bad.zip");
        using (var zip = ZipFile.Open(traversalZip, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("export.json").Open())
            {
                s.Write(Encoding.UTF8.GetBytes("{\"format\":1,\"titleId\":\"PPSA01234\",\"name\":\"Astro\",\"platform\":\"Ps5\",\"parts\":[\"SLOT0\"]}"));
            }

            using (var s = zip.CreateEntry("SLOT0/../../etc/evil").Open())
            {
                s.Write(Encoding.UTF8.GetBytes("evil"));
            }
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            vault.ImportAsync(sim.Link, traversalZip, u2Save, u2, null, CancellationToken.None));

        // 3. Nội dung lớn hơn sức chứa ảnh save (3 MiB) → từ chối, đóng save và đặt lại bản sao lưu tự động.
        var u2HostImg = sim.HostPath(u2Save.ImagePath("SLOT0"));
        var origBytes = await File.ReadAllBytesAsync(u2HostImg);

        var oversizedZip = Path.Combine(sim.CreateSubDir("imp-big"), "big.zip");
        using (var zip = ZipFile.Open(oversizedZip, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("export.json").Open())
            {
                s.Write(Encoding.UTF8.GetBytes("{\"format\":1,\"titleId\":\"PPSA01234\",\"name\":\"Astro\",\"platform\":\"Ps5\",\"parts\":[\"SLOT0\"]}"));
            }

            using (var s = zip.CreateEntry("SLOT0/huge.bin", CompressionLevel.Fastest).Open())
            {
                var chunk = new byte[1024 * 1024];
                for (var i = 0; i < 4; i++)
                {
                    s.Write(chunk);
                }
            }
        }

        await Assert.ThrowsAsync<IOException>(() =>
            vault.ImportAsync(sim.Link, oversizedZip, u2Save, u2, null, CancellationToken.None));
        Assert.Null(await sim.Link.Client.OpenedSaveAsync());
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(u2HostImg));
    }

    [Fact]
    public async Task CancelledBackupAndExport_LeaveNoTempFiles_AndCloseSave()
    {
        using var sim = await SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var vaultDir = sim.CreateSubDir("vault-cancel");
        var vault = new SaveVault(vaultDir);
        var users = await sim.Link.Client.UsersAsync();
        var u1 = users.Single(u => u.Id == 0x1a2b3c4d);
        var bigSave = (await sim.Link.Client.SavesAsync(u1.Id)).Single(s => s.TitleId == "PPSA07777");

        // Huỷ giữa lúc đang tải sao lưu.
        using (var cts = new CancellationTokenSource())
        {
            var progress = new SyncProgress<CopyProgress>(_ => cts.Cancel());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                vault.BackupAsync(sim.Link, bigSave, u1, BackupReason.Manual, progress, cts.Token));
        }

        Assert.Empty(vault.List());
        Assert.Empty(Directory.Exists(vaultDir) ? Directory.EnumerateFiles(vaultDir, "*", SearchOption.AllDirectories) : []);

        // Huỷ giữa lúc đang xuất: save đang mở phải được đóng và không còn tệp .zip/.tmp.
        var outDir = sim.CreateSubDir("export-cancel");
        var exportPath = Path.Combine(outDir, "cancelled.zip");
        using (var cts = new CancellationTokenSource())
        {
            var progress = new SyncProgress<CopyProgress>(_ => cts.Cancel());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                vault.ExportAsync(sim.Link, bigSave, exportPath, progress, cts.Token));
        }

        Assert.Null(await sim.Link.Client.OpenedSaveAsync());
        Assert.Empty(Directory.EnumerateFiles(outDir));
    }

    [Fact]
    public void List_ToleratesJunkFiles_AndStaysFastWithHundredsOfBackups()
    {
        var baseDir = Directory.Exists("/private/tmp") ? "/private/tmp" : Path.GetTempPath();
        var root = Path.Combine(baseDir, "psvh-list-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var vault = new SaveVault(root);
            var gameDir = Path.Combine(root, "PPSA01234 Astro Garden");
            Directory.CreateDirectory(gameDir);

            // Tạo đủ loại tệp rác: tệp văn bản, zip hỏng, zip lạ không có backup.json, tệp ._ của macOS, backup.json sai cấu trúc.
            File.WriteAllText(Path.Combine(gameDir, "notes.txt"), "not a zip");
            File.WriteAllBytes(Path.Combine(gameDir, "broken.zip"), [0x50, 0x4B, 0x03, 0x04, 0x00]);
            File.WriteAllBytes(Path.Combine(gameDir, "._2026-01-01 00-00-00 User.zip"), [0x00, 0x05, 0x16, 0x07]);

            using (var foreign = ZipFile.Open(Path.Combine(gameDir, "foreign.zip"), ZipArchiveMode.Create))
            {
                using var s = foreign.CreateEntry("hello.txt").Open();
                s.Write("hi"u8);
            }

            using (var badMeta = ZipFile.Open(Path.Combine(gameDir, "bad-meta.zip"), ZipArchiveMode.Create))
            {
                using var s = badMeta.CreateEntry("backup.json").Open();
                s.Write("{not json"u8);
            }

            // Tạo 250 bản sao lưu hợp lệ với dữ liệu giả lớn hơn để chứng minh List chỉ đọc backup.json.
            var dummyPayload = new byte[16 * 1024];
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 250; i++)
            {
                var created = start.AddMinutes(i);
                var zipPath = Path.Combine(gameDir, $"{created:yyyy-MM-dd HH-mm-ss} User{i:D3}.zip");
                using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                using (var payload = zip.CreateEntry("sdimg_SLOT0", CompressionLevel.NoCompression).Open())
                {
                    payload.Write(dummyPayload);
                }

                var manifest = new
                {
                    format = 1,
                    createdUtc = created,
                    reason = i % 5 == 0 ? "BeforeChange" : "Manual",
                    titleId = "PPSA01234",
                    name = "Astro Garden",
                    platform = "Ps5",
                    userId = 0x1a2b3c4du,
                    userName = "PSVIETHOA",
                    accountId = 0x4f1c0a77d2e6b913UL,
                    consoleHost = "127.0.0.1",
                    firmware = "10.20",
                    parts = new[] { "SLOT0" },
                    size = dummyPayload.Length,
                    files = new[] { new { name = "sdimg_SLOT0", size = dummyPayload.Length, sha256 = "00" } },
                };
                using (var meta = zip.CreateEntry("backup.json").Open())
                {
                    JsonSerializer.Serialize(meta, manifest);
                }
            }

            var sw = Stopwatch.StartNew();
            var list = vault.List();
            sw.Stop();

            Assert.Equal(250, list.Count);
            Assert.Equal(start.AddMinutes(249), list[0].CreatedUtc);
            Assert.Equal(start, list[^1].CreatedUtc);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"List took {sw.Elapsed.TotalMilliseconds:F0} ms");

            // Delete xoá đúng tệp đã chọn.
            var first = list[0];
            vault.Delete(first);
            Assert.False(File.Exists(first.File));
            Assert.Equal(249, vault.List().Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertSfoScrubbed(byte[] buf)
    {
        Assert.True(buf.Length >= 20);
        Assert.Equal(0, buf[0]);
        Assert.Equal((byte)'P', buf[1]);
        Assert.Equal((byte)'S', buf[2]);
        Assert.Equal((byte)'F', buf[3]);

        var keyOff = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8, 4));
        var dataOff = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12, 4));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));

        var sawAccount = false;
        var sawParams = false;

        for (uint i = 0; i < count; i++)
        {
            var e = 20 + (int)i * 16;
            var kRel = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(e, 2));
            var len = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(e + 4, 4));
            var vRel = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(e + 12, 4));

            var kPos = (int)keyOff + kRel;
            var nul = Array.IndexOf(buf, (byte)0, kPos);
            var key = Encoding.ASCII.GetString(buf, kPos, nul - kPos);
            var vPos = (int)dataOff + (int)vRel;

            if (key == "ACCOUNT_ID")
            {
                sawAccount = true;
                Assert.All(buf.AsSpan(vPos, (int)len).ToArray(), b => Assert.Equal(0, b));
            }
            else if (key == "USER_ID")
            {
                Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(vPos, 4)));
            }
            else if (key == "PARAMS")
            {
                sawParams = true;
                Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(vPos + 4, 4)));
                Assert.All(buf.AsSpan(vPos + 8, 32).ToArray(), b => Assert.Equal(0, b));
            }
        }

        Assert.True(sawAccount);
        Assert.True(sawParams);
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
