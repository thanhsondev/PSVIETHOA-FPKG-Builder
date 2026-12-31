using System.Diagnostics;
using System.Text.Json.Nodes;
using LibProsperoPkg;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Kết quả tạo một gói DLC: đường dẫn tệp (null khi lỗi) và thông báo lỗi nếu có.</summary>
/// <param name="IsSkipped">Mục không phải DLC (vật phẩm dùng một lần, gói đăng ký…): không có gói, cũng không phải lỗi.</param>
public sealed record DlcBuildResult(DlcEmuEntry Entry, string? OutputPath, long Size, string? Error, bool IsSkipped = false)
{
    public bool Success => OutputPath != null;
}

/// <summary>Đang tạo gói thứ mấy, và cả lượt đã đi được bao nhiêu.</summary>
/// <param name="Done">Số mục đã qua.</param>
/// <param name="Percent">Phần trăm của riêng gói đang tạo.</param>
/// <param name="ReadBytes">Dữ liệu đã đóng của mọi gói, trên <paramref name="TotalBytes"/>.</param>
/// <param name="WrittenBytes">Các gói đã ghi ra bao nhiêu.</param>
public readonly record struct DlcProgress(int Done, int Total, string ContentId, double Percent, long ReadBytes, long TotalBytes, long WrittenBytes, bool IsChecking);

/// <summary>Tạo các gói DLC ở đâu và như thế nào.</summary>
public sealed record DlcBuildOptions
{
    public required string OutputFolder { get; init; }

    public required string TemporaryFolder { get; init; }

    public string? GameTitle { get; init; }

    /// <summary>Tên người dùng đặt cho từng DLC, theo Content ID ghi trong ini hoặc theo nhãn; DLC không có ở đây thì lấy tên từ bản dump hoặc từ ini.</summary>
    public IReadOnlyDictionary<string, string>? Names { get; init; }

    /// <summary>Thư mục game hoặc ảnh (.exfat, .ffpfsc, .ffpkg) có dữ liệu riêng của các DLC; chỉ được đọc. Null = chỉ tạo gói quyền.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Content ID của gói game mà các DLC đi cùng; null = giữ Content ID ghi trong ini.</summary>
    public string? GameContentId { get; init; }

    public OuterImageMode ImageMode { get; init; } = OuterImageMode.PlaintextNoAuth;

    public int Level { get; init; } = BuildRequest.SonyDefaultCompressionLevel;

    /// <summary>0 = mọi nhân.</summary>
    public int Threads { get; init; }

    public Func<int>? LiveThreads { get; init; }

    public string? PublishingToolsPath { get; init; }

    /// <summary>Đĩa đầy: true = thử lại.</summary>
    public Func<string, bool>? DiskFull { get; init; }

    public Func<IReadOnlyList<string>, OutputConflictChoice>? OutputConflict { get; init; }

    public Action<DlcProgress>? Progress { get; init; }

    /// <summary>Gọi sau từng gói: dừng giữa chừng thì những gói đã xong vẫn dùng được.</summary>
    public Action<DlcBuildResult>? Finished { get; init; }

    /// <summary>Kiểm thử tắt đi để so gói của engine này với gói của thư viện.</summary>
    internal bool UseOwnEngine { get; init; } = true;

    /// <summary>Các gói DLC đi cùng gói game mà <paramref name="request"/> tạo ra: cùng chỗ lưu, cùng mức nén, cùng số nhân.</summary>
    public static DlcBuildOptions For(BuildRequest request) => new()
    {
        OutputFolder = request.OutputFolder,
        TemporaryFolder = string.IsNullOrWhiteSpace(request.TemporaryFolder) ? BuildPreparer.SuggestTemporaryFolder(request.OutputFolder) : request.TemporaryFolder,
        GameTitle = request.Title,
        GameContentId = request.ContentId,
        SourcePath = request.SourcePath,
        Names = request.DlcNames,
        ImageMode = request.ImageMode,
        Level = request is { UseSonySdk: true, ImageMode: OuterImageMode.PlaintextNoAuth } ? request.SdkCompressionLevel ?? BuildRequest.SonyDefaultCompressionLevel : request.KrakenLevel,
        Threads = request.Threads,
        LiveThreads = request.LiveThreads,
        PublishingToolsPath = request.PublishingToolsPath,
    };
}

