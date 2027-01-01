using System.Diagnostics;
using System.Globalization;
using System.Text;
using LibProsperoPkg;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Gói tạo bằng SDK Sony.</summary>
/// <param name="OutputPath">Tệp .pkg cuối.</param>
/// <param name="ProjectPath">Tệp .gp5 giữ lại cạnh gói (như build-from-folder.ps1).</param>
/// <param name="LogFolder">Thư mục &lt;tên&gt;-build-logs với 01-create-gp5.log, 02-img-create.log, 03-postprocess.log.</param>
public sealed record SonySdkBuildResult(string OutputPath, string ProjectPath, string LogFolder, IReadOnlyList<string> Warnings, SonySdkConversionReport? Report, string? RemasteredPath = null)
{
    /// <summary>sdkVersion / requiredSystemSoftwareVersion của param.json chuẩn hoá đưa cho SDK (để biết SDK có ghi lại khác đi không).</summary>
    public (string? Sdk, string? Required) ParamVersions { get; init; }

    /// <summary>Bản update: những tệp của thư mục update đã vào gói nguyên vẹn (không kể tệp được sửa hay thay khi chuẩn bị).</summary>
    public IReadOnlyList<string> UpdateFiles { get; init; } = [];
}

/// <summary>
/// Tạo gói theo chuẩn của bộ sdk-fpkg279-fix15 (profile <c>sdk279-plaintext-direct-v6</c>), đúng các bước và đúng tên tệp của
/// <c>build-from-folder.ps1</c>: [1/3] <c>&lt;tên&gt;.gp5</c> + <c>&lt;tên&gt;.playgo-scenario.json</c> trong thư mục xuất, [2/3]
/// Publishing Tools 2.79 đã vá tạo <c>&lt;tên&gt;.sdk-plaintext.pkg</c> (<c>img_create --oformat nwonly</c>), [3/3] chuyển sang gói
/// tương thích LibProsperoPkg (PLAINTEXT_NOAUTH) rồi bỏ gói thô. GP5, scenario và thư mục <c>&lt;tên&gt;-build-logs</c> được giữ lại
/// như bản gốc; <c>.naps_metric.json</c> bị xoá như bản gốc (không -KeepIntermediate).
/// </summary>
public static class SonySdkBuilder
{
    private static readonly SemaphoreSlim VcInstallGate = new(1, 1);

    /// <summary>
    /// Lượt tạo gói này dùng được SDK Sony không. Bộ công cụ chỉ hỗ trợ gói ứng dụng (APP/nwonly) dạng lớp ngoài không mã hoá,
    /// dựng từ thư mục (dự án GP5 có sẵn của người dùng đi qua engine tích hợp).
    /// </summary>
    public static bool Supports(BuildRequest request, SourceInfo source, out string? reason)
    {
        reason = request.Kind != PackageKind.Application
            ? Loc.T("Sdk.OnlyApplication")
            : request.ImageMode != OuterImageMode.PlaintextNoAuth
                ? Loc.T("Sdk.OnlyPlaintext")
                : source.IsGp5
                    ? Loc.T("Sdk.NoGp5Source")
                    : null;
        return reason == null;
    }

    /// <summary>Tiền tố tên tệp của bản vá, để gói update không trùng tên / không bị nhầm với gói gốc.</summary>
    public const string PatchPrefix = "UPDATE_";

    /// <summary>
    /// Gói đầy đủ đi kèm bản vá: tên gói thường (không tiền tố UPDATE_) với đuôi .remastered.pkg —
    /// &lt;contentId&gt;-A&lt;vv&gt;-V&lt;vv&gt;.remastered.pkg. Publishing Tools ghi nó ra là &lt;gói&gt;.pkg.remastered.pkg; công cụ đổi tên khi hoàn tất.
    /// </summary>
    public static string CompanionFileName(string contentId, string version) =>
        Path.GetFileNameWithoutExtension(PackageFileName(contentId, version)) + CompanionExtension;

    public const string CompanionExtension = ".remastered.pkg";

