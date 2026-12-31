using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.App.Views;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một người dùng của PS5 trên trang Tài khoản.</summary>
public sealed class AccountRow(ConsoleUser user, AccountsViewModel owner)
{
    public ConsoleUser User { get; } = user;

    /// <summary>Menu nổi của hàng không với tới DataContext của trang.</summary>
    public AccountsViewModel Owner { get; } = owner;

    public string Name => User.Name;

    public string Initial => User.Name.Length > 0 ? User.Name[..1].ToUpperInvariant() : "?";

    public bool IsForeground => User.IsForeground;

    public bool HasAccount => User.AccountId != 0;

    public string AccountText => HasAccount ? User.AccountHex : Loc.T("Account.None");
}

/// <summary>
/// Trang Tài khoản: mã tài khoản của từng người dùng, kích hoạt người dùng chưa có mã. Đổi một mã đang có làm save của người đó không mở được nữa nên nằm sau
/// một bước xác nhận riêng.
/// </summary>
public sealed partial class AccountsViewModel(ConsoleHub hub, DialogService dialogs) : Ps5PageViewModel(hub, dialogs)
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUsers))]
    private IReadOnlyList<AccountRow> _users = [];

    public bool HasUsers => Users.Count > 0;

    /// <summary>Đưa mã tài khoản và người dùng sang thẻ Resign (MainViewModel nối vào).</summary>
    public Action<ConsoleUser>? UseForResign { get; set; }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var users = await Task.Run(() => link.Client.UsersAsync(ct), ct);
        ct.ThrowIfCancellationRequested();
        Users = users.Select(user => new AccountRow(user, this)).ToList();
    }

    protected override void Clear() => Users = [];

    [RelayCommand]
    private async Task CopyAsync(AccountRow? row)
    {
        if (row is { HasAccount: true })
        {
            await Dialogs.SetClipboardAsync(row.User.AccountHex);
            Say(Loc.F("Account.Copied", row.Name), NoticeKind.Success);
        }
    }

    [RelayCommand]
    private void Resign(AccountRow? row)
    {
        if (row is { HasAccount: true })
        {
            UseForResign?.Invoke(row.User);
        }
    }

    /// <summary>Người dùng chưa có mã: PS5 tự suy mã từ tên.</summary>
    [RelayCommand]
    private async Task ActivateAsync(AccountRow? row)
    {
        if (row is not { HasAccount: false }
            || !await Dialogs.ConfirmAsync(Loc.F("Account.Activate.Title", row.Name), Loc.T("Account.Activate.Text"), Loc.T("Account.Activate"), Loc.T("Common.Cancel")))
        {
            return;
        }

        await SetAsync(row, null);
    }

    [RelayCommand]
    private async Task ChangeAsync(AccountRow? row)
    {
        if (row == null)
        {
            return;
        }

        if (row.HasAccount && !await Dialogs.ConfirmListAsync(Loc.F("Account.Change.Title", row.Name), Loc.T("Account.Change.Text"), [], Loc.T("Common.Continue"), Loc.T("Common.Cancel"), destructive: true, acknowledge: Loc.T("Account.Change.Acknowledge")))
        {
            return;
        }

        var text = await InputDialog.ShowAsync(Dialogs.Owner, Loc.F("Account.Change.Title", row.Name), Loc.T("Account.Change.Hint"), row.HasAccount ? row.User.AccountHex : string.Empty, Loc.T("Common.Save"),
            value => TryParse(value, out _) ? null : Loc.T("Ps5.Error.bad_account"));
        if (text != null && TryParse(text, out var id) && id != row.User.AccountId)
        {
            await SetAsync(row, id);
        }
    }

    private static bool TryParse(string text, out ulong id)
    {
        id = 0;
        return text.Length == 16 && ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id) && id != 0;
    }

    private async Task SetAsync(AccountRow row, ulong? id)
    {
        if (await RunAsync(string.Empty, async (link, ct) =>
        {
            await Task.Run(() => link.Client.SetAccountAsync(row.User.Id, id, ct), ct);
            await LoadAsync(link, ct);
        }))
        {
            Say(Loc.F("Account.Saved", row.Name), NoticeKind.Success);
        }
    }

    protected override void RefreshTexts() => Users = Users.Select(row => new AccountRow(row.User, this)).ToList();
}