/// <summary>
/// Tạo các gói DLC cài được từ danh sách trong dlc_emu.ini của game.
/// <para>
/// Mỗi DLC thành một gói nội dung thêm đúng nghĩa của PS5: DLC chỉ là quyền thì gói rỗng, DLC có dữ liệu thì gói mang theo thư mục <c>mount_point</c> của nó. Máy ghi nó vào danh
/// sách nội dung thêm của game, đưa nó cho game khi game hỏi và gắn dữ liệu vào <c>/addcont0</c> (đo trên PS5 Pro FW 10.20 với game SDK 1, 4, 9 và 12). Điều kiện duy nhất: gói
/// game không mang bộ giả lập DLC, xem <see cref="DlcEmuInspector"/>.
/// </para>
/// <para>
/// Mọi gói đều ở dạng <see cref="ProsperoPackageMode.AdditionalContentData"/>. Dạng "chỉ có quyền" (PSAL, content_type 0x22) là CNT trần, không có FIH, không có PFS, nên
/// trình cài debug của PS5 từ chối; dạng có dữ liệu với thư mục rỗng thì cài được và vẫn mang đúng giấy phép RIF của Content ID đó.
/// </para>
/// <para>
/// Phần đầu gói (license, param.json, ảnh) luôn do LibProsperoPkg dựng. Dữ liệu thì trên macOS và Linux do engine của ứng dụng nén và ghi: DLC 16 GB mất hơn sáu phút bằng
/// bộ nén của thư viện. Cấu trúc hai bên giống nhau; engine này hỏng thì thư viện làm thay.
/// </para>
/// </summary>
public static class DlcPackageBuilder
{
    private const string Version = "01.000.000";

    /// <summary>Thấp nhất có thể: DLC không đòi máy cập nhật khi chính game đã chạy được.</summary>
    private const string AnySystem = "0x0100000000000000";

    /// <summary>Gói nhỏ cũng mất thời gian dựng: cho nó một phần của thanh tiến độ.</summary>
    internal const long SmallPackageWeight = 8L << 20;

    /// <summary>Hai tệp pfsdump ghi cạnh dữ liệu DLC; chúng không thuộc về DLC.</summary>
    private const string KeyFileName = "entitlement_key.dat";

    /// <summary>
    /// Tạo gói cho mọi DLC trong <paramref name="entries"/>. DLC có dữ liệu riêng mà bản dump không có thư mục đó thì vẫn ra gói quyền kèm cảnh báo: nhiều game để sẵn nội
    /// dung DLC trong game và chỉ thiếu quyền (The Last of Us Part I). Một gói hỏng không làm dừng các gói sau.
    /// </summary>
    public static IReadOnlyList<DlcBuildResult> BuildAll(IEnumerable<DlcEmuEntry> entries, DlcBuildOptions options, Action<LogEntry>? log, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(options.OutputFolder);
        Directory.CreateDirectory(options.TemporaryFolder);
        var list = entries as IReadOnlyList<DlcEmuEntry> ?? entries.ToList();
        var targets = list.Select(entry => entry.ContentIdFor(options.GameContentId)).ToList();
        if (options.OutputConflict != null)
        {
            var existing = Existing(list, options);
            if (existing.Count > 0 && !OutputConflict.Apply(existing, options.OutputConflict(existing), (from, to) =>
                    log?.Invoke(new LogEntry(LogLevel.Info, Loc.F("Plan.OutputKept", Path.GetFileName(from), to == null ? "—" : Path.GetFileName(to))))))
            {
                throw new OperationCanceledException();
            }
        }

        using var source = DlcSource.Open(options.SourcePath, options.TemporaryFolder, list, log, cancellationToken);
        var folders = source.DataFolders(list);
        var sizes = folders.Select(folder => folder == null ? 0 : FolderScanner.ScanFolder(folder, cancellationToken).TotalBytes).ToList();
        var total = sizes.Sum() + SmallPackageWeight * list.Count;
        long before = 0, written = 0, reported = 0;
        var results = new List<DlcBuildResult>();
        for (var index = 0; index < list.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (entry, folder, size, contentId) = (list[index], folders[index], sizes[index], targets[index]);
            Report(0, 0, false);
            if (!entry.IsAdditionalContent)
            {
                var skipped = Loc.F("Dlc.SkippedSection", entry.ContentId, entry.Section);
                log?.Invoke(new LogEntry(LogLevel.Info, skipped));
                results.Add(new DlcBuildResult(entry, null, 0, skipped, true));
            }
            else
            {
                Describe(entry, contentId, folder, size, log);
                var result = Build(entry, contentId, folder, source.GameFolder, options, log, Report, cancellationToken);
                written += result.Size;
                results.Add(result);
            }

            options.Finished?.Invoke(results[^1]);
            before += size + SmallPackageWeight;

            // Engine báo từng khối 256 KiB; người nhận chỉ cần mười lần mỗi giây.
            void Report(double percent, long bytes, bool isChecking)
            {
                var now = Environment.TickCount64;
                if (options.Progress != null && (percent is <= 0 or >= 100 || now - reported >= 100))
                {
                    reported = now;
                    options.Progress(new DlcProgress(index, list.Count, contentId, percent, Math.Min(total, before + (long)((size + SmallPackageWeight) * percent / 100)), total, written + bytes, isChecking));
                }
            }
        }

        options.Progress?.Invoke(new DlcProgress(list.Count, list.Count, string.Empty, 100, total, total, written, false));
        return results;
    }

