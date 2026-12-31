using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Màu của một chấm trạng thái (Controls/StatusDot).</summary>
public enum DotKind
{
    None,
    Ok,
    Warn,
    Bad,
    Busy,
}

/// <summary>Một PS5 đã lưu, kèm trạng thái hỏi được gần nhất và đường nối dùng chung cho mọi trang.</summary>
public sealed partial class ConsoleEntry : ObservableObject
{
    private ConsoleLink _link;

    public ConsoleEntry(ConsoleHub owner, ConsoleSetting setting, int tone, int loaderPort)
    {
        Owner = owner;
        Setting = setting;
        Tone = tone % 5;
        _link = CreateLink(loaderPort);
    }

    /// <summary>Các lệnh của menu trong danh sách máy (menu nổi không với tới DataContext của danh sách).</summary>
    public ConsoleHub Owner { get; }

    public ConsoleSetting Setting { get; }

    public string Host => Setting.Host;

    public string Name => Setting.Name;

    public string DisplayName => Setting.Name.Length > 0 ? Setting.Name : Loc.F("Console.DefaultName", Host);

    /// <summary>Số cuối của địa chỉ IP ("249"), hoặc ba chữ đầu của tên máy.</summary>
    public string Badge => System.Net.IPAddress.TryParse(Host, out _) ? Host[(Host.LastIndexOfAny(['.', ':']) + 1)..] : Host[..Math.Min(3, Host.Length)].ToUpperInvariant();

    public int Tone { get; }

    public ConsoleLink Link => _link;

    /// <summary>Bao nhiêu lượt nối đang chạy với máy này (mở trang mới khi trang cũ còn đang nối).</summary>
    internal int Ensuring { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(Dot), nameof(CanStartHelper), nameof(CapsuleText), nameof(CapsuleDot))]
    private ConsoleStatus? _status;

    /// <summary>Đang nạp helper: thay cho dòng trạng thái, vd "Đang gửi helper…".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(Dot), nameof(CanStartHelper), nameof(CapsuleText), nameof(CapsuleDot))]
    private string _busyText = string.Empty;

    [ObservableProperty] private bool _isCurrent;

    public string StatusText => BusyText.Length > 0 ? BusyText : Status switch
    {
        null => Loc.T("Console.State.Unknown"),
        { State: ConsoleState.Ready or ConsoleState.OtherHelper, Hello: { } hello } => Loc.F("Console.State.Ready", hello.Firmware),
        { State: ConsoleState.NoHelper } => Loc.T("Console.State.NoHelper"),
        _ => Loc.T("Console.State.Offline"),
    };

    /// <summary>Viên máy PS5 trên thanh đầu cửa sổ: tên máy, hoặc điều người dùng cần biết về nó.</summary>
    public string CapsuleText => BusyText.Length > 0 ? Loc.T("Console.Capsule.Connecting") : Status?.State == ConsoleState.NoHelper ? Loc.T("Console.Capsule.NoHelper") : DisplayName;

    /// <summary>Máy không trả lời thì chấm xám, không đỏ: tắt máy là chuyện thường.</summary>
    public DotKind CapsuleDot => Dot == DotKind.Bad ? DotKind.None : Dot;

    public DotKind Dot => BusyText.Length > 0 ? DotKind.Busy : Status?.State switch
    {
        ConsoleState.Ready or ConsoleState.OtherHelper => DotKind.Ok,
        ConsoleState.NoHelper => DotKind.Warn,
        ConsoleState.Offline => DotKind.Bad,
        _ => DotKind.None,
    };

    public bool CanStartHelper => BusyText.Length == 0 && Status?.State == ConsoleState.NoHelper;

    public void Rename(string name)
    {
        Setting.Name = name.Trim();
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(CapsuleText));
    }

    public void UseLoaderPort(int port) => _link = CreateLink(port);

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(CapsuleText));
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>
    /// PSVIETHOA_PS5_PORT đổi cổng điều khiển khi chạy thử với bản helper trên máy tính (payload/psviethoa-helper/host), PSVIETHOA_PS5_MANAGER đổi cổng Payload Manager.
    /// </summary>
    private ConsoleLink CreateLink(int loaderPort) =>
        int.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_PS5_PORT"), out var port)
            ? new ConsoleLink(Host, loaderPort, port, int.TryParse(Environment.GetEnvironmentVariable("PSVIETHOA_PS5_MANAGER"), out var manager) ? manager : 1)
            : new ConsoleLink(Host, loaderPort);
}
