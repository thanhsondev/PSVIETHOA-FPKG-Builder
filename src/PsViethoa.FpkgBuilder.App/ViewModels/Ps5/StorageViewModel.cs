using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Đầu nhóm trong danh sách dọn dẹp: tên loại, tổng dung lượng, ô chọn cả nhóm.</summary>
public sealed partial class JunkGroup(JunkKind kind) : ObservableObject
{
    private bool _syncing;

    public JunkKind Kind { get; } = kind;

    public List<JunkRow> Rows { get; } = [];

    public string Title => Loc.T("Clean.Kind." + Kind);

    /// <summary>Câu cảnh báo riêng của nhóm (bản sửa save chưa ghi lại được có thể là bản duy nhất).</summary>
    public string Warning => Kind == JunkKind.UnsavedEdit ? Loc.T("Clean.UnsavedWarning") : string.Empty;

    public bool HasWarning => Warning.Length > 0;

    public string SizeText => Formatters.Size(Rows.Sum(row => row.Item.Size));

    /// <summary>true / false / null khi chọn một phần.</summary>
    public bool? IsAllSelected
    {
        get => Rows.All(row => row.IsSelected) ? true : Rows.Any(row => row.IsSelected) ? null : false;
        set
        {
            _syncing = true;
            foreach (var row in Rows)
            {
                row.IsSelected = value == true;
            }

            _syncing = false;
            Refresh();
        }
    }

    public event EventHandler? Changed;

