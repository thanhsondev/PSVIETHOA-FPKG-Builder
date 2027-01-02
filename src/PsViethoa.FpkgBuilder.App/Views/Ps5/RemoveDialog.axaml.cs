using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.ViewModels;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Hộp hỏi trước khi gỡ một game hay ứng dụng khỏi PS5. Phím Enter ban đầu rơi vào nút Huỷ.</summary>
public sealed partial class RemoveDialog : DialogCard
{
    private bool _agreed;

    public RemoveDialog() => InitializeComponent();

    public override double CardWidth => 580;

    /// <summary>null: người dùng không gỡ nữa.</summary>
    public static async Task<RemoveAnswer?> ShowAsync(Window owner, RemoveQuestion question)
    {
        var card = new RemoveDialog { Title = question.Title, DataContext = question };
        await DialogLayer.ShowAsync(owner, card);
        return card._agreed ? new RemoveAnswer(question.DeletesSource) : null;
    }

    public override void Cancel() => Close();

    public override void Accept()
    {
        if (DataContext is RemoveQuestion { CanRemove: true })
        {
            _agreed = true;
            Close();
        }
    }

    public override void FocusFirst() => KeepButton.Focus();

    private void Keep_Click(object? sender, RoutedEventArgs e) => Close();

    private void Remove_Click(object? sender, RoutedEventArgs e) => Accept();
}
