using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Thẻ gói của trang Giải nén PS5: trang cần tệp .pkg, chọn nhầm thư mục hay tệp khác thì nói là gì và mở đúng chỗ.</summary>
public sealed partial class ExtractionViewModel
{
    private const int MostChoices = 6;

    /// <summary>Khung chính gắn vào: mở trang khác với thứ đang chọn.</summary>
    public Action<AppPage, string>? OpenElsewhere { get; set; }

    [ObservableProperty] private SourceMismatch? _mismatch;
    [ObservableProperty] private IReadOnlyList<SourceChoice>? _packageChoices;
    [ObservableProperty] private string? _packageNote;
    private string? _nextPackageNote;

    private bool HasPackagePath => PackagePath.Trim().Length > 0;

    public string PackageName => Mismatch?.Title ?? (HasPackage || IsLoading ? MetaTitle : HasLoadError ? Loc.T("Extract.ReadFailedTitle") : Loc.T("Extract.EmptyTitle"));

    public string? PackageNeed => HasPackage || IsLoading ? null : Loc.T("Extract.EmptyHint");

    /// <summary>Bản update nhận bằng dấu trong ruột tệp (LIH thay vì FIH), không nhìn tên: đổi tên vẫn hiện đúng.</summary>
    public string? PackageKind => !HasPackage ? null : _info?.Kind == PackageContainerKind.Update ? Loc.T("InstallPage.Tag.Update") : ".pkg";

    public string? PackageFile => HasPackagePath ? SourceFormats.NameOf(PackagePath) : null;

    public string? PackageLine => IsLoading && LoadingText.Length > 0 ? LoadingText : HasPackage ? MetaLine : null;

    public IReadOnlyList<SourceFact>? PackageFacts => !HasPackage || IsLoading || _info is not { } info ? null : SourceFact.List(
        ("Step2.ContentId", info.ContentId),
        ("Step2.VersionLabel", info.Params?.ContentVersion),
        ("Fact.Sdk", info.Params?.SdkMajor?.ToString()),
        ("Fact.Files", _reader is { } files ? Formatters.Count(files.FileCount) : null),
        ("Fact.Unpacked", _reader is { } bytes ? Formatters.Size(bytes.TotalBytes) : null));

    public string? PackageProblem => Mismatch?.Text ?? LoadError ?? (NeedsBase ? _baseProblem ?? BlockedReason : null);

    public bool IsPackageBad => Mismatch != null || HasLoadError;

    public SourceTone PackageTone => PackageChoices != null || Mismatch?.Target != null || (NeedsBase && _baseProblem == null) ? SourceTone.Plain : SourceTone.Error;

    /// <summary>Đọc bản update với gói nào.</summary>
    public string? PackageNoteText => PackageNote ?? (CanExtract && UpdateBase.Count > 0 ? Loc.F(_baseFound ? "Extract.Base.Found" : "Extract.Base.With", string.Join(", ", UpdateBase.Select(SourceFormats.NameOf))) : null);

    public string? PackageFixText => Mismatch?.TargetText ?? (NeedsBase ? Loc.T("Extract.Base.Pick") : null);

    public System.Windows.Input.ICommand PackageFixCommand => Mismatch?.TargetText != null ? OpenOtherCommand : PickBaseCommand;

    /// <summary>Không tích tệp nào nghĩa là lấy cả gói: nói thẳng, "0 / 164 tệp" đọc như không có gì để xả.</summary>
    public string SelectionText => !HasPackage || SelectionSummary.Length == 0 ? string.Empty : SelectedCount == 0 ? Loc.T("Extract.WholePackage") : SelectionSummary;

    public string? SupplementNote => HasPackage && !HasSupplement ? Loc.T("Extract.OptSiNone") : null;

    private static readonly string[] PackageCard = [nameof(PackageName), nameof(PackageNeed), nameof(PackageKind), nameof(PackageFile), nameof(PackageLine), nameof(PackageFacts), nameof(PackageProblem), nameof(IsPackageBad), nameof(PackageTone), nameof(PackageNoteText), nameof(PackageFixText), nameof(PackageFixCommand), nameof(NeedsBase), nameof(BlockedBanner), nameof(SelectionText), nameof(SupplementNote)];

    [RelayCommand]
    private void OpenOther()
    {
        if (Mismatch?.Target is { } page)
        {
            var path = PackagePath.Trim();
            PackagePath = string.Empty;
            OpenElsewhere?.Invoke(page, path);
        }
    }

    [RelayCommand]
    private Task UsePackageAsync(string path) => OpenAsync(path);

    // ───────── Bản update cần gói gốc ─────────

    /// <summary>Gói gốc rồi tới các bản update đứng giữa, để đọc bản update đang mở; trống = chưa chọn.</summary>
    [ObservableProperty] private IReadOnlyList<string> _updateBase = [];

