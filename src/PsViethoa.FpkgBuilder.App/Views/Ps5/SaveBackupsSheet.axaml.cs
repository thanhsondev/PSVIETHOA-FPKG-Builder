using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using PsViethoa.FpkgBuilder.App.Controls;
using Avalonia.Interactivity;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Views;

/// <summary>Một bản sao lưu trong kho.</summary>
public sealed class SaveBackupRow(SaveBackup backup)
{
    public SaveBackup Backup { get; } = backup;

    public string Title => Backup.Name.Length > 0 ? Backup.Name : Backup.TitleId;

    public string Detail => Words.Join(Backup.TitleId, Backup.UserName, Formatters.Size(Backup.Size), Backup.Reason == BackupReason.BeforeChange ? Loc.T("SavePage.AutoBackup") : null);

    public string When => Words.DateAndTime(Backup.CreatedUtc.ToLocalTime());
}

public sealed partial class SaveBackupsSheet : SheetBody
{
    private readonly ObservableCollection<SaveBackupRow> _rows = [];
    private DialogService? _dialogs;
    private SaveVault? _vault;
    private IReadOnlyList<ConsoleUser> _users = [];
    private (SaveBackup Backup, ConsoleUser User)? _result;

    public SaveBackupsSheet() => InitializeComponent();

    /// <summary>Trả về bản được chọn và người nhận, null khi đóng mà không khôi phục.</summary>
    public static async Task<(SaveBackup Backup, ConsoleUser User)?> ShowAsync(DialogService dialogs, SaveVault vault, IReadOnlyList<SaveBackup> backups, IReadOnlyList<ConsoleUser> users, ConsoleUser? preferred)
    {
        var window = new SaveBackupsSheet { _dialogs = dialogs, _vault = vault, _users = users };
        foreach (var backup in backups)
        {
            window._rows.Add(new SaveBackupRow(backup));
        }

        window.UserCombo.ItemsSource = users.Select(user => user.Name).ToList();
        window.BackupList.ItemsSource = window._rows;
        window.BackupList.SelectionChanged += (_, _) =>
        {
            // Mặc định trả về đúng chủ cũ của bản sao lưu.
            if (preferred == null && window.BackupList.SelectedItem is SaveBackupRow row)
            {
                window.UserCombo.SelectedIndex = Math.Max(0, users.ToList().FindIndex(user => user.Id == row.Backup.UserId));
            }

            window.RestoreButton.IsEnabled = window.BackupList.SelectedItem != null && users.Count > 0;
        };
        window.UserCombo.SelectedIndex = Math.Max(0, users.ToList().FindIndex(user => user.Id == preferred?.Id));
        window.BackupList.SelectedIndex = 0;
        await ShowAsync(dialogs.Owner, window);
        return window._result;
    }

    private async void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (BackupList.SelectedItem is not SaveBackupRow row || UserCombo.SelectedIndex < 0 || UserCombo.SelectedIndex >= _users.Count)
        {
            return;
        }

        var user = _users[UserCombo.SelectedIndex];
        if (await MessageDialog.ShowAsync((Window)TopLevel.GetTopLevel(this)!, Loc.F("SavePage.RestoreAsk.Title", row.Title), Loc.F("SavePage.RestoreAsk.Text", user.Name), MessageDialog.Kind.Question, Loc.T("Common.Restore"), Loc.T("Common.Cancel")))
        {
            _result = (row.Backup, user);
            Close();
        }
    }

    private async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SaveBackupRow row }
            || !await MessageDialog.ShowAsync((Window)TopLevel.GetTopLevel(this)!, Loc.T("SavePage.DeleteBackup.Title"), Loc.F("SavePage.DeleteBackup.Text", row.Title, row.When), MessageDialog.Kind.Danger, Loc.T("Common.Delete"), Loc.T("Common.Cancel")))
        {
            return;
        }

        try
        {
            _vault!.Delete(row.Backup);
            _rows.Remove(row);
        }
        catch (Exception ex)
        {
            await _dialogs!.ShowErrorAsync(Loc.T("SavePage.DeleteBackup.Title"), ex.Message);
        }

        if (_rows.Count == 0)
        {
            Close();
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
