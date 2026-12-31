using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Các DLC của một game để chọn: cái nào thành gói, tên của nó trên PS5, cái nào đã có gói (Views/DlcList.axaml).
/// </summary>
public sealed partial class DlcChoice : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Func<DlcItem, bool> _isReady;
    private readonly Action<IReadOnlyList<DlcItem>> _build;

    /// <summary>Content ID của những DLC người dùng bỏ chọn; chỉ nhớ cho game đang mở.</summary>
    private readonly HashSet<string> _left = new(StringComparer.OrdinalIgnoreCase);

    private string? _gameTitle;
    private bool _choosingAll;

    /// <param name="isReady">DLC này đã có gói đúng như đang chọn.</param>
    /// <param name="build">Tạo gói cho riêng những DLC này.</param>
    public DlcChoice(AppSettings settings, Func<DlcItem, bool> isReady, Action<IReadOnlyList<DlcItem>> build) => (_settings, _isReady, _build) = (settings, isReady, build);

    /// <summary>Người dùng vừa chọn hay bỏ chọn một DLC.</summary>
    public Action? Changed { get; set; }

    public IReadOnlyList<DlcItem> Items { get; private set; } = [];

    public IEnumerable<DlcItem> Chosen => Items.Where(IsChosen);

    public bool HasChosen => Chosen.Any();

    /// <summary>Có DLC bị bỏ chọn.</summary>
    public bool IsPartial => _left.Count > 0;

    [ObservableProperty] private IReadOnlyList<DlcRow> _rows = [];

    /// <summary>true / false / null khi chọn một phần.</summary>
    public bool? IsAllSelected
    {
        get => Rows.All(row => row.IsSelected) ? true : Rows.Any(row => row.IsSelected) ? null : false;
        set => Select(_ => value == true);
    }

    /// <summary>Game có cả DLC chỉ mở khoá lẫn DLC mang dữ liệu riêng: chọn nhanh được từng loại.</summary>
    public bool HasKinds => Items.Any(IsHeavy) && !Items.All(IsHeavy);

    /// <summary>0 = tất cả, 1 = chỉ mở khoá, 2 = có dữ liệu riêng, -1 = người dùng tự chọn từng cái.</summary>
    public int KindIndex
    {
        get => !HasKinds ? -1 : _left.Count == 0 ? 0 : Items.All(item => IsChosen(item) != IsHeavy(item)) ? 1 : Items.All(item => IsChosen(item) == IsHeavy(item)) ? 2 : -1;
        set
        {
            if (value is 0 or 1 or 2 && value != KindIndex)
            {
                Select(item => value == 0 || IsHeavy(item) == (value == 2));
            }
        }
    }

    private static bool IsHeavy(DlcItem item) => item.Bytes > 0;

    private bool IsChosen(DlcItem item) => !_left.Contains(item.Entry.ContentId);

    private void Select(Func<DlcItem, bool> wanted)
    {
        _choosingAll = true;
        foreach (var row in Rows)
        {
            row.IsSelected = wanted(row.Item);
        }

        _choosingAll = false;
        Announce();
        Changed?.Invoke();
    }

    /// <summary>"3 DLC", hay "2 trên 3 DLC" khi có DLC bị bỏ chọn.</summary>
    public string CountText => Chosen.Count() is var chosen && chosen == Items.Count ? Loc.Count("Dlc.Count", chosen) : Loc.F("Dlc.CountOf", chosen, Items.Count);

    /// <summary>"Dữ liệu riêng 15,3 GB": DLC nào cũng chỉ là quyền thì không có gì để nói.</summary>
    public string DataText => Chosen.Sum(item => item.Bytes) is > 0 and var bytes ? Loc.F("Dlc.OwnData", Formatters.Size(bytes)) : string.Empty;

    /// <summary>"Tạo 3 gói DLC".</summary>
    public string BuildText => Loc.Count("Dlc.BuildMany", Chosen.Count());

    [RelayCommand(CanExecute = nameof(HasChosen))]
    private void BuildChosen() => _build(Chosen.ToList());

    /// <summary>Danh sách của game vừa đọc xong.</summary>
    public void Show(IReadOnlyList<DlcItem> items, string? gameTitle, bool isNewGame)
    {
        if (isNewGame)
        {
            _left.Clear();
        }

        Items = items;
        Refresh(gameTitle);
    }

    /// <summary>Dựng lại các hàng: tên game (nằm trong tên gốc của DLC), tên đã đặt hay gói đã có có thể vừa đổi.</summary>
    public void Refresh(string? gameTitle)
    {
        _gameTitle = gameTitle;
        Rows = Items.Select(item => new DlcRow(item, gameTitle, _settings.DlcNames?.GetValueOrDefault(item.Entry.ContentId), !_left.Contains(item.Entry.ContentId), _isReady(item), KeepName, KeepChoice, only => _build([only]))).ToList();
        Announce();
    }

    /// <summary>Vừa có thêm gói, hoặc chỗ lưu hay mức nén đổi nên gói cũ không còn đúng.</summary>
    public void RefreshReady()
    {
        foreach (var row in Rows)
        {
            row.IsReady = _isReady(row.Item);
        }
    }

    public void RefreshTexts() => Refresh(_gameTitle);

    private void KeepChoice(DlcRow row)
    {
        if (row.IsSelected)
        {
            _left.Remove(row.Item.Entry.ContentId);
        }
        else
        {
            _left.Add(row.Item.Entry.ContentId);
        }

        if (!_choosingAll)
        {
            Announce();
            Changed?.Invoke();
        }
    }

    private void KeepName(DlcRow row)
    {
        var name = row.Name.Trim();
        if (name.Length == 0 || name == row.Original)
        {
            _settings.DlcNames?.Remove(row.Item.Entry.ContentId);
        }
        else
        {
            (_settings.DlcNames ??= [])[row.Item.Entry.ContentId] = name;
        }

        row.IsReady = _isReady(row.Item);
        Renamed?.Invoke();
    }

    /// <summary>Người dùng vừa đổi tên một DLC.</summary>
    public Action? Renamed { get; set; }

    private void Announce()
    {
        OnPropertyChanged(nameof(HasChosen));
        OnPropertyChanged(nameof(IsAllSelected));
        OnPropertyChanged(nameof(HasKinds));
        OnPropertyChanged(nameof(KindIndex));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(DataText));
        OnPropertyChanged(nameof(BuildText));
        BuildChosenCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Một DLC trong danh sách.</summary>
