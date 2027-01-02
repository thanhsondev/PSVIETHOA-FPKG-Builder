using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Controls;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một giá trị để gõ sang ứng dụng khác: bấm thì chép, biểu tượng đổi thành dấu xong một lúc rồi trở lại.</summary>
public sealed partial class CopyValue(DialogService dialogs, string label, string text) : ObservableObject
{
    private int _turn;

    public string Label { get; } = label;

    public string Text { get; } = text;

    public bool HasText => Text.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tip), nameof(Spoken))]
    private bool _isCopied;

    public string Tip => Loc.T(IsCopied ? "RemotePage.Copied" : "RemotePage.Copy");

    /// <summary>Cho trình đọc màn hình: nút nào cũng chỉ là một biểu tượng.</summary>
    public string Spoken => Words.Join(Label, Tip);

    [RelayCommand]
    private async Task CopyAsync()
    {
        await dialogs.SetClipboardAsync(Text);
        IsCopied = true;
        var turn = ++_turn;
        DispatcherTimer.RunOnce(() =>
        {
            if (turn == _turn)
            {
                IsCopied = false;
            }
        }, TimeSpan.FromSeconds(1.6));
    }
}

/// <summary>Mã tài khoản PSN của một người dùng, theo cả ba cách viết.</summary>
public sealed class RemoteUserRow(ConsoleUser user, DialogService dialogs)
{
    public ConsoleUser User { get; } = user;

    public string Name => User.Name;

    public string Initial => User.Name.Length > 0 ? User.Name[..1].ToUpperInvariant() : "?";

    public bool IsForeground => User.IsForeground;

    public bool HasAccount => User.AccountId != 0;

    public CopyValue Base64 { get; } = new(dialogs, "Base64", user.AccountBase64);

    public CopyValue Hex { get; } = new(dialogs, Loc.T("RemotePage.Hex"), user.AccountHex);

    public CopyValue Number { get; } = new(dialogs, Loc.T("RemotePage.Number"), user.AccountNumber);
}

/// <summary>Mặt đang hiện của thẻ ghép thiết bị.</summary>
public enum PairingFace
{
    Ready,
    Waiting,
    Paired,

    /// <summary>Đang có thiết bị chơi từ xa: máy không tạo mã mới được.</summary>
    Connected,
    Failed,

    /// <summary>Máy kết thúc lượt ghép bằng một mã chưa biết nghĩa: không báo lỗi, mời thử kết nối.</summary>
    Ended,
    Expired,

    /// <summary>Không ai đang đăng nhập có mã tài khoản: phải kích hoạt trước.</summary>
    NoAccount,
    Unsupported,
}

/// <summary>
/// Trang Setup Remote Play: PS5 tạo mã PIN, người dùng gõ mã cùng mã tài khoản và địa chỉ máy vào Chiaki, chiaki-ng, PXPlay hay PS Remote Play. Helper tự chờ thiết bị và tự bỏ mã khi hết hạn, trang này chỉ hỏi lại hai
/// giây một lần trong lúc có người nhìn.
/// </summary>
public sealed partial class RemotePlayViewModel : Ps5PageViewModel
{
    private const double PinSeconds = 300;

    private readonly DispatcherTimer _clock;
    private bool _asking, _loading;
    private int _ticks;
    private long _until;

    /// <summary>Tăng ở mỗi lệnh: câu trả lời của một lần hỏi trước đó thì bỏ, không thì mã vừa tạo lại biến mất khỏi màn hình.</summary>
    private int _version;

    public RemotePlayViewModel(ConsoleHub hub, DialogService dialogs)
        : base(hub, dialogs)
    {
        _clock = Timers.Idle(1000, Tick);
        _address = _account = _number = _pin = new CopyValue(dialogs, string.Empty, string.Empty);
    }

