using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.ViewModels;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Các gói .pkg đang nằm trên PS5 và ổ cắm vào nó: hiện dần khi tìm thấy, tích gói nào thì thêm gói đó vào danh sách cài.</summary>
public sealed partial class ConsolePackagesDialog : DialogCard
{
    private readonly ObservableCollection<InstallItem> _found = [];
    private readonly CancellationTokenSource _closed = new();
    private IReadOnlyList<InstallItem> _result = [];

    public ConsolePackagesDialog()
    {
        InitializeComponent();
        List.ItemsSource = _found;
        List.SelectionChanged += (_, _) => RefreshButton();
        RefreshButton();
    }

    public override double CardWidth => 620;

    public static async Task<IReadOnlyList<InstallItem>> ShowAsync(Window owner, Func<Task<ConsoleLink>> connect, Func<Exception, string> describe)
    {
        var dialog = new ConsolePackagesDialog { Title = Loc.T("InstallPage.OnConsole") };
        _ = dialog.FindAsync(connect, describe);
        await DialogLayer.ShowAsync(owner, dialog);
        dialog._closed.Cancel();
        return dialog._result;
    }

    private async Task FindAsync(Func<Task<ConsoleLink>> connect, Func<Exception, string> describe)
    {
        Busy.IsIndeterminate = Busy.IsVisible = true;
        StateText.Text = Loc.T("InstallPage.OnConsole.Looking");
        var skipped = new List<string>();
        try
        {
            var link = await connect();
            var bad = new Progress<BackupProblem>(problem => skipped.Add(problem.Item));
            await foreach (var package in ConsolePackages.FindAsync(link, bad, _closed.Token))
            {
                var item = new InstallItem(package.ConsolePath ?? package.Path, DropKind.ConsolePackage);
                item.SetPackage(package);
                _found.Add(item);
                StateText.Text = Loc.F("InstallPage.OnConsole.Found", _found.Count);
            }

            // Báo cáo tệp hỏng đi qua hàng đợi của giao diện: đợi nó tới hết rồi mới đếm.
            await Task.Yield();
            var names = string.Join('\n', skipped.Take(8)) + (skipped.Count > 8 ? "\n…" : string.Empty);
            if (_found.Count == 0 && skipped.Count > 0)
            {
                // Có tệp .pkg mà đều không dùng được: nói tệp nào, đừng nói là không có gói nào.
                Nothing.Text = Loc.F("InstallPage.OnConsole.AllBad", skipped.Count) + "\n" + names;
            }

            Nothing.IsVisible = _found.Count == 0;
            StateText.Text = _found.Count == 0 ? string.Empty
                : skipped.Count > 0 ? Services.Words.Join(Loc.F("InstallPage.OnConsole.Found", _found.Count), Loc.F("InstallPage.OnConsole.Skipped", skipped.Count)) : Loc.F("InstallPage.OnConsole.Found", _found.Count);
            ToolTip.SetTip(StateText, skipped.Count > 0 ? names : null);
        }
        catch (Exception ex)
        {
            if (!_closed.IsCancellationRequested)
            {
                StateText.Text = describe(ex);
            }
        }
        finally
        {
            Busy.IsIndeterminate = Busy.IsVisible = false;
        }
    }

    private void RefreshButton()
    {
        var count = List.SelectedItems?.Count ?? 0;
        OkButton.IsEnabled = count > 0;
        OkButton.Content = count > 1 ? Loc.F("InstallPage.OnConsole.AddMany", count) : Loc.T("InstallPage.OnConsole.Add");
    }

    public override void Accept() => Ok_Click(null, new Avalonia.Interactivity.RoutedEventArgs());

    public override void FocusFirst() => List.Focus();

    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        _result = List.SelectedItems?.OfType<InstallItem>().ToList() ?? [];
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
