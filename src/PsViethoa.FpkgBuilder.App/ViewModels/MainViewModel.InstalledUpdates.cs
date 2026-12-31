using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Trang Update, ô thứ hai: bản cập nhật đang có trên PS5. Máy chỉ nhận bản cập nhật được tạo từ đúng những gì đang cài, nên bản mới được tạo từ gói gốc
/// cộng các tệp này.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Các tệp UPDATE_….pkg đang cài trên gói gốc; thứ tự nào cũng được.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstalledUpdates), nameof(InstalledUpdatesDetail))]
    private IReadOnlyList<string> _installedUpdates = [];

    /// <summary>Mỗi tệp một dòng, phiên bản thấp đứng trên.</summary>
    [ObservableProperty] private IReadOnlyList<InstalledUpdate> _installedRows = [];

    /// <summary>PS5 đang nối có gì của game này; trống khi chưa nối, hoặc game chưa cài trên máy đó.</summary>
    [ObservableProperty] private string? _installedOnConsole;

    /// <summary>Máy đã có bản update mà ô còn trống: gói làm ra sẽ bị từ chối.</summary>
    [ObservableProperty] private bool _isInstalledMissing;

    private TitleStatus? _consoleTitle;

    /// <summary>Phiên bản phải có sẵn trên máy của gói vừa tạo xong; null khi lượt đó không ra gói update.</summary>
    private string? _installsOn;

    public bool HasInstalledUpdates => InstalledUpdates.Count > 0;

    /// <summary>Bỏ trống thì nói luật của máy, có tệp rồi thì nói bản mới cài được lên đâu.</summary>
    public string InstalledUpdatesDetail => Loc.T(HasInstalledUpdates ? "Patch.InstalledChosen" : "Patch.InstalledNone");

    /// <summary>Có bản update trong ô thì lỗi đọc hay lệch phiên bản nằm ở đây, không ở thẻ gói gốc.</summary>
    public string? InstalledProblem => HasInstalledUpdates && HasReferenceError ? ReferenceError : null;

    /// <summary>Hộp kết quả nhắc lại: gói này chỉ cài được lên máy đang có đúng phiên bản nào.</summary>
    private string? InstallsOnText => _installsOn is { Length: > 0 } version ? Loc.F("Patch.InstallsOn", version) : null;

    partial void OnInstalledUpdatesChanged(IReadOnlyList<string> value)
    {
        RefreshReference();
        RefreshConsoleTitle();
        _ = ShowInstalledRowsAsync(value);
    }

    private async Task ShowInstalledRowsAsync(IReadOnlyList<string> files)
    {
        var rows = files.Select(file => InstalledRows.FirstOrDefault(row => row.Path == file) ?? new InstalledUpdate(file)).ToList();
        InstalledRows = rows;
        await Task.WhenAll(rows.Where(row => row.Line == null).Select(row => row.ReadAsync()));
        if (ReferenceEquals(InstalledUpdates, files))
        {
            InstalledRows = rows.OrderBy(row => row.Version, Comparer<string>.Create(SonySdkPatchReference.CompareVersions)).ToList();
        }
    }

    [RelayCommand]
    private async Task BrowseInstalledUpdatesAsync()
    {
        var near = InstalledUpdates.Count > 0 ? InstalledUpdates[^1] : ReferencePackagePath;
        AddInstalledUpdates(await _dialogs.PickFilesAsync(
            Loc.T("Patch.InstalledPick"),
            string.IsNullOrWhiteSpace(near) ? OutputFolder : Path.GetDirectoryName(near),
            new FilePickerFileType(Loc.T("Patch.PickFilter")) { Patterns = ["*.pkg"] }));
    }

    private void AddInstalledUpdates(IReadOnlyList<string> files)
    {
        if (files.Count > 0)
        {
            InstalledUpdates = [.. InstalledUpdates.Union(files)];
        }
    }

    [RelayCommand]
    private void RemoveInstalledUpdate(InstalledUpdate row) => InstalledUpdates = InstalledUpdates.Where(path => path != row.Path).ToList();

    /// <summary>Chỉ hỏi khi máy đã nối sẵn: trang này không tự kết nối tới PS5.</summary>
    private async Task AskConsoleAsync()
    {
        _consoleTitle = null;
        RefreshConsoleTitle();
        if (!IsUpdateMode || _referenceInfo?.ContentId is not { Length: >= 16 } id || Hub.Current is not { Status.Hello: not null } console)
        {
            return;
        }

        try
        {
            var status = await Task.Run(() => console.Link.Client.TitleAsync(id.Substring(7, 9)));
            if (_referenceInfo?.ContentId == id && status.Base != null)
            {
                _consoleTitle = status;
                RefreshConsoleTitle();
            }
        }
        catch (Exception ex)
        {
            // Chỉ là lời nhắc thêm: máy không trả lời thì trang vẫn dùng được như khi chưa nối.
            DebugLog.Write("Update: " + ex.Message);
        }
    }

    private void RefreshConsoleTitle()
    {
        IsInstalledMissing = _consoleTitle is { Patch: not null } && !HasInstalledUpdates;
        InstalledOnConsole = _consoleTitle is not { } title ? null : Loc.F(IsInstalledMissing ? "Patch.OnConsole.Missing" : title.Patch == null ? "Patch.OnConsole.Base" : "Patch.OnConsole.Update", title.Version);
    }

    // ───────── Thả tệp vào trang ─────────

    /// <summary>Thả lên trang Bản update: .pkg vào ô gói gốc hoặc ô bản update đang có, còn lại là bản mới. Thả nhiều thứ một lượt thì cái nào vào chỗ cái đó.</summary>
    public async Task AcceptDropAsync(IReadOnlyList<string> packages, string? source, bool ontoInstalled)
    {
        // Thả lên ô thì theo ô; thả chỗ khác thì chính gói nói nó là bản update hay gói đầy đủ.
        var updates = ontoInstalled ? packages : packages.Count == 0 ? [] : await Task.Run(() => packages.Where(IsUpdatePackage).ToList());
        if (packages.Except(updates).FirstOrDefault() is { } main)
        {
            ReferencePackagePath = main;
        }

        AddInstalledUpdates(updates);
        if (source != null)
        {
            await AcceptSourceAsync(source);
        }
    }

    private static bool IsUpdatePackage(string path)
    {
        try
        {
            return PkgProbe.Read(path).Role == PackageRole.Patch;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