    /// <summary>Tên tệp gói giống engine tích hợp: &lt;contentId&gt;-A&lt;vv&gt;-V&lt;vv&gt;.pkg; bản vá thêm <see cref="PatchPrefix"/> ở đầu.</summary>
    public static string PackageFileName(string contentId, string version, bool patch = false)
    {
        var component = ProsperoContentVersion.ParseOrDefault(version).PackageNameComponent;
        return $"{(patch ? PatchPrefix : string.Empty)}{contentId}-A{component}-V{component}.pkg";
    }

    /// <summary>Các tệp phụ mà một lượt SDK để lại cạnh gói: .gp5, .playgo-scenario.json, thư mục -build-logs, .gp5-assets/&lt;tên&gt;.</summary>
    public static IEnumerable<string> Artifacts(string outputFolder, string contentId, string version, bool patch = false)
    {
        var stem = Path.GetFileNameWithoutExtension(PackageFileName(contentId, version, patch));
        yield return Path.Combine(outputFolder, stem + ".gp5");
        yield return Path.Combine(outputFolder, stem + ".playgo-scenario.json");
        yield return Path.Combine(outputFolder, stem + "-build-logs");
        yield return Path.Combine(outputFolder, SonySdkProject.AssetsFolderName, stem);
    }

    public const string DdsConverterFileName = "prospero-dds2png.exe";

