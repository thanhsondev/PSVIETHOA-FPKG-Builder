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

/// <summary>Một người dùng trong mục Đăng nhập PSN giả: PS5 đang coi họ là gì, và làm được gì tiếp.</summary>
public sealed class SignInRow(ConsoleUser user, SignInStatus status, AccountsViewModel owner)
{
    public ConsoleUser User { get; } = user;

    public SignInStatus Status { get; } = status;

    public AccountsViewModel Owner { get; } = owner;

    public string Name => User.Name;

    private bool HasAccount => User.AccountId != 0;

    public string Text => Loc.T(Status switch
    {
        { State: SignInState.NeedsRestart, IsUndone: true } => "SignIn.Undone",
        { State: SignInState.NeedsRestart } => "SignIn.Restart",
        { State: SignInState.Fake, HasBackup: false } => "SignIn.FakeOther",
        { State: SignInState.Fake } => "SignIn.Fake",
        { State: SignInState.Real } => "SignIn.Real",
        { State: SignInState.Lost } => "SignIn.Lost",
        { State: SignInState.Partly } => "SignIn.Partly",
        _ => HasAccount ? "SignIn.None" : "SignIn.NoAccount",
    });

    public bool CanSignIn => HasAccount && Status.State is SignInState.None or SignInState.Lost;

    public bool CanRestart => Status.State is SignInState.NeedsRestart or SignInState.Partly;

    public bool CanUndo => Status.HasBackup;
}

/// <summary>
/// Trang Tài khoản: mã tài khoản của từng người dùng, kích hoạt người dùng chưa có mã. Đổi một mã đang có làm save của người đó không mở được nữa nên nằm sau
/// một bước xác nhận riêng.
/// </summary>
public sealed partial class AccountsViewModel(ConsoleHub hub, DialogService dialogs) : Ps5PageViewModel(hub, dialogs)
{
    private readonly ConsoleSignIn _signIn = new(SettingsService.Directory);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUsers))]
    private IReadOnlyList<AccountRow> _users = [];

    public bool HasUsers => Users.Count > 0;

    /// <summary>Cùng những người đó ở mục Đăng nhập PSN giả. Trống khi helper trên máy chưa biết lệnh này.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSignIns))]
    private IReadOnlyList<SignInRow> _signIns = [];

    public bool HasSignIns => SignIns.Count > 0;

    /// <summary>Đưa mã tài khoản và người dùng sang thẻ Resign (MainViewModel nối vào).</summary>
    public Action<ConsoleUser>? UseForResign { get; set; }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var (users, states) = await Task.Run(async () =>
        {
            var users = await link.Client.UsersAsync(ct);
            var states = new List<SignInStatus>();
            try
            {
                foreach (var user in users)
                {
                    states.Add(await link.Client.SignInStatusAsync(user.Id, ct));
                }
            }
            catch (HelperException ex)
            {
                // Không hỏi được thì chỉ thiếu mục này, các mã tài khoản vẫn hiện.
                DebugLog.Write("SignIn: " + ex.Message);
                states.Clear();
            }

            return (users, states);
        }, ct);
        ct.ThrowIfCancellationRequested();
        Users = users.Select(user => new AccountRow(user, this)).ToList();
        SignIns = users.Zip(states, (user, state) => new SignInRow(user, state, this)).ToList();
    }

    protected override void Clear()
    {
        Users = [];
        SignIns = [];
    }

    // ───────── Đăng nhập PSN giả ─────────

    [RelayCommand]
    private async Task SignInAsync(SignInRow? row)
    {
        if (row is not { CanSignIn: true })
        {
            return;
        }

        string[] notes = row.Status.HasRealAccount ? ["Linked", "Restart", "Undo", "Side", "Region"] : ["Restart", "Undo", "Side", "Region"];
        if (!await Dialogs.ConfirmListAsync(Loc.F("SignIn.Confirm.Title", row.Name), Loc.F("SignIn.Confirm.Text", row.Name),
                notes.Select(note => new DialogRow(Loc.T("SignIn.Confirm." + note), Loc.T("SignIn.Confirm." + note + ".Text"))).ToList(), Loc.T("SignIn.Confirm.Do"), Loc.T("Common.Cancel")))
        {
            return;
        }

        if (await ChangeSignInAsync((link, ct) => _signIn.SignInAsync(link, row.User.Id, ct)))
        {
            Say(Loc.F("SignIn.Done", row.Name), NoticeKind.Success);
        }
    }

    [RelayCommand]
    private async Task UndoSignInAsync(SignInRow? row)
    {
        if (row is { CanUndo: true }
            && await Dialogs.ConfirmAsync(Loc.F("SignIn.Undo.Title", row.Name), Loc.T("SignIn.Undo.Text"), Loc.T("SignIn.Undo"), Loc.T("Common.Cancel"))
            && await ChangeSignInAsync((link, ct) => link.Client.UndoSignInAsync(row.User.Id, ct)))
        {
            Say(Loc.F("SignIn.Undo.Done", row.Name), NoticeKind.Success);
        }
    }

    /// <summary>Làm xong hay hỏng thì cũng đọc lại: helper có thể đã trả lại một phần.</summary>
    private async Task<bool> ChangeSignInAsync(Func<ConsoleLink, CancellationToken, Task<SignInStatus>> change) => await RunAsync(string.Empty, async (link, ct) =>
    {
        try
        {
            await Task.Run(() => change(link, ct), ct);
        }
        finally
        {
            await LoadAsync(link, ct);
        }
    });

    [RelayCommand]
    private async Task RestartConsoleAsync()
    {
        if (await Dialogs.ConfirmAsync(Loc.T("Console.Power.Restart.Title"), Hub.SwitchGuard?.Invoke() ?? Loc.T("Console.Power.GameRunning"), Loc.T("Console.Power.Restart"), Loc.T("Common.Cancel"), destructive: true)
            && await RunAsync(string.Empty, (link, ct) => Task.Run(() => link.Client.PowerAsync(PowerAction.Restart, ct), ct)))
        {
            Say(Loc.T("Console.Power.Restart.Sent"), NoticeKind.Success);
        }
    }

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

    protected override void RefreshTexts()
    {
        Users = Users.Select(row => new AccountRow(row.User, this)).ToList();
        SignIns = SignIns.Select(row => new SignInRow(row.User, row.Status, this)).ToList();
    }
}
