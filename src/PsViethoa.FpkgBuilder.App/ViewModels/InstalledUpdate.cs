using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một dòng của ô "Bản update đang có trên PS5": tên tệp và phiên bản đọc từ chính gói.</summary>
public sealed partial class InstalledUpdate(string path) : ObservableObject
{
    public string Path { get; } = path;

    public string Name => SourceFormats.NameOf(Path);

    public string Version { get; private set; } = string.Empty;

    [ObservableProperty] private string? _line;

    public async Task ReadAsync()
    {
        try
        {
            var package = await Task.Run(() => PkgProbe.Read(Path));
            Version = package.Version;
            Line = Words.Join(package.Version.Length > 0 ? Loc.F("Meta.Version", package.Version) : null, Formatters.Size(package.Size));
        }
        catch (Exception ex)
        {
            // Gói không dùng được thì lượt đọc trạng thái (InspectReference) nói rõ, dòng này chỉ thiếu phiên bản.
            DebugLog.Write("Installed update: " + ex.Message);
        }
    }
}