    /// <summary>Tạo một gói. <paramref name="dataFolder"/> null = gói chỉ có quyền.</summary>
    public static DlcBuildResult BuildOne(DlcEmuEntry entry, DlcBuildOptions options, Action<LogEntry>? log, CancellationToken cancellationToken, string? dataFolder = null) =>
        Build(entry, entry.ContentIdFor(options.GameContentId), dataFolder, null, options, log, (_, _, _) => { }, cancellationToken);

    /// <summary>Các gói mà lượt này sẽ ghi đè trong thư mục lưu.</summary>
    internal static IReadOnlyList<string> Existing(IEnumerable<DlcEmuEntry> entries, DlcBuildOptions options) =>
        entries.Where(entry => entry.IsAdditionalContent).SelectMany(entry => OutputConflict.Find(options.OutputFolder, entry.ContentIdFor(options.GameContentId))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static void Describe(DlcEmuEntry entry, string contentId, string? folder, long size, Action<LogEntry>? log)
    {
        if (contentId != entry.ContentId)
        {
            log?.Invoke(new LogEntry(LogLevel.Info, Loc.F("Dlc.Retargeted", entry.ContentId, contentId)));
        }

        if (folder != null && entry.DataPath is { } named && !Path.GetFileName(folder).Equals(named[(named.LastIndexOf('/') + 1)..], StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke(new LogEntry(LogLevel.Warning, Loc.F("Dlc.FoundElsewhere", contentId, entry.MountPoint, Path.GetFileName(folder))));
        }

        log?.Invoke(folder != null ? new LogEntry(LogLevel.Info, Loc.F("Dlc.WithData", contentId, Formatters.Size(size), folder))
            : entry.IsLicenseOnly ? new LogEntry(LogLevel.Info, Loc.F("Dlc.LicenseOnly", contentId))
            : entry.ExpectsData ? new LogEntry(LogLevel.Warning, Loc.F("Dlc.NoDataFolder", contentId, entry.MountPoint))
            : IsMixedIntoTheGame(entry) ? new LogEntry(LogLevel.Warning, Loc.F("Dlc.InsideGame", contentId, entry.MountPoint))
            : new LogEntry(LogLevel.Info, Loc.F("Dlc.Entitlement", contentId)));
    }

    /// <summary>ini nói DLC đã cài và chỗ của nó là chính gốc game: chỉ bộ giả lập mới đưa được chỗ đó cho game, PS5 thì gắn gói DLC rỗng.</summary>
    private static bool IsMixedIntoTheGame(DlcEmuEntry entry) => !entry.NoExtraData && !entry.IsLicenseOnly && entry.MountPoint?.Trim().TrimEnd('/', '\\') is { } mount && mount.Equals("/app0", StringComparison.OrdinalIgnoreCase);

    private static DlcBuildResult Build(DlcEmuEntry entry, string contentId, string? dataFolder, string? gameFolder, DlcBuildOptions options, Action<LogEntry>? log, Action<double, long, bool> report, CancellationToken cancellationToken)
    {
        if (ContentIdHelper.TitleIdOf(contentId) == null)
        {
            var invalid = Loc.F("Dlc.BadContentId", contentId);
            log?.Invoke(new LogEntry(LogLevel.Error, invalid));
            return new DlcBuildResult(entry, null, 0, invalid);
        }

        var staging = Path.Combine(options.TemporaryFolder, "dlc-" + Guid.NewGuid().ToString("N")[..12]);
        // Gói được ghi trong một thư mục riêng cạnh chỗ của nó, xong mới đổi tên vào: dừng hay hỏng giữa chừng thì không có gói cụt mang tên thật, và gói cũ cùng tên còn nguyên tới lúc đó.
        var making = Path.Combine(options.OutputFolder, ".dlc-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(making);
            var watch = Stopwatch.StartNew();
            var work = new Work(entry, contentId, dataFolder, options, staging, making, Key(entry, dataFolder), log ?? (_ => { }), report, cancellationToken);
            if (gameFolder != null && !Directory.Exists(gameFolder))
            {
                // Rút ổ hay đổi tên thư mục giữa chừng: đi tiếp thì gói thiếu ảnh và conceptId mà không ai biết.
                throw new DirectoryNotFoundException(Loc.F("Fault.Missing", gameFolder));
            }

            WriteMetadata(work, gameFolder);
            log?.Invoke(new LogEntry(LogLevel.Info, Loc.F("Dlc.Named", contentId, work.Name)));
            var made = BuildPackage(work);
            cancellationToken.ThrowIfCancellationRequested();
            report(100, new FileInfo(made).Length, true);
            Check(made, options.ImageMode, cancellationToken);
            var package = Path.Combine(options.OutputFolder, Path.GetFileName(made));
            File.Move(made, package, overwrite: true);
            var size = new FileInfo(package).Length;
            log?.Invoke(new LogEntry(LogLevel.Success, Loc.F("Dlc.Built", contentId, Formatters.Size(size), Formatters.Duration(watch.Elapsed))));
            return new DlcBuildResult(entry, package, size, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // Thư viện bị cắt giữa lúc ghi có thể báo lỗi khác: người dùng chỉ bấm Dừng, không phải gói này hỏng.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            log?.Invoke(new LogEntry(LogLevel.Error, Loc.F("Dlc.Failed", contentId, ex.Message)));
            return new DlcBuildResult(entry, null, 0, ex.Message);
        }
        finally
        {
            BuildEngine.TryDeleteDirectory(making);
            BuildEngine.TryDeleteDirectory(staging);
        }
    }

    /// <summary>Một gói đang tạo.</summary>
    private sealed record Work(DlcEmuEntry Entry, string ContentId, string? DataFolder, DlcBuildOptions Options, string Staging, string Making, byte[] Key, Action<LogEntry> Log, Action<double, long, bool> Report, CancellationToken Cancellation)
    {
        /// <summary>Tên hiện trên PS5.</summary>
        public string Name { get; set; } = Entry.Label;

        /// <summary>Thư mục chỉ có sce_sys của gói: thư viện dựng phần đầu gói từ đây.</summary>
        public string Metadata => Path.Combine(Staging, "meta");

        public string Temporary => Path.Combine(Staging, "tmp");
    }

    /// <summary>Khoá quyền: ini, rồi tệp pfsdump lấy từ máy thật, rồi số mặc định của bộ giả lập.</summary>
    private static byte[] Key(DlcEmuEntry entry, string? dataFolder)
    {
        if (entry.EntitlementKey != null || dataFolder == null || !File.Exists(Path.Combine(dataFolder, KeyFileName)))
        {
            return entry.Key;
        }

        var saved = File.ReadAllBytes(Path.Combine(dataFolder, KeyFileName));
        return saved.Length == 16 ? saved : (entry with { EntitlementKey = System.Text.Encoding.ASCII.GetString(saved).Trim() }).Key;
    }

    private static string BuildPackage(Work work)
    {
        if (work.DataFolder == null)
        {
            return RunLibrary(work, work.Metadata, work.Making, null);
        }

        if (work.Options is { UseOwnEngine: true, ImageMode: OuterImageMode.PlaintextNoAuth } && FastNative.IsAvailable)
        {
            try
            {
                return WriteWithOwnEngine(work, work.DataFolder);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or IOException or UnauthorizedAccessException) && !work.Cancellation.IsCancellationRequested)
            {
                work.Log(new LogEntry(LogLevel.Warning, Loc.F("Native.FailedUsingOldEngine", ex.Message)));
            }
        }

        return BuildWithLibrary(work, work.DataFolder);
    }

    /// <summary>
    /// sce_sys của gói: param.json và ảnh của chính DLC nếu bản dump có, không thì một param.json tối thiểu và ảnh mượn của game. PS5 hiện tên và ảnh này trong danh sách nội
    /// dung thêm của game.
    /// </summary>
    private static void WriteMetadata(Work work, string? gameFolder)
    {
        var system = Directory.CreateDirectory(Path.Combine(work.Metadata, "sce_sys")).FullName;
        Directory.CreateDirectory(work.Temporary);
        var own = work.DataFolder == null ? null : Path.Combine(work.DataFolder, "sce_sys");
        var game = gameFolder == null ? null : Path.Combine(gameFolder, "sce_sys");
        File.WriteAllText(Path.Combine(system, "param.json"), Param(work, ReadParam(own), ReadParam(game)));
        foreach (var folder in new[] { own, game })
        {
            if (folder != null && CopyIcon(folder, system, work.Cancellation))
            {
                break;
            }
        }
    }

    private static string Param(Work work, JsonObject? own, JsonObject? game)
    {
        var given = work.Options.Names is { } names ? names.GetValueOrDefault(work.Entry.ContentId) ?? names.GetValueOrDefault(work.Entry.Label) : null;
        var chosen = string.IsNullOrWhiteSpace(given) ? null : given.Trim();
        var original = DlcPlan.OwnName(work.Entry, own == null ? null : System.Text.Encoding.UTF8.GetBytes(own.ToJsonString())) ?? DlcPlan.DefaultName(work.Entry, work.Options.GameTitle);
        work.Name = chosen ?? original;
        var param = own ?? [];
        param["contentId"] = work.ContentId;
        param["titleId"] = ContentIdHelper.TitleIdOf(work.ContentId);
        param["requiredSystemSoftwareVersion"] = AnySystem;
        param["contentVersion"] ??= Version;
        param["masterVersion"] ??= "01.00";
        if (game?["conceptId"] is { } concept)
        {
            // Trang của game trên PS5 đi theo conceptId; DLC phải mang số của chính game nó mở khoá.
            param["conceptId"] = concept.DeepClone();
        }

        if (param["localizedParameters"] is not JsonObject || (chosen != null && chosen != original))
        {
            param["localizedParameters"] = new JsonObject { ["defaultLanguage"] = "en-US", ["en-US"] = new JsonObject { ["titleName"] = work.Name } };
        }

        // Hai khoá chỉ dành cho ứng dụng.
        param.Remove("applicationDrmType");
        param.Remove("applicationCategoryType");
        return param.ToJsonString();
    }

    private static JsonObject? ReadParam(string? folder)
    {
        try
        {
            return folder != null && Path.Combine(folder, "param.json") is var path && File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// icon0.png 512×512 RGB cùng bản DDS của nó; ảnh kiểu khác được chuyển sang kiểu đó. DDS thiếu thì bộ mã hoá của ứng dụng làm; không có bộ đó thì bỏ ảnh, vì thư viện mất
    /// nửa phút cho mỗi ảnh.
    /// </summary>
    private static bool CopyIcon(string folder, string target, CancellationToken cancellationToken)
    {
        var (png, dds, icon) = (Path.Combine(folder, "icon0.png"), Path.Combine(folder, "icon0.dds"), Path.Combine(target, "icon0.png"));
        try
        {
            byte[]? image = null;
            if (IsPlainIcon(png))
            {
                File.WriteAllBytes(icon, File.ReadAllBytes(png));
                image = File.Exists(dds) && SceSysDds.Matches(png, dds) ? File.ReadAllBytes(dds) : null;
            }
            else if (File.Exists(png) && FastNative.IsAvailable)
            {
                PictureRepair.Convert(png, icon, alpha: false, (512, 512));
            }

            image ??= File.Exists(icon) && FastNative.IsAvailable ? SceSysDds.Encode(icon, cancellationToken) : null;
            if (image != null)
            {
                File.WriteAllBytes(Path.Combine(target, "icon0.dds"), image);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ImageMagick.MagickException)
        {
        }

        // Ảnh không có DDS đi kèm thì thư viện tự dựng DDS, rất lâu.
        File.Delete(icon);
        return false;
    }

    private static bool IsPlainIcon(string png)
    {
        if (!File.Exists(png))
        {
            return false;
        }

        var header = new byte[33];
        using var stream = File.OpenRead(png);
        return stream.ReadAtLeast(header, header.Length, false) == header.Length &&
               header.AsSpan(12, 14).SequenceEqual(new byte[] { (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 2, 0, 0, 0, 2, 0, 8, 2 });
    }

    private static string RunLibrary(Work work, string folder, string output, Action<string>? lines)
    {
        var backend = BuildPreparer.ResolveBackend(new BuildRequest { PublishingToolsPath = work.Options.PublishingToolsPath }, out var publishingTools);
        return ProsperoPackageBuilder.Build(new ProsperoBuildOptions
        {
            Mode = ProsperoPackageMode.AdditionalContentData,
            OutputFormat = ProsperoOutputFormat.DebugImage,
            SourceMode = ProsperoSourceMode.Folder,
            SourceFolder = folder,
            OutputFolder = output,
            TemporaryDirectory = work.Temporary,
            ContentId = work.ContentId,
            PrimaryId = work.ContentId,
            TitleId = ContentIdHelper.TitleIdOf(work.ContentId)!,
            Title = work.Name,
            Version = Version,
            Passcode = new string('0', 32),
            EntitlementKey = work.Key,
            // Mặc định của thư viện là 100 chunk mà 99 chunk rỗng, và PS5 coi chunk rỗng là chưa cài xong.
            PlayGoChunkCount = 1,
            UsePublisherPprNaps = true,
            KrakenCompressionLevel = work.Options.Level,
            KrakenMaxDegreeOfParallelism = work.Options.Threads,
            KrakenBackend = backend == KrakenBackendKind.PublishingTools ? ProsperoKrakenBackend.PublishingToolsRequired : ProsperoKrakenBackend.BuiltIn,
            PublishingToolsLibraryPath = publishingTools,
            PublisherImageMode = work.Options.ImageMode == OuterImageMode.Native ? ProsperoPublisherImageMode.Native : ProsperoPublisherImageMode.PlaintextNoAuth,
            GenerateParamJsonIfMissing = true,
            DeterministicBuild = true,
            TimeStamp = NativePackageBuilder.BuildTime().UtcDateTime,
            CancellationToken = work.Cancellation,
        }, lines ?? (_ => { })).OutputPath;
    }

    /// <summary>Tệp của DLC, cùng luật bỏ tệp với bộ công cụ SDK Sony, theo thứ tự của nó.</summary>
    private static List<string> DataFiles(string folder, out List<string> skipped, out List<string> emptyFolders)
    {
        var (files, left, empty) = (new List<string>(), new List<string>(), new List<string>());
        Walk(new DirectoryInfo(folder), string.Empty);
        (skipped, emptyFolders) = (left, empty);
        return files.OrderBy(path => path, PythonCaseFold.NameComparer).ToList();

        bool Walk(DirectoryInfo directory, string prefix)
        {
            var any = false;
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                var relative = prefix + item.Name;
                if (item is DirectoryInfo child)
                {
                    if (JunkFileFinder.IsJunkDirectoryName(item.Name))
                    {
                        left.Add(relative);
                        continue;
                    }

                    any = true;
                    if (!Walk(child, relative + "/") && !relative.Equals("sce_sys", StringComparison.OrdinalIgnoreCase))
                    {
                        empty.Add(relative);
                    }
                }
                else if (JunkFileFinder.IsJunkFileName(item.Name) || relative.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase) || SonySdkProject.SkipReason(relative, new HashSet<string>()) != null)
                {
                    left.Add(relative);
                }
                else
                {
                    any = true;
                    files.Add(relative);
                }
            }

            return any;
        }
    }

    private static string WriteWithOwnEngine(Work work, string folder)
    {
        var template = NativePackageBuilder.ReadContainer(RunLibrary(work, work.Metadata, Path.Combine(work.Staging, "container"), null));
        var entries = Delta.DeltaCnt.ParseEntries(template);
        var converted = new List<string>();
        List<InnerFile> files = [new("sce_sys/pfs-version.dat", null, System.Text.Encoding.ASCII.GetBytes(Version), Version.Length, 0, false)];
        files.AddRange(DataFiles(folder, out var skipped, out var empty).Select(path => NativePackageProject.AddFile(path, Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar)), 0, converted)));
        LogSkipped(work, skipped);
        if (converted.Count > 0)
        {
            work.Log(new LogEntry(LogLevel.Warning, Loc.F("Native.ElfConverted", converted.Count, string.Join(", ", converted.Take(12)))));
        }

        var output = Path.Combine(work.Making, SonySdkBuilder.PackageFileName(work.ContentId, Version));
        NativePackageWriter.Write(new NativePackageInput
        {
            ContentId = work.ContentId,
            Passcode = new string('0', 32),
            ProjectPath = string.Empty,
            Files = files,
            // Thư viện luôn đặt một thư mục "data" vào ảnh của gói DLC.
            Folders = [.. empty, "data"],
            ContainerTemplate = template,
            ParamJson = entries.First(entry => entry.Id == Delta.DeltaCnt.ParamJson).Data,
            ScenarioJson = entries.First(entry => entry.Id == Delta.DeltaCnt.PlayGoScenarioJson).Data,
            Level = work.Options.Level,
            Threads = work.Options.Threads,
            LiveThreads = work.Options.LiveThreads,
            BuildTime = NativePackageBuilder.BuildTime(),
            OutputPath = output,
            DiskFull = work.Options.DiskFull,
            IsAddon = true,
            Progress = (done, total, written) => work.Report(done * 100.0 / Math.Max(1, total), written, false),
        }, _ => { }, work.Cancellation);
        return output;
    }

    /// <summary>Bộ nén của thư viện (Windows: của Publishing Tools). Nguồn được đọc qua thư mục gương, không bị ghi thêm gì.</summary>
    private static string BuildWithLibrary(Work work, string folder)
    {
        DataFiles(folder, out var skipped, out _);
        LogSkipped(work, skipped);
        var add = Directory.EnumerateFiles(work.Metadata, "*", SearchOption.AllDirectories).ToDictionary(file => Path.GetRelativePath(work.Metadata, file).Replace('\\', '/'), file => file);
        // Thư mục tạm nằm trên ổ không tạo được liên kết (exFAT trên Windows) thì gương dựng ở thư mục tạm của hệ thống.
        using var mirror = SourceMirror.CreateInAny(folder, BuildEngine.MirrorWorkFolders(work.Temporary), new MirrorPlan([.. skipped, "sce_sys"], new Dictionary<string, byte[]>(), add, []), work.Log, force: true)
                           ?? throw new IOException(Loc.F("Dlc.MirrorFailed", folder));
        var tracker = new ProgressTracker(Stopwatch.StartNew(), PhaseCatalog.LibraryPhases);
        return RunLibrary(work, mirror.Path, work.Making, line =>
        {
            if (tracker.TryUpdate(line, out var now))
            {
                work.Report(now.OverallPercent, 0, false);
            }
        });
    }

    private static void LogSkipped(Work work, List<string> skipped)
    {
        if (skipped.Count > 0)
        {
            work.Log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Skipped", skipped.Count, string.Join(", ", skipped.Take(12)) + (skipped.Count > 12 ? ", …" : string.Empty))));
        }
    }

    /// <summary>Gói sai không bao giờ được báo là xong.</summary>
    private static void Check(string package, OuterImageMode mode, CancellationToken cancellationToken)
    {
        PackageVerifier.Verify(package, mode, false, cancellationToken);
        var contents = PackageVerifier.VerifyContents(package, new string('0', 32), false, cancellationToken);
        if (!contents.IsValid)
        {
            throw new InvalidDataException(string.Join("; ", contents.Issues.Take(3)));
        }
    }
}
