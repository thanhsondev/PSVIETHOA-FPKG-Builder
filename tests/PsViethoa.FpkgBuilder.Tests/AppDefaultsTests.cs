using System.Text.RegularExpressions;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Mặc định của ứng dụng là mặc định của bản 3.4.0: giao diện mới không được lặng lẽ đổi một tuỳ chọn đóng gói nào. Dự án kiểm thử không tham chiếu App nên đọc thẳng
/// mã nguồn của AppSettings.
/// </summary>
public sealed class AppDefaultsTests
{
    /// <summary>Giá trị khởi tạo trong AppSettings.cs của 3.4.0; null = không ghi gì (false, 0 hoặc null). Không có các mục của giao diện Giáng sinh và hộp chọn giao diện: 3.5 đã bỏ.</summary>
    private static readonly (string Name, string? Value)[] Version340 =
    [
        ("SourcePath", "string.Empty"),
        ("ExFat", "ExFatStrategy.Auto"),
        ("SourceMode", "SourceMode.Auto"),
        ("Language", @"""en"""),
        ("LanguageRevision", null),
        ("OutputFolder", "string.Empty"),
        ("OutputFolderAuto", "true"),
        ("TemporaryFolder", "string.Empty"),
        ("ContentId", "string.Empty"),
        ("Title", "string.Empty"),
        ("Version", "VersionHelper.Default"),
        ("Kind", "PackageKind.Application"),
        ("ImageMode", "OuterImageMode.PlaintextNoAuth"),
        ("KrakenBackend", "KrakenBackendKind.Auto"),
        ("KrakenLevel", "BuildRequest.DefaultKrakenLevel"),
        ("Threads", null),
        ("PfsFormat", "PfsFormat.V2"),
        ("KrakenBlockKiB", "BuildRequest.DefaultKrakenBlockKiB"),
        ("ShufflePattern", "ShufflePatternKind.None"),
        ("ShuffleAnalysis", null),
        ("SkipPfsInputCheck", null),
        ("LayoutOptimization", "true"),
        ("ForceStandardDrm", "true"),
        ("UseSonySdk", "true"),
        ("SdkPrescan", "true"),
        ("SdkKeepIntermediate", null),
        ("SdkPlayGoFallback", "true"),
        ("SdkKeepEmptyFolders", "true"),
        ("SdkFillEmptyChunks", "true"),
        ("SdkRetailPlayGoScenarios", null),
        ("SdkCompressionLevel", null),
        ("PlayGoChunks", "BuildRequest.DefaultPlayGoChunks"),
        ("PlayGoDefaultsRevision", null),
        ("OutputAutoRevision", null),
        ("SdkOptionsRevision", null),
        ("LowerRequiredFirmware", "true"),
        ("FullVerify", null),
        ("Deterministic", "true"),
        ("ComputeSha256", null),
        ("PreventSleep", "true"),
        ("OverrideSdk", null),
        ("SdkMajor", "1"),
        ("PublishingToolsPath", "string.Empty"),
        ("AdvancedExpanded", null),
        ("AutoScrollLog", "true"),
        ("Theme", @"""Dark"""),
        ("SecurityNoticeRevision", null),
        ("WindowWidth", "1320"),
        ("WindowHeight", "880"),
        ("ExtractMode", null),
        ("LastPage", null),
        ("Ps4OutputFolder", null),
        ("ZstdSourcePath", null),
        ("ZstdOutputFolder", null),
        ("ZstdLevel", "5"),
        ("ZstdMode", null),
        ("Ps4FullVerify", null),
        ("FtpHosts", "new()"),
        ("FtpParallelFiles", "4"),
        ("FtpThreadsPerFile", "4"),
        ("FtpLocalFolder", null),
        ("FtpAutoThreads", "true"),
        ("FtpExistsPolicy", @"""Resume"""),
        ("SaveHost", null),
        ("SaveAccountId", null),
        ("SavePort", null),
        ("SaveUserId", null),
        ("SaveTitleId", null),
        ("SaveInstall", "true"),
        ("Animations", "true"),
        ("QueueConcurrency", "2"),
        ("ExtractPackagePath", "string.Empty"),
        ("ExtractOutputFolder", "string.Empty"),
        ("ExtractOutputAuto", "true"),
        ("RecentSources", "new()"),
        ("CheckUpdatesOnStartup", "true"),
        ("RemovePlayGoFiles", null),
        ("PreserveSourcePlayGoLayout", "true"),
        ("PlayGoLanguages", null),
        ("KeepDlcEmu", "true"),
        ("ClearVersionFileUri", "true"),
        ("RestoreMetadataOnline", null),
        ("ClearPlayGoAttributes", null),
        ("RemoveAmprLeftovers", "true"),
        ("RemoveDumpLeftovers", "true"),
        ("DokanPromptShown", null),
        ("LastUpdateCheckUtc", null),
        ("ExtractBaseFolder", "string.Empty"),
        ("RemotePkgBaseFolder", "string.Empty"),
        ("RemotePkgAutoFolder", "true"),
        ("RemotePkgOutputFolder", "string.Empty"),
        ("ShowSystemPanel", "true"),
        ("SystemPanelCollapsed", null),
        ("SystemPanelCpuName", "true"),
        ("SystemPanelCpuTemp", "true"),
        ("SystemPanelDisks", "true"),
        ("Host", "string.Empty"),
        ("Port", "2121"),
        ("User", "string.Empty"),
        ("LastUsed", null),
    ];

    [Fact]
    public void FreshSettings_HaveTheSameDefaultsAsVersion340()
    {
        var current = Regex.Matches(File.ReadAllText(Source("Services", "AppSettings.cs")), @"public [\w<>?,. ]+? (\w+) \{ get; set; \}(?: = ([^\r\n]*);)?")
            .GroupBy(match => match.Groups[1].Value)
            .ToDictionary(group => group.Key, group => group.First().Groups[2] is { Success: true } value ? value.Value : null);
        var changed = Version340.Where(old => current.TryGetValue(old.Name, out var now) && now != old.Value).Select(old => $"{old.Name}: {old.Value ?? "-"} -> {current[old.Name] ?? "-"}");
        Assert.Empty(changed);
        Assert.Empty(Version340.Select(old => old.Name).Except(current.Keys));
    }

    /// <summary>Chuyển cấu hình cũ sang giao diện mới không được đụng tới lựa chọn của người dùng.</summary>
    [Fact]
    public void UiMigration_KeepsWhatTheUserChose()
    {
        var source = File.ReadAllText(Source("Services", "AppSettings.cs"));
        var start = source.IndexOf("class UiMigration", StringComparison.Ordinal);
        var migration = source[start..source.IndexOf("class SettingsService", start, StringComparison.Ordinal)];
        var touched = Regex.Matches(migration, @"settings\.(\w+)\s*=[^=]").Select(match => match.Groups[1].Value).ToHashSet();
        Assert.Subset(new HashSet<string> { "CurrentConsole", "UiRevision" }, touched);
    }

    private static string Source(params string[] parts)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
        {
            var file = Path.Combine([folder.FullName, "src", "PsViethoa.FpkgBuilder.App", .. parts]);
            if (File.Exists(file))
            {
                return file;
            }
        }

        throw new FileNotFoundException(string.Join('/', parts));
    }
}
