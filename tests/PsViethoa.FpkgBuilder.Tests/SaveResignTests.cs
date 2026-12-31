using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Saves;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Resign save (cơ chế PSVIETHOA STUDIO): đọc / sửa param.sfo của save PS4 (ACCOUNT_ID uint64) và PS5 (ACCOUNT_ID nhị phân, PARAMS),
/// nhận loại tệp, resign save đã giải mã ngay trên máy tính (thư mục, param.sfo, .zip), giải nén zip an toàn, và
/// resign save còn mã hoá qua helper trên máy giả. Mọi dữ liệu save đều tổng hợp.
/// </summary>
public sealed class SaveResignTests : IDisposable
{
    private const ulong OldAccount = 0x1111111111111111;
    private const ulong NewAccount = 0x1ab6ffd98ef91465;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-save-" + Guid.NewGuid().ToString("N"));

    public SaveResignTests()
    {
        Directory.CreateDirectory(_root);
        SaveResigner.BackupRoot = Path.Combine(_root, "backups");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private sealed record Field(string Key, ushort Format, byte[] Data, int Max);

    /// <summary>param.sfo của save: ACCOUNT_ID (PS4 0x0404 / PS5 0x0004), PARAMS, SAVEDATA_DIRECTORY, TITLE_ID.</summary>
    private static byte[] SaveSfoBytes(bool ps5, ulong account = OldAccount, string title = "CUSA00001", string dir = "SAVEDATA00")
    {
        var accountBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(accountBytes, account);
        var paramsData = new byte[1024];
        BinaryPrimitives.WriteUInt32LittleEndian(paramsData.AsSpan(4), 0x10000001);
        var fields = new List<Field>
        {
            new("ACCOUNT_ID", (ushort)(ps5 ? 0x0004 : 0x0404), accountBytes, 8),
            new("PARAMS", 0x0004, paramsData, 1024),
            new("SAVEDATA_DIRECTORY", 0x0204, Encoding.UTF8.GetBytes(dir + "\0"), 32),
            new("TITLE", 0x0204, Encoding.UTF8.GetBytes("Save tổng hợp\0"), 128),
            new("TITLE_ID", 0x0204, Encoding.UTF8.GetBytes(title + "\0"), 16),
        };
        var keyTable = 20 + fields.Count * 16;
        var keyBytes = fields.Sum(f => f.Key.Length + 1);
        var dataTable = (keyTable + keyBytes + 3) & ~3;
        var buffer = new byte[dataTable + fields.Sum(f => f.Max)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0x46535000);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), 0x0101);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), (uint)keyTable);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12), (uint)dataTable);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), (uint)fields.Count);
        int keyOffset = 0, dataOffset = 0;
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            var index = buffer.AsSpan(20 + 16 * i);
            BinaryPrimitives.WriteUInt16LittleEndian(index, (ushort)keyOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(index[2..], f.Format);
            BinaryPrimitives.WriteUInt32LittleEndian(index[4..], (uint)f.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(index[8..], (uint)f.Max);
            BinaryPrimitives.WriteUInt32LittleEndian(index[12..], (uint)dataOffset);
            Encoding.ASCII.GetBytes(f.Key).CopyTo(buffer, keyTable + keyOffset);
            f.Data.CopyTo(buffer, dataTable + dataOffset);
            keyOffset += f.Key.Length + 1;
            dataOffset += f.Max;
        }

        return buffer;
    }

    private string DecryptedSave(string name, bool ps5 = false)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "param.sfo"), SaveSfoBytes(ps5));
        File.WriteAllBytes(Path.Combine(folder, "game.dat"), Encoding.ASCII.GetBytes("payload"));
        return folder;
    }

    private static ulong? Account(string sfo)
    {
        var bytes = File.ReadAllBytes(sfo);
        return SaveSfo.ReadAccountId(bytes, SaveSfo.Parse(bytes));
    }

    private static ResignOptions Offline(string? title = null) => new(NewAccount, 0, null, false, title);

    // ── param.sfo ───────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("1ab6ffd98ef91465", 8, "1ab6ffd98ef91465")]
    [InlineData("0x1AB6FFD98EF91465", 8, "1ab6ffd98ef91465")]
    [InlineData(" 179A0CD8 ", 4, "179a0cd8")]
    [InlineData("179a0cd", 4, null)]
    [InlineData("zz9a0cd8", 4, null)]
    [InlineData("", 8, null)]
    public void NormalizeHex_AcceptsOnlyExactHex(string input, int bytes, string? expected) => Assert.Equal(expected, SaveResigner.NormalizeHex(input, bytes));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sfo_PatchesAccountIdForPs4AndPs5(bool ps5)
    {
        var buffer = SaveSfoBytes(ps5);
        var entries = SaveSfo.Parse(buffer);
        Assert.Equal(ps5, SaveSfo.IsPs5Format(buffer, entries));
        Assert.Equal(OldAccount, SaveSfo.ReadAccountId(buffer, entries));
        var length = buffer.Length;
        SaveSfo.PatchAccountId(buffer, entries, NewAccount);
        SaveSfo.PatchString(buffer, entries, "TITLE_ID", "PPSA12345");
        SaveSfo.PatchPs5UserId(buffer, entries, 0x179a0cd8);
        var again = SaveSfo.Parse(buffer);
        Assert.Equal(length, buffer.Length);
        Assert.Equal(NewAccount, SaveSfo.ReadAccountId(buffer, again));
        Assert.Equal("PPSA12345", SaveSfo.ReadString(buffer, again, "TITLE_ID"));
        Assert.Equal("SAVEDATA00", SaveSfo.ReadString(buffer, again, "SAVEDATA_DIRECTORY"));
        var param = SaveSfo.Find(again, "PARAMS")!;
        Assert.Equal(0x179a0cd8u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(param.DataOffset + 4)));
    }

    [Fact]
    public void Sfo_RejectsDamagedFilesAndTooLongStrings()
    {
        Assert.Throws<SfoException>(() => SaveSfo.Parse(new byte[10]));
        var wrongMagic = SaveSfoBytes(false);
        wrongMagic[0] = 0x7F;
        Assert.Throws<SfoException>(() => SaveSfo.Parse(wrongMagic));
        var overlap = SaveSfoBytes(false);
        BinaryPrimitives.WriteUInt32LittleEndian(overlap.AsSpan(8), 20);
        Assert.Throws<SfoException>(() => SaveSfo.Parse(overlap));
        var missingTerminator = SaveSfoBytes(false);
        var start = (int)BinaryPrimitives.ReadUInt32LittleEndian(missingTerminator.AsSpan(8));
        var end = (int)BinaryPrimitives.ReadUInt32LittleEndian(missingTerminator.AsSpan(12));
        missingTerminator.AsSpan(start, end - start).Fill((byte)'x');
        Assert.Throws<SfoException>(() => SaveSfo.Parse(missingTerminator));
        var buffer = SaveSfoBytes(false);
        Assert.Throws<SfoException>(() => SaveSfo.PatchString(buffer, SaveSfo.Parse(buffer), "TITLE_ID", new string('A', 40)));
        Assert.Throws<SfoException>(() => SaveSfo.PatchString(buffer, SaveSfo.Parse(buffer), "MISSING", "x"));
    }

    [Fact]
    public void ProcessPath_KeepsFirstBackupAndPatchesInPlace()
    {
        var folder = DecryptedSave("SAVEDATA00");
        var sfo = Path.Combine(folder, "sce_sys", "param.sfo");
        var original = File.ReadAllBytes(sfo);
        var log = new List<string>();
        Assert.True(SaveSfo.ProcessPath(folder, NewAccount, "CUSA99999", backup: true, log.Add));
        Assert.Equal(NewAccount, Account(sfo));
        Assert.Equal(original, File.ReadAllBytes(sfo + ".bak"));
        Assert.True(SaveSfo.ProcessPath(folder, OldAccount, null, backup: true, log.Add));
        Assert.Equal(original, File.ReadAllBytes(sfo + ".bak"));
        Assert.Contains(log, line => line.Contains("[OK]", StringComparison.Ordinal));
        Assert.False(SaveSfo.ProcessPath(Path.Combine(_root, "nothing"), NewAccount, null, true, log.Add));
    }

    // ── Nhận loại ───────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Classify_RecognizesEveryKind()
    {
        var folder = DecryptedSave("SAVEDATA00");
        var ps5 = Path.Combine(_root, "sdimg_SAVEDATA00");
        var image = new byte[0x2000];
        "pfsSKKey"u8.CopyTo(image.AsSpan(0x800));
        File.WriteAllBytes(ps5, image);
        var ps4Image = Path.Combine(_root, "sdimg_GAME00");
        var ps4Data = new byte[0x8000];
        ps4Data[0] = 1;
        File.WriteAllBytes(ps4Image, ps4Data);
        var key = Path.Combine(_root, "GAME00.bin");
        var keyData = new byte[0x60];
        "pfsSKKey"u8.CopyTo(keyData);
        File.WriteAllBytes(key, keyData);
        var zip = Path.Combine(_root, "save.zip");
        ZipFile.CreateFromDirectory(folder, zip);
        var other = Path.Combine(_root, "notes.txt");
        File.WriteAllText(other, "hi");

        Assert.Equal(SaveKind.Folder, SaveResigner.Classify(folder));
        Assert.Equal(SaveKind.ParamSfo, SaveResigner.Classify(Path.Combine(folder, "sce_sys", "param.sfo")));
        Assert.Equal(SaveKind.Ps5Encrypted, SaveResigner.Classify(ps5));
        Assert.Equal(SaveKind.Ps4Encrypted, SaveResigner.Classify(ps4Image));
        Assert.Equal(SaveKind.Ps4Key, SaveResigner.Classify(key));
        Assert.Equal(SaveKind.Zip, SaveResigner.Classify(zip));
        Assert.Equal(SaveKind.Other, SaveResigner.Classify(other));
        Assert.Equal(key, SaveResigner.FindPs4KeyForImage(ps4Image));

        Assert.True(SaveResigner.NeedsConsole(ps5, install: false));
        Assert.True(SaveResigner.NeedsConsole(ps4Image, install: false));
        Assert.False(SaveResigner.NeedsConsole(folder, install: false));
        Assert.False(SaveResigner.NeedsConsole(zip, install: false));
        Assert.True(SaveResigner.NeedsConsole(zip, install: true));
    }

    // ── Resign trên máy tính (không cần PS5) ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ProcessAny_DecryptedFolder_ResignsOffline()
    {
        var folder = DecryptedSave("SAVEDATA00");
        var log = new List<string>();
        var result = await SaveResigner.ProcessAnyAsync(folder, Offline("CUSA12345"), log.Add);
        Assert.Equal(new ResignCount(1, 0), result);
        var sfo = Path.Combine(folder, "sce_sys", "param.sfo");
        Assert.Equal(NewAccount, Account(sfo));
        var bytes = File.ReadAllBytes(sfo);
        Assert.Equal("CUSA12345", SaveSfo.ReadString(bytes, SaveSfo.Parse(bytes), "TITLE_ID"));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(folder, "game.dat")));
    }

    [Fact]
    public async Task ProcessAny_Stopped_FinishesTheCurrentSaveAndLeavesTheRestAlone()
    {
        string[] names = ["SAVEDATA00", "SAVEDATA01", "SAVEDATA02"];
        var original = SaveSfoBytes(false);
        foreach (var name in names)
        {
            DecryptedSave(Path.Combine("many", name));
        }

        var folder = Path.Combine(_root, "many");
        var files = names.Select(name => Path.Combine(folder, name, "sce_sys", "param.sfo")).ToList();
        using var stop = new CancellationTokenSource();
        var stopped = await Assert.ThrowsAsync<ResignStoppedException>(() => SaveResigner.ProcessAnyAsync(folder, Offline(), _ =>
        {
            if (files.Any(file => Account(file) == NewAccount))
            {
                stop.Cancel();
            }
        }, stop.Token));

        Assert.Equal(new ResignCount(1, 0), stopped.Done);
        // Đúng một save đã đổi chủ, trọn vẹn và còn bản gốc bên cạnh; hai save kia chưa ai chạm vào.
        var done = Assert.Single(files, file => Account(file) == NewAccount);
        Assert.Equal(original, File.ReadAllBytes(done + ".bak"));
        Assert.All(files.Where(file => file != done), file =>
        {
            Assert.Equal(original, File.ReadAllBytes(file));
            Assert.False(File.Exists(file + ".bak"));
        });
        Assert.Equal(new ResignCount(3, 0), await SaveResigner.ProcessAnyAsync(folder, Offline(), _ => { }));
        Assert.All(files, file => Assert.Equal(original, File.ReadAllBytes(file + ".bak")));
    }

    [Fact]
    public void Walk_IgnoresAppleDoubleAndDirectoryLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Directory.CreateDirectory(Path.Combine(_root, "input")).FullName;
        var other = DecryptedSave("other");
        File.WriteAllText(Path.Combine(folder, "._param.sfo"), "metadata");
        Directory.CreateSymbolicLink(Path.Combine(folder, "other"), other);
        Assert.Empty(SaveFiles.Walk(folder));
    }

    [Fact]
    public async Task ProcessAny_ZipWithAFileConflictDoesNotPublishPartialData()
    {
        var path = Path.Combine(_root, "collision.zip");
        var output = Path.Combine(_root, "collision_resigned.zip");
        File.WriteAllText(output, "old");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            zip.CreateEntry("data");
            zip.CreateEntry("data/slot");
            using var sfo = zip.CreateEntry("sce_sys/param.sfo").Open();
            sfo.Write(SaveSfoBytes(false));
        }

        Assert.Equal(new ResignCount(0, 1), await SaveResigner.ProcessAnyAsync(path, Offline(), _ => { }));
        Assert.Equal("old", File.ReadAllText(output));
    }

    [Fact]
    public async Task ProcessAny_CancelledBeforeOfflineJobDoesNotPatchSfo()
    {
        var folder = DecryptedSave("slot");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SaveResigner.ProcessAnyAsync(folder, Offline(), _ => { }, new CancellationToken(true)));
        Assert.Equal(OldAccount, Account(Path.Combine(folder, "sce_sys", "param.sfo")));
    }

    [Fact]
    public async Task ProcessAny_Zip_WritesResignedCopyAndKeepsSource()
    {
        var folder = DecryptedSave("SAVEDATA00");
        var zip = Path.Combine(_root, "save.zip");
        ZipFile.CreateFromDirectory(folder, zip);
        var before = File.ReadAllBytes(zip);
        var result = await SaveResigner.ProcessAnyAsync(zip, Offline(), _ => { });
        Assert.Equal(new ResignCount(1, 0), result);
        Assert.Equal(before, File.ReadAllBytes(zip));
        var resigned = Path.Combine(_root, "save_resigned.zip");
        Assert.True(File.Exists(resigned));
        using var archive = ZipFile.OpenRead(resigned);
        var entry = archive.Entries.Single(e => e.FullName.EndsWith("param.sfo", StringComparison.Ordinal));
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var sfo = memory.ToArray();
        Assert.Equal(NewAccount, SaveSfo.ReadAccountId(sfo, SaveSfo.Parse(sfo)));
    }

    [Fact]
    public async Task ProcessAny_MixedZip_PublishesPlainSaveBesideEncryptedResult()
    {
        using var sim = await Ps5.SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var source = CopyConsoleSaves(sim);
        var plain = DecryptedSave("zip-plain");
        var zip = Path.Combine(_root, "mixed.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(Path.Combine(source, "sdimg_AUTOSAVE"), "encrypted/sdimg_AUTOSAVE");
            foreach (var file in Directory.EnumerateFiles(plain, "*", SearchOption.AllDirectories))
            {
                archive.CreateEntryFromFile(file, Path.Combine("plain", Path.GetRelativePath(plain, file)).Replace(Path.DirectorySeparatorChar, '/'));
            }
        }

        var log = new List<string>();
        var result = await SaveResigner.ProcessAnyAsync(
            zip,
            new ResignOptions(NewAccount, 0x2b3c4d5e, sim.Link, false, null),
            log.Add);

        Assert.Equal(new ResignCount(2, 0), result);
        Assert.True(File.Exists(Path.Combine(_root, "sdimg_AUTOSAVE_resigned", "sdimg_AUTOSAVE")));
        var plainZip = Path.Combine(_root, "mixed_resigned.zip");
        Assert.True(File.Exists(plainZip));
        using var output = ZipFile.OpenRead(plainZip);
        var param = output.GetEntry("plain/sce_sys/param.sfo");
        Assert.NotNull(param);
        using var stream = param!.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        Assert.Equal(NewAccount, SaveSfo.ReadAccountId(memory.ToArray(), SaveSfo.Parse(memory.ToArray())));
        Assert.Equal("payload"u8.ToArray(), ReadEntryBytes(output.GetEntry("plain/game.dat")!));
    }

    [Fact]
    public async Task ProcessAny_ReportsUnknownAndMissingAndSkipsKeys()
    {
        var other = Path.Combine(_root, "notes.txt");
        File.WriteAllText(other, "hi");
        Assert.Equal(new ResignCount(0, 1), await SaveResigner.ProcessAnyAsync(other, Offline(), _ => { }));
        Assert.Equal(new ResignCount(0, 1), await SaveResigner.ProcessAnyAsync(Path.Combine(_root, "missing"), Offline(), _ => { }));
        var key = Path.Combine(_root, "GAME00.bin");
        var keyData = new byte[0x60];
        "pfsSKKey"u8.CopyTo(keyData);
        File.WriteAllBytes(key, keyData);
        Assert.Equal(new ResignCount(0, 0), await SaveResigner.ProcessAnyAsync(key, Offline(), _ => { }));
    }

    [Fact]
    public void SafeExtractZip_RefusesPathsOutsideTarget()
    {
        var zip = Path.Combine(_root, "evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("../escape.txt").Open()))
            {
                writer.Write("x");
            }

            using (var writer = new StreamWriter(archive.CreateEntry("save/ok.txt").Open()))
            {
                writer.Write("ok");
            }
        }

        var target = Path.Combine(_root, "out");
        Directory.CreateDirectory(target);
        Assert.True(SaveResigner.SafeExtractZip(zip, target));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(target, "save", "ok.txt")));
        File.WriteAllText(Path.Combine(_root, "broken.zip"), "not a zip");
        Assert.False(SaveResigner.SafeExtractZip(Path.Combine(_root, "broken.zip"), target));
    }

    // ── Save còn mã hoá và đưa lên PS5 (helper trên máy giả) ────────────────────────────────────────────────────────

    /// <summary>Save mã hoá lấy từ máy khác: PS5 mở và đổi chủ, tệp nguồn giữ nguyên, bản đã đổi chủ nằm cạnh nó.</summary>
    [Fact]
    public async Task Encrypted_WithoutInstall_WritesResignedCopiesBesideTheSource()
    {
        using var sim = await Ps5.SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var folder = CopyConsoleSaves(sim);
        var before = Directory.GetFiles(folder).ToDictionary(f => f, File.ReadAllBytes);
        var log = new List<string>();
        var result = await SaveResigner.ProcessAnyAsync(folder, new ResignOptions(NewAccount, 0x2b3c4d5e, sim.Link, false, null), log.Add);
        Assert.True(result == new ResignCount(2, 0), string.Join('\n', log));
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));

        var ps5 = Path.Combine(folder, "sdimg_AUTOSAVE_resigned", "sdimg_AUTOSAVE");
        var ps4 = Path.Combine(folder, "sdimg_GAME_resigned", "sdimg_GAME");
        Assert.True(SaveResigner.IsPs5Save(ps5));
        Assert.Equal(before[Path.Combine(folder, "GAME.bin")], File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(ps4)!, "GAME.bin")));
        foreach (var image in new[] { ps5, ps4 })
        {
            File.Copy(image, sim.HostPath(Core.Ps5.HelperPayload.Inbox + "/sdimg_check"), true);
            File.Copy(Path.Combine(folder, "GAME.bin"), sim.HostPath(Core.Ps5.HelperPayload.Inbox + "/check.bin"), true);
            var owner = await sim.Link.Client.SaveOwnerAsync(Core.Ps5.HelperPayload.Inbox + "/sdimg_check");
            Assert.Equal((NewAccount, 0x2b3c4d5eu), (owner.AccountId, owner.UserId));
        }

        Assert.DoesNotContain(Directory.GetFiles(sim.HostPath(Core.Ps5.HelperPayload.Inbox)), f => Path.GetFileName(f).Contains("rs", StringComparison.Ordinal));

        var previous = File.ReadAllBytes(ps4);
        var again = await SaveResigner.ProcessAnyAsync(folder, new ResignOptions(OldAccount, 0x1a2b3c4d, sim.Link, false, null), log.Add);
        Assert.Equal(new ResignCount(2, 0), again);
        Assert.Equal(previous, File.ReadAllBytes(ps4));
        Assert.True(File.Exists(Path.Combine(folder, "sdimg_GAME_resigned (2)", "GAME.bin")));
    }

    /// <summary>Đưa luôn lên máy: save cũ của người nhận được sao lưu, save mới có trong danh sách của máy.</summary>
    [Fact]
    public async Task Encrypted_WithInstall_LandsOnTheConsoleForTheChosenUser()
    {
        using var sim = await Ps5.SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var folder = CopyConsoleSaves(sim);
        var log = new List<string>();
        var options = new ResignOptions(NewAccount, 0x2b3c4d5e, sim.Link, true, null);
        Assert.True(await SaveResigner.ProcessAnyAsync(folder, options, log.Add) == new ResignCount(2, 0), string.Join('\n', log));
        var saves = await sim.Link.Client.SavesAsync(0x2b3c4d5e);
        foreach (var (title, part, ps4) in new[] { ("PPSA07777", "AUTOSAVE", false), ("CUSA00123", "GAME", true) })
        {
            var owner = await sim.Link.Client.SaveOwnerAsync(saves.Single(s => s.TitleId == title).ImagePath(part));
            Assert.Equal((NewAccount, 0x2b3c4d5eu), (owner.AccountId, owner.UserId));
            Assert.Contains($"{title}/{part}", sim.Savedata("2b3c4d5e", "SELECT title_id, dir_name FROM savedata", ps4));
        }

        Assert.False(Directory.Exists(SaveResigner.BackupRoot));
        Assert.Equal(new ResignCount(2, 0), await SaveResigner.ProcessAnyAsync(folder, options, log.Add));
        Assert.Equal(2, new Core.Ps5.SaveVault(SaveResigner.BackupRoot).List().Count);
    }

    /// <summary>Save đã giải mã: nội dung vào save cùng tên mà người nhận đã có; chưa có thì nói rõ phải làm gì.</summary>
    [Fact]
    public async Task Decrypted_WithInstall_GoesIntoTheExistingSave()
    {
        using var sim = await Ps5.SaveTestSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var user = (await sim.Link.Client.UsersAsync()).Single(u => u.Id == 0x1a2b3c4d);
        var target = (await sim.Link.Client.SavesAsync(user.Id)).Single(s => s.TitleId == "PPSA07777");
        var zip = Path.Combine(_root, "out.zip");
        await new Core.Ps5.SaveVault(Path.Combine(_root, "vault")).ExportAsync(sim.Link, target, zip, null, CancellationToken.None);
        var content = Path.Combine(_root, "content");
        ZipFile.ExtractToDirectory(zip, content);
        File.WriteAllText(Path.Combine(content, "AUTOSAVE", "added.dat"), "from outside");
        var log = new List<string>();
        var options = new ResignOptions(NewAccount, user.Id, sim.Link, true, null);
        Assert.True(await SaveResigner.ProcessAnyAsync(Path.Combine(content, "AUTOSAVE"), options, log.Add) == new ResignCount(1, 0), string.Join('\n', log));
        Assert.Contains("from outside", Encoding.ASCII.GetString(File.ReadAllBytes(sim.HostPath(target.ImagePath("AUTOSAVE")))));
        var owner = await sim.Link.Client.SaveOwnerAsync(target.ImagePath("AUTOSAVE"));
        Assert.Equal((user.AccountId, user.Id), (owner.AccountId, owner.UserId));

        log.Clear();
        Assert.Equal(new ResignCount(0, 1), await SaveResigner.ProcessAnyAsync(DecryptedSave("SAVEDATA00"), options, log.Add));
        Assert.Contains(log, l => l.Contains("SAVEDATA00", StringComparison.Ordinal));
        Assert.Equal(new ResignCount(0, 1), await SaveResigner.ProcessAnyAsync(Path.Combine(content, "AUTOSAVE"), options with { Console = null }, log.Add));
    }

    /// <summary>Một save PS5 và một save PS4 (kèm khoá) của người dùng thứ nhất, như người dùng chép từ một máy khác về máy tính.</summary>
    private string CopyConsoleSaves(Ps5.SaveTestSimulator sim)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "from-other-console")).FullName;
        foreach (var file in new[] { "savedata_prospero/PPSA07777/sdimg_AUTOSAVE", "savedata/CUSA00123/sdimg_GAME", "savedata/CUSA00123/GAME.bin" })
        {
            File.Copy(sim.HostPath("/user/home/1a2b3c4d/" + file), Path.Combine(folder, Path.GetFileName(file)));
        }

        return folder;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