public sealed partial class DlcRow : ObservableObject
{
    private readonly Action<DlcRow> _named, _chosen;

    public DlcRow(DlcItem item, string? gameTitle, string? given, bool isSelected, bool isReady, Action<DlcRow> named, Action<DlcRow> chosen, Action<DlcItem> build)
    {
        (Item, Original) = (item, item.NameFor(gameTitle));
        _name = string.IsNullOrWhiteSpace(given) ? Original : given;
        (_isSelected, _isReady) = (isSelected, isReady);
        (_named, _chosen) = (named, chosen);
        BuildCommand = new RelayCommand(() => build(Item));
    }

    public DlcItem Item { get; }

    public string Label => Item.Entry.Label;

    /// <summary>Tên khi người dùng để trống.</summary>
    public string Original { get; }

    /// <summary>"GOWRDLCCONTENT00, 15,3 GB, đã có gói".</summary>
    public string Detail => Words.Join(Label, Item.Bytes > 0 ? Formatters.Size(Item.Bytes) : Loc.T("Dlc.UnlockOnly"), IsReady ? Loc.T("Dlc.HasPackage") : null);

    [ObservableProperty] private string _name;

    [ObservableProperty] private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    private bool _isReady;

    /// <summary>Chỉ tạo gói của DLC này.</summary>
    public IRelayCommand BuildCommand { get; }

    partial void OnNameChanged(string value) => _named(this);

    partial void OnIsSelectedChanged(bool value) => _chosen(this);
}

/// <summary>
/// Những gói DLC đã tạo trong phiên này. Một DLC có thể nặng hàng chục GB: đã tạo riêng rồi thì lượt tạo gói game không làm lại. Đổi tên, mức nén hay chỗ lưu thì gói cũ không còn đúng.
/// </summary>
public sealed class DlcShelf
{
    private readonly Dictionary<(string Source, string ContentId), (string Path, string Made)> _packages = [];

    public event Action? Changed;

    public string? Find(DlcItem item, DlcBuildOptions options) =>
        _packages.TryGetValue(KeyOf(item, options), out var package) && package.Made == MadeAs(item, options) && File.Exists(package.Path) ? package.Path : null;

    public void Put(DlcItem item, DlcBuildOptions options, string path)
    {
        _packages[KeyOf(item, options)] = (path, MadeAs(item, options));
        Changed?.Invoke();
    }

    private static (string Source, string ContentId) KeyOf(DlcItem item, DlcBuildOptions options) => (Clean(options.SourcePath), item.Entry.ContentId.ToUpperInvariant());

    private static string MadeAs(DlcItem item, DlcBuildOptions options) =>
        string.Join('|', options.Names?.GetValueOrDefault(item.Entry.ContentId) ?? item.NameFor(options.GameTitle?.Trim()), options.GameContentId?.Trim(), Clean(options.OutputFolder), options.Level, options.ImageMode);

    private static string Clean(string? path) => Path.TrimEndingDirectorySeparator(path?.Trim() ?? string.Empty);
}
