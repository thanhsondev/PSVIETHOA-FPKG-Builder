using System.Diagnostics;
using System.Globalization;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Cli;

/// <summary>Bộ phân tích tham số dòng lệnh tối giản, không phụ thuộc thư viện ngoài.</summary>
internal sealed class Arguments
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);

    // Mọi giá trị của một tuỳ chọn lặp lại (ví dụ --include a --include b).
    private readonly Dictionary<string, List<string>> _multi = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Positionals { get; } = new();

    /// <summary>Tất cả giá trị của tuỳ chọn (theo thứ tự xuất hiện), rỗng nếu không có.</summary>
    public IReadOnlyList<string> GetAll(params string[] names)
    {
        var values = new List<string>();
        foreach (var name in names)
        {
            if (_multi.TryGetValue(name, out var list))
            {
                values.AddRange(list);
            }
        }

        return values;
    }

    private void Set(string name, string? value)
    {
        _options[name] = value;
        if (value != null)
        {
            if (!_multi.TryGetValue(name, out var list))
            {
                _multi[name] = list = new List<string>();
            }

            list.Add(value);
        }
    }

    public static Arguments Parse(IEnumerable<string> args)
    {
        var result = new Arguments();
        var list = args.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var token = list[i];
            if (token.StartsWith("--", StringComparison.Ordinal) && token.Length > 2)
            {
                var body = token[2..];
                var eq = body.IndexOf('=');
                if (eq > 0)
                {
                    result.Set(body[..eq], body[(eq + 1)..]);
                }
                else if (!body.Equals("yes", StringComparison.OrdinalIgnoreCase) && i + 1 < list.Count && IsValueToken(list[i + 1]))
                {
                    result.Set(body, list[++i]);
                }
                else
                {
                    result.Set(body, null);
                }
            }
            else if (token.StartsWith('-') && token.Length == 2 && !IsNumber(token))
            {
                var key = token[1..];
                if (i + 1 < list.Count && IsValueToken(list[i + 1]))
                {
                    result.Set(key, list[++i]);
                }
                else
                {
                    result.Set(key, null);
                }
            }
            else
            {
                result.Positionals.Add(token);
            }
        }

        return result;
    }

    /// <summary>Token đứng sau một tuỳ chọn là giá trị nếu không bắt đầu bằng '-' — trừ số âm (ví dụ --level -2, --shuffle-prediction-level -4).</summary>
    private static bool IsValueToken(string token) => !token.StartsWith('-') || IsNumber(token);

    private static bool IsNumber(string token) =>
        token.Length > 1 && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    public bool Has(params string[] names) => names.Any(_options.ContainsKey);

    public bool HasOnly(params string[] names) => _options.Keys.All(key => names.Contains(key, StringComparer.OrdinalIgnoreCase));

    public string? Get(params string[] names)
    {
        foreach (var name in names)
        {
            if (_options.TryGetValue(name, out var value))
            {
                return value;
            }
        }

        return null;
    }

    public int? GetInt(params string[] names) =>
        int.TryParse(Get(names), out var value) ? value : null;
}

internal static class CommandLine
{
    public static async Task<int> RunAsync(string[] args)
    {
        var arguments = Arguments.Parse(args);
        Loc.Current.SetLanguage(arguments.Get("lang") ?? Environment.GetEnvironmentVariable("FPKG_LANG") ?? Loc.DetectSystemLanguage());

        var command = arguments.Positionals.FirstOrDefault()?.ToLowerInvariant();
        if (command == null || arguments.Has("help", "h") || command is "help")
        {
            Console.WriteLine(Loc.T("Cli.Help"));
            Console.WriteLine();
            Console.WriteLine(Loc.T("Cli.Credits"));
            return command == null && !arguments.Has("help", "h") ? 1 : 0;
        }

        try
        {
            return command switch
            {
                "build" => await BuildAsync(arguments),
                "inspect" => Inspect(arguments),
                "install-dokan" => InstallDokan(),
                "dlc-from-ini" => DlcFromIni(arguments),
                "verify" => Verify(arguments),
                "clean-junk" => CleanJunk(arguments),
                "info" => Info(),
                "check-update" => CheckUpdate(),
                "pkg-info" => PackageCommands.Info(arguments),
                "pkg-list" => PackageCommands.List(arguments),
                "pkg-extract" => PackageCommands.Extract(arguments),
                "pkg-dlc-template" => PackageCommands.DlcTemplate(arguments),
                "ps5-status" or "ps5-send" or "ps5-install" or "ps5-uninstall" => await Ps5Commands.RunAsync(command, arguments),
                "ps4-info" => Ps4Commands.Info(arguments),
                "ps4-list" => Ps4Commands.List(arguments),
                "ps4-extract" => await Ps4Commands.ExtractAsync(arguments),
                "ps4-base" => await Ps4Commands.BaseAsync(arguments),
                "ps4-patch" => await Ps4Commands.PatchAsync(arguments),
                "ps4-dlc" => await Ps4Commands.DlcAsync(arguments),
                "ps4-merge" => await Ps4Commands.MergeAsync(arguments),
                "zstd-info" => ZstdCommands.Info(arguments),
                "zstd-list" => ZstdCommands.List(arguments),
                "zstd-pack" => ZstdCommands.Pack(arguments),
                "zstd-unpack" => ZstdCommands.Unpack(arguments),
                "zstd-reindex" => ZstdCommands.Reindex(arguments),
                "zstd-patch" => ZstdCommands.Patch(arguments),
                "zstd-undo" => ZstdCommands.Undo(arguments),
                _ => Unknown(command),
            };
        }
        catch (BuildValidationException ex)
        {
            Console.Error.WriteLine(Loc.T("Cli.InvalidArgs"));
            foreach (var error in ex.Errors)
            {
                Console.Error.WriteLine($"  - [{error.Field}] {error.Message}");
            }

            return 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(Loc.T("Cli.Canceled"));
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(Loc.F("Cli.Error", ex.Message));
            if (Environment.GetEnvironmentVariable("FPKG_DEBUG") == "1")
            {
                Console.Error.WriteLine(ex);
            }

            return 2;
        }
    }

