using Avalonia.Controls.Selection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Files;

public enum FileSort
{
    Name,
    Type,
    Size,
    Date,
}

/// <summary>Một khung tệp: đang ở thư mục nào, danh sách đã xếp, đang chọn gì. Khung không biết khung kia; việc giữa hai khung do <see cref="FilesViewModel"/> lo.</summary>
public sealed partial class FilePane : ObservableObject
{
    private readonly Func<Exception, string> _describe;
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private CancellationTokenSource? _loading;
    private IReadOnlyList<FileItem> _all = [];

    public FilePane(IFileSource source, Func<Exception, string> describe)
    {
        Source = source;
        _describe = describe;
        _path = source.Home;
        Selection = new SelectionModel<FileItem> { SingleSelect = false };
        Selection.SelectionChanged += (_, _) => RaiseSelection();
    }

    public IFileSource Source { get; }

    public bool IsConsole => Source.IsConsole;

    public SelectionModel<FileItem> Selection { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Parts), nameof(CanGoUp))]
    private string _path;

    public IReadOnlyList<PathPart> Parts => Source.PartsOf(Path);

    public bool CanGoUp => Source.ParentOf(Path) != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private IReadOnlyList<FileItem> _items = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(IsEmpty))]
    private string _error = string.Empty;

    public bool HasError => Error.Length > 0;

    public bool IsEmpty => !IsLoading && !HasError && Items.Count == 0;

    // ───────── Chọn ─────────

    public IReadOnlyList<FileItem> Selected => Selection.SelectedItems.OfType<FileItem>().ToList();

    public int SelectedCount => Selection.Count;

    public bool HasSelection => Selection.Count > 0;

    /// <summary>Ô đánh dấu ở đầu danh sách: null khi mới chọn một phần.</summary>
    public bool? AllSelected
    {
        get => Selection.Count == 0 ? false : Selection.Count >= Items.Count ? true : null;
        set
        {
            if (value == true)
            {
                Selection.SelectAll();
            }
            else
            {
                Selection.Clear();
            }
        }
    }

    public event EventHandler? SelectionChanged;

    /// <summary>"9 mục" hoặc "2 trong 9 mục, 77 GB".</summary>
    public string Summary => HasSelection
        ? Words.Join(Loc.F("Files.SelectedOf", SelectedCount, Items.Count), Selected.Sum(item => item.Size) is > 0 and var size ? Formatters.Size(size) : null)
        : Loc.Count("Files.Count", Items.Count);

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(AllSelected));
        OnPropertyChanged(nameof(Summary));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    // ───────── Đi lại ─────────

    /// <summary>Thư mục vừa mở được, để nhớ vào "gần đây".</summary>
    public event EventHandler<string>? Opened;

    public Task GoAsync(string folder)
    {
        if (folder != Path)
        {
            _back.Push(Path);
            _forward.Clear();
        }

        return OpenAsync(folder);
    }

    [RelayCommand]
    private Task Go(string? folder) => folder == null ? Task.CompletedTask : GoAsync(folder);

    [RelayCommand]
    private Task Up() => Source.ParentOf(Path) is { } parent ? GoAsync(parent) : Task.CompletedTask;

    [RelayCommand]
    private Task Home() => GoAsync(Source.Top);

    public string HomeTip => Loc.T(Source.IsConsole ? "Files.Root" : "Files.Home");

    [RelayCommand]
    private Task Back()
    {
        if (!_back.TryPop(out var folder))
        {
            return Task.CompletedTask;
        }

        _forward.Push(Path);
        return OpenAsync(folder);
    }

    [RelayCommand]
    private Task Forward()
    {
        if (!_forward.TryPop(out var folder))
        {
            return Task.CompletedTask;
        }

        _back.Push(Path);
        return OpenAsync(folder);
    }

    [RelayCommand]
    public Task RefreshAsync() => IsSearching ? Task.CompletedTask : OpenAsync(Path, keepSelection: true);

    private async Task OpenAsync(string folder, bool keepSelection = false)
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var kept = keepSelection ? Selected.Select(item => item.Path).ToHashSet() : [];
        IsSearching = false;
        IsEditing = false;
        if (Path != folder)
        {
            _incoming = [];
        }

        Path = folder;
        Error = string.Empty;
        IsLoading = true;
        if (!keepSelection)
        {
            Show([]);
        }

        try
        {
            var items = await Source.ListAsync(folder, loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            Show(items);
            for (var i = 0; i < Items.Count && kept.Count > 0; i++)
            {
                if (kept.Contains(Items[i].Path))
                {
                    Selection.Select(i);
                }
            }

            Opened?.Invoke(this, folder);
        }
        catch (Exception ex)
        {
            if (!loading.IsCancellationRequested)
            {
                DebugLog.Write("Files: " + ex);
                Show([]);
                Error = _describe(ex);
            }
        }
        finally
        {
            if (loading == _loading)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Bỏ mọi thứ của máy cũ.</summary>
    public void Reset()
    {
        _loading?.Cancel();
        _back.Clear();
        _forward.Clear();
        IsSearching = false;
        Path = Source.Home;
        Error = string.Empty;
        Show([]);
    }

    // ───────── Gõ đường dẫn ─────────

    [ObservableProperty] private bool _isEditing;

    [ObservableProperty] private string _pathText = string.Empty;

    [RelayCommand]
    private void Edit()
    {
        PathText = Path;
        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit() => IsEditing = false;

    [RelayCommand]
    private Task ApplyEdit()
    {
        IsEditing = false;
        return PathText.Trim().Length == 0 ? Task.CompletedTask : GoAsync(Source.Normalize(PathText));
    }

    // ───────── Xếp ─────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameHeader), nameof(SizeHeader), nameof(DateHeader), nameof(SortsByName), nameof(SortsBySize), nameof(SortsByDate))]
    private FileSort _sort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameHeader), nameof(SizeHeader), nameof(DateHeader))]
    private bool _descending;

    public bool SortsByName => Sort == FileSort.Name;

    public bool SortsBySize => Sort == FileSort.Size;

    public bool SortsByDate => Sort == FileSort.Date;

    public string NameHeader => Header(FileSort.Name, "Files.Col.Name");

    public string SizeHeader => Header(FileSort.Size, "Files.Col.Size");

    public string DateHeader => Header(FileSort.Date, "Files.Col.Date");

    private string Header(FileSort sort, string key) => Loc.T(key) + (Sort == sort ? Descending ? " ↓" : " ↑" : string.Empty);

    [RelayCommand]
    private void SortBy(FileSort sort)
    {
        // Lần đầu bấm Dung lượng hoặc Ngày thì cái lớn nhất, mới nhất lên trước.
        Descending = Sort == sort ? !Descending : sort is FileSort.Size or FileSort.Date;
        Sort = sort;
        Show(_all);
    }

    private List<FileItem> _incoming = [];

    /// <summary>Hiện cả tệp có tên bắt đầu bằng dấu chấm.</summary>
    public bool ShowHidden
    {
        get;
        set
        {
            field = value;
            Show(_all);
        }
    }

    /// <summary>Những mục vừa được thả vào thư mục đang mở: thành hàng ngay, có vạch tiến độ.</summary>
    public void AddIncoming(IReadOnlyList<FileItem> items)
    {
        _incoming = [.. _incoming, .. items];
        Show(_all);
    }

    public void RemoveIncoming(IReadOnlyList<FileItem> items)
    {
        _incoming = _incoming.Except(items).ToList();
        Show(_all);
    }

    /// <summary>Đo xong mọi thư mục: cái lớn nhất lên đầu.</summary>
    public void SortBiggest()
    {
        Sort = FileSort.Size;
        Descending = true;
        Show(_all);
    }

    private void Show(IReadOnlyList<FileItem> items)
    {
        _all = items;
        Selection.Clear();
        var ordered = items.Where(item => ShowHidden || !item.IsHidden).Concat(_incoming.Where(item => items.All(other => other.Name != item.Name))).OrderByDescending(item => item.IsFolder);
        var names = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture, ignoreCase: true);
        ordered = Sort switch
        {
            FileSort.Size => Descending ? ordered.ThenByDescending(item => item.SortSize) : ordered.ThenBy(item => item.SortSize),
            FileSort.Date => Descending ? ordered.ThenByDescending(item => item.Modified) : ordered.ThenBy(item => item.Modified),
            FileSort.Type => Descending ? ordered.ThenByDescending(item => item.TypeText, names) : ordered.ThenBy(item => item.TypeText, names),
            _ => Descending ? ordered.ThenByDescending(item => item.Name, names) : ordered.ThenBy(item => item.Name, names),
        };
        Items = ordered.ThenBy(item => item.Name, names).ToList();
        RaiseSelection();
    }

    // ───────── Kết quả tìm ─────────

    /// <summary>Danh sách đang là kết quả tìm, không phải một thư mục.</summary>
    [ObservableProperty] private bool _isSearching;

    [ObservableProperty] private string _searchTitle = string.Empty;

    /// <summary>Tìm và hiện dần; mở một thư mục hay bấm Đóng thì dừng.</summary>
    public async Task SearchAsync(string title, Func<CancellationToken, IAsyncEnumerable<FileItem>> find)
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        Error = string.Empty;
        SearchTitle = title;
        IsSearching = true;
        IsLoading = true;
        Show([]);
        var found = new List<FileItem>();
        var shown = Environment.TickCount64;
        try
        {
            await foreach (var item in find(loading.Token))
            {
                found.Add(item);
                // Kết quả về dồn dập thì gộp lại, không vẽ lại danh sách cho từng tệp.
                if (Environment.TickCount64 - shown > 250)
                {
                    shown = Environment.TickCount64;
                    Show([.. found]);
                }
            }
        }
        catch (Exception ex)
        {
            if (!loading.IsCancellationRequested)
            {
                Error = found.Count == 0 ? _describe(ex) : string.Empty;
            }
        }
        finally
        {
            if (loading == _loading)
            {
                Show(found);
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private Task CloseSearch() => OpenAsync(Path);

    public void RefreshTexts()
    {
        foreach (var item in _all)
        {
            item.RefreshTexts();
        }

        OnPropertyChanged(nameof(HomeTip));
        OnPropertyChanged(nameof(NameHeader));
        OnPropertyChanged(nameof(SortsByName));
        OnPropertyChanged(nameof(SortsBySize));
        OnPropertyChanged(nameof(SortsByDate));
        OnPropertyChanged(nameof(SizeHeader));
        OnPropertyChanged(nameof(DateHeader));
        OnPropertyChanged(nameof(Summary));
    }
}