    public static async Task<SonySdkBuildResult> BuildAsync(
        SonySdkRuntime runtime,
        BuildRequest request,
        string appFolder,
        SonySdkSourcePlan plan,
        Action<LogEntry> log,
        Action<BuildPhase, double, string?> progress,
        CancellationToken cancellationToken,
        Action<long, long>? sizes = null)
    {
        // Môi trường chạy: Visual C++ runtime.
        progress(PhaseCatalog.SdkRuntime, 0, null);
        if (!SonySdkToolchain.VcRuntimeInstalled)
        {
            // Hàng chờ chạy song song: chỉ một lượt cài Visual C++ (vc_redist từ chối chạy hai bản cài cùng lúc), các lượt khác chờ.
            await VcInstallGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!SonySdkToolchain.VcRuntimeInstalled)
                {
                    log(new LogEntry(LogLevel.Warning, Loc.T("Sdk.VcRuntimeInstalling")));
                    var installed = await Task.Run(
                        () => SonySdkToolchain.InstallVcRuntime(message => log(new LogEntry(LogLevel.Info, message)), TimeSpan.FromMinutes(10)),
                        cancellationToken).ConfigureAwait(false);
                    if (!installed)
                    {
                        throw new InvalidOperationException(Loc.T("Sdk.VcRuntimeMissing"));
                    }
                }
            }
            finally
            {
                VcInstallGate.Release();
            }
        }

        progress(PhaseCatalog.SdkRuntime, 100, null);
        cancellationToken.ThrowIfCancellationRequested();

        // Tên tệp như build-from-folder.ps1: mọi thứ nằm cạnh gói cuối trong thư mục xuất, gốc tên = tên gói.
        var finalPath = Path.Combine(request.OutputFolder, PackageFileName(request.ContentId, request.Version, patch: !string.IsNullOrWhiteSpace(request.SdkReferencePackage)));
        var stem = Path.GetFileNameWithoutExtension(finalPath);
        var projectPath = Path.Combine(request.OutputFolder, stem + ".gp5");
        var scenarioPath = Path.Combine(request.OutputFolder, stem + ".playgo-scenario.json");
        var rawPath = Path.Combine(request.OutputFolder, stem + ".partial.pkg");
        var metricPath = rawPath + ".naps_metric.json";
        var logFolder = Path.Combine(request.OutputFolder, stem + "-build-logs");
        var assetsFolder = Path.Combine(request.OutputFolder, SonySdkProject.AssetsFolderName, stem);
        var warnings = new List<string>();

        // Publishing Tools không mở được đường dẫn có ký tự ngoài ASCII (dòng lệnh ANSI, src_path trong GP5): thư mục nguồn và
        // thư mục xuất (chứa cả .gp5-assets) đi qua bí danh ASCII khi cần; đường dẫn thật ghi trong nhật ký.
        using var aliases = SonySdkPathAliases.Create(SonySdkPathAliases.DefaultBases(request.TemporaryFolder, request.OutputFolder), log);
        var realSource = SonySdkProject.RealPath(appFolder);
        var realOutput = SonySdkProject.RealPath(request.OutputFolder);
        aliases.Add(realSource, "src");
        aliases.Add(realOutput, "out");
        if (!string.IsNullOrWhiteSpace(plan.OverlayRoot))
        {
            // Thư mục update của bản vá: tệp của nó cũng được GP5 trỏ thẳng tới.
            aliases.Add(SonySdkProject.RealPath(plan.OverlayRoot), "upd");
        }

        // Bản vá: gói gốc phải hợp lệ (cùng Content ID, phiên bản thấp hơn) và không trùng tệp sẽ ghi; thư mục của nó cũng qua bí danh.
        string? referencePath = null;
        if (!string.IsNullOrWhiteSpace(request.SdkReferencePackage))
        {
            var reference = await Task.Run(() => SonySdkPatchReference.Inspect(request.SdkReferencePackage!, request.Passcode, cancellationToken), cancellationToken).ConfigureAwait(false);
            // Phiên bản của bản mới: ô "Phiên bản" khi công cụ ghi nó vào gói; không thì param.json của thư mục update (nếu có) hoặc của nguồn.
            var newVersion = request.SdkApplyPackageDetails && !string.IsNullOrWhiteSpace(request.Version)
                ? request.Version
                : (plan.OverlayRoot is { } overlay ? SonySdkPatchReference.SourceContentVersion(overlay) : null) ?? SonySdkPatchReference.SourceContentVersion(appFolder);
            if (SonySdkPatchReference.Mismatch(reference, request.ContentId, newVersion) is { } mismatch)
            {
                throw new InvalidDataException(mismatch);
            }

            referencePath = SonySdkProject.RealPath(reference.Path);
            if (string.Equals(referencePath, SonySdkProject.RealPath(finalPath), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(referencePath, SonySdkProject.RealPath(Path.Combine(request.OutputFolder, CompanionFileName(request.ContentId, request.Version))), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Loc.F("Patch.ReferenceIsOutput", referencePath));
            }

            aliases.Add(Path.GetDirectoryName(referencePath)!, "ref");
            log(new LogEntry(LogLevel.Info, Loc.F("Patch.Building", reference.Path, reference.ContentVersion ?? "—", Formatters.Size(reference.Length))));
        }

        // KHÔNG giải liên kết (RealPath) cho từng tệp ở đây: 95 000 tệp × mở handle từng thành phần đường dẫn trên ổ USB là hàng phút.
        // Thư mục gốc đã được giải sẵn, mọi đường dẫn tệp do bộ duyệt sinh ra đều nằm dưới gốc đó nên chỉ cần thay tiền tố bí danh.
        string ToolPath(string path) => runtime.ToolPath(aliases.Map(path));
        var realRawPath = SonySdkProject.RealPath(rawPath);

        // pic*.dds không có PNG: bộ chuyển đổi của bộ công cụ (prospero-dds2png.exe) khôi phục PNG.
        var converterPath = Path.Combine(runtime.ToolkitRoot, DdsConverterFileName);
        Action<string, string, bool>? converter = File.Exists(converterPath)
            ? (dds, png, preserveAlpha) =>
            {
                var arguments = new List<string> { ToolPath(dds), ToolPath(png) };
                if (preserveAlpha)
                {
                    arguments.Add("--preserve-alpha");
                }

                var (exit, output) = SonySdkRunner.RunToolAsync(runtime, converterPath, arguments, cancellationToken).GetAwaiter().GetResult();
                if (exit != 0)
                {
                    throw new InvalidOperationException(Loc.F("Sdk.DdsConvertFailed", Path.GetFileName(dds), exit, output.Trim()));
                }
            }
            : null;
        if (aliases.Count > 0)
        {
            log(new LogEntry(LogLevel.Info, Loc.T("Sdk.AliasNote")));
        }

        string? sdkTemp = null;
        try
        {
            foreach (var stale in new[] { projectPath, scenarioPath, rawPath, metricPath })
            {
                DeleteQuietly(stale);
            }

            // Như -Force của build-from-folder.ps1: bỏ .gp5-assets/<tên> của lần trước rồi tạo lại.
            BuildEngine.TryDeleteDirectory(assetsFolder);
            Directory.CreateDirectory(logFolder);

            // [1/3] GP5 + scenario. Như build-from-folder.ps1 của fix12: gói đầy đủ tự chọn attributePub (--auto-size-profile sdk279);
            // bản vá giữ attributePub của nguồn vì kích thước phần vá không quyết định được kích thước gói remastered.
            if (referencePath == null)
            {
                plan = plan with { AutoSizeProfile = SonySdkPackageSize.Sdk279 };
            }
            else
            {
                log(new LogEntry(LogLevel.Info, Loc.T("Sdk.AutoSizeReference")));
            }

            progress(PhaseCatalog.SdkProject, 0, null);
            var project = await Task.Run(
                () => SonySdkProject.Create(
                    appFolder,
                    projectPath,
                    request.Passcode,
                    ToolPath,
                    plan,
                    cancellationToken,
                    count => progress(PhaseCatalog.SdkProject, 0, Loc.F("Sdk.Listed", count.ToString("N0", CultureInfo.CurrentCulture))),
                    converter),
                cancellationToken).ConfigureAwait(false);
            WriteLog(Path.Combine(logFolder, "01-create-gp5.log"), project.Report);
            (string? Sdk, string? Required) paramVersions = default;
            try
            {
                var normalizedParams = PackageInspector.ParseParamJson(File.ReadAllBytes(project.ParamJsonPath));
                paramVersions = (normalizedParams.SdkVersion, normalizedParams.RequiredSystemSoftwareVersion);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
            }

            // Tên Publishing Tools từ chối ("invalid attribute value dst_path"): dừng ngay với danh sách tệp thay vì để SDK tự dừng sau vài phút.
            if (project.UnsupportedPaths is { Count: > 0 } unsupported)
            {
                throw new InvalidDataException(Loc.F("Sdk.PathUnsupported", unsupported.Count, string.Join(", ", unsupported.Take(8)) + (unsupported.Count > 8 ? ", …" : string.Empty)));
            }

            log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Step1", project.FileCount, Formatters.Size(project.TotalBytes), project.ProjectPath)));
            log(new LogEntry(LogLevel.Info, Loc.F("Sdk.ParamNormalized", Path.GetRelativePath(request.OutputFolder, project.ParamJsonPath), project.ParamChanges.Count == 0 ? Loc.T("Sdk.ParamUnchanged") : string.Join(" · ", project.ParamChanges))));
            if (plan.OverlayRoot != null)
            {
                log(new LogEntry(LogLevel.Success, Loc.F("Patch.OverlaySummary", project.OverlayReplaced.Count, project.OverlayAdded.Count, Summarize(project.OverlayReplaced.Concat(project.OverlayAdded).ToList()))));
                if (project.OverlayReplaced.Count + project.OverlayAdded.Count == 0)
                {
                    throw new InvalidDataException(Loc.F("Patch.OverlayEmpty", plan.OverlayRoot));
                }
            }

            foreach (var png in project.RecoveredPngs)
            {
                log(png.Describe());
            }

            if (project.RepairedSelfs.Count > 0)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.SelfRepaired", project.RepairedSelfs.Count, Summarize(project.RepairedSelfs.Select(item => item.Relative + " (" + item.Repairs + ")").ToList()))));
            }

            if (project.RepairedUcps.Count > 0)
            {
                log(new LogEntry(LogLevel.Warning, Loc.F("Sdk.UcpRepaired", project.RepairedUcps.Count, Summarize(project.RepairedUcps.ToList()))));
            }

            if (project.InvalidUcps.Count > 0)
            {
                log(new LogEntry(LogLevel.Warning, Loc.F("Plan.UcpInvalid", string.Join("; ", project.InvalidUcps.Select(item => item.Relative + " (" + item.Error + ")")))));
            }

            // UDS theo npbind.dat (bộ fix15): sửa digest giữ dữ liệu, hoặc UCP rỗng thay cho tệp thiếu/không đọc được.
            if (project.UdsFixes.Where(fix => !fix.Stub).Select(fix => fix.Relative).ToList() is { Count: > 0 } udsRepaired)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.UdsRepaired", Summarize(udsRepaired))));
            }

            if (project.UdsFixes.Where(fix => fix.Stub).Select(fix => fix.Relative + " (" + fix.NpCommunicationId + ")").ToList() is { Count: > 0 } udsStubbed)
            {
                log(new LogEntry(LogLevel.Warning, Loc.F("Sdk.UdsStubbed", Summarize(udsStubbed))));
            }

            if (project.SizeSelection is { } size)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.PackageSize", Formatters.Size(project.SizeInputs.Bytes), project.SizeInputs.Files.ToString("N0", CultureInfo.CurrentCulture), Formatters.Size(size.EstimatedBytes), size.AttributePub, size.MountLevel)));
                if (size.MountLevel != project.OriginalMountLevel)
                {
                    log(new LogEntry(LogLevel.Warning, Loc.F("Sdk.MountLevelLowered", project.OriginalMountLevel, size.MountLevel)));
                }

                if (size.EstimatedBytes > SonySdkPackageSize.ProfileLimit(SonySdkPackageSize.Sdk279))
                {
                    log(new LogEntry(LogLevel.Warning, Loc.F("Sdk.PackageSizeOverLimit", Formatters.Size(size.EstimatedBytes), Formatters.Size(SonySdkPackageSize.ProfileLimit(SonySdkPackageSize.Sdk279)))));
                }
            }

            // Bố cục nguồn (fix15): bao nhiêu tệp nằm ở chunk khác 0 theo bảng của gói gốc. Bố cục dự phòng: mọi tệp game ở chunk 0, đã báo khi lập kế hoạch.
            if (plan.PlayGo is { IsTrivial: false, SourceLayout: not null } structure)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.PlayGoMapped", structure.Chunks.Count, project.PlayGoMappedFiles, project.FileCount - 1 - project.PlayGoMappedFiles)));
            }
            else if (plan.PlayGo is { IsTrivial: false, ScriptLayout: false })
            {
                log(new LogEntry(LogLevel.Info, Loc.T(project.ScenarioFromSource ? "Sdk.PlayGoScenarioOriginal" : "Sdk.PlayGoScenarioGenerated")));
            }

            if (project.Excluded.Count > 0)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Skipped", project.Excluded.Count, Summarize(project.Excluded))));
            }

            // Tách hai loại: gộp chung từng làm "._dlc_emu.ini (tệp rác)" đứng ngay sau "bộ giả lập DLC…" và đọc thành "đã xoá dlc_emu.ini"
            // (issue #9). Tệp "._tên" là bản phụ macOS ghi khi chép qua ổ exFAT/FAT, tệp thật cùng tên vẫn vào gói.
            if (project.SkippedJunk is { Count: > 0 } junk)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.SkippedJunk", junk.Count, Summarize(junk))));
            }

            if (project.SkippedByOption is { Count: > 0 } byOption)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.SkippedByOption", byOption.Count, Summarize(byOption))));
            }

            if (project.KeptEmptyDirectories.Count > 0)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.EmptyDirsKept", project.KeptEmptyDirectories.Count, Summarize(project.KeptEmptyDirectories.Select(path => path + "/").ToList()))));
            }

            if (project.FilledChunks.Count > 0)
            {
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.PlayGoChunksFilled", project.FilledChunks.Count, Summarize(project.FilledChunks.Select(chunk => chunk.ToString(CultureInfo.InvariantCulture)).ToList()))));
            }

            progress(PhaseCatalog.SdkProject, 100, null);

            // Windows Defender quét mỗi tệp ở lần mở đầu tiên (~11 ms) trong khi Publishing Tools mở tuần tự từng tệp: mở trước song song
            // (chỉ đọc) để kết quả quét có sẵn trong bộ nhớ đệm — không đổi GP5 hay gói, chỉ rút ngắn pha kiểm tra tệp của SDK.
            if (request.SdkPrescan && SonySdkPrescan.Applicable && project.SourceFiles is { Count: > 0 } sourceFiles)
            {
                progress(PhaseCatalog.SdkPrescan, 0, null);
                var parallelism = SonySdkPrescan.DefaultParallelism;
                var prescan = await Task.Run(
                    () => SonySdkPrescan.Run(
                        sourceFiles,
                        parallelism,
                        (done, total) => progress(PhaseCatalog.SdkPrescan, done * 100.0 / Math.Max(1, total), Loc.F("Sdk.PrescanProgress", done.ToString("N0", CultureInfo.CurrentCulture), total.ToString("N0", CultureInfo.CurrentCulture))),
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Prescanned", prescan.Files.ToString("N0", CultureInfo.CurrentCulture), Formatters.Duration(prescan.Elapsed), prescan.FilesPerSecond.ToString("N0", CultureInfo.CurrentCulture), parallelism, prescan.Failed)));
                progress(PhaseCatalog.SdkPrescan, 100, null);
                cancellationToken.ThrowIfCancellationRequested();
            }

            // Thư mục tạm riêng cho tiến trình SDK: TEMP/TMP của img_create trỏ vào thư mục tạm người dùng chọn.
            sdkTemp = Path.Combine(request.TemporaryFolder, "sdk-tmp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sdkTemp);

            // [2/3] Gói thô từ Publishing Tools
            log(new LogEntry(LogLevel.Info, Loc.T("Sdk.Step2")));
            progress(PhaseCatalog.SdkImage, 0, null);
            var imageStarted = DateTime.UtcNow;
            var imageWatch = Stopwatch.StartNew();
            var imageLog = Path.Combine(logFolder, "02-img-create.log");
            SonySdkImageResult image;
            var droppedParams = new List<string>();
            while (true)
            {
                try
                {
                    image = await SonySdkRunner.CreateImageAsync(
                        runtime,
                        ToolPath,
                        project.ProjectPath,
                        realRawPath,
                        compressionLevel: request.SdkCompressionLevel,
                        entry =>
                        {
                            if (entry.Level == LogLevel.Warning && entry.Message.StartsWith("SDK: ", StringComparison.Ordinal))
                            {
                                warnings.Add(entry.Message);
                            }

                            log(entry);
                        },
                        sdkProgress =>
                        {
                            var written = sdkProgress.BytesWritten > 0 ? Loc.F("Sdk.Written", Formatters.Size(sdkProgress.BytesWritten)) : null;
                            sizes?.Invoke(project.SizeInputs.Bytes, sdkProgress.BytesWritten);
                            progress(PhaseCatalog.SdkImage, sdkProgress.Percent, written);
                        },
                        cancellationToken,
                        temporaryFolder: sdkTemp,
                        referencePackagePath: referencePath,
                        threads: request.LiveThreads ?? (() => request.Threads)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    var levelArgument = request.SdkCompressionLevel is { } level ? "--compression_level " + level.ToString(CultureInfo.InvariantCulture) + " " : string.Empty;
                    WriteStageLog(imageLog, "img_create --oformat nwonly " + levelArgument + Quote(project.ProjectPath) + " " + Quote(rawPath), imageStarted, DateTime.UtcNow, "cancelled");
                    throw;
                }

                // Publishing Tools đi kèm có thể không biết khoá param.json của SDK mới hơn (vd flexContent của CoD MW 2019:
                // "Param flexContent: Unexpected parameter"). Bỏ khoá đó trong bản param.json dựng cho gói (nguồn giữ nguyên) rồi chạy lại.
                if (!image.Succeeded && droppedParams.Count < 8 && UnexpectedParam(image) is { } badParam && DropParamKey(project.ParamJsonPath, badParam))
                {
                    droppedParams.Add(badParam);
                    log(new LogEntry(LogLevel.Warning, Loc.F("Sdk.ParamDropped", badParam)));
                    try { if (File.Exists(realRawPath)) File.Delete(realRawPath); } catch (IOException) { }
                    imageStarted = DateTime.UtcNow;
                    imageWatch.Restart();
                    continue;
                }
                break;
            }

            WriteStageLog(imageLog, image.CommandLine, imageStarted, DateTime.UtcNow, image.ExitCode.ToString(CultureInfo.InvariantCulture), image.Errors.ToArray());
            if (!image.Succeeded)
            {
                throw new InvalidOperationException(Loc.F("Sdk.ImageFailed", SonySdkRunner.Describe(image)));
            }

            log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Step2Done", Formatters.Size(new FileInfo(rawPath).Length), Formatters.Duration(imageWatch.Elapsed))));
            cancellationToken.ThrowIfCancellationRequested();

            // Bản vá: gói delta không có header FIH (không chuyển đổi/kiểm tra kiểu gói đầy đủ được); SDK đã ghi kèm gói đầy đủ
            // <đầu ra>.remastered.pkg — đổi tên cả hai như build-from-folder.ps1 của fix8.
            if (referencePath != null)
            {
                var rawRemastered = rawPath + SonySdkPatchReference.RemasteredSuffix;
                if (!File.Exists(rawRemastered))
                {
                    throw new InvalidOperationException(Loc.F("Patch.NoRemastered", Path.GetFileName(rawRemastered)));
                }

                var finalRemastered = Path.Combine(request.OutputFolder, CompanionFileName(request.ContentId, request.Version));
                File.Move(rawPath, finalPath, overwrite: true);
                File.Move(rawRemastered, finalRemastered, overwrite: true);
                DeleteQuietly(metricPath);
                log(new LogEntry(LogLevel.Success, Loc.F("Patch.Done", Path.GetFileName(finalPath), Formatters.Size(new FileInfo(finalPath).Length), Path.GetFileName(finalRemastered), Formatters.Size(new FileInfo(finalRemastered).Length))));
                progress(PhaseCatalog.SdkConvert, 100, null);
                CleanIntermediate(request, projectPath, scenarioPath, assetsFolder, logFolder, stem, log);
                var touched = project.RepairedSelfs.Select(item => item.Relative).Concat(plan.Replace.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return new SonySdkBuildResult(finalPath, projectPath, logFolder, warnings, null, finalRemastered)
                {
                    ParamVersions = paramVersions,
                    UpdateFiles = project.OverlayReplaced.Concat(project.OverlayAdded).Where(name => !touched.Contains(name)).ToList(),
                };
            }

            // Bộ công cụ fix6 (profile direct-v3): img_create đã ghi thẳng gói PLAINTEXT_NOAUTH — chỉ đổi tên, không còn bước chuyển đổi.
            if (SonySdkConverter.IsAlreadyPlaintext(rawPath))
            {
                File.Move(rawPath, finalPath, overwrite: true);
                DeleteQuietly(metricPath);
                log(new LogEntry(LogLevel.Info, Loc.T("Sdk.Step3Direct")));
                progress(PhaseCatalog.SdkConvert, 100, null);
                CleanIntermediate(request, projectPath, scenarioPath, assetsFolder, logFolder, stem, log);
                return new SonySdkBuildResult(finalPath, projectPath, logFolder, warnings, null) { ParamVersions = paramVersions };
            }

            // [3/3] Bộ công cụ cũ (chưa có dấu plaintext): chuyển sang gói tương thích LibProsperoPkg (sửa tại chỗ rồi đổi tên)
            log(new LogEntry(LogLevel.Info, Loc.T("Sdk.Step3")));
            progress(PhaseCatalog.SdkConvert, 0, null);
            var convertStarted = DateTime.UtcNow;
            var convertLog = Path.Combine(logFolder, "03-postprocess.log");
            var convertCommand = "SonySdkConverter (postprocess-sdk279-plaintext.py port) " + Quote(rawPath) + " " + Quote(finalPath);
            SonySdkConversionReport report;
            try
            {
                report = await Task.Run(
                    () => SonySdkConverter.ConvertInPlace(rawPath, (percent, _) => progress(PhaseCatalog.SdkConvert, percent, null), cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                WriteStageLog(convertLog, convertCommand, convertStarted, DateTime.UtcNow, ex is OperationCanceledException ? "cancelled" : "1", ex.Message);
                throw;
            }

            File.Move(rawPath, finalPath, overwrite: true);
            DeleteQuietly(metricPath);
            WriteStageLog(
                convertLog,
                convertCommand,
                convertStarted,
                DateTime.UtcNow,
                "0",
                $"Created {finalPath}",
                $"Marked {report.OuterBlocks} outer-PFS blocks plaintext/no-auth; cleared {report.ClearedEncryptionFlags} CNT encryption flag(s).",
                $"Rebuilt {report.CntHeaderWrapBytes}-byte deterministic CNT RSA-3072 header wrap.",
                $"Repaired {report.PlayGoCrcBlocks} changed PlayGo mount-image CRC block(s).");
            log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Step3Done", report.OuterBlocks, report.ClearedEncryptionFlags, report.CntHeaderWrapBytes, report.PlayGoCrcBlocks)));
            CleanIntermediate(request, projectPath, scenarioPath, assetsFolder, logFolder, stem, log);
            progress(PhaseCatalog.SdkConvert, 100, null);
            return new SonySdkBuildResult(finalPath, projectPath, logFolder, warnings, report) { ParamVersions = paramVersions };
        }
        catch (Exception)
        {
            // Gói thô dở dang bỏ đi; GP5 và nhật ký giữ lại để tra lỗi (script gốc cũng để lại).
            DeleteQuietly(rawPath);
            DeleteQuietly(rawPath + SonySdkPatchReference.RemasteredSuffix);
            DeleteQuietly(metricPath);
            if (cancellationToken.IsCancellationRequested)
            {
                // Người dùng bấm Dừng: không có lỗi nào để tra, đừng để lại dự án dở trong thư mục xuất. Nhật ký vẫn ở lại như khi xong.
                CleanIntermediate(request, projectPath, scenarioPath, assetsFolder, logFolder, stem, _ => { });
            }

            throw;
        }
        finally
        {
            if (sdkTemp != null)
            {
                BuildEngine.TryDeleteDirectory(sdkTemp);
            }
        }
    }

    /// <summary>
    /// Như build-from-folder.ps1 của fix6: .gp5, .playgo-scenario.json và .gp5-assets/&lt;tên&gt; là đầu vào do công cụ tạo — xoá sau
    /// khi tạo gói xong (nhật ký giữ lại); <see cref="BuildRequest.SdkKeepIntermediate"/> giữ chúng cạnh gói để tra cứu.
    /// </summary>
    private static void CleanIntermediate(BuildRequest request, string projectPath, string scenarioPath, string assetsFolder, string logFolder, string stem, Action<LogEntry> log)
    {
        if (request.SdkKeepIntermediate)
        {
            log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Artifacts", Path.GetFileName(projectPath), Path.GetFileName(logFolder), SonySdkProject.AssetsFolderName + "/" + stem)));
            return;
        }

        DeleteQuietly(projectPath);
        DeleteQuietly(scenarioPath);
        BuildEngine.TryDeleteDirectory(assetsFolder);
        try
        {
            var assetsRoot = Path.GetDirectoryName(assetsFolder);
            if (assetsRoot != null && Directory.Exists(assetsRoot) && !Directory.EnumerateFileSystemEntries(assetsRoot).Any())
            {
                Directory.Delete(assetsRoot);
            }
        }
        catch (Exception)
        {
        }

        log(new LogEntry(LogLevel.Info, Loc.F("Sdk.Cleaned", Path.GetFileName(logFolder))));
    }

    private static string? UnexpectedParam(SonySdkImageResult image)
    {
        foreach (var line in image.Errors)
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"param\.json: Param ([A-Za-z0-9_]+): Unexpected parameter");
            if (m.Success)
            {
                return m.Groups[1].Value;
            }
        }

        return null;
    }

    private static bool DropParamKey(string paramJsonPath, string key)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(paramJsonPath)) is not System.Text.Json.Nodes.JsonObject node || !node.Remove(key))
        {
            return false;
        }

        SonySdkProject.WriteScriptText(paramJsonPath, PythonJson.Serialize(node) + "\n");
        return true;
    }

    private static string Quote(string value) => "\"" + value + "\"";

    private static string Summarize(IReadOnlyList<string> items) =>
        string.Join(", ", items.Take(12)) + (items.Count > 12 ? ", …" : string.Empty);

    /// <summary>02-img-create.log / 03-postprocess.log với đúng các khoá của build-from-folder.ps1 (command, started_utc, finished_utc, elapsed, exit_code).</summary>
    private static void WriteStageLog(string path, string command, DateTime started, DateTime finished, string exitCode, params string[] extra)
    {
        var builder = new StringBuilder();
        builder.Append("command=").Append(command).Append('\n');
        builder.Append("started_utc=").Append(started.ToString("o", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("finished_utc=").Append(finished.ToString("o", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("elapsed=").Append((finished - started).ToString("c", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("exit_code=").Append(exitCode).Append('\n');
        foreach (var line in extra)
        {
            builder.Append(line).Append('\n');
        }

        WriteLog(path, builder.ToString());
    }

    private static void WriteLog(string path, string content)
    {
        try
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