    /// <summary>Gói trùng tên trong thư mục xuất: --overwrite ghi đè, --keep-existing giữ bản cũ, mặc định hỏi trên console.</summary>
    private static Func<IReadOnlyList<string>, OutputConflictChoice> ConflictPrompt(Arguments arguments) => existing =>
    {
        if (arguments.Has("overwrite"))
        {
            return OutputConflictChoice.Overwrite;
        }

        if (arguments.Has("keep-existing"))
        {
            return OutputConflictChoice.KeepExisting;
        }

        Console.WriteLine(Loc.F("Cli.ConflictFound", string.Join(", ", existing.Select(Path.GetFileName))));
        if (Console.IsInputRedirected)
        {
            Console.WriteLine(Loc.T("Cli.ConflictNeedChoice"));
            return OutputConflictChoice.Overwrite;
        }

        Console.Write(Loc.T("Conflict.Overwrite") + " [o] / " + Loc.T("Conflict.Keep") + " [k] / " + Loc.T("Common.Cancel") + " [c]? ");
        var key = Console.ReadLine()?.Trim().ToLowerInvariant();
        return key switch
        {
            "k" => OutputConflictChoice.KeepExisting,
            "c" => OutputConflictChoice.Cancel,
            _ => OutputConflictChoice.Overwrite,
        };
    };

    private static int Unknown(string command)
    {
        Console.Error.WriteLine(Loc.F("Cli.Unknown", command));
        return 1;
    }

    /// <summary>check-update: hỏi GitHub Releases xem có bản mới hơn phiên bản đang chạy không.</summary>
    private static int CheckUpdate()
    {
        try
        {
            var current = typeof(CommandLine).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var info = UpdateChecker.CheckAsync(current, UpdateChecker.PlatformAssetHint(), CancellationToken.None, UpdateChecker.PreferredAssetToken()).GetAwaiter().GetResult();
            Console.WriteLine(info.IsNewer
                ? Loc.F("Update.CliAvailable", info.LatestVersion, current, info.AssetUrl ?? info.ReleaseUrl)
                : Loc.F("Update.UpToDate", current, info.LatestVersion));
            if (info.AssetSha256 != null)
            {
                Console.WriteLine(Loc.F("Update.CliSha256", info.AssetName, info.AssetSha256));
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Loc.F("Update.Failed", ex.Message));
            return 2;
        }
    }

    private static int Info()
    {
        Console.WriteLine("PSVIETHOA FPKG Builder CLI");
        Console.WriteLine(Loc.T("Cli.Credits"));
        Console.WriteLine(Loc.F("Cli.Os", Environment.OSVersion, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture));
        Console.WriteLine(Loc.F("Cli.Runtime", Environment.Version, Environment.ProcessorCount));
        Console.WriteLine(Loc.F("Cli.Library", BuildEngine.LibraryVersion));
        Console.WriteLine(Loc.T(BuildEngine.KeysAvailable ? "Cli.KeysReady" : "Cli.KeysMissing"));
        var backend = BuildPreparer.ResolveBackend(new BuildRequest(), out var dll);
        Console.WriteLine(Loc.F("Cli.DefaultBackend", Describe(backend) + (dll != null ? " — " + dll : string.Empty)));
        Console.WriteLine(Loc.F("Cli.MountBackend", PsViethoa.FpkgBuilder.Core.ExFat.ImageMounter.BackendLabel));
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine(Loc.F("Cli.MountBundled", PsViethoa.FpkgBuilder.Core.ExFat.DokanInstaller.BundledInstallerPath ?? Loc.T("Cli.No")));
        }