    /// <summary>Đang mở một bản update mà chưa có gói gốc: thẻ gói nói và có nút chọn ngay tại chỗ.</summary>
    public bool NeedsBase => HasPackage && _info?.Kind == PackageContainerKind.Update && !CanExtract;

    /// <summary>Lý do khác (gói bán lẻ, chỉ có metadata) thì không làm gì hơn được: vẫn là dải báo ở đầu trang.</summary>
    public string? BlockedBanner => NeedsBase ? null : BlockedReason;

    private string? _baseProblem;

    /// <summary>Gói gốc do app tự tìm thấy, không phải người dùng chọn.</summary>
    private bool _baseFound;

    /// <summary>Những nơi khác có thể có gói gốc: trang Update và thư mục xuất của khung chính.</summary>
    public Func<IEnumerable<string>>? KnownFolders { get; set; }

    /// <summary>
    /// Gói gốc nằm gần bản update hoặc ở nơi vừa dùng thì tự lấy, khỏi bắt người dùng chọn. Nhận bằng mã băm ghi trong bản update nên không thể nhầm gói. Tìm quá
    /// 5 giây (ổ mạng, ổ đang ngủ) thì thôi: thẻ gói vẫn có nút chọn tay như trước.
    /// </summary>
    private async Task<IReadOnlyList<string>> FindBaseAsync(string update, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var more = KnownFolders?.Invoke().ToList() ?? [];
        try
        {
            return await Task.Run(() => UpdateBaseFinder.Find(update, UpdateBaseFinder.Near(update).Concat(more), limit.Token) ?? [], cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    [RelayCommand]
    private async Task PickBaseAsync() =>
        await UseBaseAsync(await _dialogs.PickFilesAsync(Loc.T("Extract.Base.Pick"), Path.GetDirectoryName(PackagePath.Trim()), new FilePickerFileType(Loc.T("Extract.PkgFilter")) { Patterns = ["*.pkg"] }));

    /// <summary>Gói gốc, kèm các bản update đứng trước bản đang mở nếu có; thứ tự nào cũng được.</summary>
    private async Task UseBaseAsync(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        var main = await Task.Run(() => files.FirstOrDefault(file => RoleOf(file) == PackageRole.Base));
        if (main == null)
        {
            _baseProblem = Loc.T("Extract.Base.None");
            RaisePackageCard();
            return;
        }

        _baseProblem = null;
        _baseFound = false;
        UpdateBase = [main, .. files.Where(file => file != main && file != PackagePath.Trim())];
        StartLoad();
    }

    private void RejectBase(string update)
    {
        _baseProblem = Loc.F("Patch.InstalledMismatch", update);
        UpdateBase = [];
        Dispatcher.UIThread.Post(StartLoad);
    }

    /// <summary>Gói gốc của đúng game mà bản update đang mở thuộc về (cùng mã game trong Content ID).</summary>
    private static bool IsBaseOf(string file, string updateId)
    {
        try
        {
            var found = PkgProbe.Read(file);
            return found.Role == PackageRole.Base && found.TitleId.Length > 0 && updateId.Contains(found.TitleId, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static PackageRole? RoleOf(string file)
    {
        try
        {
            return PkgProbe.Read(file).Role;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RaisePackageCard()
    {
        foreach (var name in PackageCard)
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }

    private void ClearPackageCard()
    {
        Mismatch = null;
        PackageChoices = null;
        PackageNote = _nextPackageNote;
        _nextPackageNote = null;
    }

    /// <summary>Đường dẫn không phải một tệp: thư mục có đúng một gói thì lấy gói đó, có nhiều thì hỏi, thư mục game thì chỉ sang Tạo PKG.</summary>
    private void ExplainPackage(string path)
    {
        if (!Directory.Exists(path))
        {
            Mismatch = SourceFormats.Explain(path);
            return;
        }

        IReadOnlyList<string> packages;
        try
        {
            packages = GameFolders.PackagesIn(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Mismatch = new(Loc.T("Source.Unreadable"), ex.Message);
            return;
        }

        if (packages.Count == 1)
        {
            _nextPackageNote = Loc.F("Source.Took", Path.GetFileName(packages[0]));
            _ = OpenAsync(packages[0]);
        }
        else if (packages.Count > 1)
        {
            Mismatch = new(Loc.F("Source.SeveralPkg", SourceFormats.NameOf(path)), Loc.F("Ps4.Look.PickPackage", packages.Count));
            PackageChoices = packages.Take(MostChoices).Select(file => new SourceChoice(Loc.F("Source.Use", Path.GetFileName(file)), UsePackageCommand, file)).ToList();
        }
        else
        {
            Mismatch = GameFolders.IsPs5(path)
                ? new(Loc.T("Ps4.Look.Unpacked"), Loc.T("Ps4.Look.UnpackedText"), AppPage.Ps5Build, Loc.F("Source.OpenIn", Loc.T("Nav.Ps5Build")))
                : new(Loc.T("Ps4.Look.NoPackage"), Loc.T("Extract.Look.PickFile"));
        }
    }
}
