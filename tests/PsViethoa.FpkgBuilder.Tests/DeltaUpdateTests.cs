using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Services.Delta;
using Xunit;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Bản cập nhật PS5 bằng engine của ứng dụng: các cặp phiên bản nhỏ tự sinh, trên gói gốc của mọi engine, và chuỗi nhiều bản cập nhật. Máy có SDK Sony thì các bảng còn
/// được so với chính gói Sony tạo.
/// </summary>
public sealed class DeltaUpdateTests(DeltaUpdateTests.OldEngineBase oldEngineBase, ITestOutputHelper output) : IClassFixture<DeltaUpdateTests.OldEngineBase>, IDisposable
{
    /// <summary>Gói gốc do engine cũ (các bản 3.x) tạo từ <see cref="MakeSource"/>: mất chừng nửa phút nên cả lớp dùng chung một gói.</summary>
    public sealed class OldEngineBase : IAsyncLifetime
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "psviethoa-delta-old-" + Guid.NewGuid().ToString("N"));

        public string? Package { get; private set; }

        public async Task InitializeAsync()
        {
            if (CanBuild)
            {
                var request = Request(_folder, MakeSource(_folder, "game"), "base", "01.000.000", null);
                request.NativeEngine = NativeEngineMode.Off;
                request.UseSonySdk = false;
                request.FullVerify = false;
                Package = (await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None)).OutputPath;
            }
        }

        public Task DisposeAsync()
        {
            if (Directory.Exists(_folder))
            {
                Directory.Delete(_folder, true);
            }

            return Task.CompletedTask;
        }
    }

    private const string Passcode = "00000000000000000000000000000000";
    private const string ContentId = "EP9999-PPSA99998_00-PSVIETHOADELTA00";

    private static readonly DateTimeOffset Moment = new(2026, 12, 30, 1, 2, 3, 456, TimeSpan.Zero);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "psviethoa-delta-" + Guid.NewGuid().ToString("N"))).FullName;

    private static bool CanBuild => BuildEngine.KeysAvailable && FastNative.IsAvailable;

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

    // ===================== Các kiểu thay đổi =====================

    public static TheoryData<string, bool> Changes()
    {
        var data = new TheoryData<string, bool>();
        foreach (var change in new[] { "nothing", "byte-in-text", "byte-in-random", "small-file", "new-file", "removed", "renamed", "longer", "shorter", "module", "empty-file" })
        {
            data.Add(change, false);
            data.Add(change, true);
        }

        return data;
    }

    /// <summary>Mỗi kiểu thay đổi: máy ghép ra đúng bản mới, gói đi kèm bằng đúng bản ghép, và không tệp nào của người dùng bị đụng tới.</summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Update_AssemblesToTheNewVersion(string change, bool fromOldEngine)
    {
        if (!CanBuild)
        {
            return;
        }

        NativePackageBuilder.BuildTimeForTests.Value = Moment;
        var source = MakeSource("game");
        var basePackage = fromOldEngine ? CopyOldBase() : await BuildBase(source, "base");
        Change(source, change);
        var before = Snapshot(source, Path.GetDirectoryName(basePackage)!);

        var request = Request(source, "update", "01.001.000", basePackage);
        var (update, full) = await BuildUpdate(request);

        Assert.StartsWith(SonySdkBuilder.PatchPrefix, Path.GetFileName(update));
        Assert.EndsWith(SonySdkPatchReference.RemasteredSuffix, full);
        Assert.Equal(before, Snapshot(source, Path.GetDirectoryName(basePackage)!));
        Assert.Empty(Directory.EnumerateFileSystemEntries(request.TemporaryFolder));
        AssertAssembles(basePackage, [update], full);
        AssertContents(source, basePackage, [update]);
        if (change is "nothing" or "small-file" or "renamed")
        {
            Assert.True(NewData(update) < 1 << 20, $"{change}: {NewData(update)} new bytes");
        }
    }

    /// <summary>Ba lựa chọn của ô "Tạo": chỉ update, game kèm update, cả hai. Không tệp thừa nào ở lại.</summary>
    [Theory]
    [InlineData(SdkPatchOutput.UpdateOnly, true, false)]
    [InlineData(SdkPatchOutput.FullOnly, false, true)]
    [InlineData(SdkPatchOutput.Both, true, true)]
    public async Task Output_KeepsExactlyWhatWasAsked(SdkPatchOutput output, bool update, bool full)
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        Change(source, "byte-in-text");
        var request = Request(source, "out", "01.001.000", basePackage);
        request.SdkPatchOutput = output;
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);
        var names = Directory.EnumerateFileSystemEntries(request.OutputFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        List<string> expected = [];
        if (full)
        {
            expected.Add(SonySdkBuilder.CompanionFileName(ContentId, "01.001.000"));
        }

        if (update)
        {
            expected.Add(SonySdkBuilder.PackageFileName(ContentId, "01.001.000", patch: true));
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), names);
        Assert.Equal(Path.Combine(request.OutputFolder, update ? expected[^1] : expected[0]), outcome.OutputPath);
        Assert.Equal(new FileInfo(outcome.OutputPath).Length, outcome.Verification.Length);
    }

    // ===================== Nhiều bản cập nhật =====================

    /// <summary>
    /// Máy chỉ nhận bản cập nhật tạo từ đúng trạng thái đang cài: bản thứ hai và thứ ba được tạo từ gói gốc cộng các bản trước, đưa vào theo thứ tự nào cũng được.
    /// </summary>
    [Fact]
    public async Task Chain_EachUpdateStandsOnTheOneBefore()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        var updates = new List<string>();
        for (var step = 1; step <= 3; step++)
        {
            Change(source, step switch { 1 => "byte-in-text", 2 => "small-file", _ => "new-file" });
            var request = Request(source, "step" + step, $"01.00{step}.000", basePackage);
            request.InstalledUpdates = Enumerable.Reverse(updates).ToList();
            var (update, full) = await BuildUpdate(request);
            updates.Add(update);
            AssertAssembles(basePackage, updates, full);
            AssertContents(source, basePackage, updates);

            // Mục 0x40B là bảng so với trạng thái ngay trước, 0x40C là bảng so với gói gốc đầu tiên; mỗi trạng thái trước đây có một bảng trong relocinfoset.
            using var view = DeltaUpdateView.Open(update);
            var entries = DeltaCnt.ParseEntries(view.Container);
            Assert.Equal(view.TargetTable[..0x1000], entries.Single(entry => entry.Id == 0x40B).Data);
            Assert.Equal(view.OriginTable[..0x1000], entries.Single(entry => entry.Id == 0x40C).Data);
            Assert.Equal(step == 1, view.TargetTable.AsSpan().SequenceEqual(view.OriginTable));
            Assert.Equal((uint)step, BinaryPrimitives.ReadUInt32BigEndian(view.Container.AsSpan(0x8C)));
            Assert.Equal(step, DeltaRelocation.ReadSet(Supplement(view, "common/etc/relocinfoset.dat")).Count);
        }

        // Bản tạo thẳng từ gói gốc không được coi là hợp lệ trên máy đã có bản cập nhật.
        var (direct, _) = await BuildUpdate(Request(source, "direct", "01.004.000", basePackage));
        using var installed = DeltaReference.Open(basePackage, updates);
        Assert.False(DeltaVerifier.Verify(direct, installed, Passcode, false, 2, CancellationToken.None).IsValid);
        Assert.Throws<DeltaStackException>(() => DeltaReference.Open(basePackage, [updates[1]]));
    }

    /// <summary>Hai mục 0x40B / 0x40C tráo chỗ (lỗi có thật của bản thử đầu) phải bị phát hiện, và gói như vậy vẫn làm gốc được cho bản sau.</summary>
    [Fact]
    public async Task Verifier_FindsSwappedRelocationEntries()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        Change(source, "byte-in-text");
        var (first, _) = await BuildUpdate(Request(source, "one", "01.001.000", basePackage));
        Change(source, "small-file");
        var request = Request(source, "two", "01.002.000", basePackage);
        request.InstalledUpdates = [first];
        var (second, _) = await BuildUpdate(request);
        long tail;
        List<DeltaCntEntry> entries;
        byte[] cnt;
        using (var view = DeltaUpdateView.Open(second))
        {
            (tail, cnt) = (view.TailOffset, view.Container);
            entries = [.. DeltaCnt.ParseEntries(cnt)];
        }

        var table = BinaryPrimitives.ReadUInt32BigEndian(cnt.AsSpan(0x18));
        using (var stream = new FileStream(second, FileMode.Open, FileAccess.ReadWrite))
        {
            foreach (var (id, other) in new[] { (0x40Bu, 0x40Cu), (0x40Cu, 0x40Bu) })
            {
                var row = entries.FindIndex(entry => entry.Id == id);
                stream.Position = tail + BinaryPrimitives.ReadUInt32BigEndian(cnt.AsSpan((int)table + row * 32 + 16));
                stream.Write(entries.Single(entry => entry.Id == other).Data);
            }
        }

        using var state = DeltaReference.Open(basePackage, [first]);
        var result = DeltaVerifier.Verify(second, state, Passcode, false, 2, CancellationToken.None);
        Assert.Contains(result.Issues, issue => issue.Stage == "Relocation tables");
        using var next = DeltaReference.Open(basePackage, [first, second]);
        Assert.Equal(state.Image.Digest, next.Between.Single().Stamp.Digest);
    }

    // ===================== Thư mục update =====================

    /// <summary>Nguồn chỉ có tệp đổi: tệp còn lại lấy từ gói gốc, từ gói gốc cùng bản đã cài, hoặc từ thư mục game gốc.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UpdateFolder_TakesTheRestFromTheInstalledState(bool installed, bool fromFolder)
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        var version = "01.001.000";
        List<string> updates = [];
        if (installed)
        {
            Change(source, "new-file");
            var (first, _) = await BuildUpdate(Request(source, "one", version, basePackage));
            updates.Add(first);
            version = "01.002.000";
        }

        var folder = Path.Combine(_root, "only-changes");
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        var changed = Text(77, 40_000);
        File.WriteAllBytes(Path.Combine(folder, "data", "c_small.txt"), changed);
        var request = Request(folder, "merged", version, basePackage);
        request.SdkPatchExactSource = false;
        request.InstalledUpdates = updates;
        request.SdkPatchBaseFolder = fromFolder ? source : null;
        var (update, full) = await BuildUpdate(request);
        updates.Add(update);
        AssertAssembles(basePackage, updates, full);

        File.WriteAllBytes(Path.Combine(source, "data", "c_small.txt"), changed);
        AssertContents(source, basePackage, updates);
        using var view = DeltaUpdateView.Open(update);
        Assert.Single(DeltaCnt.ParseEntries(view.Container), entry => entry.Name.EndsWith("origin-param.json", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(request.TemporaryFolder));
    }

    /// <summary>
    /// "Tệp tôi bỏ vào thư mục update có nằm trong gói không": tạo xong thì ghép với gói gốc và so từng byte. Tệp đã sửa và tệp mới thì nói là đã vào, tệp giống hệt
    /// bản đang cài thì nói là không đổi gì, và ghép ra khác nguồn thì bị phát hiện.
    /// </summary>
    [Fact]
    public async Task UpdateFolder_IsComparedWithWhatTheUpdateGivesBack()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        var folder = Path.Combine(_root, "only-changes");
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        string changed = Path.Combine(folder, "data", "c_small.txt"), added = Path.Combine(folder, "data", "moi.bin"), empty = Path.Combine(folder, "data", "rong.bin");
        File.WriteAllBytes(changed, Text(77, 40_000));
        File.WriteAllBytes(added, Random(78, 9_500_000));
        File.WriteAllBytes(empty, []);
        var same = Directory.EnumerateFiles(Path.Combine(source, "data"), "*", SearchOption.AllDirectories).First(file => Path.GetFileName(file) != "c_small.txt" && new FileInfo(file).Length > 1000);
        var sameName = Path.GetRelativePath(source, same).Replace('\\', '/');
        var copy = Path.Combine(folder, sameName);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(same, copy);
        var request = Request(folder, "merged", "01.001.000", basePackage);
        request.SdkPatchExactSource = false;
        request.SdkPatchOutput = SdkPatchOutput.UpdateOnly;
        var log = new List<LogEntry>();
        var outcome = await new BuildEngine().BuildAsync(request, entry => { lock (log) { log.Add(entry); } }, null, CancellationToken.None);

        Assert.Equal(3, outcome.UpdatedFiles);
        var inside = Assert.Single(log, entry => entry.Level == LogLevel.Success && entry.Message.Contains("data/moi.bin", StringComparison.Ordinal));
        Assert.Contains("data/c_small.txt", inside.Message);
        Assert.DoesNotContain(sameName, inside.Message);
        Assert.Contains(log, entry => entry.Message.Contains(sameName + " (", StringComparison.Ordinal) && !entry.Message.Contains("data/moi.bin", StringComparison.Ordinal));

        // Tệp nguồn đổi sau khi tạo: ghép ra không còn giống nó nữa. Đổi một byte ở cuối tệp nhiều đoạn, và đổi cỡ.
        IReadOnlyList<UpdatedFile> Check(params string[] files) => UpdateFolderCheck.Run(basePackage, [], outcome.OutputPath, files.Select(file => (Path.GetRelativePath(folder, file), file)), Passcode, null, CancellationToken.None);
        Assert.All(Check(changed, added, empty, copy), file => Assert.True(file.Inside));
        using (var stream = File.Open(added, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Seek(-1, SeekOrigin.End);
            var last = stream.ReadByte();
            stream.Seek(-1, SeekOrigin.End);
            stream.WriteByte((byte)(last ^ 1));
        }

        File.AppendAllText(changed, "x");
        Assert.All(Check(changed, added), file => Assert.False(file.Inside));
    }

    /// <summary>
    /// Mở một bản update để giải nén thì app tự tìm gói gốc ở gần nó: nhận bằng dấu và mã băm trong ruột tệp, nên đổi tên cũng vẫn đúng, và không bao giờ lấy nhầm
    /// gói khác của cùng game.
    /// </summary>
    [Fact]
    public async Task BaseOfAnUpdate_IsFoundByWhatIsInTheFiles()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "game-pkg");
        Change(source, "new-file");
        var (first, whole) = await BuildUpdate(Request(source, "one-pkg", "01.001.000", basePackage));
        Change(source, "byte-in-random");
        var last = Request(source, "two-pkg", "01.002.000", basePackage);
        last.InstalledUpdates = [first];
        var (second, _) = await BuildUpdate(last);
        // Gói cùng game nhưng dựng từ nội dung khác: không phải gói gốc của hai bản update trên.
        var other = await BuildBase(source, "other-pkg");

        IReadOnlyList<string>? Find(string update) => UpdateBaseFinder.Find(update, UpdateBaseFinder.Near(update), CancellationToken.None);
        Assert.Equal([basePackage], Find(first));
        // Gói đầy đủ đi kèm của bản trước chính là trạng thái bản sau đứng trên: một tệp đó là đủ.
        Assert.Equal([whole], Find(second));
        AssertContents(source, whole, [second]);
        File.Delete(whole);
        Assert.Equal([basePackage, first], Find(second));
        AssertContents(source, basePackage, [.. Find(second)!.Skip(1), second]);

        // Đổi tên cả ba: bản update vẫn là bản update, gói gốc vẫn là gói gốc.
        string Rename(string file, string name)
        {
            var to = Path.Combine(Path.GetDirectoryName(file)!, name);
            File.Move(file, to);
            return to;
        }

        var renamedBase = Rename(basePackage, "UPDATE_ten nham.pkg");
        var renamedFirst = Rename(first, "goi goc.pkg");
        var renamedSecond = Rename(second, "a.pkg");
        Assert.Equal([renamedBase, renamedFirst], Find(renamedSecond));
        Assert.Equal(PackageContainerKind.Update, PackageInspector.Inspect(renamedFirst, Passcode, CancellationToken.None).Kind);
        Assert.NotEqual(PackageContainerKind.Update, PackageInspector.Inspect(renamedBase, Passcode, CancellationToken.None).Kind);

        // Thiếu một mắt thì không có câu trả lời, chứ không lấy tạm gói khác.
        File.Move(renamedFirst, Path.Combine(Path.GetDirectoryName(renamedFirst)!, "goi goc.bak"));
        Assert.Null(Find(renamedSecond));
        File.Delete(renamedBase);
        Assert.True(File.Exists(other));
        Assert.Null(Find(renamedSecond));
    }

    /// <summary>Tìm gói gốc không được đi vào thư mục nhà hay sang ổ khác: macOS hiện hộp hỏi quyền vào Desktop, Documents, và đó không phải chỗ của ứng dụng.</summary>
    [Fact]
    public void BaseOfAnUpdate_IsNeverLookedForInTheHomeFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal([home], UpdateBaseFinder.Near(Path.Combine(home, "UPDATE_x.pkg")));
        var downloads = Path.Combine(home, "Downloads");
        var near = UpdateBaseFinder.Near(Path.Combine(downloads, "UPDATE_x.pkg")).ToList();
        Assert.Equal(downloads, near[0]);
        Assert.All(near, folder => Assert.StartsWith(downloads, folder));
        if (!OperatingSystem.IsWindows())
        {
            var drive = UpdateBaseFinder.Near("/Volumes/USB-khong-co-that/UPDATE_x.pkg").ToList();
            Assert.Equal(["/Volumes/USB-khong-co-that"], drive);
        }

        // Thư mục thường thì vẫn nhìn sang hàng xóm: gói gốc hay nằm ở "Tên game-pkg" bên cạnh.
        var root = Directory.CreateDirectory(Path.Combine(_root, "near")).FullName;
        var sister = Directory.CreateDirectory(Path.Combine(root, "game-pkg")).FullName;
        Assert.Contains(sister, UpdateBaseFinder.Near(Path.Combine(root, "update-pkg", "UPDATE_x.pkg")));
    }

    // ===================== Từ chối =====================

    [Fact]
    public async Task Refuses_WhatThePs5WouldRefuse()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        await Refused(Request(source, "same", "01.000.000", basePackage), "01.000.000");

        var other = Request(source, "other", "01.001.000", basePackage);
        other.ContentId = ContentId[..^1] + "9";
        await Refused(other, ContentId);

        Change(source, "byte-in-text");
        var (first, companion) = await BuildUpdate(Request(source, "one", "01.001.000", basePackage));
        var stale = Request(source, "stale", "01.001.000", basePackage);
        stale.InstalledUpdates = [first];
        await Refused(stale, "01.001.000");
        await Refused(Request(source, "companion", "01.002.000", companion), Path.GetFileName(companion));

        // Tệp không phải bản cập nhật, hoặc bản cập nhật của gói gốc khác.
        var wrong = Request(source, "wrong", "01.002.000", basePackage);
        wrong.InstalledUpdates = [basePackage];
        await Refused(wrong, Path.GetFileName(basePackage));
        Change(source, "removed");
        var otherBase = await BuildBase(source, "other-base");
        var foreign = Request(source, "foreign", "01.002.000", otherBase);
        foreign.InstalledUpdates = [first];
        await Refused(foreign, Path.GetFileName(first));

        // Gói gốc có lớp ngoài mã hoá.
        var native = Request(source, "native", "01.000.000", null);
        native.NativeEngine = NativeEngineMode.Off;
        native.UseSonySdk = false;
        native.ImageMode = OuterImageMode.Native;
        var encrypted = await new BuildEngine().BuildAsync(native, _ => { }, null, CancellationToken.None);
        await Refused(Request(source, "encrypted", "01.001.000", encrypted.OutputPath), Path.GetFileName(encrypted.OutputPath));
    }

    /// <summary>Bản cập nhật đang được đọc nằm ngay trong thư mục xuất: không hỏi ghi đè, không đổi tên nó.</summary>
    [Fact]
    public async Task InstalledUpdateInTheOutputFolder_IsNeverTouched()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "out");
        Change(source, "byte-in-text");
        var one = Request(source, "out", "01.001.000", basePackage);
        one.SdkPatchOutput = SdkPatchOutput.UpdateOnly;
        var first = (await new BuildEngine().BuildAsync(one, _ => { }, null, CancellationToken.None)).OutputPath;
        var hash = Hash(first);
        Change(source, "small-file");
        var two = Request(source, "out", "01.002.000", basePackage);
        two.InstalledUpdates = [first];
        var asked = new List<string>();
        await new BuildEngine().BuildAsync(two, _ => { }, null, CancellationToken.None, null, existing =>
        {
            asked.AddRange(existing);
            return OutputConflictChoice.KeepExisting;
        });
        Assert.Empty(asked);
        Assert.Equal(hash, Hash(first));
    }

    // ===================== Kiểm tra và đọc =====================

    /// <summary>Một byte sai ở bất kỳ phần nào của tệp cập nhật đều phải bị phát hiện.</summary>
    [Fact]
    public async Task Verifier_FindsDamage()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        Change(source, "byte-in-text");
        var (update, _) = await BuildUpdate(Request(source, "update", "01.001.000", basePackage));
        using var reference = DeltaReference.Open(basePackage);
        Assert.True(DeltaVerifier.Verify(update, reference, Passcode, true, 2, CancellationToken.None).IsValid);
        long tail, container;
        using (var view = DeltaUpdateView.Open(update))
        {
            (tail, container) = (view.TailOffset, view.ContainerLength);
        }

        foreach (var position in new[] { 0x10030L, 2 * 0x10000 + 100, tail - 0x10000 + 0x20, tail + 0x44, tail + container / 2 })
        {
            var damaged = Path.Combine(_root, "damaged.pkg");
            File.Copy(update, damaged, true);
            using (var stream = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Position = position;
                var value = stream.ReadByte();
                stream.Position = position;
                stream.WriteByte((byte)(value ^ 1));
            }

            Assert.False(DeltaVerifier.Verify(damaged, reference, Passcode, true, 2, CancellationToken.None).IsValid, $"0x{position:X}");
        }

        using (var stream = new FileStream(update, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(stream.Length - 1);
        }

        Assert.False(DeltaVerifier.Verify(update, reference, Passcode, false, 2, CancellationToken.None).IsValid);
    }

    /// <summary>
    /// Kiểm tra đầy đủ một gói đầy đủ so nội dung với SHA3 của nguồn: gói có mọi digest đúng nhưng dữ liệu không phải của nguồn (ở đây: bảng SHA3 bị đổi một
    /// byte) thì trượt, kiểm tra nhanh thì không xem tới.
    /// </summary>
    [Fact]
    public async Task FullCheck_ComparesAFullPackageWithItsSource()
    {
        if (!CanBuild)
        {
            return;
        }

        var package = await BuildBase(MakeSource("game"), "base");
        var good = PackageVerifier.VerifyContents(package, Passcode, true, CancellationToken.None);
        Assert.True(good.IsValid, string.Join("; ", good.Issues));
        Assert.Contains(good.Checks, check => check.EndsWith("match the source.", StringComparison.Ordinal));
        Assert.Contains(good.Checks, check => check.Contains("CRC32C", StringComparison.Ordinal));

        long table;
        using (var image = DeltaPackageImage.Open(package))
        {
            var supplement = image.Read(image.SupplementOffset, (int)(image.Length - image.SupplementOffset));
            var hashes = DeltaReference.Open(package) is var reference ? reference.Meta18!["ihsh"]! : [];
            reference.Dispose();
            table = image.SupplementOffset + supplement.AsSpan().IndexOf(hashes.AsSpan(0, 96));
        }

        using (var stream = new FileStream(package, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = table + 48 + 8;
            var value = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(value ^ 1));
        }

        Assert.Contains(PackageVerifier.VerifyContents(package, Passcode, true, CancellationToken.None).Issues, issue => issue.Stage == "Game data");
    }

    /// <summary>Dữ liệu chèn vào giữa tệp lớn: phần phía sau dời chỗ và phải lấy lại từ gói gốc, kể cả khi tệp vừa đổi tên.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovedData_IsTakenFromTheBase(bool renamed)
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var old = Random(31, 6_000_000);
        var path = Path.Combine(source, "data", "archive.pak");
        File.WriteAllBytes(path, old);
        var basePackage = await BuildBase(source, "base");
        File.Delete(path);
        File.WriteAllBytes(renamed ? Path.Combine(source, "data", "archive2.pak") : path, [.. old[..1_000_000], .. Random(32, 777), .. old[1_000_000..4_000_000], .. old[4_100_000..]]);
        var (update, full) = await BuildUpdate(Request(source, "update", "01.001.000", basePackage));
        AssertAssembles(basePackage, [update], full);
        AssertContents(source, basePackage, [update]);
        Assert.True(NewData(update) < 1_700_000, $"{NewData(update)} new bytes");
    }

    /// <summary>
    /// Hai nửa của một tệp đổi chỗ cho nhau. Đo trên Publishing Tools: nó ghi lại khối cuối của tệp cũ khi khối đó không còn ở cuối tệp hay ở chỗ cũ; ứng dụng lấy
    /// lại được cả khối đó.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LastBlockOfAFile_MovesOnlyWhenAllowed(bool like)
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var path = Path.Combine(source, "data", "archive.pak");
        var old = Text(41, 6 * 262_144);
        File.WriteAllBytes(path, old);
        var basePackage = await BuildBase(source, "base");
        File.WriteAllBytes(path, [.. old[(3 * 262_144)..], .. old[..(3 * 262_144)]]);
        NativePackageBuilder.UpdateOptionsForTests.Value = like ? DeltaOptions.LikePublishingTools with { ReuseIncompressible = true } : new DeltaOptions();
        var (update, full) = await BuildUpdate(Request(source, "update", "01.001.000", basePackage));
        AssertAssembles(basePackage, [update], full);
        AssertContents(source, basePackage, [update]);
        using var image = DeltaPackageImage.Open(basePackage, [update]);
        using var view = DeltaUpdateView.Open(update);
        var fresh = image.Spans.Where(span => span.UncompressedLength == 262_144 && view.Table[1 + span.StoredOffset / DeltaPackageImage.Block] >= DeltaRelocation.FromUpdate).ToList();
        Assert.Equal(like, fresh.Exists(span => span.CompressedLength is > 50_000 and < 200_000));
    }

    /// <summary>Tệp cập nhật đứng một mình: tên, phiên bản, ảnh, danh sách tệp và phần kiểm tra không cần gói gốc.</summary>
    [Fact]
    public async Task UpdateFile_CanBeReadWithoutItsBase()
    {
        if (!CanBuild)
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base");
        Change(source, "new-file");
        var (update, _) = await BuildUpdate(Request(source, "update", "01.001.000", basePackage));

        var probed = PkgProbe.Read(update);
        Assert.Equal(("Delta test", "01.001.000", "01.000.000", PackageRole.Patch, ContentId), (probed.Title, probed.Version, probed.InstallsOver, probed.Role, probed.ContentId));
        Assert.NotNull(probed.Icon);

        var info = PackageInspector.Inspect(update, Passcode, CancellationToken.None);
        Assert.Equal((PackageContainerKind.Update, false, true), (info.Kind, info.CanExtract, info.CanList));
        Assert.Equal(("01.001.000", "01.000.000", "01.000.000"), (info.Params!.ContentVersion, info.Params.TargetContentVersion, info.Params.OriginContentVersion));
        Assert.NotNull(info.ExtractBlockedReason);

        using (var reader = PackageReader.Open(update, Passcode, null, CancellationToken.None))
        {
            Assert.Contains(reader.Entries, entry => entry.Path == "data/new.txt");
            Assert.Throws<DeltaBaseMissingException>(() => Unwrap(() => reader.ReadAllBytes(reader.Entries.Single(entry => entry.Path == "data/a_text.txt"))));
        }

        var alone = PackageVerifier.VerifyContents(update, Passcode, true, CancellationToken.None);
        Assert.True(alone.IsValid, string.Join("; ", alone.Issues));
        Assert.Equal("Update", PackageVerifier.Verify(update, OuterImageMode.PlaintextNoAuth, false, CancellationToken.None).ContainerType);

        static void Unwrap(Action action)
        {
            try
            {
                action();
            }
            catch (AggregateException ex)
            {
                throw ex.GetBaseException();
            }
        }
    }

    // ===================== So với Publishing Tools =====================

    /// <summary>
    /// Ba bản cập nhật liên tiếp do Publishing Tools tạo: đọc được, hợp lệ, và từ số liệu của chúng ta viết lại đúng từng byte cả năm bảng. Nó cũng nhận gói gốc
    /// cùng bản cập nhật của engine này làm gốc (đường của Windows).
    /// </summary>
    [Fact]
    public async Task SonyUpdates_ReadAndRewriteToTheSameBytes()
    {
        if (!CanBuild || SonyTool.Missing(output))
        {
            return;
        }

        var source = MakeSource("game");
        var basePackage = await BuildBase(source, "base", sony: true);
        List<string> updates = [];
        for (var step = 1; step <= 3; step++)
        {
            Change(source, step switch { 1 => "byte-in-text", 2 => "small-file", _ => "new-file" });
            var request = Request(source, "sony" + step, $"01.00{step}.000", basePackage);
            request.NativeEngine = NativeEngineMode.Off;
            request.InstalledUpdates = updates.ToList();
            var (update, _) = await BuildUpdate(request);
            Assert.Empty(Directory.EnumerateFileSystemEntries(request.TemporaryFolder));
            var info = PackageInspector.Inspect(update, Passcode, CancellationToken.None);
            Assert.Equal((PackageContainerKind.Update, $"01.00{step}.000", $"01.00{step - 1}.000"), (info.Kind, info.Params!.ContentVersion, info.Params.TargetContentVersion));
            Assert.True(PackageVerifier.VerifyContents(update, Passcode, true, CancellationToken.None).IsValid);

            using (var state = DeltaReference.Open(basePackage, updates))
            using (var view = DeltaUpdateView.Open(update))
            using (var next = DeltaReference.Open(basePackage, [.. updates, update]))
            {
                var result = DeltaVerifier.Verify(update, state, Passcode, true, 2, CancellationToken.None);
                Assert.True(result.IsValid, string.Join("; ", result.Issues));
                uint[] Follow(uint[] earlier) => view.Table.Select(value => value < DeltaRelocation.FromUpdate ? earlier[value] : DeltaRelocation.Hole).ToArray();
                var map = new DeltaRelocation.Map(
                    new(next.Image.PackedVersion, view.Table.Length, next.Image.Digest),
                    new(state.Origin.Version, state.Origin.Blocks, state.Origin.Digest),
                    new(state.Image.PackedVersion, state.Image.ImageBlocks, state.Image.Digest),
                    view.Table,
                    Follow(state.OriginBlocks),
                    step,
                    next.Image.InnerBlocks,
                    1 + view.Table.Count(value => value >= DeltaRelocation.FromUpdate), // tính cả khối LIH
                    state.Between.Select(item => item with { Table = Follow(item.Table) }).ToList());
                var origin = DeltaRelocation.BuildTable(DeltaRelocation.Kind.Origin, map);
                var target = DeltaRelocation.BuildTable(DeltaRelocation.Kind.Target, map);
                Assert.Equal(view.OriginTable, origin);
                Assert.Equal(view.TargetTable, target);
                Assert.Equal(Supplement(view, "common/update-relocinfo.dat"), DeltaRelocation.BuildTable(DeltaRelocation.Kind.Update, map));
                Assert.Equal(Supplement(view, "common/gathered-relocinfo.dat"), DeltaRelocation.BuildTable(DeltaRelocation.Kind.Gathered, map));
                Assert.Equal(Supplement(view, "common/etc/relocinfoset.dat"), DeltaRelocation.BuildSet(map, origin, target));
            }

            updates.Add(update);
        }

        // Gói gốc và bản cập nhật của engine này làm gốc cho Publishing Tools.
        var ours = await BuildBase(source, "ours");
        Change(source, "byte-in-random");
        var (first, _) = await BuildUpdate(Request(source, "ours1", "01.001.000", ours));
        Change(source, "longer");
        var last = Request(source, "ours2", "01.002.000", ours);
        last.NativeEngine = NativeEngineMode.Off;
        last.InstalledUpdates = [first];
        var (second, full) = await BuildUpdate(last);
        AssertAssembles(ours, [first, second], full);
        AssertContents(source, ours, [first, second]);
    }

    // ===================== Dựng dữ liệu =====================

    private string MakeSource(string name) => MakeSource(_root, name);

    private static string MakeSource(string root, string name)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        Directory.CreateDirectory(Path.Combine(folder, "data", "small"));
        Directory.CreateDirectory(Path.Combine(folder, "mount", "dlc0"));
        File.WriteAllText(Path.Combine(folder, "sce_sys", "param.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["contentId"] = ContentId,
            ["contentVersion"] = "01.000.000",
            ["masterVersion"] = "01.00",
            ["titleId"] = "PPSA99998",
            ["sdkVersion"] = "0x0450000000000000",
            ["requiredSystemSoftwareVersion"] = "0x0450000000000000",
            ["applicationCategoryType"] = 0,
            ["applicationDrmType"] = "standard",
            ["attribute"] = 0,
            ["attribute2"] = 0,
            ["attribute3"] = 0,
            ["localizedParameters"] = new Dictionary<string, object> { ["defaultLanguage"] = "en-US", ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Delta test" } },
        }));
        File.WriteAllBytes(Path.Combine(folder, "sce_sys", "keystone"), new byte[96]);
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.SteelBlue, 512, 512))
        {
            image.Write(Path.Combine(folder, "sce_sys", "icon0.png"), ImageMagick.MagickFormat.Png24);
        }

        var module = new byte[3 * 64 * 1024];
        Random(9, 2 * 64 * 1024).CopyTo(module, 0);
        new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(module, 0);
        File.WriteAllBytes(Path.Combine(folder, "eboot.bin"), module);
        var data = Path.Combine(folder, "data");
        File.WriteAllBytes(Path.Combine(data, "a_text.txt"), Text(1, 900_000));
        File.WriteAllBytes(Path.Combine(data, "b_random.bin"), Random(2, 700_000));
        File.WriteAllBytes(Path.Combine(data, "c_small.txt"), Text(3, 5_000));
        File.WriteAllBytes(Path.Combine(data, "d_text.txt"), Text(4, 1_500_000));
        File.WriteAllBytes(Path.Combine(data, "e_empty.bin"), []);
        File.WriteAllBytes(Path.Combine(data, "f_exact.bin"), Random(5, 65_536));
        File.WriteAllBytes(Path.Combine(data, "name with space.txt"), Text(6, 30_000));
        for (var i = 0; i < 40; i++)
        {
            File.WriteAllBytes(Path.Combine(data, "small", $"s{i:D2}.txt"), Text(100 + i, 300 + i * 97));
        }

        foreach (var table in new[] { "playgo-chunk.dat", "playgo-ficm.dat", "playgo-hash-table.dat" })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "playgo-multi", table), Path.Combine(folder, "sce_sys", table));
        }

        return folder;
    }

    private static void Change(string source, string change)
    {
        var data = Path.Combine(source, "data");
        switch (change)
        {
            case "byte-in-text": Flip(Path.Combine(data, "d_text.txt"), 700_000); break;
            case "byte-in-random": Flip(Path.Combine(data, "b_random.bin"), 300_000); break;
            case "small-file": Flip(Path.Combine(data, "c_small.txt"), 100); break;
            case "module": Flip(Path.Combine(source, "eboot.bin"), 70_000); break;
            case "new-file": File.WriteAllBytes(Path.Combine(data, "new.txt"), Text(20, 400_000)); break;
            case "removed": File.Delete(Path.Combine(data, "a_text.txt")); break;
            case "renamed": File.Move(Path.Combine(data, "b_random.bin"), Path.Combine(data, "y_random.bin")); break;
            case "longer": File.AppendAllText(Path.Combine(data, "a_text.txt"), new string('x', 300_000)); break;
            case "shorter": Cut(Path.Combine(data, "d_text.txt"), 600_000); break;
            case "empty-file": Cut(Path.Combine(data, "a_text.txt"), 0); break;
        }

        static void Flip(string path, int position)
        {
            var bytes = File.ReadAllBytes(path);
            bytes[position] ^= 1;
            File.WriteAllBytes(path, bytes);
        }

        static void Cut(string path, long length)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
            stream.SetLength(length);
        }
    }

    private static byte[] Random(int seed, int size)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] Text(int seed, int size)
    {
        var random = new Random(seed);
        var words = Enumerable.Range(0, 300).Select(_ => new string(Enumerable.Range(0, random.Next(3, 10)).Select(_ => (char)random.Next('a', 'q')).ToArray())).ToArray();
        var data = new byte[size];
        for (var at = 0; at < size;)
        {
            foreach (var letter in words[random.Next(words.Length)] + " ")
            {
                if (at < size)
                {
                    data[at++] = (byte)letter;
                }
            }
        }

        return data;
    }

    private string CopyOldBase()
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "base")).FullName, Path.GetFileName(oldEngineBase.Package!));
        File.Copy(oldEngineBase.Package!, path);
        return path;
    }

    private BuildRequest Request(string source, string output, string version, string? reference) => Request(_root, source, output, version, reference);

    private static BuildRequest Request(string root, string source, string output, string version, string? reference) => new()
    {
        NativeEngine = NativeEngineMode.Required,
        SourcePath = source,
        OutputFolder = Path.Combine(root, output),
        TemporaryFolder = Path.Combine(root, "tmp-" + output),
        ContentId = ContentId,
        Title = "Delta test",
        Version = version,
        SdkApplyPackageDetails = true,
        SdkReferencePackage = reference,
        SdkPatchExactSource = true,
        KrakenLevel = 4,
        SdkCompressionLevel = 4,
        Threads = 2,
        FullVerify = true,
        PreventSleep = false,
    };

    private async Task<string> BuildBase(string source, string output, bool sony = false)
    {
        var request = Request(source, output, "01.000.000", null);
        if (sony)
        {
            request.NativeEngine = NativeEngineMode.Off;
        }

        return (await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None)).OutputPath;
    }

    private static async Task<(string Update, string Full)> BuildUpdate(BuildRequest request)
    {
        request.SdkPatchOutput = SdkPatchOutput.Both;
        var outcome = await new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None);
        var full = Path.Combine(request.OutputFolder, SonySdkBuilder.CompanionFileName(ContentId, request.Version));
        Assert.True(File.Exists(full));
        return (outcome.OutputPath, full);
    }

    private static async Task Refused(BuildRequest request, string mentions)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new BuildEngine().BuildAsync(request, _ => { }, null, CancellationToken.None));
        Assert.Contains(mentions, error.Message);
        Assert.False(Directory.Exists(request.OutputFolder) && Directory.EnumerateFiles(request.OutputFolder).Any());
    }

    /// <summary>Gói gốc + các bản cập nhật, ghép theo bảng của chúng, phải bằng gói đầy đủ đi kèm tới từng byte.</summary>
    private static void AssertAssembles(string basePackage, IReadOnlyList<string> updates, string full)
    {
        using var stack = DeltaPackageStack.Open(basePackage, updates);
        using var stream = stack.OpenStream();
        Assert.Equal(new FileInfo(full).Length, stream.Length);
        using var expected = File.OpenRead(full);
        Assert.Equal(SHA256.HashData(expected), SHA256.HashData(stream));
    }

    private static void AssertContents(string source, string basePackage, IReadOnlyList<string> updates)
    {
        using var reader = PackageReader.OpenInstalled(basePackage, updates, Passcode, null, CancellationToken.None);
        var packed = reader.Entries.Where(entry => !entry.IsDirectory && !entry.Path.StartsWith("sce_sys/", StringComparison.Ordinal) && !entry.Path.StartsWith("playgo-", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Path, entry => Convert.ToHexString(SHA256.HashData(reader.ReadAllBytes(entry))));
        var wanted = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(path => (Path: path, Name: Path.GetRelativePath(source, path).Replace('\\', '/')))
            .Where(file => !file.Name.StartsWith("sce_sys/", StringComparison.Ordinal))
            .ToDictionary(file => file.Name, file => Hash(file.Path));
        Assert.Equal(wanted.OrderBy(item => item.Key, StringComparer.Ordinal), packed.OrderBy(item => item.Key, StringComparer.Ordinal));
        Assert.Contains(reader.Entries, entry => entry.IsDirectory && entry.Path.Trim('/') == "mount/dlc0");
    }

    private static long NewData(string update)
    {
        using var view = DeltaUpdateView.Open(update);
        return view.Table.Count(value => value >= DeltaRelocation.FromUpdate) * (long)DeltaPackageImage.Block;
    }

    private static byte[] Supplement(DeltaUpdateView view, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(view.ReadSupplement()), ZipArchiveMode.Read);
        using var stream = archive.GetEntry(name)!.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }

    private static List<(string, string, DateTime)> Snapshot(params string[] folders) => folders
        .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        .Order(StringComparer.Ordinal)
        .Select(path => (path, Hash(path), File.GetLastWriteTimeUtc(path)))
        .ToList();

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