        Console.WriteLine();
        Console.WriteLine(ComponentProbe.Report(ComponentProbe.Run(dll), Loc.T("Cli.ComponentsHeader")));
        return 0;
    }

    /// <summary>dlc-from-ini: tạo một gói DLC riêng cho từng mục trong dlc_emu.ini của game.</summary>
    private static int DlcFromIni(Arguments arguments)
    {
        var source = arguments.Positionals.Skip(1).FirstOrDefault() ?? arguments.Get("source", "s");
        if (string.IsNullOrWhiteSpace(source))
        {
            Console.Error.WriteLine(Loc.T("Cli.NeedSource"));
            return 1;
        }

        var only = arguments.GetAll("dlc") is { Count: > 0 } chosen ? chosen : null;
        var entries = DlcEmuIni.Read(source, CancellationToken.None).Where(entry => DlcPlan.IsChosen(entry, only)).ToList();
        if (entries.Count == 0)
        {
            Console.Error.WriteLine(Loc.T("Cli.DlcNeedIni"));
            return 1;
        }

        var output = arguments.Get("output", "o") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source)) ?? ".", "dlc-pkg");
        Console.WriteLine(Loc.T("Cli.DlcHeader"));
        foreach (var entry in entries)
        {
            Console.WriteLine($"  - {entry.ContentId} ({(entry.DownloadStatus.Length > 0 ? entry.DownloadStatus : entry.Section)})");
        }

        // Chỉ có tệp ini: game nằm cùng thư mục với nó.
        var game = source.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(Path.GetFullPath(source))! : source;
        var metadata = MetadataReader.Read(game, CancellationToken.None);
        var percent = -1;
        var results = DlcPackageBuilder.BuildAll(entries, new DlcBuildOptions
        {
            OutputFolder = output,
            TemporaryFolder = arguments.Get("temp") ?? BuildPreparer.SuggestTemporaryFolder(output),
            GameTitle = arguments.Get("title", "t") ?? (metadata.HasParamJson ? metadata.Title : null),
            Names = DlcNames(arguments),
            GameContentId = arguments.Has("keep-content-id") ? null : arguments.Get("content-id") ?? metadata.ContentId,
            SourcePath = game,
            ImageMode = string.Equals(arguments.Get("image"), "native", StringComparison.OrdinalIgnoreCase) ? OuterImageMode.Native : OuterImageMode.PlaintextNoAuth,
            Level = arguments.GetInt("level") ?? BuildRequest.SonyDefaultCompressionLevel,
            Threads = arguments.GetInt("threads", "j") ?? 0,
            OutputConflict = ConflictPrompt(arguments),
            Progress = progress =>
            {
                // Mỗi 5% một dòng: DLC có dữ liệu có thể lớn hàng chục GB.
                var now = progress.TotalBytes > 0 ? (int)(progress.ReadBytes * 20 / progress.TotalBytes) * 5 : 0;
                if (Interlocked.Exchange(ref percent, now) < now)
                {
                    Console.WriteLine(Loc.F("Cli.DlcProgress", now, Math.Min(progress.Done + 1, progress.Total), progress.Total, Formatters.Size(progress.ReadBytes), Formatters.Size(progress.TotalBytes)));
                }
            },
        }, entry => Console.WriteLine("  " + entry.Message), CancellationToken.None);
        var ok = results.Count(result => result.Success);
        var wanted = results.Count(result => !result.IsSkipped);
        Console.WriteLine(Loc.F("Cli.DlcSummary", ok, wanted, Path.GetFullPath(output)));
        return ok == wanted && ok > 0 ? 0 : 2;
    }

    /// <summary>--dlc-name &lt;NHÃN&gt;=&lt;tên&gt;, lặp lại được: tên DLC hiện trên PS5.</summary>
    private static Dictionary<string, string> DlcNames(Arguments arguments)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in arguments.GetAll("dlc-name"))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && eq < pair.Length - 1)
            {
                names[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
            }
        }

        return names;
    }

    /// <summary>Cài driver Dokan kèm theo (Windows) để gắn ảnh .exfat/.ffpfsc không sao chép.</summary>
    private static int InstallDokan()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine(Loc.T("Cli.DokanWindowsOnly"));
            return 1;
        }

        var result = PsViethoa.FpkgBuilder.Core.ExFat.DokanInstaller.Install(TimeSpan.FromMinutes(10));
        switch (result.Outcome)
        {
            case PsViethoa.FpkgBuilder.Core.ExFat.DokanInstallOutcome.Installed:
                Console.WriteLine(Loc.F("Cli.DokanInstalled", result.Detail ?? PsViethoa.FpkgBuilder.Core.ExFat.DokanInstaller.BundledVersion));
                return 0;
            case PsViethoa.FpkgBuilder.Core.ExFat.DokanInstallOutcome.AlreadyInstalled:
                Console.WriteLine(Loc.F("Cli.DokanAlready", result.Detail ?? "?"));
                return 0;
            case PsViethoa.FpkgBuilder.Core.ExFat.DokanInstallOutcome.RebootRequired:
                Console.WriteLine(Loc.T("Cli.DokanReboot"));
                return 0;
            case PsViethoa.FpkgBuilder.Core.ExFat.DokanInstallOutcome.Cancelled:
                Console.WriteLine(Loc.T("Cli.DokanCancelled"));
                return 3;
            case PsViethoa.FpkgBuilder.Core.ExFat.DokanInstallOutcome.NotBundled:
                Console.Error.WriteLine(Loc.T("Cli.DokanNotBundled"));
                return 2;
            default:
                Console.Error.WriteLine(Loc.F("Cli.DokanFailed", result.ExitCode, result.Detail ?? string.Empty));
                return 2;
        }
    }

    private static string Describe(KrakenBackendKind backend) => Loc.T(backend switch
    {
        KrakenBackendKind.PublishingTools => "Cli.BackendNative",
        KrakenBackendKind.Uncompressed => "Cli.BackendNone",
        _ => "Cli.BackendBuiltIn",
    });

    private static string YesNo(bool value, bool loud = false) => Loc.T(value ? "Cli.Yes" : loud ? "Cli.NO" : "Cli.No");

    private static int Inspect(Arguments arguments)
    {
        var source = arguments.Positionals.Skip(1).FirstOrDefault() ?? arguments.Get("source", "s");
        if (string.IsNullOrWhiteSpace(source) || SourceLocator.Detect(source) == SourceKind.None)
        {
            Console.Error.WriteLine(Loc.T("Cli.NeedSource"));
            return 1;
        }

        var metadata = MetadataReader.Read(source, CancellationToken.None);
        if (metadata.IsGp5)
        {
            Console.WriteLine(Loc.F("Cli.SourceGp5", Path.GetFullPath(source), metadata.Gp5Layout ?? "—", metadata.Gp5RootFolder ?? "—"));
        }
        else if (metadata.IsExFat)
        {
            Console.WriteLine(metadata.IsPfsFileSystem
                ? Loc.F("Cli.SourcePfsFs", Path.GetFullPath(source), metadata.ContainerEntryName ?? "—", metadata.ContainerStoredLength is { } fsStored ? Formatters.Size(fsStored) : "—", metadata.AppRootInImage)
                : metadata.IsPfsContainer
                ? Loc.F("Cli.SourcePfs", Path.GetFullPath(source), metadata.ContainerEntryName ?? "—", metadata.ContainerStoredLength is { } stored ? Formatters.Size(stored) : "—", metadata.VolumeLabel ?? "—", metadata.AppRootInImage)
                : Loc.F("Cli.SourceExFat", Path.GetFullPath(source), metadata.VolumeLabel ?? "—", metadata.AppRootInImage));
        }
        else
        {
            Console.WriteLine(Loc.F("Cli.Folder", Path.GetFullPath(source)));
        }

        Console.WriteLine(Loc.F("Cli.Layout", YesNo(metadata.HasSceSys, loud: true), YesNo(metadata.HasEboot), YesNo(metadata.IconPath != null || metadata.IconBytes != null)));
        Console.WriteLine(metadata.HasParamJson
            ? Loc.F("Cli.Param", metadata.ContentId ?? "—", metadata.Version ?? "—", metadata.SdkMajor?.ToString() ?? "—", metadata.Title ?? "—")
            : Loc.T("Cli.NoParam") + (metadata.ParamJsonError != null ? " (" + metadata.ParamJsonError + ")" : string.Empty));
        Console.WriteLine(MetadataReader.DescribePlayGo(metadata, BuildRequest.DefaultPlayGoChunks, arguments.Has("remove-playgo")));

        var stats = FolderScanner.Scan(source, CancellationToken.None);
        Console.WriteLine(Loc.F("Cli.Stats", Formatters.Count(stats.FileCount), Formatters.Count(stats.DirectoryCount), Formatters.SizeWithBytes(stats.TotalBytes), Formatters.Size(stats.LargestFileBytes), stats.ScanDuration.TotalMilliseconds.ToString("0")));

        var junk = JunkFileFinder.Find(source, CancellationToken.None);
        Console.WriteLine(junk.Count == 0 ? Loc.T("Cli.NoJunk") : Loc.F("Cli.Junk", junk.Count));
        foreach (var item in junk.Take(10))
        {
            Console.WriteLine("  - " + item.Path);
        }

        Console.WriteLine(Loc.F("Cli.Ampr", metadata.Ampr.Relevant ? AmprInspector.Describe(metadata.Ampr) : Loc.T("Cli.AmprNone")));
        Console.WriteLine(Loc.F("Cli.DlcEmu", metadata.DlcEmu.Present ? DlcEmuInspector.Describe(metadata.DlcEmu) : Loc.T("Cli.DlcNone")));
        if (metadata.DlcEmu.Present)
        {
            var dlcEntries = DlcEmuIni.Read(source, CancellationToken.None);
            if (dlcEntries.Count > 0)
            {
                Console.WriteLine(Loc.T("Cli.DlcHeader"));
                foreach (var dlc in dlcEntries)
                {
                    Console.WriteLine($"  - {dlc.ContentId} ({dlc.DownloadStatus})");
                }
            }
        }

        var output = arguments.Get("output", "o") ?? BuildPreparer.SuggestOutputFolder(source);
        var temp = arguments.Get("temp") ?? BuildPreparer.SuggestTemporaryFolder(output);
        var staging = metadata.IsExFat && !PsViethoa.FpkgBuilder.Core.ExFat.ImageMounter.CanMountPath(source) ? stats.TotalBytes : 0;
        // Mặc định gói được ghi thẳng ra thư mục xuất (engine của ứng dụng hoặc SDK Sony); --no-sony-sdk, thiếu bộ công cụ hay dự án .gp5 thì có ảnh
        // trung gian.
        var sonySdk = !arguments.Has("no-sony-sdk") && !metadata.IsGp5 && (BuildRequest.DefaultNativeEngine != NativeEngineMode.Off || SonySdkToolchain.Resolve(out _) != null);
        var estimate = PackageSizeEstimator.Estimate(source, BuildRequest.SonyDefaultCompressionLevel, null, CancellationToken.None);
        if (estimate != null)
        {
            Console.WriteLine(Loc.F("Cli.Estimate", Formatters.Size(estimate.Bytes)));
        }

        var disk = DiskSpaceAdvisor.Check(output, temp, stats.TotalBytes, staging, sonySdk, estimate?.SpaceNeeded);
        Console.WriteLine(Loc.F("Cli.Disk", disk.Summary) + (disk.Sufficient ? string.Empty : Loc.T("Cli.DiskLow")));
        return 0;
    }

    private static int Verify(Arguments arguments)
    {
        var path = arguments.Positionals.Skip(1).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Console.Error.WriteLine(Loc.T("Cli.NeedPkg"));
            return 1;
        }

        var mode = string.Equals(arguments.Get("image"), "native", StringComparison.OrdinalIgnoreCase)
            ? OuterImageMode.Native
            : OuterImageMode.PlaintextNoAuth;
        var verification = PackageVerifier.Verify(path, mode, arguments.Has("sha256"), CancellationToken.None);
        PrintVerification(path, verification);

        // Kiểm tra nội dung bằng engine: nhanh mặc định, --full giải nén thử mọi tệp trong bộ nhớ.
        var passcode = arguments.Get("passcode") ?? new string('0', BuildRequest.PasscodeLength);
        ContentVerification contents;
        if (PackageCommands.Installed(arguments, path) is { } chain)
        {
            // Bản cập nhật cùng gói gốc: ghép trong bộ nhớ như máy sẽ làm.
            using var reference = Core.Services.Delta.DeltaReference.Open(chain[0], chain[1..^1]);
            contents = Core.Services.Delta.DeltaVerifier.Verify(path, reference, passcode, arguments.Has("full"), Environment.ProcessorCount, CancellationToken.None);
        }
        else
        {
            contents = PackageVerifier.VerifyContents(path, passcode, arguments.Has("full"), CancellationToken.None);
        }

        PrintContents(contents);
        return contents.IsValid ? 0 : 2;
    }

    private static int CleanJunk(Arguments arguments)
    {
        var source = arguments.Positionals.Skip(1).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            Console.Error.WriteLine(Loc.T("Cli.NeedFolder"));
            return 1;
        }

        var junk = JunkFileFinder.Find(source, CancellationToken.None);
        foreach (var item in junk)
        {
            Console.WriteLine(Loc.T(item.IsDirectory ? "Cli.JunkDir" : "Cli.JunkFile") + item.Path);
        }

        if (arguments.Has("dry-run"))
        {
            Console.WriteLine(Loc.F("Cli.JunkDryRun", junk.Count));
            return 0;
        }

        var (deleted, errors) = JunkFileFinder.Delete(junk);
        Console.WriteLine(Loc.F("Cli.JunkDeleted", deleted, junk.Count));
        foreach (var error in errors)
        {
            Console.Error.WriteLine("  ! " + error);
        }

        return errors.Count == 0 ? 0 : 2;
    }

    private static async Task<int> BuildAsync(Arguments arguments)
    {
        var quiet = arguments.Has("quiet", "q");
        var source = arguments.Get("source", "s") ?? arguments.Positionals.Skip(1).FirstOrDefault() ?? string.Empty;
        var kind = SourceLocator.Detect(source);
        var output = arguments.Get("output", "o") ?? (kind != SourceKind.None ? BuildPreparer.SuggestOutputFolder(source) : string.Empty);

        if (arguments.Has("clean-junk") && kind == SourceKind.Folder)
        {
            var junk = JunkFileFinder.Find(source, CancellationToken.None);
            var (deleted, errors) = JunkFileFinder.Delete(junk);
            if (!quiet)
            {
                Console.WriteLine(Loc.F("Cli.CleanResult", deleted, junk.Count));
            }

            foreach (var error in errors)
            {
                Console.Error.WriteLine("  ! " + error);
            }
        }

        SourceMetadata? metadata = null;
        if (kind != SourceKind.None)
        {
            try
            {
                metadata = MetadataReader.Read(source, CancellationToken.None);
            }
            catch (Exception)
            {
                metadata = null;
            }
        }

        var request = new BuildRequest
        {
            SourcePath = source,
            OutputFolder = output,
            TemporaryFolder = arguments.Get("temp") ?? string.Empty,
            ContentId = arguments.Get("content-id", "c") ?? metadata?.ContentId ?? string.Empty,
            Title = arguments.Get("title", "t") ?? metadata?.Title ?? string.Empty,
            Version = arguments.Get("version", "v") ?? VersionHelper.CanonicalOrDefault(metadata?.Version),
            // Dự án GP5 mang passcode riêng: dùng khi không truyền --passcode.
            Passcode = arguments.Get("passcode") ?? metadata?.Gp5Passcode ?? new string('0', BuildRequest.PasscodeLength),
            Kind = (arguments.Get("kind") ?? "app").ToLowerInvariant() switch
            {
                "homebrew" => PackageKind.Homebrew,
                "dlc" or "ac" => PackageKind.DlcWithData,
                _ => PackageKind.Application,
            },
            ImageMode = string.Equals(arguments.Get("image"), "native", StringComparison.OrdinalIgnoreCase)
                ? OuterImageMode.Native
                : OuterImageMode.PlaintextNoAuth,
            ExFat = (arguments.Get("exfat") ?? "auto").ToLowerInvariant() switch
            {
                "mount" => ExFatStrategy.Mount,
                "extract" => ExFatStrategy.Extract,
                _ => ExFatStrategy.Auto,
            },
            Threads = arguments.GetInt("threads", "j") ?? 0,
            PlayGoChunks = arguments.GetInt("playgo") ?? BuildRequest.DefaultPlayGoChunks,
            SdkMajorOverride = arguments.GetInt("sdk"),
            Deterministic = !arguments.Has("no-deterministic"),
            ComputeSha256 = arguments.Has("sha256"),
            PublishingToolsPath = arguments.Get("dll"),
            PreventSleep = !arguments.Has("no-sleep-guard"),
        };

        BuildPresets.Apply(BuildPresets.ById(arguments.Get("preset")) ?? BuildPresets.Default, request);

        if (arguments.Get("backend") is { } backendText)
        {
            request.KrakenBackend = backendText.ToLowerInvariant() switch
            {
                "builtin" or "built-in" or "managed" => KrakenBackendKind.BuiltIn,
                "pubtools" or "oodle" or "native" => KrakenBackendKind.PublishingTools,
                "none" or "uncompressed" or "raw" => KrakenBackendKind.Uncompressed,
                _ => KrakenBackendKind.Auto,
            };
        }

        if (arguments.GetInt("level") is { } level)
        {
            request.KrakenLevel = level;
        }

        if (arguments.Get("pfs") is { } pfs)
        {
            request.PfsFormat = pfs.Trim().ToLowerInvariant() is "v3" or "3" ? PfsFormat.V3 : PfsFormat.V2;
        }

        if (arguments.GetInt("block-size") is { } blockKiB)
        {
            request.KrakenBlockKiB = blockKiB;
        }

        if (arguments.Get("shuffle") is { } shuffleText)
        {
            // Tên mẫu sai là lỗi tham số (mã thoát 1) thay vì âm thầm dùng "none".
            if (!Enum.TryParse<ShufflePatternKind>(shuffleText.Trim(), ignoreCase: true, out var parsed))
            {
                throw new BuildValidationException([new ValidationError(BuildPreparer.FieldShuffle, Loc.F("Cli.UnknownShuffle", shuffleText, string.Join(", ", Enum.GetNames<ShufflePatternKind>())))]);
            }

            request.ShufflePattern = parsed;
        }

        if (arguments.Has("shuffle-analysis"))
        {
            request.ShuffleAnalysis = true;
        }

        if (arguments.Get("shuffle-prediction-level") is { } predictionText && !string.Equals(predictionText, "auto", StringComparison.OrdinalIgnoreCase))
        {
            request.ShufflePredictionLevel = int.TryParse(predictionText, out var prediction) ? prediction : null;
        }

        if (arguments.Has("skip-pfs-input-check"))
        {
            request.SkipPfsInputCheck = true;
        }

        if (arguments.Has("keep-drm"))
        {
            request.ForceStandardDrm = false;
        }

        // Không nói gì: macOS và Linux dùng engine của ứng dụng, Windows dùng SDK Sony. --no-sony-sdk vẫn là engine cũ như các bản trước.
        var oldEngine = arguments.Has("no-sony-sdk") || arguments.Has("builtin-engine");
        var engineChoice = arguments.Get("engine")?.Trim().ToLowerInvariant();
        if (engineChoice == "sony" && !SonySdkToolchain.IsSupported)
        {
            // Kịch bản có sẵn của người dùng vẫn phải chạy: ở đây engine của ứng dụng làm việc của SDK Sony.
            Console.Error.WriteLine(Loc.T("Cli.EngineSonyHere"));
            engineChoice = "auto";
        }

        request.NativeEngine = engineChoice switch
        {
            null => oldEngine ? NativeEngineMode.Off : BuildRequest.DefaultNativeEngine,
            "auto" or "automatic" => NativeEngineMode.Automatic,
            "native" => NativeEngineMode.Required,
            "sony" or "builtin" => NativeEngineMode.Off,
            var other => throw new BuildValidationException([new ValidationError("Engine", Loc.F("Cli.UnknownEngine", other))]),
        };
        if (request.NativeEngine != NativeEngineMode.Off && (arguments.Has("level") || arguments.Has("preset")))
        {
            request.NativeCompressionLevel = request.KrakenLevel;
        }

        if (arguments.Has("no-sony-sdk") || arguments.Has("builtin-engine") || string.Equals(arguments.Get("engine"), "builtin", StringComparison.OrdinalIgnoreCase))
        {
            request.UseSonySdk = false;
        }
        else
        {
            // SDK Sony và engine của ứng dụng: Publishing Tools tự quyết mức nén, PFS… — các cờ của engine không có tác dụng, báo để khỏi hiểu lầm. --sdk,
            // --playgo-languages (bộ fix15: --sdk-version, --playgo-languages) và --playgo (số chunk dự phòng) áp dụng cho cả SDK.
            var ignored = new[]
                {
                    "preset", "level", "pfs", "block-size", "shuffle", "shuffle-analysis", "shuffle-prediction-level", "skip-pfs-input-check",
                    "playgo", "backend", "dll", "no-deterministic", "no-layout-optimization", "source-mode", "project", "keep-playgo", "remove-playgo", "keep-drm",
                }
                .Where(flag => arguments.Has(flag))
                // --playgo đặt số chunk của PlayGo dự phòng khi có --sdk-playgo-fallback.
                .Where(flag => !(flag == "playgo" && !arguments.Has("no-sdk-playgo-fallback")))
                // Engine của ứng dụng nhận mức nén qua --level / --preset.
                .Where(flag => !(flag is "level" or "preset" && request.NativeEngine != NativeEngineMode.Off))
                .Select(flag => "--" + flag)
                .ToList();
            if (ignored.Count > 0)
            {
                Console.Error.WriteLine(Loc.F(request.NativeEngine == NativeEngineMode.Off ? "Cli.SdkIgnoredFlags" : "Cli.NativeIgnoredFlags", string.Join(", ", ignored)));
            }
        }

        // --version / --title ghi vào param.json của gói SDK (contentVersion, titleName) khi khác nguồn.
        request.SdkApplyPackageDetails = arguments.Get("version", "v") != null || arguments.Get("title", "t") != null;

        if (arguments.Get("sdk-reference") is { } sdkReference && !string.IsNullOrWhiteSpace(sdkReference))
        {
            request.SdkReferencePackage = sdkReference;

            // Nguồn thiếu tệp so với gói gốc (thư mục update) thì công cụ tự lấy tệp thiếu từ gói gốc; --sdk-base-folder = đọc chúng từ thư mục
            // game gốc thay vì giải nén; --sdk-patch-exact = coi nguồn là bản đầy đủ (tệp thiếu = đã xoá), như bộ công cụ gốc.
            var baseFolder = arguments.Get("sdk-base-folder");
            request.SdkPatchBaseFolder = string.IsNullOrWhiteSpace(baseFolder) ? null : baseFolder;
            request.SdkPatchExactSource = arguments.Has("sdk-patch-exact");
            // --installed-update <pkg> (lặp lại được): các bản cập nhật đang có trên máy, đứng trên gói gốc này.
            request.InstalledUpdates = arguments.GetAll("installed-update").Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath).ToList();
            // --sdk-patch-output update|full|both: giữ lại tệp nào (mặc định both).
            request.SdkPatchOutput = (arguments.Get("sdk-patch-output") ?? "both").Trim().ToLowerInvariant() switch
            {
                "update" or "delta" => SdkPatchOutput.UpdateOnly,
                "full" or "remastered" => SdkPatchOutput.FullOnly,
                _ => SdkPatchOutput.Both,
            };
            {
                if (string.IsNullOrWhiteSpace(request.ContentId))
                {
                    // Thư mục update không có param.json: Content ID lấy từ gói gốc.
                    try
                    {
                        request.ContentId = SonySdkPatchReference.Inspect(sdkReference, request.Passcode, CancellationToken.None, request.NativeEngine != NativeEngineMode.Off).ContentId ?? string.Empty;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine("  ! " + ex.Message);
                    }
                }
            }
        }

        if (arguments.Has("sdk-keep-intermediate"))
        {
            request.SdkKeepIntermediate = true;
        }

        if (arguments.Has("no-sdk-prescan"))
        {
            request.SdkPrescan = false;
        }

        if (arguments.Has("no-sdk-playgo-fallback"))
        {
            request.SdkPlayGoFallback = false;
        }

        if (arguments.Has("sdk-drop-empty-folders"))
        {
            request.SdkKeepEmptyFolders = false;
        }

        if (arguments.Has("sdk-keep-empty-chunks"))
        {
            request.SdkFillEmptyChunks = false;
        }

        if (arguments.Has("sdk-retail-scenarios"))
        {
            request.SdkRetailPlayGoScenarios = true;
        }

        if (arguments.Has("restore-metadata") || arguments.Get("metadata-url") != null)
        {
            request.RestoreMetadataOnline = true;
            request.MetadataSourceUrl = arguments.Get("metadata-url");
        }

        if (arguments.Get("sdk-compression-level") is { } sdkLevelText)
        {
            request.SdkCompressionLevel = int.TryParse(sdkLevelText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sdkLevel)
                ? sdkLevel
                : int.MinValue;
        }

        if (arguments.Has("keep-ampr"))
        {
            request.RemoveAmprLeftovers = false;
        }

        if (arguments.Has("keep-dump-leftovers"))
        {
            request.RemoveDumpLeftovers = false;
        }

        // 2.2.6: mặc định giữ playgo* (engine 0.6.11 giữ bố cục khối của nguồn); --keep-playgo vẫn nhận cho tương thích.
        if (arguments.Has("remove-playgo"))
        {
            request.RemovePlayGoFiles = true;
        }

        if (arguments.Get("playgo-languages") is { } playGoLanguages)
        {
            request.PreserveSourcePlayGoLayout = false;
            request.PlayGoLanguages = playGoLanguages.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
                ? null
                : playGoLanguages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (arguments.Has("keep-version-uri"))
        {
            request.ClearVersionFileUri = false;
        }

        // 2.2.1: attribute3 được giữ nguyên mặc định (cờ PS5 Pro / 120 Hz / VRR); --keep-attribute3 cũ vẫn nhận, --clear-attribute3 để xoá.
        if (arguments.Has("clear-attribute3"))
        {
            request.ClearPlayGoAttributes = true;
        }

        if (arguments.Has("keep-attribute3"))
        {
            request.ClearPlayGoAttributes = false;
        }

        if (arguments.Has("keep-required-fw"))
        {
            request.LowerRequiredFirmware = false;
        }

        if (arguments.Has("full-verify"))
        {
            request.FullVerify = true;
        }

        // Như trong app: DLC nằm trong gói game cùng bộ giả lập, như các bản trước. --dlc-packages, hay chọn hoặc đặt tên cho DLC, thì mỗi DLC thành một gói riêng; --strip-dlc-emu chỉ bỏ bộ giả lập.
        request.KeepDlcEmu = !(arguments.Has("strip-dlc-emu") || arguments.Has("no-dlc-emu"));
        request.DlcNames = DlcNames(arguments);
        request.DlcOnly = arguments.GetAll("dlc") is { Count: > 0 } only ? only : null;
        request.DlcAsPackages = request.KeepDlcEmu && !arguments.Has("keep-dlc-emu") && (arguments.Has("dlc-packages") || request.DlcOnly != null || request.DlcNames is { Count: > 0 });

        if (arguments.Has("no-layout-optimization"))
        {
            request.LayoutOptimization = false;
        }

        if (arguments.Get("source-mode") is { } sourceMode)
        {
            request.SourceMode = sourceMode.Trim().ToLowerInvariant() switch
            {
                "folder" => SourceMode.Folder,
                "gp5" or "project" => SourceMode.Gp5Project,
                _ => SourceMode.Auto,
            };
        }

        if (arguments.Get("project") is { } project)
        {
            request.ProjectFilePath = project;
            if (request.SourceMode == SourceMode.Auto)
            {
                request.SourceMode = SourceMode.Gp5Project;
            }
        }

        // --sdk-build-base: gói gốc là gói BASE sắp tạo từ --sdk-base-folder; Content ID của thư mục update không có param.json lấy từ đó.
        SourceMetadata? buildBaseMetadata = null;
        if (arguments.Has("sdk-build-base"))
        {
            var folder = arguments.Get("sdk-base-folder");
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                Console.Error.WriteLine(Loc.T("Update.NeedsBaseFolder"));
                return 2;
            }

            buildBaseMetadata = MetadataReader.Read(folder, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(buildBaseMetadata.ContentId))
            {
                Console.Error.WriteLine(Loc.F("Patch.BaseFolderInvalid", folder));
                return 2;
            }

            if (string.IsNullOrEmpty(request.ContentId))
            {
                request.ContentId = buildBaseMetadata.ContentId;
            }

            request.SdkPatchBaseFolder = folder;
            request.SdkReferencePackage = Path.Combine(output, SonySdkBuilder.PackageFileName(buildBaseMetadata.ContentId, VersionHelper.CanonicalOrDefault(buildBaseMetadata.Version)));
        }

        if (string.IsNullOrEmpty(request.ContentId) && metadata != null)
        {
            request.ContentId = ContentIdHelper.Suggest(metadata.TitleId, request.Title);
            if (!quiet)
            {
                Console.WriteLine(Loc.F("Cli.SuggestedId", request.ContentId));
            }
        }

        var validationErrors = BuildPreparer.Validate(request);
        if (validationErrors.Count > 0)
        {
            throw new BuildValidationException(validationErrors);
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (!cancellation.IsCancellationRequested)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine(Loc.T("Cli.CancelRequested"));
                cancellation.Cancel();
            }
        };

        var renderer = new ConsoleProgressRenderer(quiet);
        var engine = new BuildEngine();

        // --sdk-build-base (cùng --sdk-base-folder): tạo gói BASE từ thư mục game gốc trước, rồi tạo gói UPDATE từ nguồn so với chính gói
        // base đó — một lượt ra cả hai, không giải nén gì vì tệp không đổi được đọc từ thư mục game gốc.
        if (buildBaseMetadata is { } baseMetadata)
        {
            var baseFolder = request.SdkPatchBaseFolder!;
            var baseRequest = request.Clone();
            baseRequest.SourcePath = baseFolder;
            baseRequest.ContentId = baseMetadata.ContentId ?? string.Empty;
            baseRequest.Title = baseMetadata.Title ?? string.Empty;
            baseRequest.Version = VersionHelper.CanonicalOrDefault(baseMetadata.Version);
            baseRequest.SdkApplyPackageDetails = false;
            baseRequest.SdkReferencePackage = null;
            baseRequest.SdkPatchBaseFolder = null;
            Console.WriteLine(Loc.F("Update.StepBase", baseFolder));
            var baseOutcome = await engine.BuildAsync(baseRequest, renderer.Log, new Progress<BuildProgress>(renderer.Update), cancellation.Token, _ => false, ConflictPrompt(arguments));
            renderer.Finish();
            Console.WriteLine(Loc.F("Update.BaseDone", Path.GetFileName(baseOutcome.OutputPath), Formatters.Size(baseOutcome.Verification.Length), Formatters.Duration(baseOutcome.Elapsed)));
            request.SdkReferencePackage = baseOutcome.OutputPath;
            request.SdkPatchBaseFolder = baseFolder;
            if (string.IsNullOrWhiteSpace(request.ContentId))
            {
                request.ContentId = baseRequest.ContentId;
            }

            Console.WriteLine(Loc.F("Update.StepUpdate", request.SourcePath));
            renderer = new ConsoleProgressRenderer(quiet);
        }

        var outcome = await engine.BuildAsync(
            request,
            renderer.Log,
            new Progress<BuildProgress>(renderer.Update),
            cancellation.Token,
            path =>
            {
                // Đĩa đầy: chờ người dùng giải phóng dung lượng rồi nhấn Enter để thử lại; 'q' hoặc không có bàn phím → huỷ.
                Console.Error.WriteLine();
                Console.Error.WriteLine(Loc.F("Build.DiskFullBody", path));
                Console.Error.Write(Loc.T("Cli.DiskFullPrompt"));
                if (Console.IsInputRedirected)
                {
                    return false;
                }

                var answer = Console.ReadLine();
                return answer != null && !answer.Trim().StartsWith("q", StringComparison.OrdinalIgnoreCase);
            },
            ConflictPrompt(arguments));

        renderer.Finish();

        foreach (var warning in outcome.Warnings)
        {
            Console.WriteLine(Loc.F("Cli.Warning", warning));
        }

        Console.WriteLine();
        Console.WriteLine(Loc.F("Cli.Success", Formatters.Duration(outcome.Elapsed)));
        PrintVerification(outcome.OutputPath, outcome.Verification);
        var wanted = outcome.Dlc.Count(result => !result.IsSkipped);
        if (wanted == 0)
        {
            return 0;
        }

        var made = outcome.Dlc.Count(result => result.Success);
        Console.WriteLine();
        Console.WriteLine(Loc.F("Cli.DlcSummary", made, wanted, Path.GetFullPath(Path.GetDirectoryName(outcome.OutputPath)!)));
        return made == wanted ? 0 : 2;
    }

    private static void PrintVerification(string path, PackageVerification verification)
    {
        Console.WriteLine(Loc.F("Cli.File", path));
        Console.WriteLine(Loc.F("Cli.Type", verification.ContainerLabel));
        Console.WriteLine(Loc.F("Cli.Size", Formatters.SizeWithBytes(verification.Length)));
        Console.WriteLine(Loc.F("Cli.Fih", verification.SignedByte.ToString("X2"), verification.OuterMode.ToString("X4")));
        if (verification.SeedMarker != null)
        {
            Console.WriteLine(Loc.F("Cli.Marker", verification.SeedMarker));
        }

        Console.WriteLine(Loc.F("Cli.ContentId", verification.ContentId ?? "—", verification.EntryCount));
        if (verification.Sha256 != null)
        {
            Console.WriteLine(Loc.F("Cli.Sha", verification.Sha256));
        }

        if (verification.Contents is { } contents)
        {
            PrintContents(contents);
        }
    }

    private static void PrintContents(ContentVerification contents)
    {
        foreach (var check in contents.Checks)
        {
            Console.WriteLine(Loc.F("Plan.VerifyCheck", check));
        }

        foreach (var issue in contents.Issues)
        {
            Console.Error.WriteLine(Loc.F("Plan.VerifyIssue", issue.Stage, issue.Message));
        }

        Console.WriteLine(contents.IsValid
            ? Loc.F(contents.IsFull ? "Plan.VerifiedFull" : "Plan.VerifiedQuick", contents.Checks.Count, Formatters.Duration(contents.Elapsed))
            : Loc.F("Verify.ContentFailed", string.Join("; ", contents.Issues)));
    }
}

