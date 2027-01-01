using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Bộ tự cập nhật: chỉ tải từ nơi được phép và chỉ nhận tệp khớp SHA-256; nhận đúng cách cài; thay tệp thì hoặc xong hết hoặc trả lại nguyên
/// như cũ, không bao giờ mất tệp của người dùng. Mọi thứ chạy trong thư mục tạm, máy chủ HTTP nằm ngay trong tiến trình thử.
/// </summary>
public sealed class AppUpdaterTests : IDisposable
{
    private const string OldVersion = "3.4.0";
    private const string NewVersion = "9.9.9";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-updater-" + Guid.NewGuid().ToString("N"));

    public AppUpdaterTests() => Directory.CreateDirectory(_root);

    public void Dispose() => RobustDelete.Tree(_root);

    // ===================== Phiên bản và SHA-256 =====================

    [Theory]
    [InlineData("sha256:E19F08BA5B729F37E9899720D4430A9FA02516323D4DB4E93730BE87172576D3", "e19f08ba5b729f37e9899720d4430a9fa02516323d4db4e93730be87172576d3")]
    [InlineData("sha256:e19f08ba5b729f37e9899720d4430a9fa02516323d4db4e93730be87172576d", null)]
    [InlineData("sha256:e19f08ba5b729f37e9899720d4430a9fa02516323d4db4e93730be87172576d3a", null)]
    [InlineData("sha256:g19f08ba5b729f37e9899720d4430a9fa02516323d4db4e93730be87172576d3", null)]
    [InlineData("sha512:e19f08ba5b729f37e9899720d4430a9fa02516323d4db4e93730be87172576d3", null)]
    [InlineData("e19f08ba5b729f37e9899720d4430a9fa02516323d4db4e93730be87172576d3", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Digest_OnlyAFullSha256Counts(string? digest, string? expected) => Assert.Equal(expected, UpdateChecker.ParseSha256(digest));

    [Fact]
    public void Parse_TakesTheDigestOfTheChosenAsset()
    {
        var zip = new string('a', 64);
        var setup = new string('b', 64);
        var json = $$"""
            {"tag_name":"v9.9.9","html_url":"https://example/r","assets":[
              {"name":"App-9.9.9-Windows-x64.zip","browser_download_url":"https://example/a.zip","size":10,"digest":"sha256:{{zip}}"},
              {"name":"App-9.9.9-Windows-x64-Setup.exe","browser_download_url":"https://example/a.exe","size":20,"digest":"sha256:{{setup}}"},
              {"name":"App-9.9.9-Linux-x64.tar.gz","browser_download_url":"https://example/a.tar.gz","size":30}]}
            """;
        Assert.Equal(setup, UpdateChecker.Parse(json, OldVersion, "Windows-x64", "Setup").AssetSha256);
        Assert.Equal(zip, UpdateChecker.Parse(json, OldVersion, "Windows-x64", ".zip").AssetSha256);
        Assert.Null(UpdateChecker.Parse(json, OldVersion, "Linux-x64", ".tar.gz").AssetSha256);
        Assert.Null(UpdateChecker.Parse(json, OldVersion, "macOS-Intel").AssetSha256);
    }

    [Theory]
    [InlineData("v3.5.0", "3.5.0", true)]
    [InlineData("3.5", "3.5.0+abc", true)]
    [InlineData("3.5.0-test1", "3.5.0-TEST1", true)]
    [InlineData("3.5.0-test1", "3.5.0", false)]
    [InlineData("3.5.1", "3.5.0", false)]
    [InlineData("", "", false)]
    public void IsSameVersion_ComparesNumberAndSuffix(string a, string b, bool expected) => Assert.Equal(expected, UpdateChecker.IsSameVersion(a, b));

    // ===================== Tải =====================

    [Theory]
    [InlineData("https://github.com/thanhsondev/PSVIETHOA-FPKG-Builder/releases/download/v3.4.0/a.zip", true)]
    [InlineData("https://release-assets.githubusercontent.com/x?sig=1", true)]
    [InlineData("http://github.com/a.zip", false)]
    [InlineData("https://github.com:8443/a.zip", false)]
    [InlineData("https://github.com.example.org/a.zip", false)]
    [InlineData("https://evilgithubusercontent.com/a.zip", false)]
    [InlineData("https://github.com@example.org/a.zip", false)]
    [InlineData("https://user@github.com/a.zip", false)]
    [InlineData("file:///etc/passwd", false)]
    public void TrustedDownload_IsHttpsOnGitHubOnly(string url, bool expected) => Assert.Equal(expected, AppUpdater.IsTrustedDownload(new Uri(url)));

    [Fact]
    public async Task Download_VerifiesReportsProgressAndReusesTheFile()
    {
        var body = RandomBytes(3_000_000);
        using var server = new LocalServer();
        server.Map("/start", LocalServer.Redirect("/file"));
        server.Map("/file", LocalServer.Ok(body));
        var stale = Path.Combine(_root, "downloads", "App-1.0-macOS-Intel.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "old version");
        var reports = new List<UpdateProgress>();

        var info = Info(server.Url("/start"), body);
        var path = await AppUpdater.DownloadAsync(info, _root, new InlineProgress(reports.Add), CancellationToken.None, server.Options);
        Assert.Equal(body, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal(100, reports[^1].Percent);
        Assert.Equal(body.Length, reports[^1].Received);

        // Lần sau tệp còn khớp: không tải lại; tệp bị sửa: tải lại.
        var requests = server.Requests;
        Assert.Equal(path, await AppUpdater.DownloadAsync(info, _root, null, CancellationToken.None, server.Options));
        Assert.Equal(requests, server.Requests);
        File.WriteAllBytes(path, RandomBytes(body.Length));
        await AppUpdater.DownloadAsync(info, _root, null, CancellationToken.None, server.Options);
        Assert.Equal(body, File.ReadAllBytes(path));
        Assert.True(server.Requests > requests);
    }

    [Fact]
    public async Task Download_WithAWrongHashLeavesNothingBehind()
    {
        var body = RandomBytes(200_000);
        using var server = new LocalServer();
        server.Map("/file", LocalServer.Ok(body));
        await RejectsDownload(UpdateFailure.HashMismatch, Info(server.Url("/file"), body) with { AssetSha256 = new string('0', 64) }, server.Options);
    }

    [Theory]
    [InlineData("closed early", UpdateFailure.Network)]
    [InlineData("shorter file", UpdateFailure.SizeMismatch)]
    [InlineData("shorter, no length", UpdateFailure.SizeMismatch)]
    [InlineData("longer, no length", UpdateFailure.SizeMismatch)]
    [InlineData("not found", UpdateFailure.Network)]
    [InlineData("stalled", UpdateFailure.Network)]
    public async Task Download_ThatIsNotCompleteLeavesNothingBehind(string problem, UpdateFailure expected)
    {
        var body = RandomBytes(200_000);
        using var server = new LocalServer();
        server.Map("/file", problem switch
        {
            "closed early" => new LocalServer.Response(200, body[..100_000], DeclaredLength: body.Length),
            "shorter file" => LocalServer.Ok(body[..100_000]),
            "shorter, no length" => new LocalServer.Response(200, body[..100_000], DeclaredLength: null),
            "longer, no length" => new LocalServer.Response(200, [.. body, .. body], DeclaredLength: null),
            "stalled" => new LocalServer.Response(200, body[..100_000], DeclaredLength: body.Length, HoldOpen: true),
            _ => new LocalServer.Response(404, [], DeclaredLength: 0),
        });
        var options = new UpdaterOptions { AllowUrl = server.Options.AllowUrl, StallTimeout = TimeSpan.FromSeconds(problem == "stalled" ? 1 : 60) };
        await RejectsDownload(expected, Info(server.Url("/file"), body), options);
    }

    [Fact]
    public async Task Download_CancelledBeforeItStartsKeepsTheCachedUpdate()
    {
        var cached = Write(Path.Combine(_root, "downloads", "cached.zip"), "cached");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdater.DownloadAsync(
            Info("https://github.com/example", [1]), _root, null, new CancellationToken(true)));
        Assert.True(File.Exists(cached));
    }

    [Fact]
    public async Task Download_RefusedUrlDoesNotShowPrivateParts()
    {
        var info = Info("https://sample:private@example.invalid/file?signature=private", [1]);
        var error = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.DownloadAsync(info, _root, null, CancellationToken.None));
        Assert.Equal(UpdateFailure.HostNotAllowed, error.Reason);
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public async Task Download_CancelledLeavesNothingBehind()
    {
        var body = RandomBytes(2_000_000);
        using var server = new LocalServer();
        server.Map("/file", new LocalServer.Response(200, body[..1_000_000], DeclaredLength: body.Length, HoldOpen: true));
        using var cancel = new CancellationTokenSource();
        var progress = new InlineProgress(_ => cancel.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AppUpdater.DownloadAsync(Info(server.Url("/file"), body), _root, progress, cancel.Token, server.Options));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "downloads")));
    }