    public void Refresh()
    {
        if (!_syncing)
        {
            OnPropertyChanged(nameof(IsAllSelected));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>Một mục dọn được.</summary>
public sealed partial class JunkRow : ObservableObject
{
    private readonly JunkGroup _group;

    public JunkRow(JunkItem item, JunkGroup group)
    {
        Item = item;
        _group = group;
        // Chỉ tệp ẩn và tệp tạm được chọn sẵn: xoá chúng không ai mất gì.
        _isSelected = item.Kind is JunkKind.System or JunkKind.Temporary;
    }

    public JunkItem Item { get; }

    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _group.Refresh();

    public string Title => Item switch
    {
        { Kind: JunkKind.System } => Loc.F("Clean.HiddenFiles", Item.Count),
        { Name.Length: > 0 } => Item.Name,
        { TitleId.Length: > 0 } => Item.TitleId,
        _ => FileName(Item.Path),
    };

    public string Detail => Item.Path;

    public string SizeText => Formatters.Size(Item.Size);

    private static string FileName(string path) => path[(path.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/');
}

/// <summary>Trang Bộ nhớ: dung lượng từng ổ và dọn các tệp không còn dùng.</summary>
public sealed partial class StorageViewModel(ConsoleHub hub, DialogService dialogs) : Ps5PageViewModel(hub, dialogs)
{
    private readonly List<JunkGroup> _groups = [];

    [ObservableProperty] private IReadOnlyList<VolumeRow> _volumes = [];

    /// <summary>Danh sách phẳng gồm đầu nhóm và các mục, để ListBox ảo hoá được.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows), nameof(IsClean), nameof(ShowIntro))]
    private IReadOnlyList<object> _rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClean), nameof(ShowIntro))]
    private bool _hasScanned;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIntro))]
    private bool _isScanning;

    public bool HasRows => Rows.Count > 0;

    /// <summary>Các nhóm dọn được, mỗi nhóm một thẻ.</summary>
    [ObservableProperty] private IReadOnlyList<JunkGroup> _groupCards = [];

    public IReadOnlyList<JunkGroup> Groups => GroupCards;

    partial void OnGroupCardsChanged(IReadOnlyList<JunkGroup> value) => OnPropertyChanged(nameof(Groups));

    /// <summary>Từ trang Bộ nhớ sang trang Dọn dẹp.</summary>
    public Action? OpenCleanup { get; set; }

    [RelayCommand]
    private void OpenCleanupPage() => OpenCleanup?.Invoke();

    public bool IsClean => HasScanned && !HasRows;

    public bool ShowIntro => !HasScanned && !IsScanning;

    private IEnumerable<JunkRow> Selected => _groups.SelectMany(group => group.Rows).Where(row => row.IsSelected);

    public bool HasSelection => Selected.Any();

    public string SelectionText => Loc.F("Clean.Selected", Selected.Count(), Formatters.Size(Selected.Sum(row => row.Item.Size)));

    public string TotalText => HasRows ? Loc.F("Clean.Found", Formatters.Size(_groups.Sum(group => group.Rows.Sum(row => row.Item.Size)))) : string.Empty;

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var volumes = await Task.Run(() => link.Client.VolumesAsync(ct), ct);
        ct.ThrowIfCancellationRequested();
        Volumes = volumes.Select(volume => new VolumeRow(volume)).ToList();
    }

    protected override void Clear()
    {
        Volumes = [];
        HasScanned = false;
        Show([]);
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsScanning = true;
        await RunAsync(string.Empty, async (link, ct) =>
        {
            var items = await Task.Run(() => link.Client.JunkAsync(ct), ct);
            Show(items);
            HasScanned = true;
        });
        IsScanning = false;
    }

    private void Show(IReadOnlyList<JunkItem> items)
    {
        _groups.Clear();
        var rows = new List<object>();
        foreach (var kind in items.GroupBy(item => item.Kind).OrderBy(group => Order(group.Key)))
        {
            var group = new JunkGroup(kind.Key);
            group.Rows.AddRange(kind.OrderByDescending(item => item.Size).Select(item => new JunkRow(item, group)));
            group.Changed += (_, _) => RaiseSelection();
            _groups.Add(group);
            rows.Add(group);
            rows.AddRange(group.Rows);
        }

        GroupCards = _groups.ToList();
        Rows = rows;
        RaiseSelection();
        OnPropertyChanged(nameof(TotalText));
    }

    private static int Order(JunkKind kind) => kind switch
    {
        JunkKind.System => 0,
        JunkKind.Temporary => 1,
        JunkKind.Package => 2,
        JunkKind.Download => 3,
        JunkKind.OrphanPatch => 4,
        _ => 5,
    };

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionText));
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        var picked = Selected.ToList();
        if (picked.Count == 0)
        {
            return;
        }

        var size = Formatters.Size(picked.Sum(row => row.Item.Size));
        var unsaved = picked.Any(row => row.Item.Kind == JunkKind.UnsavedEdit);
        if (!await Dialogs.ConfirmAsync(Loc.F("Clean.Confirm.Title", picked.Count, size), Loc.T(unsaved ? "Clean.Confirm.Unsaved" : "Clean.Confirm.Text"), Loc.T("Common.Delete"), Loc.T("Common.Cancel"), destructive: true))
        {
            return;
        }

        var failed = new List<string>();
        long freed = 0;
        await RunAsync(string.Empty, async (link, ct) =>
        {
            var done = 0;
            foreach (var row in picked)
            {
                BusyText = Loc.F("Clean.Deleting", ++done, picked.Count);
                try
                {
                    await Task.Run(() => link.Client.DeleteJunkAsync(row.Item, ct), ct);
                    freed += row.Item.Size;
                }
                catch (HelperException ex)
                {
                    failed.Add(row.Title + ": " + ex.Message);
                }
            }

            await LoadAsync(link, ct);
            Show(await Task.Run(() => link.Client.JunkAsync(ct), ct));
        });

        if (failed.Count > 0)
        {
            Say(string.Join("\n", failed.Take(4)), NoticeKind.Error);
        }
        else if (Notice.Length == 0)
        {
            Say(Loc.F("Clean.Freed", Formatters.Size(freed)), NoticeKind.Success);
        }
    }

    protected override void RefreshTexts()
    {
        Volumes = Volumes.Select(row => new VolumeRow(row.Volume)).ToList();
        Show(_groups.SelectMany(group => group.Rows).Select(row => row.Item).ToList());
    }
}
