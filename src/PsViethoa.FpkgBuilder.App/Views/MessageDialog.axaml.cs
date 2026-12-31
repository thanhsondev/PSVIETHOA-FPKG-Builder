using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Hộp thông báo / xác nhận chung. Nút bấm được bằng Enter khi đang có tiêu điểm, Esc là huỷ.</summary>
public partial class MessageDialog : DialogCard
{
    public enum Kind
    {
        Info,
        Question,
        Error,
        Danger,
    }

    public MessageDialog()
    {
        InitializeComponent();
        Closed += () => DebugLog.Write($"MessageDialog closed: {Title}, {_result?.ToString() ?? "null"}");
    }

    public static async Task<bool> ShowAsync(Window owner, string title, string message, Kind kind, string confirmLabel, string? cancelLabel, IReadOnlyList<DialogRow>? rows = null, string? acknowledge = null)
    {
        var dialog = new MessageDialog { Title = title };
        dialog.Fill(title, message, confirmLabel, cancelLabel, kind == Kind.Danger ? "destructive" : "primary");
        if (rows is { Count: > 0 })
        {
            dialog.RowsList.ItemsSource = rows;
            dialog.RowsPanel.IsVisible = true;
        }

        if (acknowledge != null)
        {
            dialog.AcknowledgeText.Text = acknowledge;
            dialog.AcknowledgeBox.IsVisible = true;
            dialog.ConfirmButton.IsEnabled = false;
            dialog.AcknowledgeBox.IsCheckedChanged += (_, _) => dialog.ConfirmButton.IsEnabled = dialog.AcknowledgeBox.IsChecked == true;
        }

        await DialogLayer.ShowAsync(owner, dialog);
        return dialog._result == ConfirmResult;
    }

    private void Fill(string title, string message, string confirmLabel, string? cancelLabel, string confirmClass)
    {
        TitleText.Text = title;
        MessageText.Text = message;
        MessageText.IsVisible = message.Length > 0;
        ConfirmButton.Content = confirmLabel;
        ConfirmButton.Classes.Add(confirmClass);
        CancelButton.IsVisible = cancelLabel != null;
        CancelButton.Content = cancelLabel;
        // Việc khó hoàn tác: phím Enter ban đầu rơi vào nút Huỷ.
        _first = confirmClass == "destructive" && cancelLabel != null ? CancelButton : ConfirmButton;
    }

    private Button? _first;
    private int? _result;

    public override void Accept() => Finish(ConfirmResult);

    public override void Cancel() => Finish(CancelResult);

    public override void FocusFirst() => _first?.Focus();

    private void Finish(int? result)
    {
        _result = result;
        Close();
    }

    public const int ConfirmResult = 0;
    public const int AltResult = 1;
    public const int CancelResult = 2;

    /// <summary>Hộp thoại ba lựa chọn (ví dụ: ghi đè / giữ bản cũ / huỷ). Trả về mã ConfirmResult, AltResult hoặc CancelResult.</summary>
    public static async Task<int> ShowChoiceAsync(Window owner, string title, string message, string confirmLabel, string altLabel, string cancelLabel)
    {
        var dialog = new MessageDialog { Title = title };
        dialog.Fill(title, message, confirmLabel, cancelLabel, "primary");
        dialog.AltButton.Content = altLabel;
        dialog.AltButton.IsVisible = true;
        await DialogLayer.ShowAsync(owner, dialog);
        return dialog._result ?? CancelResult;
    }

    private void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        DebugLog.Write("MessageDialog confirm click");
        Finish(ConfirmResult);
    }

    private void Alt_Click(object? sender, RoutedEventArgs e)
    {
        DebugLog.Write("MessageDialog alt click");
        Finish(AltResult);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        DebugLog.Write("MessageDialog cancel click");
        Finish(CancelResult);
    }

}
