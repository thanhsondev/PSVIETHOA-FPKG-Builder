using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Các phép thử "chạy êm trên mọi nền tảng": chạy được trên macOS, Windows và Linux mà không cần SDK/Wine — chuỗi dịch đủ và khớp
/// tham số, bộ công cụ kèm theo đủ tệp, các dịch vụ phụ thuộc hệ điều hành không ném lỗi ở nơi chúng không áp dụng.
/// </summary>
public sealed class CrossPlatformTests
{
    private static Dictionary<string, string> LoadLanguage(string code)
    {
        var assembly = typeof(Loc).Assembly;
        using var stream = assembly.GetManifestResourceStream("PsViethoa.FpkgBuilder.Core.Localization." + code + ".json")
                           ?? throw new InvalidOperationException("missing localization resource " + code);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    [Fact]
    public void Localization_BothLanguagesHaveTheSameKeys()
    {
        var vi = LoadLanguage("vi");
        var en = LoadLanguage("en");
        Assert.Empty(vi.Keys.Except(en.Keys).Order());
        Assert.Empty(en.Keys.Except(vi.Keys).Order());
        Assert.All(vi, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key));
        Assert.All(en, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key));
    }

    [Fact]
    public void Localization_PlaceholdersMatchBetweenLanguages()
    {
        var vi = LoadLanguage("vi");
        var en = LoadLanguage("en");
        var placeholder = new Regex(@"\{(\d+)(?:[:,][^}]*)?\}");
        var mismatched = new List<string>();
        foreach (var (key, english) in en)
        {
            if (!vi.TryGetValue(key, out var vietnamese))
            {
                continue;
            }

            var a = placeholder.Matches(english).Select(m => m.Groups[1].Value).Distinct().Order().ToArray();
            var b = placeholder.Matches(vietnamese).Select(m => m.Groups[1].Value).Distinct().Order().ToArray();
            if (!a.SequenceEqual(b))
            {
                mismatched.Add(key);
            }
        }

        Assert.Empty(mismatched);
    }

    /// <summary>Chuỗi có tham số phải định dạng được (không thừa/thiếu ngoặc nhọn) ở cả hai ngôn ngữ.</summary>
    [Theory]
    [InlineData("vi")]
    [InlineData("en")]
    public void Localization_EveryStringIsAValidFormatString(string code)
    {
        var broken = new List<string>();
        var arguments = Enumerable.Range(0, 12).Select(i => (object)("arg" + i)).ToArray();
        foreach (var (key, value) in LoadLanguage(code))
        {
            if (!value.Contains('{'))
            {
                continue;
            }

            try
            {
                _ = string.Format(value, arguments);
            }
            catch (FormatException)
            {
                // Chuỗi chứa JSON/ngoặc nhọn thật (không phải chuỗi định dạng) chỉ hợp lệ khi không có {số}.
                if (Regex.IsMatch(value, @"\{\d+\}"))
                {
                    broken.Add(key);
                }
            }
        }

        Assert.Empty(broken);
    }

    /// <summary>Bộ công cụ kèm trong repo (libs/sony-sdk) phải đủ tệp sau mỗi lần cập nhật — thiếu một tệp là cả chế độ SDK hỏng trên mọi máy.</summary>
    [Fact]
    public void BundledToolkit_HasEveryFileTheAppNeeds()
    {
        var directory = SonySdkToolchain.FindToolchain();
        if (directory == null)
        {
            return;
        }

        var toolkit = SonySdkToolchain.ToolchainIn(Path.GetDirectoryName(directory)!) == directory ? Path.GetDirectoryName(directory)! : directory;
        foreach (var relative in new[]
                 {
                     "toolchain/prospero-pub-cmd.exe", "toolchain/libScePubTools.dll", "toolchain/ext/ric.exe", "toolchain/ext/sc2.exe", "toolchain/ext/ispc_texcomp.dll",
                     "prospero-dds2png.exe", "scripts/create-gp5-from-folder.py", "build-from-folder.ps1",
                 })
        {
            var path = Path.Combine(toolkit, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), "missing toolkit file: " + relative);
            Assert.True(new FileInfo(path).Length > 0, "empty toolkit file: " + relative);
        }

        // fix8: build-from-folder.ps1 phải biết tạo bản vá.
        Assert.Contains("--ref_pkg_path", File.ReadAllText(Path.Combine(toolkit, "build-from-folder.ps1")));
    }

    [Fact]
    public void OsDependentServices_NeverThrowWhereTheyDoNotApply()
    {
        // Không ném lỗi trên hệ điều hành nào: trả null/false/"không áp dụng" khi không dùng được.
        using (var inhibitor = SleepInhibitor.TryAcquire())
        {
            Assert.True(inhibitor == null || !string.IsNullOrEmpty(inhibitor.Mechanism));
        }

        var rows = ComponentProbe.Run(null);
        Assert.NotEmpty(rows);
        Assert.Contains(rows, row => row.Id == "sony-sdk");
        Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Detail), row.Id));

        _ = SonySdkToolchain.RosettaInstalled;
        _ = SonySdkToolchain.RosettaMissing;
        _ = SonySdkToolchain.VcRuntimeInstalled;
        Assert.False(string.IsNullOrEmpty(SonySdkToolchain.WinePrefixPath()));
        Assert.False(string.IsNullOrEmpty(UpdateChecker.PreferredAssetToken()));
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(SonySdkToolchain.FindWine());
            Assert.Equal("Windows-x64", UpdateChecker.PlatformAssetHint());
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.StartsWith("Linux-", UpdateChecker.PlatformAssetHint());
            Assert.Equal(".tar.gz", UpdateChecker.PreferredAssetToken());
            Assert.False(SonySdkToolchain.RosettaMissing);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.StartsWith("macOS-", UpdateChecker.PlatformAssetHint());
        }
    }

    [Fact]
    public void Aliases_AreNeverPlacedOnTheSourceDrive()
    {
        var bases = SonySdkPathAliases.DefaultBases(Path.Combine(Path.GetTempPath(), "tmp-x"), Path.Combine(Path.GetTempPath(), "out-x"));
        Assert.NotEmpty(bases);
        Assert.All(bases, folder => Assert.True(Path.IsPathRooted(folder), folder));
        Assert.Equal(2, typeof(SonySdkPathAliases).GetMethod(nameof(SonySdkPathAliases.DefaultBases), BindingFlags.Public | BindingFlags.Static)!.GetParameters().Length);
        Assert.True(SonySdkPathAliases.IsAsciiSafe(@"C:\Games\PPSA01234-app"));
        Assert.False(SonySdkPathAliases.IsAsciiSafe("/Volumes/SSD/Ghost of Yōtei"));
        Assert.False(SonySdkPathAliases.IsAsciiSafe("D:\\Việt hoá\\game"));
    }

    [Theory]
    [InlineData("/Users/a/b c/game.gp5", "Z:\\Users\\a\\b c\\game.gp5")]
    [InlineData("/tmp/x", "Z:\\tmp\\x")]
    public void WinePaths_MapUnixPathsToTheZDrive(string unix, string expected)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(expected, SonySdkToolchain.ToWinePath(unix));
    }

    /// <summary>Tên gói và tên tệp đi kèm không chứa ký tự mà Windows cấm — cùng một tên dùng được trên cả ba hệ điều hành.</summary>
    [Theory]
    [InlineData("UP9000-PPSA26344_00-GHOST2SHIP000000", "01.512.000")]
    [InlineData("EP4295-PPSA21607_00-SMURFSDREAMPS5EU", "1.2")]
    public void OutputNames_AreValidOnEveryFileSystem(string contentId, string version)
    {
        var name = SonySdkBuilder.PackageFileName(contentId, version);
        Assert.EndsWith(".pkg", name);
        Assert.DoesNotContain(name, c => "<>:\"/\\|?*".Contains(c) || c < 0x20);
        Assert.All(SonySdkBuilder.Artifacts(Path.GetTempPath(), contentId, version), path => Assert.DoesNotContain(Path.GetFileName(path), c => "<>:\"|?*".Contains(c)));
        Assert.True((name + SonySdkPatchReference.RemasteredSuffix).Length < 120);
    }

    /// <summary>
    /// macOS: DriveInfo.GetDrives() gọi getmntinfo() dùng chung một vùng đệm tĩnh — hai luồng gọi cùng lúc (lúc mở app, Giải nén gói và
    /// FPKG trên PS5 cùng liệt kê ổ) làm tiến trình sập với AccessViolationException không bắt được. Mọi chỗ phải đi qua
    /// DiskSpaceAdvisor.AllDrives (có khoá); phép thử quét mã nguồn để không ai gọi thẳng lại.
    /// </summary>
    [Fact]
    public void DriveEnumeration_OnlyThroughTheLockedHelper()
    {
        var src = FindSourceRoot();
        if (src == null)
        {
            return;   // chạy ngoài kho mã (gói test rời): không có mã nguồn để quét
        }

        var offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                           && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                           && !path.EndsWith("DiskSpaceAdvisor.cs", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("DriveInfo.GetDrives()", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(src, path))
            .ToList();
        Assert.Empty(offenders);

        // Gọi song song nhiều lần vẫn không sập và luôn trả về danh sách.
        Parallel.For(0, 32, _ => Assert.NotNull(DiskSpaceAdvisor.AllDrives(fresh: true)));
    }

    /// <summary>
    /// Ảnh Giáng sinh đang hiển thị (ImageBrush nền khung log / danh sách, lớp vẽ) không được Dispose ngay: luồng render của Avalonia
    /// còn vẽ frame trước với ảnh đó và ném ObjectDisposedException — tiến trình sập (macOS #20, #27). Phải đi qua DeferredDisposal.
    /// </summary>
    [Fact]
    public void XmasBitmaps_AreDisposedOnlyAfterTheRenderThreadMovedOn()
    {
        var src = FindSourceRoot();
        if (src == null)
        {
            return;
        }

        var direct = new System.Text.RegularExpressions.Regex(@"\b(old|_bitmap|bitmap)\??\.Dispose\(\)");
        var offenders = Directory.EnumerateFiles(Path.Combine(src, "PsViethoa.FpkgBuilder.App", "Xmas"), "*.cs")
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index)))
            .Where(x => direct.IsMatch(x.line))
            .Select(x => $"{Path.GetFileName(x.path)}:{x.index + 1}: {x.line.Trim()}")
            .ToList();
        Assert.Empty(offenders);
    }

    /// <summary>
    /// #20 / #27: trên macOS, sau MacCryptoGuard.Install() mọi dlopen("libcrypto.dylib") phải về thư viện chặn (không phải bản hệ thống
    /// gọi abort()), và SHA3-256 của engine vẫn đúng (vector chuẩn FIPS 202 cho "abc"). Nơi khác: không làm gì, không ném lỗi.
    /// </summary>
    [Fact]
    public void MacCryptoGuard_ShadowsSystemLibcryptoOnMacOnly()
    {
        var installed = MacCryptoGuard.Install();
        Assert.Equal(OperatingSystem.IsMacOS(), installed);
        Assert.Equal(installed, MacCryptoGuard.Install());

        if (OperatingSystem.IsMacOS())
        {
            Assert.True(System.Runtime.InteropServices.NativeLibrary.TryLoad("libcrypto.dylib", out var handle));
            Assert.True(System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, "psviethoa_crypto_guard", out _));
            System.Runtime.InteropServices.NativeLibrary.Free(handle);
        }

        var digest = LibProsperoPkg.Util.ProsperoSha3.HashData("abc"u8);
        Assert.Equal("3A985DA74FE225B2045C172D6BD390BD855F086E3E9D525B46BFE24511431532", Convert.ToHexString(digest));
    }

    /// <summary>
    /// Prefix Wine tạo bằng bản kèm theo cũ được xoá để dựng lại, nhưng các liên kết bên trong (z: → "/", Pictures → ~/Pictures, ổ ngoài) chỉ
    /// bị gỡ: dữ liệu thật của người dùng còn nguyên. Wine không phải bản kèm theo thì prefix không bao giờ bị coi là cũ.
    /// </summary>
    [Fact]
    public void WinePrefix_IsRebuiltOnceAndNeverFollowsLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Windows không dùng Wine.
        }

        var root = Path.Combine(Path.GetTempPath(), "psviethoa-prefix-" + Guid.NewGuid().ToString("N"));
        try
        {
            var wine = Path.Combine(root, "wine", "bin", "wine");
            var prefix = Path.Combine(root, "prefix");
            var pictures = Path.Combine(root, "real", "Ảnh của tôi");
            Directory.CreateDirectory(Path.GetDirectoryName(wine)!);
            Directory.CreateDirectory(Path.Combine(prefix, "dosdevices"));
            Directory.CreateDirectory(Path.Combine(prefix, "drive_c", "users", "me"));
            Directory.CreateDirectory(pictures);
            File.WriteAllText(wine, string.Empty);
            File.WriteAllText(Path.Combine(pictures, "photo.jpg"), "photo");
            File.WriteAllText(Path.Combine(prefix, "system.reg"), "REG");
            Directory.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "z:"), Path.Combine(root, "real"));
            Directory.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "c:"), "../drive_c");
            Directory.CreateSymbolicLink(Path.Combine(prefix, "drive_c", "users", "me", "Pictures"), pictures);
            File.CreateSymbolicLink(Path.Combine(prefix, "dosdevices", "e::"), Path.Combine(root, "missing-device"));

            // Wine của hệ thống (không có tệp mã): dùng tiếp, không coi là cũ.
            Assert.True(WinePrefixRevision.IsReady(prefix, wine));
            Assert.False(WinePrefixRevision.IsStale(prefix, wine));

            // Bản kèm theo mới: prefix chưa ghi mã là cũ → xoá sạch prefix, dữ liệu thật còn nguyên.
            File.WriteAllText(Path.Combine(root, "wine", WinePrefixRevision.StampName), "rev-2\n");
            Assert.True(WinePrefixRevision.IsStale(prefix, wine));
            Assert.True(WinePrefixRevision.Reset(prefix));
            Assert.False(Directory.Exists(prefix));
            Assert.Equal("photo", File.ReadAllText(Path.Combine(pictures, "photo.jpg")));

            // Tạo lại và ghi mã: lần sau dùng ngay.
            Directory.CreateDirectory(prefix);
            File.WriteAllText(Path.Combine(prefix, "system.reg"), "REG");
            WinePrefixRevision.Mark(prefix, wine);
            Assert.True(WinePrefixRevision.IsReady(prefix, wine));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Danh sách tệp Wine giữ lại cho macOS không được mất các tệp mà thiếu là tạo gói hỏng (đo khi cắt gọn ở 3.4.0).</summary>
    [Fact]
    public void WineKeepList_HasTheModulesTheToolsCannotRunWithout()
    {
        var src = FindSourceRoot();
        if (src == null)
        {
            return;
        }

        var keep = File.ReadAllLines(Path.Combine(Path.GetDirectoryName(src)!, "scripts", "wine-keep.txt"))
            .Where(line => line.Length > 0 && line[0] != '#')
            .ToList();
        Assert.Equal(keep.Count, keep.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var architecture in new[] { "x86_64", "i386" })
        {
            foreach (var module in new[] { "ntdll.dll", "kernel32.dll", "kernelbase.dll", "ucrtbase.dll", "apisetschema.dll", "atl100.dll", "rsaenh.dll", "ws2_32.dll" })
            {
                Assert.Contains($"{architecture} {module}", keep, StringComparer.OrdinalIgnoreCase);
            }
        }

        // orbis-pub-cmd (PS4) là chương trình 32-bit: cần lớp WoW64.
        Assert.Contains("x86_64 wow64.dll", keep, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("x86_64 wow64cpu.dll", keep, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Mặc định tiếng Anh từ 3.4.0: mã trống / lạ là tiếng Anh; "vi" do bản cũ tự ghi chuyển sang tiếng Anh, trừ máy dùng tiếng Việt hoặc đặt
    /// vùng Việt Nam; người đã chọn tiếng Anh không đổi.
    /// </summary>
    [Theory]
    [InlineData(null, "vi-VN", "VN", "en")]
    [InlineData("xx", "en-US", "US", "en")]
    [InlineData("vi", "en-US", "US", "en")]
    [InlineData("vi", "fr-FR", "", "en")]
    [InlineData("vi", "vi-VN", "VN", "vi")]
    [InlineData("vi", "vi", "US", "vi")]
    [InlineData("vi", "en-VN", "VN", "vi")]
    [InlineData("en", "vi-VN", "VN", "en")]
    public void Language_DefaultsToEnglishButKeepsVietnameseForVietnameseComputers(string? stored, string ui, string region, string expected) =>
        Assert.Equal(expected, Loc.MigrateOldDefault(stored, ui, region));

    private static string? FindSourceRoot()
    {
        var current = AppContext.BaseDirectory;
        for (var depth = 0; depth < 8 && current != null; depth++)
        {
            var candidate = Path.Combine(current, "src");
            if (File.Exists(Path.Combine(current, "Directory.Build.props")) && Directory.Exists(candidate))
            {
                return candidate;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }
}
