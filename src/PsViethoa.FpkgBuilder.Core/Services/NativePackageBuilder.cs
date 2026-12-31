using System.Text;
using System.Buffers.Binary;
using System.Globalization;
using LibProsperoPkg;
using LibProsperoPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services.Delta;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Tạo gói ứng dụng bằng LibProsperoPkg từ dự án GP5 của SDK Sony (<see cref="SonySdkProject"/>), không qua Publishing Tools.
/// Khác với đường "engine tích hợp" cũ (thư mục gương, như fpkg-gui): bố cục PlayGo, tệp giữ chỗ cho chunk rỗng, thư mục rỗng, sửa UCP/SELF,
/// param.json chuẩn hoá và danh sách tệp bị loại đều do cùng một mã với chế độ SDK Sony quyết định.
/// </summary>
public static class NativePackageBuilder
{
    /// <summary>Dấu trong <see cref="Exception.Data"/>: lỗi nằm ở nguồn và engine cũ cũng không cứu được, nên không chuyển sang nó.</summary>
    internal const string SourceFault = "psviethoa-source-fault";

    /// <summary>Engine này làm được lượt này không; false kèm lý do (đã dịch).</summary>
    public static bool Supports(BuildRequest request, SourceInfo source, out string? reason)
    {
        reason = !BuildEngine.KeysAvailable
            ? Loc.T("Native.NoKeys")
            : !FastNative.IsAvailable
            ? Loc.T("Native.NoLibrary")
            : SonySdkBuilder.Supports(request, source, out var unsupported) || (source.IsGp5 && unsupported == Loc.T("Sdk.NoGp5Source") && Gp5SourceView.IsApplication(source.Path)) ? null
            : SonySdkToolchain.IsSupported ? unsupported
            : Loc.T(request.Kind != PackageKind.Application || source.IsGp5 ? "Native.OnlyApplication" : "Native.OnlyPlaintext");
        return reason == null;
    }

    /// <summary>Ghi dự án vào <paramref name="workFolder"/> (thư mục tạm của lượt này) và báo những gì đã sửa so với nguồn.</summary>
    public static NativePackageProject Prepare(BuildRequest request, string appFolder, SonySdkSourcePlan plan, string workFolder, Action<LogEntry> log, CancellationToken cancellationToken, Gp5SourceView? view = null)
    {
        Directory.CreateDirectory(workFolder);
        var projectPath = Path.Combine(workFolder, Path.GetFileNameWithoutExtension(SonySdkBuilder.PackageFileName(request.ContentId, request.Version, patch: !string.IsNullOrWhiteSpace(request.SdkReferencePackage))) + ".gp5");
        var project = SonySdkProject.Create(
            appFolder,
            projectPath,
            request.Passcode,
            path => path,
            // Bản cập nhật giữ attributePub của nguồn như bộ công cụ gốc: cỡ phần cập nhật không nói lên cỡ của game.
            plan with { AutoSizeProfile = string.IsNullOrWhiteSpace(request.SdkReferencePackage) ? SonySdkPackageSize.Sdk279 : null },
            cancellationToken,
            ddsConverter: (dds, png, preserveAlpha) => File.WriteAllBytes(png, ProsperoDdsEncoder.DecodeDdsToPng(File.ReadAllBytes(dds), preserveAlpha)));
        if (project.UnsupportedPaths is { Count: > 0 } unsupported)
        {
            // Publishing Tools từ chối những tên này. Trong đó tên có chữ ngoài ASCII thì engine cũ cũng ghi sai ("?" thay cho từng chữ), nên lỗi phải tới người dùng;
            // tên có '%', ';' hay dấu chấm ở cuối thì engine cũ ghi đúng.
            var foreign = unsupported.Where(path => !Ascii.IsValid(path)).ToList();
            var shown = SonySdkToolchain.IsSupported || foreign.Count == 0 ? unsupported : foreign;
            var error = new InvalidDataException(Loc.F(
                SonySdkToolchain.IsSupported ? "Sdk.PathUnsupported" : foreign.Count > 0 ? "Native.NamesNotAscii" : "Native.NamesUnusual",
                shown.Count,
                string.Join(", ", shown.Take(8)) + (shown.Count > 8 ? ", …" : string.Empty)));
            if (foreign.Count > 0)
            {
                error.Data[SourceFault] = true;
            }

            throw error;
        }

        view?.ApplyPlayGo(project.ProjectPath);
        LogProject(project, plan, workFolder, log);
        var native = NativePackageProject.Create(project, appFolder, plan.SceSysOverlay, cancellationToken);
        if (native.ConvertedElfs.Count > 0)
        {
            log(new LogEntry(LogLevel.Warning, Loc.F("Native.ElfConverted", native.ConvertedElfs.Count, Summarize(native.ConvertedElfs))));
        }

        if (native.EncodedDds.Count > 0)
        {
            log(new LogEntry(LogLevel.Info, Loc.F("Native.DdsEncoded", string.Join(", ", native.EncodedDds))));
        }

        return native;
    }

