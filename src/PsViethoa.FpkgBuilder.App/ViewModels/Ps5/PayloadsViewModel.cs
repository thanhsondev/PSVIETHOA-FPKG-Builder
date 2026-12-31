using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một tệp payload đã nhớ trên máy tính.</summary>
public sealed class PayloadFile(string path)
{
    public string Path { get; } = path;

    public string Name => System.IO.Path.GetFileName(Path);

    public string Detail => Exists ? Words.Join(Formatters.Size(new FileInfo(Path).Length), System.IO.Path.GetDirectoryName(Path)) : Loc.T("Payload.Missing");

    public bool Exists => File.Exists(Path);
}

/// <summary>Một tiến trình trên PS5.</summary>
public sealed class ProcessRow(ConsoleProcess process)
{
    public string Name => process.IsHelper ? "PSVIETHOA Helper" : process.Name;

    public string Detail => Words.Join("PID " + process.Pid, process.TitleId);

    public string MemoryText => process.Memory > 0 ? Formatters.Size(process.Memory) : string.Empty;

    public bool IsHelper => process.IsHelper;

    /// <summary>Vài tiến trình của Sony cũng tên .elf mà không mang mã ứng dụng.</summary>
    private static readonly string[] Sony = ["mini-", "Sce", "orbis", "Agc", "fs_", "sys"];

    /// <summary>Payload là tệp .elf hay .bin không thuộc ứng dụng nào của máy (AgcCompositor.elf mang mã NPXS nên là của Sony). Mọi thứ khác xếp riêng, thường không ai cần xem.</summary>
    public bool IsSystem => !process.IsHelper && (process.TitleId.Length > 0 || !(process.Name.EndsWith(".elf", StringComparison.OrdinalIgnoreCase) || process.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) || Sony.Any(name => process.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>Trang Payload: gửi tệp .elf / .bin tới loader, nhớ các tệp đã gửi, xem gì đang chạy. Gửi được cả khi helper chưa chạy.</summary>
public sealed partial class PayloadsViewModel : Ps5PageViewModel
{
    private readonly AppSettings _settings;

    public PayloadsViewModel(ConsoleHub hub, DialogService dialogs, AppSettings settings)
        : base(hub, dialogs)
    {
        _settings = settings;
        _port = settings.LoaderPort;
        foreach (var path in settings.PayloadFiles)
        {
            Files.Add(new PayloadFile(path));
        }

        Files.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFiles));
    }

    protected override bool NeedsHelper => false;

    public ObservableCollection<PayloadFile> Files { get; } = new();

    public bool HasFiles => Files.Count > 0;

    [ObservableProperty] private IReadOnlyList<ProcessRow> _processes = [];
    [ObservableProperty] private IReadOnlyList<ProcessRow> _systemProcesses = [];

    public bool HasProcesses => Processes.Count > 0 || SystemProcesses.Count > 0;

    public string SystemHeader => Loc.F("Payload.ShowSystem", SystemProcesses.Count);

    partial void OnSystemProcessesChanged(IReadOnlyList<ProcessRow> value)
    {
        OnPropertyChanged(nameof(SystemHeader));
        OnPropertyChanged(nameof(HasProcesses));
    }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var rows = (await Task.Run(() => link.Client.ProcessesAsync(ct), ct)).Select(process => new ProcessRow(process)).ToList();
        ct.ThrowIfCancellationRequested();
        Processes = rows.Where(row => !row.IsSystem).OrderByDescending(row => row.IsHelper).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToList();
        SystemProcesses = rows.Where(row => row.IsSystem).OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    protected override void Clear()
    {
        Processes = [];
        SystemProcesses = [];
    }

    [RelayCommand]
    private Task RefreshAsync() => OpenAsync();

    // ───────── Cổng ─────────

    [ObservableProperty] private decimal? _port;

    partial void OnPortChanged(decimal? value)
    {
        if (value is >= 1 and <= 65535 && (int)value != _settings.LoaderPort)
        {
            Hub.SetLoaderPort((int)value);
        }
    }

    // ───────── Gửi ─────────

    /// <summary>Phần trăm đã gửi của tệp đang gửi.</summary>
    [ObservableProperty] private double _percent;

    public static bool Accepts(IReadOnlyList<string> paths) => paths.Any(IsPayload);

    private static bool IsPayload(string path) => Path.GetExtension(path).ToLowerInvariant() is ".elf" or ".bin" or ".self" && !Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal);

    [RelayCommand]
    private async Task PickAsync()
    {
        var file = await Dialogs.PickFileAsync(Loc.T("Payload.Pick"), null,
            new FilePickerFileType(Loc.T("Payload.Filter")) { Patterns = ["*.elf", "*.bin", "*.self"] }, new FilePickerFileType(Loc.T("Pick.AllFiles")) { Patterns = ["*"] });
        if (file != null)
        {
            await SendPathAsync(file);
        }
    }

    public Task SendDroppedAsync(IReadOnlyList<string> paths) => SendPathAsync(paths.First(IsPayload));

    [RelayCommand]
    private Task SendAsync(PayloadFile? file) => file == null ? Task.CompletedTask : SendPathAsync(file.Path);

    private async Task SendPathAsync(string path)
    {
        if (IsBusy || Hub.Current is not { } console)
        {
            return;
        }

        IsBusy = true;
        Percent = 0;
        Notice = string.Empty;
        var name = Path.GetFileName(path);
        BusyText = Loc.F("Payload.Sending", name);
        try
        {
            var link = console.Link;
            var progress = new Progress<double>(value => Percent = value);
            await Task.Run(async () => await ElfLoader.SendAsync(link.Host, link.LoaderPort, await File.ReadAllBytesAsync(path), progress));
            Remember(path);
            Say(Loc.F("Payload.Sent", name), NoticeKind.Success);
        }
        catch (Exception ex)
        {
            Say(Hub.Describe(ex), NoticeKind.Error);
            return;
        }
        finally
        {
            IsBusy = false;
            BusyText = string.Empty;
        }

        // Payload cần chút thời gian để chạy trước khi thấy trong danh sách.
        if (Hub.Current?.Status?.State == ConsoleState.Ready)
        {
            await Task.Delay(1500);
            await OpenAsync();
        }
    }

    private void Remember(string path)
    {
        foreach (var known in Files.Where(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Files.Remove(known);
        }

        Files.Insert(0, new PayloadFile(path));
        while (Files.Count > 12)
        {
            Files.RemoveAt(Files.Count - 1);
        }

        SaveFiles();
    }

    [RelayCommand]
    private void Forget(PayloadFile? file)
    {
        if (file != null && Files.Remove(file))
        {
            SaveFiles();
        }
    }

    private void SaveFiles()
    {
        _settings.PayloadFiles = Files.Select(file => file.Path).ToList();
        SettingsService.Save(_settings);
    }

    protected override void RefreshTexts() => OnPropertyChanged(nameof(SystemHeader));
}
