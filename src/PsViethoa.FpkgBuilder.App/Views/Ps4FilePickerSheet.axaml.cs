using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using PsViethoa.FpkgBuilder.App.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Một tệp trong PKG trên hộp chọn tệp xả.</summary>
public sealed partial class Ps4PickerRow : ObservableObject
{
    public Ps4PickerRow(Ps4PackageReader.PackageFileInfo file, bool selected)
    {
        Path = file.Path;
        IsMetadata = file.IsMetadata;
        Bytes = file.Bytes;
        SizeText = Formatters.Size(file.Bytes);
        _selected = selected;
    }

    public string Path { get; }

    public bool IsMetadata { get; }

    public string Area => Loc.T(IsMetadata ? "Ps4.Picker.AreaMeta" : "Ps4.Picker.AreaData");

    public long Bytes { get; }

    public string SizeText { get; }

    [ObservableProperty] private bool _selected;
}

/// <summary>Chọn từng tệp để xả (lọc theo tên, chọn phần đang hiện, xả tất cả). Như FilePickerWindow của bản Studio.</summary>
public sealed partial class Ps4FilePickerSheet : SheetBody
{
    private readonly List<Ps4PickerRow> _rows = new();
    private (bool Accepted, string[]? Paths) _result;

    /// <summary>Cột đang xếp (khoá chữ của tên cột); trống là thứ tự trong gói.</summary>
    private string _sort = string.Empty;
    private bool _descending;

    public Ps4FilePickerSheet()
    {
        InitializeComponent();
        SearchBox.TextChanged += (_, _) => ApplyFilter();
        // Bấm chỗ nào trên hàng cũng là đánh dấu tệp đó, không riêng ô tròn; phím cách làm như vậy với hàng đang đứng.
        FileList.Tapped += (_, e) =>
        {
            if (e.Source is Visual at && at.FindAncestorOfType<CheckBox>(includeSelf: true) == null && at.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is Ps4PickerRow row)
            {
                row.Selected = !row.Selected;
            }
        };
        FileList.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Space && e.Source is not CheckBox && FileList.SelectedItem is Ps4PickerRow row)
            {
                row.Selected = !row.Selected;
                e.Handled = true;
            }
        };
        ShowColumns();
    }

    /// <summary>Lần đầu bấm Dung lượng thì tệp lớn nhất lên trước, như trang Tệp; bấm lần nữa để đảo.</summary>
    private void Sort_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string column })
        {
            _descending = _sort == column ? !_descending : column == "Files.Col.Size";
            _sort = column;
            ShowColumns();
            ApplyFilter();
        }
    }

    private void ShowColumns()
    {
        foreach (var button in Columns.Children.OfType<Button>())
        {
            // Ô chọn giữ chỗ ở đầu hàng cũng là một Button, nhưng không mang tên cột.
            if (button.Tag is not string column)
            {
                continue;
            }

            var on = column == _sort;
            button.Classes.Set("on", on);
            button.Content = Loc.T(column) + (on ? _descending ? " ↓" : " ↑" : string.Empty);
        }
    }

    /// <summary>Accepted=false: huỷ. Paths=null: xả toàn bộ.</summary>
    public static async Task<(bool Accepted, string[]? Paths)> PickAsync(Window owner, IReadOnlyList<Ps4PackageReader.PackageFileInfo> files, IReadOnlyCollection<string>? previous)
    {
        var dialog = new Ps4FilePickerSheet();
        var selected = previous == null ? null : new HashSet<string>(previous, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var row = new Ps4PickerRow(file, selected?.Contains(file.Path) == true);
            row.PropertyChanged += (_, _) => dialog.UpdateCount();
            dialog._rows.Add(row);
        }

        dialog.ApplyFilter();
        await ShowAsync(owner, dialog);
        return dialog._result;
    }

    private IEnumerable<Ps4PickerRow> Visible()
    {
        var filter = SearchBox.Text?.Trim() ?? string.Empty;
        var rows = filter.Length == 0 ? _rows : _rows.Where(r => r.Path.Contains(filter, StringComparison.OrdinalIgnoreCase));
        return _sort switch
        {
            "Files.Col.Name" => By(r => r.Path, StringComparer.CurrentCultureIgnoreCase),
            "Files.Col.Type" => By(r => r.IsMetadata, Comparer<bool>.Default),
            "Files.Col.Size" => By(r => r.Bytes, Comparer<long>.Default),
            _ => rows,
        };

        IEnumerable<Ps4PickerRow> By<T>(Func<Ps4PickerRow, T> key, IComparer<T> order) => _descending ? rows.OrderByDescending(key, order) : rows.OrderBy(key, order);
    }

    private void ApplyFilter()
    {
        FileList.ItemsSource = Visible().ToList();
        UpdateCount();
    }

    private void UpdateCount() =>
        CountText.Text = Loc.F("Ps4.Picker.Count", _rows.Count(r => r.Selected).ToString("N0"), _rows.Count.ToString("N0"));

    private void SelectVisible_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var row in Visible())
        {
            row.Selected = true;
        }
    }

    private void Clear_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            row.Selected = false;
        }
    }

    private void All_Click(object? sender, RoutedEventArgs e)
    {
        _result = (true, null);
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private void Accept_Click(object? sender, RoutedEventArgs e)
    {
        var chosen = _rows.Where(r => r.Selected).Select(r => r.Path).ToArray();
        if (chosen.Length == 0)
        {
            CountText.Text = Loc.T("Ps4.Picker.NoneChosen");
            return;
        }

        _result = (true, chosen);
        Close();
    }
}