    /// <summary>
    /// <see cref="BuildRequest.SdkKeepIntermediate"/>: để .gp5, tệp scenario và .gp5-assets/&lt;tên&gt; cạnh gói như chế độ SDK Sony. Dự án được ghi trong thư mục tạm nên
    /// mọi đường dẫn trỏ vào đó được đổi sang chỗ mới; đường dẫn tới nguồn giữ nguyên.
    /// </summary>
    public static void KeepProject(NativePackageProject project, string workFolder, string outputFolder, Action<LogEntry> log)
    {
        var stem = Path.GetFileNameWithoutExtension(project.ProjectPath);
        var assets = Path.Combine(SonySdkProject.AssetsFolderName, stem);
        var source = Path.Combine(workFolder, assets);
        if (Directory.Exists(source))
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(outputFolder, assets, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        // Tên thật (/private/var/…) chứa tên ngắn (/var/…) nên phải đổi trước.
        var text = File.ReadAllText(project.ProjectPath);
        foreach (var folder in new[] { SonySdkProject.RealPath(workFolder), Path.GetFullPath(workFolder) }.Distinct())
        {
            text = text.Replace(SonySdkProject.EscapeAttribute(folder), SonySdkProject.EscapeAttribute(SonySdkProject.RealPath(outputFolder)), StringComparison.Ordinal);
        }

        File.WriteAllText(Path.Combine(outputFolder, stem + ".gp5"), text);
        var scenario = stem + ".playgo-scenario.json";
        if (File.Exists(Path.Combine(workFolder, scenario)))
        {
            File.Copy(Path.Combine(workFolder, scenario), Path.Combine(outputFolder, scenario), overwrite: true);
        }

        log(new LogEntry(LogLevel.Info, Loc.F("Native.ProjectKept", stem + ".gp5", SonySdkProject.AssetsFolderName + "/" + stem)));
    }

    /// <summary>
    /// CNT mẫu: LibProsperoPkg dựng một gói thu nhỏ chỉ có sce_sys, từ đó lấy ảnh, license, khoá gói, UCP… đúng như nó vẫn làm. Mọi bảng phụ thuộc
    /// nội dung game được <see cref="NativePackageWriter"/> thay và niêm phong lại.
    /// </summary>
    private static byte[] BuildContainerTemplate(BuildRequest request, NativePackageProject project, string workFolder, CancellationToken cancellationToken)
    {
        var output = Path.Combine(workFolder, "container-out");
        var temporary = Path.Combine(workFolder, "container-tmp");
        Directory.CreateDirectory(temporary);
        var options = BuildEngine.CreateOptions(request, workFolder, KrakenBackendKind.BuiltIn, null, cancellationToken);
        options.OutputFolder = output;
        options.TemporaryDirectory = temporary;
        options.SourceMode = ProsperoSourceMode.Gp5Project;
        options.ProjectFilePath = project.TemplateProjectPath;
        options.SourceFolder = Path.GetDirectoryName(project.TemplateProjectPath)!;
        options.PlayGoChunkCount = 1;
        options.PlayGoLanguageMask = ulong.MaxValue;
        options.OverrideSourcePlayGoLanguages = false;
        options.SdkVersionOverride = null;
        options.OuterPfsSeed = OuterImage.PlainMarker.ToArray();
        options.KrakenCompressionLevel = 1;
        return ReadContainer(ProsperoPackageBuilder.Build(options, _ => { }).OutputPath);
    }

    /// <summary>Khối CNT của một gói đầy đủ.</summary>
    internal static byte[] ReadContainer(string package)
    {
        using var stream = File.OpenRead(package);
        var header = new byte[0x60];
        stream.ReadExactly(header);
        stream.Position = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(0x58));
        var fields = new byte[0x5A0];
        stream.ReadExactly(fields);
        var container = new byte[BinaryPrimitives.ReadInt64BigEndian(fields.AsSpan(0x4B8))];
        stream.Position -= fields.Length;
        stream.ReadExactly(container);
        return container;
    }

