using Avalonia.Media;
using Avalonia.Media.Immutable;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một ổ của PS5: tên dễ hiểu, thanh dung lượng, còn trống bao nhiêu.</summary>
public sealed class VolumeRow(ConsoleVolume volume)
{
    public ConsoleVolume Volume { get; } = volume;

    public string Name => NameOf(Volume);

    public string Detail => Volume.Path;

    public double Percent => Volume.Total > 0 ? Math.Clamp(Volume.Used * 100.0 / Volume.Total, 0, 100) : 0;

    public string FreeText => Loc.F("Storage.Free", Formatters.Size(Volume.Free), Formatters.Size(Volume.Total));

    public string TotalText => Formatters.Size(Volume.Total);

    public string UsedText => Loc.F("Storage.Used", Formatters.Size(Volume.Used), Formatters.Size(Volume.Total));

    private string Free => Formatters.Size(Volume.Free);

    /// <summary>Số lớn và đơn vị cạnh nó: "526", "GB trống".</summary>
    public string FreeNumber => Free[..Math.Max(0, Free.LastIndexOf(' '))];

    public string FreeUnit => Loc.F("Storage.FreeUnit", Free[(Free.LastIndexOf(' ') + 1)..]);

    private static readonly IBrush Internal = new ImmutableSolidColorBrush(Color.FromRgb(0x2b, 0x23, 0xd4));
    private static readonly IBrush External = new ImmutableSolidColorBrush(Color.FromRgb(0x0a, 0x84, 0xff));
    private static readonly IBrush Low = new ImmutableSolidColorBrush(Color.FromRgb(0xff, 0x3b, 0x30));

    public IReadOnlyList<Controls.Ios.StackPart> Parts => [new(Percent / 100, IsLow ? Low : Volume.Kind == VolumeKind.Internal ? Internal : External)];

    /// <summary>Còn dưới 5 %: thanh chuyển màu cảnh báo.</summary>
    public bool IsLow => Percent >= 95;

    public static string NameOf(ConsoleVolume volume)
    {
        var name = Loc.T("Storage.Kind." + volume.Kind);
        // Cắm nhiều ổ USB thì gọi theo số của ổ: usb1 là "USB 2".
        return volume.Kind == VolumeKind.Usb && volume.Path.Length > 0 && volume.Path[^1] is > '0' and <= '9' ? name + " " + (volume.Path[^1] - '0' + 1) : name;
    }
}