    [Fact]
    public async Task Download_WithoutADigestNeverStarts()
    {
        var body = RandomBytes(1000);
        using var server = new LocalServer();
        server.Map("/file", LocalServer.Ok(body));
        await RejectsDownload(UpdateFailure.NoDigest, Info(server.Url("/file"), body) with { AssetSha256 = null }, server.Options);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task Download_FromAnotherHostIsRefusedEvenAfterARedirect()
    {
        var body = RandomBytes(1000);
        using var server = new LocalServer();
        using var elsewhere = new LocalServer();
        server.Map("/file", LocalServer.Ok(body));
        server.Map("/away", LocalServer.Redirect(elsewhere.Url("/file")));
        server.Map("/loop", LocalServer.Redirect("/loop"));
        elsewhere.Map("/file", LocalServer.Ok(body));

        // Quy tắc mặc định: máy chủ thử không phải GitHub.
        await RejectsDownload(UpdateFailure.HostNotAllowed, Info(server.Url("/file"), body), UpdaterOptions.Default);
        Assert.Equal(0, server.Requests);

        // Nơi đầu được phép nhưng chuyển hướng sang nơi khác, và chuyển hướng vòng tròn.
        await RejectsDownload(UpdateFailure.HostNotAllowed, Info(server.Url("/away"), body), server.Options);
        Assert.Equal(0, elsewhere.Requests);
        await RejectsDownload(UpdateFailure.HostNotAllowed, Info(server.Url("/loop"), body), server.Options);
    }

    [Theory]
    [InlineData("../evil.zip")]
    [InlineData("..\\evil.zip")]
    [InlineData("a/b.zip")]
    [InlineData(".hidden.zip")]
    [InlineData("name.")]
    public async Task Download_RefusesAssetNamesThatAreNotPlainFileNames(string name)
    {
        var body = RandomBytes(1000);
        using var server = new LocalServer();
        server.Map("/file", LocalServer.Ok(body));
        await RejectsDownload(UpdateFailure.NoAsset, Info(server.Url("/file"), body) with { AssetName = name }, server.Options);
        Assert.Equal(0, server.Requests);
    }

    // ===================== Cách cài =====================

    [Fact]
    public void Detect_MacBundle()
    {
        var bundle = CreateBundle(Path.Combine(_root, "Applications", "FPKG đổi tên.app"), OldVersion);
        var executable = Path.Combine(bundle, "Contents", "MacOS", "PsViethoa.FpkgBuilder.App");
        var layout = AppUpdater.Detect(UpdatePlatform.MacOS, executable);
        Assert.Equal(UpdateLayoutKind.MacBundle, layout.Kind);
        Assert.Equal(bundle, layout.AppPath);
        Assert.Equal(bundle, layout.RelaunchPath);
        Assert.Equal(Path.GetDirectoryName(bundle), layout.StagingParent);
        Assert.Null(layout.CliFolder);

        var cli = Write(Path.Combine(_root, "Applications", "fpkg-cli", "fpkg-cli"), "cli");
        Assert.Equal(Path.GetDirectoryName(cli), AppUpdater.Detect(UpdatePlatform.MacOS, executable).CliFolder);
    }

    [Fact]
    public void Detect_MacBundleThatCannotBeReplaced()
    {
        // Ứng dụng khác mang tên giống; tệp chạy trần; bản bị macOS chạy từ ổ tạm chỉ đọc.
        var other = CreateBundle(Path.Combine(_root, "Other.app"), OldVersion, "com.example.other");
        Assert.False(AppUpdater.Detect(UpdatePlatform.MacOS, Path.Combine(other, "Contents", "MacOS", "PsViethoa.FpkgBuilder.App")).CanSelfUpdate);
        Assert.False(AppUpdater.Detect(UpdatePlatform.MacOS, Write(Path.Combine(_root, "bare"), "x")).CanSelfUpdate);
        var moved = CreateBundle(Path.Combine(_root, "AppTranslocation", "0A1B", "d", "App.app"), OldVersion);
        var layout = AppUpdater.Detect(UpdatePlatform.MacOS, Path.Combine(moved, "Contents", "MacOS", "PsViethoa.FpkgBuilder.App"));
        Assert.Equal(UpdateLayoutKind.Unsupported, layout.Kind);
        Assert.Contains("Applications", layout.Problem);
    }

    [Fact]
    public void Detect_WindowsSetupAndPortable()
    {
        var app = Path.Combine(_root, "win", "app");
        var executable = Write(Path.Combine(app, "PSVIETHOA FPKG Builder.exe"), "exe");

        // Tệp chạy bị tách ra một mình (ví dụ chép ra màn hình nền): không rải bộ công cụ quanh nó.
        Assert.Equal(UpdateLayoutKind.Unsupported, AppUpdater.Detect(UpdatePlatform.Windows, executable).Kind);

        Directory.CreateDirectory(Path.Combine(app, "sony-sdk"));
        var portable = AppUpdater.Detect(UpdatePlatform.Windows, executable);
        Assert.Equal(UpdateLayoutKind.WindowsPortable, portable.Kind);
        Assert.Equal(app, portable.AppPath);
        Assert.Equal(executable, portable.RelaunchPath);
        Assert.Null(portable.CliFolder);

        var cli = Write(Path.Combine(_root, "win", "fpkg-cli", "fpkg-cli.exe"), "cli");
        Assert.Equal(Path.GetDirectoryName(cli), AppUpdater.Detect(UpdatePlatform.Windows, executable).CliFolder);

        Write(Path.Combine(app, "Uninstall.exe"), "nsis");
        Assert.Equal(UpdateLayoutKind.WindowsSetup, AppUpdater.Detect(UpdatePlatform.Windows, executable).Kind);
    }

    [Fact]
    public void Detect_LinuxFolder()
    {
        var root = Path.Combine(_root, "linux");
        var executable = Write(Path.Combine(root, "app", "PsViethoa.FpkgBuilder.App"), "elf");
        Assert.Equal(UpdateLayoutKind.Unsupported, AppUpdater.Detect(UpdatePlatform.Linux, executable).Kind);
        Write(Path.Combine(root, "README-Linux.txt"), "readme");
        var layout = AppUpdater.Detect(UpdatePlatform.Linux, executable);
        Assert.Equal(UpdateLayoutKind.LinuxFolder, layout.Kind);
        Assert.Equal(root, layout.StagingParent);
        Assert.Equal(executable, layout.RelaunchPath);
    }

    [Theory]
    [InlineData("bin/Debug/net10.0/PsViethoa.FpkgBuilder.App")]
    [InlineData("bin/Release/net10.0/publish/PsViethoa.FpkgBuilder.App")]
    [InlineData("tools/dotnet")]
    public void Detect_BuildFoldersAreNeverUpdated(string relative)
    {
        var executable = Write(Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar)), "x");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(executable)!, "sony-sdk"));
        Assert.All(Enum.GetValues<UpdatePlatform>(), platform =>
        {
            var layout = AppUpdater.Detect(platform, executable);
            Assert.False(layout.CanSelfUpdate);
            Assert.False(string.IsNullOrWhiteSpace(layout.Problem));
        });
        Assert.False(AppUpdater.Detect().CanSelfUpdate); // chính tiến trình chạy phép thử
    }

    [Fact]
    public void Detect_FolderWithoutWritePermission()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var root = Path.Combine(_root, "readonly");
        var executable = Write(Path.Combine(root, "app", "PsViethoa.FpkgBuilder.App"), "elf");
        Directory.CreateDirectory(Path.Combine(root, "sony-sdk"));
        Assert.True(AppUpdater.Detect(UpdatePlatform.Linux, executable).CanSelfUpdate);
        foreach (var folder in new[] { root, Path.Combine(root, "app") })
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var layout = AppUpdater.Detect(UpdatePlatform.Linux, executable);
                Assert.Equal(UpdateLayoutKind.Unsupported, layout.Kind);
                Assert.Contains(folder, layout.Problem);
            }
            finally
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Theory]
    [InlineData(UpdateLayoutKind.MacBundle, "App-9.9.9-macOS-Intel.zip", true)]
    [InlineData(UpdateLayoutKind.WindowsPortable, "App-9.9.9-Windows-x64.zip", true)]
    [InlineData(UpdateLayoutKind.WindowsPortable, "App-9.9.9-Windows-x64-Setup.exe", false)]
    [InlineData(UpdateLayoutKind.WindowsSetup, "App-9.9.9-Windows-x64-Setup.exe", true)]
    [InlineData(UpdateLayoutKind.WindowsSetup, "App-9.9.9-Windows-x64.zip", false)]
    [InlineData(UpdateLayoutKind.LinuxFolder, "App-9.9.9-Linux-x64.tar.gz", true)]
    public void InstallProblem_NeedsTheRightFileAndADigest(UpdateLayoutKind kind, string asset, bool usable)
    {
        var layout = new UpdateLayout(kind, UpdatePlatform.Linux, "x", "x", "x");
        var info = new UpdateInfo(NewVersion, "v" + NewVersion, "https://example/r", asset, "https://example/a", 10, null, true, new string('a', 64));
        Assert.Equal(usable, AppUpdater.InstallProblem(layout, info) == null);
        Assert.NotNull(AppUpdater.InstallProblem(layout, info with { AssetSha256 = null }));
        Assert.NotNull(AppUpdater.InstallProblem(layout with { Kind = UpdateLayoutKind.Unsupported }, info));
    }

    // ===================== Giải nén =====================

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("app/../../evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("C:/evil.txt")]
    public async Task Archives_WithPathsOutsideTheFolderAreRefused(string name)
    {
        var zip = Path.Combine(_root, "bad.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            AddZip(archive, "app/good.txt", "good");
            AddZip(archive, name, "evil");
        }

        var tar = Path.Combine(_root, "bad.tar.gz");
        WriteTarGz(tar, writer =>
        {
            AddTar(writer, "app/good.txt", "good");
            AddTar(writer, name, "evil");
        });
        await RefusesArchive(UpdatePlatform.Windows, zip);
        await RefusesArchive(UpdatePlatform.Linux, tar);
        if (OperatingSystem.IsMacOS())
        {
            await RefusesArchive(UpdatePlatform.MacOS, zip);
        }
    }

    [Theory]
    [InlineData("link", "../outside", null)]
    [InlineData("link", "/etc", null)]
    [InlineData("a/link", "../../outside", null)]
    [InlineData("a/link", "..", "a/link/evil.txt")]
    public async Task Archives_WithLinksOutsideTheFolderAreRefused(string link, string target, string? through)
    {
        var zip = Path.Combine(_root, "links.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            AddZip(archive, link, target, 0xA1FF << 16);
            if (through != null)
            {
                AddZip(archive, through, "evil");
            }
        }

        var tar = Path.Combine(_root, "links.tar.gz");
        WriteTarGz(tar, writer =>
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, link) { LinkName = target });
            if (through != null)
            {
                AddTar(writer, through, "evil");
            }
        });
        await RefusesArchive(UpdatePlatform.Windows, zip);
        if (!OperatingSystem.IsWindows())
        {
            await RefusesArchive(UpdatePlatform.Linux, tar);
        }
    }

    [Fact]
    public async Task Archives_ThatAreDamagedAreReportedAsSuch()
    {
        var file = Path.Combine(_root, "damaged");
        File.WriteAllBytes(file, RandomBytes(5000));
        foreach (var platform in new[] { UpdatePlatform.Windows, UpdatePlatform.Linux })
        {
            var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.ExtractAsync(platform, file, Path.Combine(_root, "out-" + platform), CancellationToken.None));
            Assert.Equal(UpdateFailure.BadContent, ex.Reason);
        }
    }

    // ===================== Chuẩn bị bản mới =====================

    /// <summary>
    /// Gói đúng dạng của máy đang chạy phép thử (.app ký ad-hoc trong .zip, hoặc .tar.gz) với tệp chạy giả là kịch bản sh: giải nén, chạy thử, tạo
    /// bản sao làm tiến trình cài.
    /// </summary>
    [Theory]
    [InlineData("echo 9.9.9", true)]
    [InlineData("echo starting; echo 9.9.9", true)]
    [InlineData("echo 9.9.8", false)]
    [InlineData("echo 9.9.9; exit 1", false)]
    [InlineData("echo 'Library not loaded: libbrotlidec' >&2; kill -9 $$", false)]
    [InlineData("sleep 30; echo 9.9.9", false)]
    public async Task Stage_OnlyAcceptsAVersionThatStartsHere(string script, bool starts)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // tệp chạy giả là kịch bản sh
        }

        var (layout, archive) = OperatingSystem.IsMacOS() ? (CreateMacInstall(), CreateMacArchive(script)) : (CreateLinuxInstall(), CreateLinuxArchive(script));
        var before = Snapshot(layout.StagingParent);
        var info = Info("https://example/a", File.ReadAllBytes(archive), Path.GetFileName(archive));
        var state = Path.Combine(_root, "state");

        // Chỉ trường hợp "không trả lời" mới cần hạn ngắn: lần chạy đầu của một tệp lạ có thể bị macOS kiểm tra vài giây.
        var options = new UpdaterOptions { SelfTestTimeout = TimeSpan.FromSeconds(script.Contains("sleep") ? 3 : 60) };
        if (!starts)
        {
            var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.StageAsync(layout, info, archive, state, OldVersion, CancellationToken.None, options));
            Assert.Equal(UpdateFailure.SelfTest, ex.Reason);
            Assert.Contains(script.Contains("Library") ? "libbrotlidec" : script.Contains("sleep") ? "-1" : "exit", ex.Message);
            Assert.Equal(before, Snapshot(layout.StagingParent));
            return;
        }

        var staged = await AppUpdater.StageAsync(layout, info, archive, state, OldVersion, CancellationToken.None, options);
        Assert.Equal(layout.StagingParent, Path.GetDirectoryName(staged.UpdateFolder));
        Assert.StartsWith(AppUpdater.FolderPrefix, Path.GetFileName(staged.UpdateFolder));
        Assert.True((File.GetUnixFileMode(staged.Runner!) & UnixFileMode.UserExecute) != 0);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(staged.Runner)!, "lib.dll")));

        // Bản sao nằm ngoài new/ (new/ sẽ bị chuyển đi) và chạy được: macOS 27 giết tệp chạy tên "….App" nằm ngoài gói .app.
        Assert.Equal("runner", Path.GetFileName(Path.GetDirectoryName(staged.Runner)));
        Run(staged.Runner!);

        // Người dùng chọn "Để sau" rồi đóng ứng dụng: lần mở sau không có gì để báo, chỉ dọn thư mục chuẩn bị.
        Assert.Null(AppUpdater.TakeLastResult(state, OldVersion));
        AppUpdater.CleanUp(state, OldVersion);
        Assert.Equal(before, Snapshot(layout.StagingParent));
    }

    [Fact]
    public async Task Stage_WithoutTheAppInsideIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var layout = CreateLinuxInstall();
        var before = Snapshot(layout.StagingParent);
        var archive = Path.Combine(_root, "App-9.9.9-Linux-x64.tar.gz");
        WriteTarGz(archive, writer => AddTar(writer, "something/else.txt", "x"));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.StageAsync(
            layout, Info("https://example/a", File.ReadAllBytes(archive), Path.GetFileName(archive)), archive, Path.Combine(_root, "state"), OldVersion, CancellationToken.None));
        Assert.Equal(UpdateFailure.BadContent, ex.Reason);
        Assert.Equal(before, Snapshot(layout.StagingParent));
    }

    /// <summary>macOS: gói .app ký ad-hoc thật qua ditto và codesign; gói bị sửa sau khi ký thì bị từ chối.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stage_MacBundleNeedsAnIntactSignature(bool tampered)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var layout = CreateMacInstall();
        var before = Snapshot(layout.StagingParent);
        var archive = CreateMacArchive("echo " + NewVersion, tampered);
        var info = Info("https://example/a", File.ReadAllBytes(archive), Path.GetFileName(archive));
        var state = Path.Combine(_root, "state");
        if (tampered)
        {
            var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.StageAsync(layout, info, archive, state, OldVersion, CancellationToken.None));
            Assert.Equal(UpdateFailure.Signature, ex.Reason);
            Assert.Equal(before, Snapshot(layout.StagingParent));
            return;
        }

        var staged = await AppUpdater.StageAsync(layout, info, archive, state, OldVersion, CancellationToken.None);
        var items = AppUpdater.PlanItems(layout, staged.UpdateFolder!);
        var item = Assert.Single(items);
        Assert.Equal(layout.AppPath, item.To);
        Assert.Equal("data.txt", new FileInfo(Path.Combine(item.From, "Contents", "Resources", "link.txt")).LinkTarget);
    }

    // ===================== Thay tệp =====================

    [Fact]
    public void Apply_ReplacesOnlyWhatTheArchiveContains()
    {
        var layout = CreateLinuxInstall();
        var root = layout.StagingParent;
        Write(Path.Combine(root, "Ghi chú của tôi.txt"), "mine");
        Write(Path.Combine(root, "app", "my-plugin.dll"), "mine");
        Write(Path.Combine(root, "sony-sdk", "toolchain", "my-keys.txt"), "mine");
        var plan = CreatePlan(layout, withCli: true);
        var relaunched = new List<string>();

        Assert.Equal(0, AppUpdater.Apply(SavePlan(plan), Options(relaunched)));

        Assert.Equal("new exe", File.ReadAllText(layout.ExecutablePath));
        Assert.Equal("new lib", File.ReadAllText(Path.Combine(root, "app", "lib.dll")));
        Assert.Equal("new tool", File.ReadAllText(Path.Combine(root, "sony-sdk", "toolchain", "tool.exe")));
        Assert.Equal("added", File.ReadAllText(Path.Combine(root, "extra-sdk", "sub", "file.txt")));
        Assert.Equal("new readme", File.ReadAllText(Path.Combine(root, "README-Linux.txt")));

        // Tệp của người dùng ở mọi cấp vẫn còn; fpkg-cli không có thì không thêm vào.
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "Ghi chú của tôi.txt")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "app", "my-plugin.dll")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "sony-sdk", "toolchain", "my-keys.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, "fpkg-cli")));

        // Tệp chạy thay sau cùng; bản cũ còn trong thư mục lưu cho tới lần mở sau.
        Assert.Equal(layout.ExecutablePath, plan.Items[^1].To);
        Assert.Equal("old exe", File.ReadAllText(plan.Items[^1].Backup));
        Assert.Equal([layout.ExecutablePath], relaunched);

        var result = AppUpdater.TakeLastResult(plan.StateFolder, NewVersion);
        Assert.True(result is { Success: true, FromVersion: OldVersion, ToVersion: NewVersion, KeptFolder: null });
        Assert.Null(AppUpdater.TakeLastResult(plan.StateFolder, NewVersion));
        Assert.True(Directory.Exists(plan.UpdateFolder));
        AppUpdater.CleanUp(plan.StateFolder, NewVersion);
        Assert.False(Directory.Exists(plan.UpdateFolder));
        Assert.Empty(Directory.GetFiles(Path.Combine(plan.StateFolder, "downloads")));
        Assert.Equal(["update.lock"], Directory.GetFiles(plan.StateFolder).Select(Path.GetFileName));
    }

    [Fact]
    public void Apply_UpdatesTheCliOnlyWhenItIsThereAndKeepsARenamedExecutable()
    {
        // Bản .zip của Windows; người dùng đã đổi tên tệp chạy.
        var app = Path.Combine(_root, "win", "app");
        var executable = Write(Path.Combine(app, "FPKG của tôi.exe"), "old exe");
        Write(Path.Combine(app, "orbis-pub", "tool.exe"), "old tool");
        Write(Path.Combine(_root, "win", "fpkg-cli", "fpkg-cli.exe"), "old cli");
        Write(Path.Combine(_root, "win", "fpkg-cli", "my-script.cmd"), "mine");
        var layout = AppUpdater.Detect(UpdatePlatform.Windows, executable);
        var update = Path.Combine(app, AppUpdater.FolderPrefix + "test");
        Write(Path.Combine(update, "new", "app", "PSVIETHOA FPKG Builder.exe"), "new exe");
        Write(Path.Combine(update, "new", "app", "orbis-pub", "tool.exe"), "new tool");
        Write(Path.Combine(update, "new", "fpkg-cli", "fpkg-cli.exe"), "new cli");
        Write(Path.Combine(update, "new", "fpkg-cli", "._fpkg-cli.exe"), "macOS junk");
        var relaunched = new List<string>();

        Assert.Equal(0, AppUpdater.Apply(SavePlan(Plan(layout, update)), Options(relaunched)));

        Assert.Equal("new exe", File.ReadAllText(executable));
        Assert.False(File.Exists(Path.Combine(app, "PSVIETHOA FPKG Builder.exe")));
        Assert.Equal("new tool", File.ReadAllText(Path.Combine(app, "orbis-pub", "tool.exe")));
        Assert.Equal("new cli", File.ReadAllText(Path.Combine(_root, "win", "fpkg-cli", "fpkg-cli.exe")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_root, "win", "fpkg-cli", "my-script.cmd")));
        Assert.False(File.Exists(Path.Combine(_root, "win", "fpkg-cli", "._fpkg-cli.exe")));
        Assert.Equal([executable], relaunched);
    }

    [Fact]
    public void Apply_SwapsAWholeMacBundle()
    {
        var installed = CreateBundle(Path.Combine(_root, "Applications", "FPKG.app"), OldVersion);
        Write(Path.Combine(installed, "Contents", "Resources", "only-in-old.txt"), "old");
        var layout = AppUpdater.Detect(UpdatePlatform.MacOS, Path.Combine(installed, "Contents", "MacOS", "PsViethoa.FpkgBuilder.App"));
        var update = Path.Combine(layout.StagingParent, AppUpdater.FolderPrefix + "test");
        CreateBundle(Path.Combine(update, "new", "PSVIETHOA FPKG Builder.app"), NewVersion);
        Write(Path.Combine(update, "new", "fpkg-cli", "fpkg-cli"), "new cli");
        var relaunched = new List<string>();

        Assert.Equal(0, AppUpdater.Apply(SavePlan(Plan(layout, update)), Options(relaunched)));

        // Tên .app do người dùng đặt được giữ; nội dung là bản mới nguyên gói (chữ ký niêm phong cả gói nên không trộn).
        Assert.Contains(NewVersion, File.ReadAllText(layout.ExecutablePath));
        Assert.False(File.Exists(Path.Combine(installed, "Contents", "Resources", "only-in-old.txt")));
        Assert.False(Directory.Exists(Path.Combine(layout.StagingParent, "fpkg-cli")));
        Assert.Equal([installed], relaunched);
    }

    [Fact]
    public void Apply_PutsEverythingBackWhenAFileCannotBeReplaced()
    {
        var layout = CreateLinuxInstall();
        Write(Path.Combine(layout.StagingParent, "fpkg-cli", "fpkg-cli"), "old cli");
        layout = AppUpdater.Detect(UpdatePlatform.Linux, layout.ExecutablePath);
        var before = Snapshot(layout.StagingParent);
        var plan = CreatePlan(layout, withCli: true);
        var planPath = SavePlan(plan);

        // Tệp cuối cùng (tệp chạy của ứng dụng) biến mất khỏi bản mới: mọi thứ trước nó đã thay xong và phải trả lại.
        File.Delete(plan.Items[^1].From);
        var relaunched = new List<string>();
        Assert.Equal(1, AppUpdater.Apply(planPath, Options(relaunched)));
        Assert.Equal(before, Snapshot(layout.StagingParent, plan.UpdateFolder));
        Assert.Equal([layout.ExecutablePath], relaunched);

        var result = AppUpdater.TakeLastResult(plan.StateFolder, OldVersion);
        Assert.Equal(UpdateOutcome.RolledBack, result?.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result?.Detail));
        AppUpdater.CleanUp(plan.StateFolder, OldVersion);
        Assert.Equal(before, Snapshot(layout.StagingParent));
    }

    /// <summary>
    /// macOS: tệp đang cài bị khoá ("uchg", Finder gọi là Đã khoá). File.Move không ghi đè của .NET tạo liên kết cứng rồi mới xoá tên cũ, nên từng
    /// để lại một bản không xoá được trong thư mục lưu.
    /// </summary>
    [Fact]
    public void Apply_LeavesNothingBehindWhenAnInstalledFileIsLocked()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var layout = CreateLinuxInstall();
        var before = Snapshot(layout.StagingParent);
        var locked = Path.Combine(layout.StagingParent, "app", "lib.dll");
        var plan = CreatePlan(layout, withCli: false);
        var planPath = SavePlan(plan);
        Run("/usr/bin/chflags", "uchg", locked);
        try
        {
            Assert.Equal(1, AppUpdater.Apply(planPath, Options([])));
            Assert.Equal(before, Snapshot(layout.StagingParent, plan.UpdateFolder));
            Assert.Equal(UpdateOutcome.RolledBack, AppUpdater.TakeLastResult(plan.StateFolder, OldVersion)?.Outcome);
            AppUpdater.CleanUp(plan.StateFolder, OldVersion);
            Assert.False(Directory.Exists(plan.UpdateFolder));
        }
        finally
        {
            Run("/usr/bin/chflags", "nouchg", locked);
        }
    }

    [Fact]
    public void Apply_DoesNotTouchAnythingWhileTheOldVersionRuns()
    {
        var layout = CreateLinuxInstall();
        var before = Snapshot(layout.StagingParent);
        var plan = CreatePlan(layout, withCli: false);
        using var self = Process.GetCurrentProcess();
        plan.OldProcessId = self.Id;
        plan.OldProcessStartedUtc = self.StartTime.ToUniversalTime();
        var relaunched = new List<string>();

        Assert.Equal(1, AppUpdater.Apply(SavePlan(plan), Options(relaunched)));
        Assert.Equal(before, Snapshot(layout.StagingParent, plan.UpdateFolder));
        Assert.Empty(relaunched); // bản cũ vẫn đang mở
        Assert.Equal(UpdateOutcome.OldStillRunning, AppUpdater.TakeLastResult(plan.StateFolder, OldVersion)?.Outcome);
    }

    /// <summary>
    /// Bản cũ đã thoát nhưng hệ điều hành chưa dọn xong: tiến trình còn đó mà không đọc được gì. Từng bị hiểu là "bản cũ không chịu thoát" nên
    /// không cập nhật và cũng không mở lại ứng dụng (gặp thật khi nó thoát đúng lúc đang bị theo dõi). Tiến trình mà cha nó không nhận mã thoát
    /// ("zombie") giữ nguyên trạng thái đó đủ lâu để thử.
    /// </summary>
    [Fact]
    public void Apply_TreatsAProcessThatIsBeingTornDownAsExited()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Windows không có trạng thái này
        }

        var layout = CreateLinuxInstall();
        var plan = CreatePlan(layout, withCli: false);

        // sh chạy nền "sleep 0.3" rồi tự biến thành "sleep 20", nên không bao giờ nhận mã thoát của tiến trình con.
        using var parent = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "sleep 0.3 & echo $!; exec sleep 20"]) { RedirectStandardOutput = true })!;
        try
        {
            plan.OldProcessId = int.Parse(parent.StandardOutput.ReadLine()!);
            using (var old = Process.GetProcessById(plan.OldProcessId))
            {
                plan.OldProcessStartedUtc = old.StartTime.ToUniversalTime();
            }

            Thread.Sleep(1000);
            var watch = Stopwatch.StartNew();
            var options = new UpdaterOptions { OldProcessTimeout = TimeSpan.FromSeconds(15), Relaunch = _ => { } };
            Assert.Equal(0, AppUpdater.Apply(SavePlan(plan), options));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "waited " + watch.Elapsed);
            Assert.Equal("new exe", File.ReadAllText(layout.ExecutablePath));
        }
        finally
        {
            parent.Kill();
        }
    }

    [Fact]
    public void Apply_IgnoresAProcessIdThatWasReused()
    {
        var layout = CreateLinuxInstall();
        var plan = CreatePlan(layout, withCli: false);
        using var self = Process.GetCurrentProcess();
        plan.OldProcessId = self.Id;
        plan.OldProcessStartedUtc = self.StartTime.ToUniversalTime().AddHours(-1);
        Assert.Equal(0, AppUpdater.Apply(SavePlan(plan), Options([])));
        Assert.Equal("new exe", File.ReadAllText(layout.ExecutablePath));
    }

    [Fact]
    public void Apply_StopsWhenAnotherWindowIsStillOpen()
    {
        var layout = CreateLinuxInstall();
        var before = Snapshot(layout.StagingParent);

        // Tiến trình khác đang dùng tệp chạy của ứng dụng (ở đây là chính tiến trình thử, đóng vai cửa sổ thứ hai).
        Assert.True(AppUpdater.IsRunning([Environment.ProcessPath!], exceptProcessId: -1));
        Assert.False(AppUpdater.IsRunning([layout.ExecutablePath], exceptProcessId: -1));

        // Cửa sổ khác đang giữ khoá của bộ cập nhật.
        var plan = CreatePlan(layout, withCli: false);
        var planPath = SavePlan(plan);
        var relaunched = new List<string>();
        using (AppUpdater.TryLock(plan.StateFolder))
        {
            Assert.Null(AppUpdater.TryLock(plan.StateFolder));
            Assert.Equal(1, AppUpdater.Apply(planPath, Options(relaunched)));
            Assert.Null(AppUpdater.TakeLastResult(plan.StateFolder, OldVersion));
        }

        Assert.Equal(before, Snapshot(layout.StagingParent, plan.UpdateFolder));
        Assert.Equal([layout.ExecutablePath], relaunched);
        Assert.Equal(UpdateOutcome.OtherInstance, AppUpdater.TakeLastResult(plan.StateFolder, OldVersion)?.Outcome);
    }

    [Fact]
    public void Apply_RejectsPlansThatReachOutsideTheUpdateFolder()
    {
        var layout = CreateLinuxInstall();
        var outside = Write(Path.Combine(_root, "outside.txt"), "x");
        var good = CreatePlan(layout, withCli: false);
        var broken = new Action<UpdatePlan>[]
        {
            plan => plan.Schema = 99,
            plan => plan.Items.Clear(),
            plan => plan.Items[0] = plan.Items[0] with { From = outside },
            plan => plan.Items[0] = plan.Items[0] with { Backup = outside },
            plan => plan.Items[0] = plan.Items[0] with { From = Path.Combine(plan.UpdateFolder, "..", "outside.txt") },
            plan => plan.Items[0] = plan.Items[0] with { To = "relative.txt" },
            plan => plan.UpdateFolder = _root,
        };
        foreach (var change in broken)
        {
            var plan = CreatePlan(layout, withCli: false);
            change(plan);
            var path = Path.Combine(_root, "broken.json");
            Assert.True(JsonFileStore.Save(path, plan));
            Assert.Equal(2, AppUpdater.Apply(path, Options([])));
        }

        Assert.Equal(2, AppUpdater.Apply(Path.Combine(_root, "missing.json"), Options([])));
        Assert.Equal("old exe", File.ReadAllText(layout.ExecutablePath));
        Assert.Equal(0, AppUpdater.Apply(SavePlan(good), Options([])));
    }

    // ===================== Lần mở kế tiếp =====================

    [Theory]
    [InlineData(UpdateLayoutKind.WindowsSetup, NewVersion, UpdateOutcome.Updated)]
    [InlineData(UpdateLayoutKind.WindowsSetup, OldVersion, UpdateOutcome.SetupFailed)]
    [InlineData(UpdateLayoutKind.LinuxFolder, NewVersion, UpdateOutcome.Updated)]
    [InlineData(UpdateLayoutKind.LinuxFolder, OldVersion, UpdateOutcome.Interrupted)]
    public void LastResult_WithoutAResultFileGoesByTheRunningVersion(UpdateLayoutKind kind, string running, UpdateOutcome expected)
    {
        var folder = Path.Combine(_root, "state");
        Assert.Null(AppUpdater.TakeLastResult(folder, running));
        Assert.True(JsonFileStore.Save(Path.Combine(folder, "state.json"), new UpdateState { Kind = kind, FromVersion = OldVersion, ToVersion = NewVersion, Started = true }));
        AppUpdater.CleanUp(folder, running); // chưa báo thì chưa được dọn
        Assert.Equal(expected, AppUpdater.TakeLastResult(folder, running)?.Outcome);
        Assert.Null(AppUpdater.TakeLastResult(folder, running));
    }

    /// <summary>Ứng dụng ghép khoá chuỗi từ tên kết quả ("Updater.Result." + Outcome): thêm kết quả mới mà quên chuỗi thì người dùng thấy cái khoá.</summary>
    [Fact]
    public void LastResult_EveryFailureHasAnExplanation() =>
        Assert.All(Enum.GetValues<UpdateOutcome>().Where(outcome => outcome != UpdateOutcome.Updated), outcome =>
            Assert.NotEqual("Updater.Result." + outcome, Loc.T("Updater.Result." + outcome)));

    [Fact]
    public void LastResult_KeepsTheOldFilesThatCouldNotBePutBack()
    {
        var folder = Path.Combine(_root, "state");
        var update = Path.Combine(_root, AppUpdater.FolderPrefix + "stopped");
        var old = Write(Path.Combine(update, "old", "app", "PsViethoa.FpkgBuilder.App"), "the only copy");
        Write(Path.Combine(update, "new", "app", "x.dll"), "new");
        Write(Path.Combine(update, "runner", "x.dll"), "new");
        var other = Path.Combine(_root, "not-ours");
        Write(Path.Combine(other, "file.txt"), "mine");
        Assert.True(JsonFileStore.Save(Path.Combine(folder, "state.json"), new UpdateState
        {
            Kind = UpdateLayoutKind.LinuxFolder, FromVersion = OldVersion, ToVersion = NewVersion, Started = true, Folders = [update, other],
        }));

        var result = AppUpdater.TakeLastResult(folder, OldVersion);
        Assert.Equal(UpdateOutcome.Interrupted, result?.Outcome);
        Assert.Equal(Path.Combine(update, "old"), result?.KeptFolder);
        AppUpdater.CleanUp(folder, OldVersion);
        Assert.Equal("the only copy", File.ReadAllText(old));
        Assert.False(Directory.Exists(Path.Combine(update, "new")));

        // Thư mục không mang tên của bộ cập nhật thì không bao giờ bị xoá, dù tệp trạng thái có ghi.
        Assert.Equal("mine", File.ReadAllText(Path.Combine(other, "file.txt")));
    }

    [Fact]
    public void CleanUp_KeepsADownloadThatWasNotInstalledYet()
    {
        var folder = Path.Combine(_root, "state");
        var download = Write(Path.Combine(folder, "downloads", "App-9.9.9-Linux-x64.tar.gz"), "verified");
        var part = Write(download + ".part", "half");
        Assert.True(JsonFileStore.Save(Path.Combine(folder, "state.json"), new UpdateState { FromVersion = OldVersion, ToVersion = NewVersion }));
        AppUpdater.CleanUp(folder, OldVersion);
        Assert.True(File.Exists(download));
        Assert.False(File.Exists(part));

        // Người dùng đã tự cài bản đó: tệp tải không còn để làm gì.
        AppUpdater.CleanUp(folder, NewVersion);
        Assert.False(File.Exists(download));
        Assert.False(File.Exists(Path.Combine(folder, "state.json")));
    }

    // ===================== Giao việc cho tiến trình cài =====================

    [Theory]
    [InlineData("touch \"$(dirname \"$2\")/ready\"; sleep 30", true)]
    [InlineData("exit 3", false)]
    [InlineData("sleep 30", false)]
    public async Task LaunchInstaller_WaitsUntilTheNewVersionHasTakenOver(string script, bool answers)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // tiến trình cài giả là kịch bản sh
        }

        var layout = CreateLinuxInstall();
        var update = Path.Combine(layout.StagingParent, AppUpdater.FolderPrefix + "test");
        CreateStaged(update, withCli: false);
        var runner = Executable(Path.Combine(update, "runner", "psviethoa-runner"), script);
        var state = Path.Combine(_root, "state");
        var staged = new StagedUpdate(layout, OldVersion, NewVersion, "x", "x", update, runner);
        var options = new UpdaterOptions { InstallerTimeout = TimeSpan.FromSeconds(script == "sleep 30" ? 2 : 60) };
        if (!answers)
        {
            var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.LaunchInstallerAsync(staged, state, CancellationToken.None, options));
            Assert.Equal(UpdateFailure.Installer, ex.Reason);
            Assert.Null(AppUpdater.TakeLastResult(state, OldVersion)); // chưa giao được thì lần sau không có gì để báo
            return;
        }

        using var handoff = await AppUpdater.LaunchInstallerAsync(staged, state, CancellationToken.None, options);
        var plan = JsonFileStore.Load<UpdatePlan>(Path.Combine(update, "plan.json"));
        Assert.Equal(Environment.ProcessId, plan.OldProcessId);
        Assert.Equal(layout.ExecutablePath, plan.Executable);
        Assert.Equal(layout.ExecutablePath, plan.RelaunchPath);
        Assert.Contains(layout.ExecutablePath, plan.Programs);
        Assert.True(plan.Items.Count > 3);

        // Ứng dụng không thoát nữa: rút lại, coi như chưa có gì.
        handoff.Cancel();
        Assert.Null(AppUpdater.TakeLastResult(state, OldVersion));
        Assert.Equal("old exe", File.ReadAllText(layout.ExecutablePath));
    }

    // ===================== Đóng những gì còn mở =====================

    /// <summary>
    /// Chương trình chỉ biết chờ. Chép /bin/sleep thì không được: macOS giết ngay bản sao của tệp hệ thống, có bản Linux thì mọi lệnh nằm chung một tệp và phân biệt nhau bằng tên. Null = máy không có
    /// trình biên dịch C.
    /// </summary>
    private static readonly Lazy<byte[]?> Waiter = new(() =>
    {
        if (OperatingSystem.IsWindows())
        {
            return File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "ping.exe"));
        }

        var folder = Directory.CreateTempSubdirectory("psviethoa-waiter-").FullName;
        try
        {
            var source = Write(Path.Combine(folder, "waiter.c"), "#include <unistd.h>\nint main(void) { sleep(90); return 0; }\n");
            using var cc = Process.Start(new ProcessStartInfo("cc", ["-o", Path.Combine(folder, "waiter"), source]) { RedirectStandardError = true });
            return cc != null && cc.WaitForExit(30000) && cc.ExitCode == 0 ? File.ReadAllBytes(Path.Combine(folder, "waiter")) : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            RobustDelete.Tree(folder);
        }
    });

    /// <summary>Một tiến trình thật chạy từ đúng tệp này, đóng vai cửa sổ khác của ứng dụng, fpkg-cli hay bản cũ chưa thoát.</summary>
    private static Process StartFrom(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Waiter.Value!);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var process = Process.Start(new ProcessStartInfo(path, OperatingSystem.IsWindows() ? "-n 90 127.0.0.1" : string.Empty) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        Assert.True(SpinWait.SpinUntil(() => process.MainModule?.FileName is { Length: > 0 }, TimeSpan.FromSeconds(5)));
        return process;
    }

    /// <summary>Bản đang cài có một cửa sổ khác đang mở, và bản mới đã chuẩn bị xong.</summary>
    private (StagedUpdate Staged, Process Other) StagedWithAnotherWindow()
    {
        var layout = CreateLinuxInstall();

        // Mang tên khác: macOS 27 giết ngay tệp chạy trần có tên kết thúc bằng ".App", vì nó trông như một gói ứng dụng.
        var other = StartFrom(Path.Combine(layout.AppPath, "fpkg-builder"));
        var update = Path.Combine(layout.StagingParent, AppUpdater.FolderPrefix + "test");
        CreateStaged(update, withCli: false);
        var runner = Executable(Path.Combine(update, "runner", "psviethoa-runner"), "touch \"$(dirname \"$2\")/ready\"; sleep 30");

        // macOS: /var là liên kết tới /private/var, tiến trình thì báo đường dẫn thật.
        return (new StagedUpdate(layout with { ExecutablePath = other.MainModule!.FileName }, OldVersion, NewVersion, "x", "x", update, runner), other);
    }

    private Task<UpdateHandoff> LaunchAsync(StagedUpdate staged, UpdaterOptions options) =>
        AppUpdater.LaunchInstallerAsync(staged, Path.Combine(_root, "state"), CancellationToken.None, options);

    /// <summary>Lỗi gặp trên Windows: còn một cửa sổ khác đang mở thì bản cập nhật chỉ báo lỗi, bắt người dùng tự đi tìm mà đóng.</summary>
    [Fact]
    public async Task LaunchInstaller_ClosesAnotherWindowOfTheApp()
    {
        if (OperatingSystem.IsWindows() || Waiter.Value == null)
        {
            return; // tiến trình cài giả là kịch bản sh
        }

        var (staged, other) = StagedWithAnotherWindow();
        using (other)
        {
            var asked = new List<int>();
            using var handoff = await LaunchAsync(staged, new UpdaterOptions
            {
                HasWindow = _ => true,
                AskToClose = process =>
                {
                    asked.Add(process.Id);
                    _ = Task.Delay(400).ContinueWith(_ => other.Kill());
                },
            });
            Assert.Equal([other.Id], asked);
            Assert.True(other.WaitForExit(2000));
            handoff.Cancel();
        }
    }

    [Fact]
    public async Task LaunchInstaller_StopsWhenTheOtherWindowHasWorkToDo()
    {
        if (Waiter.Value == null)
        {
            return;
        }

        var (staged, other) = StagedWithAnotherWindow();
        using (other)
        {
            var asked = 0;
            var ex = await Assert.ThrowsAsync<UpdateException>(() => LaunchAsync(staged, new UpdaterOptions { CloseTimeout = TimeSpan.FromMilliseconds(900), HasWindow = _ => true, AskToClose = _ => asked++ }));
            Assert.Equal(UpdateFailure.OtherInstance, ex.Reason);
            Assert.Equal(1, asked); // hỏi đi hỏi lại thì người dùng thấy một loạt hộp thoại
            Assert.False(other.HasExited);
            other.Kill();
        }
    }

    /// <summary>Đã đóng cửa sổ mà kẹt lúc thoát: người dùng không thấy gì để đóng cả. Vừa mở, chưa kịp hiện cửa sổ thì không phải như vậy.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(60, false)]
    public async Task LaunchInstaller_EndsOnlyWhatLostItsWindow(int stuckAfterSeconds, bool ends)
    {
        if (Waiter.Value == null)
        {
            return;
        }

        var (staged, other) = StagedWithAnotherWindow();
        using (other)
        {
            var options = new UpdaterOptions
            {
                CloseTimeout = TimeSpan.FromMilliseconds(ends ? 8000 : 700), StuckAfter = TimeSpan.FromSeconds(stuckAfterSeconds), HasWindow = _ => false, AskToClose = _ => Assert.Fail("asked"),
            };
            if (ends && OperatingSystem.IsWindows())
            {
                await Assert.ThrowsAnyAsync<Exception>(() => LaunchAsync(staged, options)); // tới được bước chạy tiến trình cài giả (kịch bản sh)
            }
            else if (ends)
            {
                using var handoff = await LaunchAsync(staged, options);
                handoff.Cancel();
            }
            else
            {
                Assert.Equal(UpdateFailure.OtherInstance, (await Assert.ThrowsAsync<UpdateException>(() => LaunchAsync(staged, options))).Reason);
            }

            Assert.Equal(ends, other.WaitForExit(ends ? 3000 : 0));
            if (!ends)
            {
                other.Kill();
            }
        }
    }

    /// <summary>fpkg-cli đang tạo gói thì không bị đụng tới, và khi đằng nào cũng chưa cài được thì cửa sổ khác cũng không bị đóng oan.</summary>
    [Fact]
    public async Task LaunchInstaller_NeverClosesTheCommandLine()
    {
        if (Waiter.Value == null)
        {
            return;
        }

        var (staged, other) = StagedWithAnotherWindow();
        using var cli = StartFrom(Path.Combine(_root, "installed", "fpkg-cli", AppUpdater.CliFileName(UpdatePlatform.Linux)));
        using (other)
        {
            var layout = staged.Layout with { CliFolder = Path.GetDirectoryName(cli.MainModule!.FileName) };
            var watch = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<UpdateException>(() => LaunchAsync(staged with { Layout = layout }, new UpdaterOptions { HasWindow = _ => true, AskToClose = _ => Assert.Fail("asked") }));
            Assert.Equal(UpdateFailure.OtherInstance, ex.Reason);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "waited " + watch.Elapsed);
            Assert.False(cli.HasExited);
            Assert.False(other.HasExited);
            cli.Kill();
            other.Kill();
        }
    }

    /// <summary>Tiến trình cài: cửa sổ của bản cũ đã đóng mà nó kẹt lại thì kết thúc hộ rồi cài; cửa sổ còn mở (người dùng đổi ý) thì không bao giờ.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Apply_EndsTheOldVersionOnlyWhenItsWindowIsGone(bool window, int exitCode)
    {
        if (Waiter.Value == null)
        {
            return;
        }

        var layout = CreateLinuxInstall();
        var plan = CreatePlan(layout, withCli: false);
        using var old = StartFrom(Path.Combine(_root, "elsewhere", "old-version"));
        plan.OldProcessId = old.Id;
        plan.OldProcessStartedUtc = old.StartTime.ToUniversalTime();
        var options = new UpdaterOptions
        {
            OldProcessTimeout = TimeSpan.FromSeconds(window ? 1 : 15), StuckAfter = TimeSpan.FromMilliseconds(300), HasWindow = _ => window, Relaunch = _ => { },
        };
        Assert.Equal(exitCode, AppUpdater.Apply(SavePlan(plan), options));
        Assert.Equal(!window, old.WaitForExit(window ? 0 : 3000));
        Assert.Equal(window ? "old exe" : "new exe", File.ReadAllText(layout.ExecutablePath));
        if (window)
        {
            old.Kill();
        }
    }

    // ===================== Đồ nghề =====================

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>Kịch bản sh chạy được (chỉ gọi trên macOS / Linux).</summary>
    private static string Executable(string path, string script)
    {
        Write(path, "#!/bin/sh\n" + script + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static UpdateInfo Info(string url, byte[] body, string name = "App-9.9.9-macOS-Intel.zip") =>
        new(NewVersion, "v" + NewVersion, "https://example/r", name, url, body.Length, null, true, Convert.ToHexStringLower(SHA256.HashData(body)));

    private async Task RejectsDownload(UpdateFailure expected, UpdateInfo info, UpdaterOptions options)
    {
        var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.DownloadAsync(info, _root, null, CancellationToken.None, options));
        Assert.Equal(expected, ex.Reason);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        var downloads = Path.Combine(_root, "downloads");
        Assert.Empty(Directory.Exists(downloads) ? Directory.GetFiles(downloads) : []);
    }

    private async Task RefusesArchive(UpdatePlatform platform, string archive)
    {
        var destination = Path.Combine(_root, "extract", platform.ToString());
        var ex = await Assert.ThrowsAsync<UpdateException>(() => AppUpdater.ExtractAsync(platform, archive, destination, CancellationToken.None));
        Assert.Equal(UpdateFailure.UnsafeArchive, ex.Reason);
        Assert.Empty(Directory.GetFiles(_root, "evil*", SearchOption.AllDirectories));
    }

    /// <summary>Gói .app tối thiểu; tệp chạy là kịch bản sh in số phiên bản.</summary>
    private static string CreateBundle(string bundle, string version, string identifier = AppUpdater.MacBundleId, string? script = null)
    {
        Write(Path.Combine(bundle, "Contents", "Info.plist"), $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>CFBundleIdentifier</key><string>{identifier}</string>
              <key>CFBundleExecutable</key><string>PsViethoa.FpkgBuilder.App</string>
              <key>CFBundleShortVersionString</key><string>{version}</string>
              <key>CFBundlePackageType</key><string>APPL</string>
            </dict>
            </plist>
            """);
        Executable(Path.Combine(bundle, "Contents", "MacOS", "PsViethoa.FpkgBuilder.App"), script ?? "echo " + version);
        return bundle;
    }

    private UpdateLayout CreateMacInstall()
    {
        var bundle = CreateBundle(Path.Combine(_root, "Applications", "PSVIETHOA FPKG Builder.app"), OldVersion);
        var layout = AppUpdater.Detect(UpdatePlatform.MacOS, Path.Combine(bundle, "Contents", "MacOS", "PsViethoa.FpkgBuilder.App"));
        Assert.Equal(UpdateLayoutKind.MacBundle, layout.Kind);
        return layout;
    }

    /// <summary>Tệp .zip có gói .app ký ad-hoc thật (chỉ gọi trên macOS); tampered: sửa một tệp sau khi ký.</summary>
    private string CreateMacArchive(string script, bool tampered = false)
    {
        var bundle = CreateBundle(Path.Combine(_root, "source", "PSVIETHOA FPKG Builder.app"), NewVersion, script: script);
        Write(Path.Combine(bundle, "Contents", "MacOS", "lib.dll"), "new lib");
        var data = Write(Path.Combine(bundle, "Contents", "Resources", "data.txt"), "data");
        File.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(data)!, "link.txt"), "data.txt");
        Run("/usr/bin/codesign", "--force", "--deep", "--sign", "-", bundle);
        if (tampered)
        {
            File.AppendAllText(data, "changed");
        }

        // --sequesterRsrc: tệp chạy giả là kịch bản nên chữ ký nằm trong thuộc tính mở rộng, gói thật thì nằm ngay trong Mach-O.
        var archive = Path.Combine(_root, "App-9.9.9-macOS-Intel.zip");
        Run("/usr/bin/ditto", "-c", "-k", "--sequesterRsrc", "--keepParent", bundle, archive);
        return archive;
    }

    /// <summary>Bản Linux đang cài (không có fpkg-cli), dùng cho các phép thử thay tệp trên mọi hệ điều hành.</summary>
    private UpdateLayout CreateLinuxInstall()
    {
        var root = Path.Combine(_root, "installed");
        var executable = Write(Path.Combine(root, "app", "PsViethoa.FpkgBuilder.App"), "old exe");
        Write(Path.Combine(root, "app", "lib.dll"), "old lib");
        Write(Path.Combine(root, "sony-sdk", "toolchain", "tool.exe"), "old tool");
        Write(Path.Combine(root, "README-Linux.txt"), "old readme");
        var layout = AppUpdater.Detect(UpdatePlatform.Linux, executable);
        Assert.Equal(UpdateLayoutKind.LinuxFolder, layout.Kind);
        return layout;
    }

    private string CreateLinuxArchive(string script)
    {
        var source = Path.Combine(_root, "source");
        Executable(Path.Combine(source, "app", "PsViethoa.FpkgBuilder.App"), script);
        Write(Path.Combine(source, "app", "lib.dll"), "new lib");
        Write(Path.Combine(source, "sony-sdk", "toolchain", "tool.exe"), "new tool");
        var archive = Path.Combine(_root, "App-9.9.9-Linux-x64.tar.gz");
        using var file = File.Create(archive);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        TarFile.CreateFromDirectory(source, gzip, includeBaseDirectory: false);
        return archive;
    }

    private static void CreateStaged(string updateFolder, bool withCli)
    {
        var unpacked = Path.Combine(updateFolder, "new");
        Write(Path.Combine(unpacked, "app", "PsViethoa.FpkgBuilder.App"), "new exe");
        Write(Path.Combine(unpacked, "app", "lib.dll"), "new lib");
        Write(Path.Combine(unpacked, "app", "zlib.dll"), "new zlib");
        Write(Path.Combine(unpacked, "sony-sdk", "toolchain", "tool.exe"), "new tool");
        Write(Path.Combine(unpacked, "extra-sdk", "sub", "file.txt"), "added");
        Write(Path.Combine(unpacked, "README-Linux.txt"), "new readme");
        if (withCli)
        {
            Write(Path.Combine(unpacked, "fpkg-cli", "fpkg-cli"), "new cli");
        }
    }

    private UpdatePlan CreatePlan(UpdateLayout layout, bool withCli)
    {
        var update = Path.Combine(layout.StagingParent, AppUpdater.FolderPrefix + "test");
        if (!Directory.Exists(update))
        {
            CreateStaged(update, withCli);
        }

        return Plan(layout, update);
    }

    private UpdatePlan Plan(UpdateLayout layout, string updateFolder) => new()
    {
        Schema = UpdatePlan.CurrentSchema,
        FromVersion = OldVersion,
        ToVersion = NewVersion,
        OldProcessId = int.MaxValue, // không có tiến trình nào mang số này: bản cũ đã thoát
        UpdateFolder = updateFolder,
        Items = AppUpdater.PlanItems(layout, updateFolder),
        Executable = layout.ExecutablePath,
        Programs = layout.Programs.ToList(),
        RelaunchPath = layout.RelaunchPath,
        StateFolder = Path.Combine(_root, "state"),
        ResultFile = Path.Combine(_root, "state", "result.json"),
    };

    /// <summary>Ghi kế hoạch và trạng thái như LaunchInstallerAsync làm trước khi ứng dụng thoát.</summary>
    private static string SavePlan(UpdatePlan plan)
    {
        var path = Path.Combine(plan.UpdateFolder, "plan.json");
        Write(Path.Combine(plan.StateFolder, "downloads", "App-9.9.9.zip"), "downloaded");
        Assert.True(JsonFileStore.Save(path, plan));
        Assert.True(JsonFileStore.Save(Path.Combine(plan.StateFolder, "state.json"), new UpdateState
        {
            Kind = UpdateLayoutKind.LinuxFolder, FromVersion = plan.FromVersion, ToVersion = plan.ToVersion, Started = true, Folders = [plan.UpdateFolder],
        }));
        return path;
    }

    private static UpdaterOptions Options(List<string> relaunched) => new()
    {
        OldProcessTimeout = TimeSpan.FromMilliseconds(300),
        OtherInstanceTimeout = TimeSpan.FromMilliseconds(300),
        Relaunch = plan => relaunched.Add(plan.RelaunchPath),
    };

    /// <summary>Mọi tệp và nội dung trong thư mục (trừ <paramref name="except"/>), để so trước và sau.</summary>
    private static SortedDictionary<string, string> Snapshot(string folder, string? except = null)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            if (except == null || !path.StartsWith(except, StringComparison.Ordinal))
            {
                files[Path.GetRelativePath(folder, path)] = File.Exists(path) ? File.ReadAllText(path) : "<folder>";
            }
        }

        return files;
    }

    private static void AddZip(ZipArchive archive, string name, string text, int attributes = 0)
    {
        var entry = archive.CreateEntry(name);
        entry.ExternalAttributes = attributes;
        using var writer = new StreamWriter(entry.Open());
        writer.Write(text);
    }

    private static void WriteTarGz(string path, Action<TarWriter> write)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip);
        write(writer);
    }

    private static void AddTar(TarWriter writer, string name, string text) =>
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });

    private static void Run(string file, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, file + ": " + error);
    }

    private sealed class InlineProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => report(value);
    }

    /// <summary>Máy chủ HTTP tối thiểu trên 127.0.0.1; tự viết để trả được cả phản hồi hỏng (đứt giữa chừng, sai độ dài, đứng im).</summary>
    private sealed class LocalServer : IDisposable
    {
        public sealed record Response(int Status, byte[] Body, long? DeclaredLength, string? Location = null, bool HoldOpen = false);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Dictionary<string, Response> _routes = new();
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        public LocalServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        private int Port { get; }

        public int Requests => _requests;

        /// <summary>Chỉ cho tải từ đúng máy chủ này.</summary>
        public UpdaterOptions Options => new() { AllowUrl = url => url.IsLoopback && url.Port == Port };

        public static Response Ok(byte[] body) => new(200, body, body.Length);

        public static Response Redirect(string location) => new(302, [], 0, location);

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        public void Map(string path, Response response) => _routes[path] = response;

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var path = (await reader.ReadLineAsync(_stop.Token))?.Split(' ')[1] ?? "/";
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token)))
                    {
                    }

                    Interlocked.Increment(ref _requests);
                    var response = _routes.GetValueOrDefault(path) ?? new Response(404, [], 0);
                    var head = new StringBuilder($"HTTP/1.1 {response.Status} X\r\nConnection: close\r\n");
                    if (response.DeclaredLength is { } length)
                    {
                        head.Append($"Content-Length: {length}\r\n");
                    }

                    if (response.Location != null)
                    {
                        head.Append($"Location: {response.Location}\r\n");
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head + "\r\n"), _stop.Token);
                    await stream.WriteAsync(response.Body, _stop.Token);
                    if (response.HoldOpen)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