/// <summary>Vẽ thanh tiến trình một dòng trong terminal, in nhật ký phía trên.</summary>
internal sealed class ConsoleProgressRenderer
{
    private readonly bool _quiet;
    private readonly bool _interactive;
    private readonly object _gate = new();
    private readonly Stopwatch _lastDraw = Stopwatch.StartNew();
    private string _lastLine = string.Empty;
    private BuildProgress? _latest;

    public ConsoleProgressRenderer(bool quiet)
    {
        _quiet = quiet;
        _interactive = !Console.IsOutputRedirected;
    }

    public void Log(LogEntry entry)
    {
        if (_quiet && entry.Level == LogLevel.Info)
        {
            return;
        }

        lock (_gate)
        {
            ClearLine();
            var prefix = entry.Level switch
            {
                LogLevel.Warning => "⚠ ",
                LogLevel.Error => "✖ ",
                LogLevel.Success => "✔ ",
                _ => "  ",
            };
            Console.WriteLine($"{entry.TimeText} {prefix}{entry.Message}");
            if (_interactive)
            {
                Redraw();
            }
        }
    }

    public void Update(BuildProgress progress)
    {
        lock (_gate)
        {
            _latest = progress;
            if (_lastDraw.ElapsedMilliseconds < 120 && !progress.IsComplete)
            {
                return;
            }

            Redraw();
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            ClearLine();
        }
    }