    /// <summary>Mở trang Tài khoản (MainViewModel nối vào).</summary>
    public Action? OpenAccounts { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Face), nameof(IsWaiting), nameof(IsPaired), nameof(IsConnected), nameof(IsFailed), nameof(IsQuiet), nameof(IsExpired), nameof(IsNoAccount), nameof(FaceTitle), nameof(HasFaceTitle), nameof(FaceText), nameof(ActText),
        nameof(HasAct), nameof(CanSwitch), nameof(AccountOwner), nameof(HasPlayer), nameof(NumberOwner), nameof(IsTooLarge), nameof(PinTop), nameof(PinBottom), nameof(PinText), nameof(LeftText), nameof(LeftPart))]
    private RemotePlayStatus? _play;

    partial void OnPlayChanged(RemotePlayStatus? value)
    {
        _loading = true;
        IsSwitchedOn = value?.IsOn == true;
        _loading = false;
        ShowValues();
        UpdateClock();
    }

    // ───────── Những gì phải gõ ─────────

    [ObservableProperty] private CopyValue _address;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountText))]
    private CopyValue _account;

    /// <summary>Cũng mã đó viết thành số: PXPlay hỏi kiểu này. Trống khi PXPlay không nhận được số lớn như vậy.</summary>
    [ObservableProperty] private CopyValue _number;

    [ObservableProperty] private CopyValue _pin;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUsers), nameof(AccountOwner), nameof(NumberOwner))]
    private IReadOnlyList<RemoteUserRow> _users = [];

    public bool HasUsers => Users.Count > 0;

    /// <summary>"User1, Base64": mã này của ai và viết kiểu gì.</summary>
    public string AccountOwner => HasPlayer ? Words.Join(PlayerName, "Base64") : string.Empty;

    /// <summary>"User1, dạng số"; khi không dùng được thì nói vì sao.</summary>
    public string NumberOwner => !HasPlayer ? string.Empty : IsTooLarge ? Loc.T("RemotePage.PxPlay.TooLarge") : Words.Join(PlayerName, Loc.T("RemotePage.PxPlay.Number"));

    /// <summary>Có người dùng ghép được: người mà helper sẽ tạo mã PIN cho.</summary>
    public bool HasPlayer => Play is { HasAccount: true };

    private string PlayerName => Users.FirstOrDefault(row => row.User.Id == Play?.UserId)?.Name ?? string.Empty;

    public bool IsTooLarge => Play is { HasAccount: true } play && !PsnAccount.FitsPxPlay(play.AccountId);

    public string AccountText => Account.HasText ? Account.Text : Loc.T("Account.None");

    /// <summary>"0407 1985" cho dễ đọc; nút chép thì đưa đủ tám số liền nhau.</summary>
    public string PinText => Play is { Pin.Length: 8 } ? PinTop + " " + PinBottom : Loc.T("RemotePage.Pin.None");

    public string PinTop => Play is { Pin.Length: 8 } play ? play.Pin[..4] : string.Empty;

    public string PinBottom => Play is { Pin.Length: 8 } play ? play.Pin[4..] : string.Empty;

    /// <summary>Chỉ thay ô nào đổi giá trị: dấu "đã chép" vừa hiện không bị lần hỏi sau xoá mất.</summary>
    private void ShowValues()
    {
        var host = Hub.Current?.Host ?? string.Empty;
        var account = Play is { HasAccount: true } play ? PsnAccount.Base64(play.AccountId) : string.Empty;
        var pin = Play?.Pin ?? string.Empty;
        Address = Keep(Address, "RemotePage.Address", host);
        Account = Keep(Account, "RemotePage.Account", account);
        Number = Keep(Number, "RemotePage.PxPlay", Play is { HasAccount: true } player && !IsTooLarge ? PsnAccount.Number(player.AccountId) : string.Empty);
        Pin = Keep(Pin, "RemotePage.Pin", pin);
    }

    private CopyValue Keep(CopyValue shown, string label, string text) => shown.Text == text && shown.Label == Loc.T(label) ? shown : new CopyValue(Dialogs, Loc.T(label), text);

    /// <summary>Đổi sang mã vừa PXPlay. Save hiện có gắn với mã cũ nên phải hỏi kỹ; mã PIN đang chờ là của mã cũ nên bỏ luôn.</summary>
    [RelayCommand]
    private async Task ShortenAsync()
    {
        if (Play is not { HasAccount: true } play || !IsTooLarge)
        {
            return;
        }

        var (name, id) = (PlayerName, PsnAccount.Shorten(play.AccountId));
        string[] notes = ["Saves", "Restart", "Other"];
        if (!await Dialogs.ConfirmListAsync(Loc.F("RemotePage.Shorten.Title", name), Loc.F("RemotePage.Shorten.Text", PsnAccount.Number(id)),
                notes.Select(note => new DialogRow(Loc.T("RemotePage.Shorten." + note), Loc.T("RemotePage.Shorten." + note + ".Text"))).ToList(), Loc.T("RemotePage.Shorten.Do"), Loc.T("Common.Cancel"),
                destructive: true, acknowledge: Loc.T("Account.Change.Acknowledge"))
            || (IsWaiting && !await CommandAsync(RemotePlayCommand.Cancel)))
        {
            return;
        }

        if (await RunAsync(string.Empty, async (link, ct) =>
        {
            _version++;
            await Task.Run(() => link.Client.SetAccountAsync(play.UserId, id, ct), ct);
            await LoadAsync(link, ct);
        }))
        {
            Say(Loc.F("RemotePage.Shorten.Done", name), NoticeKind.Success);
        }
    }

    // ───────── Thẻ ghép thiết bị ─────────

    public PairingFace Face => Play switch
    {
        null => PairingFace.Ready,
        { IsSupported: false } => PairingFace.Unsupported,
        { State: PairingState.Waiting } => PairingFace.Waiting,
        { InSession: true } => PairingFace.Connected,
        { State: PairingState.Paired } => PairingFace.Paired,
        { HasAccount: false } => PairingFace.NoAccount,
        { State: PairingState.Failed, Problem: PairingProblem.Unclear } => PairingFace.Ended,
        { State: PairingState.Failed } => PairingFace.Failed,
        { State: PairingState.Expired } => PairingFace.Expired,
        _ => PairingFace.Ready,
    };

    public bool IsWaiting => Face == PairingFace.Waiting;

    public bool IsPaired => Face == PairingFace.Paired;

    public bool IsConnected => Face == PairingFace.Connected;

    public bool IsFailed => Face == PairingFace.Failed;

    public bool IsQuiet => Face is PairingFace.Ended or PairingFace.Unsupported;

    public bool IsExpired => Face == PairingFace.Expired;

    public bool IsNoAccount => Face == PairingFace.NoAccount;

    private bool IsOff => Play is { IsOn: false };

    public string FaceTitle => Face switch
    {
        PairingFace.Paired => Loc.T("RemotePage.Paired"),
        PairingFace.Connected => Loc.T("RemotePage.Connected"),
        PairingFace.Failed => Loc.T(Play!.Problem switch
        {
            PairingProblem.WrongPin => "RemotePage.WrongPin",
            PairingProblem.WrongAccount => "RemotePage.WrongAccount",
            PairingProblem.Network => "RemotePage.Network",
            _ => "RemotePage.Stopped",
        }),
        PairingFace.Ended => Loc.T("RemotePage.Ended"),
        PairingFace.Expired => Loc.T("RemotePage.Expired"),
        PairingFace.NoAccount => Loc.T("RemotePage.NoAccount"),
        PairingFace.Unsupported => Loc.T("RemotePage.Unsupported"),
        _ => IsOff ? Loc.T("RemotePage.Off") : string.Empty,
    };

    public bool HasFaceTitle => FaceTitle.Length > 0;

    public string FaceText => Face switch
    {
        PairingFace.Paired => Loc.T("RemotePage.Paired.Text"),
        PairingFace.Connected => Loc.T("RemotePage.Connected.Text"),
        PairingFace.Failed => Loc.T(Play!.Problem switch
        {
            PairingProblem.WrongPin => "RemotePage.WrongPin.Text",
            PairingProblem.WrongAccount => "RemotePage.WrongAccount.Text",
            PairingProblem.Network => "RemotePage.Network.Text",
            _ => "RemotePage.Stopped.Text",
        }),
        PairingFace.Ended => Loc.F("RemotePage.Ended.Text", Play!.Code),
        PairingFace.Expired => Loc.T("RemotePage.Expired.Text"),
        PairingFace.NoAccount => Loc.T("RemotePage.NoAccount.Text"),
        PairingFace.Unsupported => Loc.T("Ps5.Error.unsupported"),
        _ => Loc.T("RemotePage.Ready"),
    };

    /// <summary>Nút nói đúng việc sắp làm, kể cả khi phải bật Remote Play trước.</summary>
    public string ActText => Loc.T(Face switch
    {
        PairingFace.NoAccount => "RemotePage.OpenAccounts",
        _ when IsOff => "RemotePage.MakeOn",
        PairingFace.Paired => "RemotePage.Another",
        PairingFace.Failed or PairingFace.Ended or PairingFace.Expired => "RemotePage.MakeNew",
        _ => "RemotePage.Make",
    });

    public bool HasAct => Face is not (PairingFace.Unsupported or PairingFace.Waiting or PairingFace.Connected);

    /// <summary>"Còn 4:32".</summary>
    public string LeftText => IsWaiting ? Loc.F("RemotePage.Left", Formatters.Clock(Left)) : string.Empty;

    /// <summary>1 khi vừa tạo mã, 0 khi hết hạn.</summary>
    public double LeftPart => IsWaiting ? Math.Clamp(Left.TotalSeconds / PinSeconds, 0, 1) : 0;

    private TimeSpan Left => TimeSpan.FromSeconds(Math.Max(0, Math.Round((_until - Environment.TickCount64) / 1000d)));

    [RelayCommand]
    private async Task ActAsync()
    {
        if (Face == PairingFace.NoAccount)
        {
            OpenAccounts?.Invoke();
            return;
        }

        if (!await CommandAsync(IsOff ? [RemotePlayCommand.TurnOn, RemotePlayCommand.NewPin] : [RemotePlayCommand.NewPin]))
        {
            // Vừa bị từ chối: có thể người dùng trên PS5 đã đổi, hoặc Remote Play đã bị tắt ngay trên máy.
            _ = RefreshAsync();
        }
    }

    [RelayCommand]
    private Task CancelPinAsync() => CommandAsync(RemotePlayCommand.Cancel);

    // ───────── Công tắc Remote Play của máy ─────────

    [ObservableProperty] private bool _isSwitchedOn;

    partial void OnIsSwitchedOnChanged(bool value)
    {
        if (!_loading)
        {
            _ = SwitchAsync(value);
        }
    }

    public bool CanSwitch => Play is { IsSupported: true };

    private async Task SwitchAsync(bool on)
    {
        if (!await CommandAsync(on ? RemotePlayCommand.TurnOn : RemotePlayCommand.TurnOff))
        {
            // Công tắc nói đúng điều máy đang làm, không phải điều vừa bấm.
            _loading = true;
            IsSwitchedOn = Play?.IsOn == true;
            _loading = false;
        }
    }

    // ───────── Hỏi máy ─────────

    private Task<bool> CommandAsync(params RemotePlayCommand[] commands) => RunAsync(string.Empty, async (link, ct) =>
    {
        foreach (var command in commands)
        {
            _version++;
            Show(await Task.Run(() => link.Client.RemotePlayAsync(command, ct), ct));
        }
    });

    private void Show(RemotePlayStatus play)
    {
        _until = Environment.TickCount64 + (long)play.Left.TotalMilliseconds;
        // Số giây còn lại đổi ở mỗi lần hỏi: đồng hồ tự đếm, không coi đó là một thay đổi của trang.
        Play = Play is { } shown && shown with { Left = play.Left } == play ? shown : play;
        ShowValues();
    }

    protected override async Task LoadAsync(ConsoleLink link, CancellationToken ct)
    {
        var (play, users) = await Task.Run(async () => (await link.Client.RemotePlayAsync(ct: ct), await link.Client.UsersAsync(ct)), ct);
        ct.ThrowIfCancellationRequested();
        ShowUsers(users);
        Show(play);
    }

    private void ShowUsers(IReadOnlyList<ConsoleUser> users)
    {
        if (!users.SequenceEqual(Users.Select(row => row.User)))
        {
            Users = users.Select(user => new RemoteUserRow(user, Dialogs)).ToList();
        }
    }

    /// <summary>Đọc lại trong lúc trang đang mở. Mất liên lạc thì thôi: màn hình kết nối tự hiện lên.</summary>
    private async Task RefreshAsync(bool users = false)
    {
        if (_asking || IsBusy || !IsReady || Hub.Current is not { } console)
        {
            return;
        }

        _asking = true;
        var version = _version;
        try
        {
            var (play, people) = await Task.Run(async () => (await console.Link.Client.RemotePlayAsync(), users ? await console.Link.Client.UsersAsync() : null));
            if (Hub.Current == console && version == _version)
            {
                if (people != null)
                {
                    ShowUsers(people);
                }

                Show(play);
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("RemotePlay: " + ex.Message);
        }
        finally
        {
            _asking = false;
        }
    }

    public override void OnShown()
    {
        base.OnShown();
        UpdateClock();
        // Vừa từ trang Tài khoản về, hoặc mã đã được dùng trong lúc ở trang khác.
        _ = RefreshAsync(users: true);
    }

    public override void OnHidden()
    {
        base.OnHidden();
        UpdateClock();
    }

    private void UpdateClock()
    {
        if (IsShown && Play != null)
        {
            _clock.Start();
        }
        else
        {
            _clock.Stop();
        }
    }

    /// <summary>Đang chờ thiết bị thì đếm lùi và hỏi máy hai giây một lần, kể cả khi người dùng đang gõ mã ở cửa sổ khác. Lúc khác chỉ năm giây một lần, khi cửa sổ này đang được dùng.</summary>
    private void Tick()
    {
        _ticks++;
        if (IsWaiting)
        {
            OnPropertyChanged(nameof(LeftText));
            OnPropertyChanged(nameof(LeftPart));
        }

        if (IsWaiting ? _ticks % 2 == 0 : _ticks % 5 == 0 && Hub.IsActive)
        {
            _ = RefreshAsync();
        }
    }

    protected override void Clear()
    {
        _version++;
        Users = [];
        Play = null;
    }

    protected override void RefreshTexts()
    {
        Users = Users.Select(row => new RemoteUserRow(row.User, Dialogs)).ToList();
        ShowValues();
        foreach (var name in new[] { nameof(FaceTitle), nameof(FaceText), nameof(ActText), nameof(LeftText), nameof(PinText), nameof(AccountOwner), nameof(NumberOwner), nameof(AccountText) })
        {
            OnPropertyChanged(name);
        }
    }
}
