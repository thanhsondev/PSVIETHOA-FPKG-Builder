using System.Net;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Cli;

internal static class Ps5Commands
{
    public static async Task<int> RunAsync(string command, Arguments args)
    {
        var values = args.Positionals;
        if (values.Count < 2 || !IPAddress.TryParse(values[1], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
            || ip.ToString() != values[1] || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast))
        {
            return Invalid(command);
        }

        using var cancel = new CancellationTokenSource();
        void Stop(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancel.Cancel();
        }

        var link = new ConsoleLink(values[1]);
        Console.CancelKeyPress += Stop;
        try
        {
            return command switch
            {
                "ps5-status" when values.Count == 2 && args.HasOnly("lang") => await StatusAsync(link, cancel.Token),
                "ps5-send" when values.Count == 3 && args.HasOnly("port", "lang") => await SendAsync(link, args, cancel.Token),
                "ps5-install" when values.Count >= 3 && args.HasOnly("yes", "lang") && args.Get("yes") == null =>
                    await InstallAsync(link, args, cancel.Token),
                "ps5-uninstall" when values.Count == 3 && args.HasOnly("part", "label", "lang") =>
                    await UninstallAsync(link, args, cancel.Token),
                _ => Invalid(command),
            };
        }
        finally
        {
            Console.CancelKeyPress -= Stop;
        }
    }

    private static int Invalid(string command)
    {
        Console.Error.WriteLine(Loc.T("Cli.InvalidArgs"));
        Console.Error.WriteLine(Loc.T("Install.Usage." + command));
        return 1;
    }

    private static async Task<int> StatusAsync(ConsoleLink link, CancellationToken ct)
    {
        // Xem trạng thái không tự nạp ELF hay dừng helper đang chạy.
        var result = await link.ProbeAsync(ct);
        Console.WriteLine(Loc.F("Install.Status." + result.State, link.Host));
        if (result.Hello is { } hello)
        {
            Console.WriteLine(Loc.F("Install.Hello", hello.Version, hello.Firmware, hello.FtpPort, Loc.T("Install.Readiness." + hello.Install))
                + (hello.Installing ? " · " + Loc.T("Install.Receiving") : string.Empty));
        }
        return result.State is ConsoleState.NoHelper or ConsoleState.Offline ? 2 : 0;
    }

    private static async Task<int> SendAsync(ConsoleLink link, Arguments args, CancellationToken ct)
    {
        var port = args.Has("port") ? args.GetInt("port") ?? 0 : link.LoaderPort;
        var path = args.Positionals[2];
        if (port is < 1 or > 65535 || !File.Exists(path))
        {
            return Invalid("ps5-send");
        }

        await using var file = File.OpenRead(path);
        if (file.Length is 0 or > ElfLoader.MaxBytes)
        {
            throw new InvalidDataException(Loc.T("Ps5.Error.PayloadSize"));
        }
        var bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, ct);
        if (!ElfLoader.IsElf(bytes))
        {
            throw new InvalidDataException(Loc.T("Ps5.Error.NotElf"));
        }

        await ElfLoader.SendAsync(link.Host, port, bytes, ct: ct);
        Console.WriteLine(Loc.F("Install.Sent", Path.GetFileName(path), link.Host, port));
        return 0;
    }

    private static async Task<int> InstallAsync(ConsoleLink link, Arguments args, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("FPKG_DEBUG") == "1")
        {
            PkgInstaller.Diary = Console.Error.WriteLine;
        }

        var paths = args.Positionals.Skip(2).ToArray();
        if (paths.FirstOrDefault(path => !PkgProbe.IsLink(path) && !File.Exists(path)) is { } missing)
        {
            var input = missing.TrimStart();
            Console.Error.WriteLine(input.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || input.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                ? Loc.T("Install.LinkInvalid")
                : Loc.F("Install.MissingFile", missing));
            return 1;
        }

        var packages = new List<InstallPackage>();
        foreach (var path in paths)
        {
            packages.Add(PkgProbe.IsLink(path) ? await PkgProbe.ReadLinkAsync(path, ct) : PkgProbe.Read(path, ct));
        }
        await using var installer = new PkgInstaller();
        foreach (var package in PkgProbe.Order(packages))
        {
            Console.WriteLine(Loc.F("Install.Package", package.DisplayName, package.ContentId, package.Version, Formatters.Size(package.Size)));
            var warnings = await installer.CheckAsync(link, package, ct);
            foreach (var warning in warnings)
            {
                Console.Error.WriteLine(Loc.T("Install.Warning." + warning));
            }

            if (warnings.Count > 0 && !args.Has("yes"))
            {
                Console.Error.WriteLine(Loc.T("Install.NeedYes"));
                return 3;
            }

            var outcome = await installer.InstallAsync(link, package, new ProgressPrinter(), ct);
            if (!outcome.Verified)
            {
                Console.Error.WriteLine(Loc.F("Install.Unverified", package.ContentId));
                return 2;
            }
            Console.WriteLine(Loc.F("Install.Verified", package.ContentId, Formatters.Clock(outcome.Elapsed)));
        }
        return 0;
    }

    private static async Task<int> UninstallAsync(ConsoleLink link, Arguments args, CancellationToken ct)
    {
        var title = args.Positionals[2].ToUpperInvariant();
        var label = args.Get("label");
        var part = args.Get("part")?.ToLowerInvariant() switch
        {
            "app" => InstalledPart.App,
            null when !args.Has("part") => InstalledPart.App,
            "patch" => InstalledPart.Patch,
            "addon" => InstalledPart.Addon,
            _ => (InstalledPart?)null,
        };
        if (part == null || !ContentIdHelper.IsValidTitleId(title) || title.StartsWith("NPXS", StringComparison.Ordinal)
            || (part == InstalledPart.Addon
                ? label is not { Length: 16 } || !label.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                : args.Has("label")))
        {
            return Invalid("ps5-uninstall");
        }

        await link.EnsureAsync(ct: ct);
        var gone = await link.Client.UninstallAsync(part.Value, title, label, ct);
        Console.WriteLine(Loc.F(gone ? "Install.Removed" : "Install.Removing", label == null ? title : title + "/" + label));
        return gone ? 0 : 2;
    }

    private sealed class ProgressPrinter : IProgress<InstallProgress>
    {
        private string? _last;
        private long _next;

        public void Report(InstallProgress p)
        {
            var stage = p.HeldFor > TimeSpan.Zero ? "Held" : p.Stage.ToString();
            if (stage != _last)
            {
                _last = stage;
                if (p.Stage != InstallStage.Done)
                {
                    Console.WriteLine(Loc.T("Install.Stage." + stage));
                }
                _next = 0;
            }
            if (p.Stage == InstallStage.Streaming && Environment.TickCount64 >= _next)
            {
                Console.WriteLine(Loc.F("Install.Progress", 100.0 * p.Bytes / p.Total, Formatters.Size(p.Bytes),
                    Formatters.Size(p.Total), Formatters.Rate(p.BytesPerSecond), p.Remaining is { } eta ? Formatters.Clock(eta) : "—"));
                _next = Environment.TickCount64 + 1000;
            }
        }
    }
}