    private void Redraw()
    {
        if (_latest == null)
        {
            return;
        }

        var p = _latest;
        var eta = p.Eta is { } remaining && !p.IsComplete ? Loc.F("Cli.ProgressEta", Formatters.Clock(remaining)) : string.Empty;
        var rate = (p.TotalBytes > 0 && !p.IsComplete ? " · " + Formatters.Pair(p.DoneBytes, p.TotalBytes) : string.Empty) + (p.Throughput != null && !p.IsComplete ? " · " + p.Throughput : string.Empty);
        var text = Loc.F("Cli.Progress", Bar(p.OverallPercent), p.OverallPercent, p.Phase, p.PhasePercent, Formatters.Clock(p.Elapsed), eta + rate);

        if (_interactive)
        {
            var width = Math.Max(20, SafeWindowWidth() - 1);
            if (text.Length > width)
            {
                text = text[..width];
            }

            Console.Write('\r' + text.PadRight(_lastLine.Length));
            _lastLine = text;
        }
        else if (p.IsComplete || p.PhasePercent % 10 == 0)
        {
            Console.WriteLine(text);
        }

        _lastDraw.Restart();
    }

    private void ClearLine()
    {
        if (_interactive && _lastLine.Length > 0)
        {
            Console.Write('\r' + new string(' ', _lastLine.Length) + '\r');
            _lastLine = string.Empty;
        }
    }

    private static string Bar(double percent)
    {
        const int width = 24;
        var filled = (int)Math.Round(Math.Clamp(percent, 0, 100) / 100.0 * width);
        return new string('█', filled) + new string('░', width - filled);
    }

    private static int SafeWindowWidth()
    {
        try
        {
            return Console.WindowWidth;
        }
        catch (Exception)
        {
            return 100;
        }
    }
}