    /// <summary>Kiểm thử cố định thời điểm ghi vào gói cho riêng lượt của nó.</summary>
    internal static readonly AsyncLocal<DateTimeOffset?> BuildTimeForTests = new();

    /// <summary>Cách chọn khối của bản cập nhật trong các phép thử so với Publishing Tools; null = cách của ứng dụng.</summary>
    internal static readonly AsyncLocal<DeltaOptions?> UpdateOptionsForTests = new();

    /// <summary>
    /// Thời điểm ghi vào gói, thứ duy nhất thay đổi giữa hai lượt cùng nguồn. Biến <c>PSVIETHOA_BUILD_TIME</c> (giây Unix, có thể có phần lẻ) cố
    /// định nó để đối chiếu từng byte với một gói có sẵn.
    /// </summary>
    public static DateTimeOffset BuildTime() =>
        BuildTimeForTests.Value ??
        (double.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_BUILD_TIME"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? DateTimeOffset.UnixEpoch.AddMilliseconds(Math.Round(seconds * 1000))
            : DateTimeOffset.UtcNow);

    /// <summary>Ghi gói; trả về đường dẫn.</summary>
    public static string Build(BuildRequest request, NativePackageProject project, string workFolder, DateTimeOffset time, Action<string> report, Func<string, bool>? diskFull, CancellationToken cancellationToken, Action<long, long, long>? bytes = null)
    {
        var output = Path.Combine(request.OutputFolder, SonySdkBuilder.PackageFileName(request.ContentId, request.Version));
        NativePackageWriter.Write(CreateInput(request, project, workFolder, output, time, diskFull, bytes, cancellationToken), report, cancellationToken);
        return output;
    }

    /// <summary>Ghi bản cập nhật đứng trên <paramref name="reference"/> và / hoặc gói đầy đủ đi kèm; đường dẫn null = không ghi tệp đó.</summary>
    public static DeltaWriteResult BuildUpdate(BuildRequest request, NativePackageProject project, DeltaReference reference, string? updatePath, string? fullPath, string workFolder, DateTimeOffset time, Action<string> report, Func<string, bool>? diskFull, CancellationToken cancellationToken, Action<long, long, long>? bytes = null) =>
        DeltaPackageWriter.Write(CreateInput(request, project, workFolder, updatePath ?? fullPath!, time, diskFull, bytes, cancellationToken), reference, updatePath, fullPath, UpdateOptionsForTests.Value ?? new DeltaOptions(), report, cancellationToken);

    private static NativePackageInput CreateInput(BuildRequest request, NativePackageProject project, string workFolder, string output, DateTimeOffset time, Func<string, bool>? diskFull, Action<long, long, long>? bytes, CancellationToken cancellationToken) => new()
    {
        ContentId = request.ContentId,
        Passcode = request.Passcode,
        ProjectPath = project.ProjectPath,
        Files = project.Files,
        Folders = project.Folders,
        ContainerTemplate = BuildContainerTemplate(request, project, workFolder, cancellationToken),
        ParamJson = NativePackageWriter.BuildParamJson(project.ParamJson, time, project.HasSound),
        ScenarioJson = project.ScenarioJson,
        Level = request.KrakenLevel,
        Threads = request.Threads,
        LiveThreads = request.LiveThreads,
        BuildTime = time,
        OutputPath = output,
        DiskFull = diskFull,
        Progress = bytes,
    };

    /// <summary>Những gì dự án đã đổi so với nguồn, cùng câu chữ với chế độ SDK Sony.</summary>
    private static void LogProject(SonySdkProjectResult project, SonySdkSourcePlan plan, string baseFolder, Action<LogEntry> log)
    {
        log(new LogEntry(LogLevel.Info, Loc.F("Sdk.ParamNormalized", Path.GetRelativePath(SonySdkProject.RealPath(baseFolder), SonySdkProject.RealPath(project.ParamJsonPath)), project.ParamChanges.Count == 0 ? Loc.T("Sdk.ParamUnchanged") : string.Join(" · ", project.ParamChanges))));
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
    }

    private static string Summarize(IReadOnlyList<string> items) =>
        string.Join(", ", items.Take(12)) + (items.Count > 12 ? ", …" : string.Empty);
}
