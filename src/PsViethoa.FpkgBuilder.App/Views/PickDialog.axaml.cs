using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Một lựa chọn trong hộp chọn; <see cref="IsEnabled"/> = false thì hiện mờ kèm lý do ở <see cref="Detail"/>.</summary>
public sealed record PickOption(string Title, string Detail, bool IsEnabled = true);

/// <summary>Hộp chọn một hoặc nhiều mục trong danh sách ngắn (người dùng nhận save, nhóm dữ liệu khôi phục…).</summary>
public sealed partial class PickDialog : DialogCard
{
    private int[]? _result;

    public PickDialog() => InitializeComponent();

    /// <summary>Trả về vị trí các mục đã chọn, null khi huỷ. Chọn nhiều thì mọi mục được đánh dấu sẵn.</summary>
    public static async Task<IReadOnlyList<int>?> ShowAsync(Window owner, string title, string message, IReadOnlyList<PickOption> options, string okLabel, bool multiple = false)
    {
        var dialog = new PickDialog { Title = title };
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.MessageText.IsVisible = message.Length > 0;
        dialog.OkButton.Content = okLabel;
        dialog.OptionList.SelectionMode = multiple ? SelectionMode.Multiple | SelectionMode.Toggle : SelectionMode.Single;
        dialog.OptionList.ItemsSource = options;
        dialog.OptionList.SelectionChanged += (_, _) => dialog.OkButton.IsEnabled = dialog.OptionList.Selection.Count > 0;
        if (multiple)
        {
            dialog.OptionList.SelectAll();
        }
        else if (options.ToList().FindIndex(option => option.IsEnabled) is >= 0 and var first)
        {
            dialog.OptionList.SelectedIndex = first;
        }

        dialog.OkButton.IsEnabled = dialog.OptionList.Selection.Count > 0;
        await DialogLayer.ShowAsync(owner, dialog);
        return dialog._result;
    }

    public override void Accept() => Ok_Click(null, new Avalonia.Interactivity.RoutedEventArgs());

    public override void FocusFirst() => OptionList.Focus();

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        _result = OptionList.Selection.SelectedIndexes.Order().ToArray();
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
