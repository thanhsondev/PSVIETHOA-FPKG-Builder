using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Saves;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>
/// Thẻ Resign nối với PS5 đang dùng: save đã giải mã đổi ngay trên máy tính, save còn mã hoá thì helper trên PS5 lo. Không có gì phải nạp hay cấu hình thêm, chỉ
/// cần chọn người nhận save.
/// </summary>
public sealed partial class SaveViewModel : IPage
{
    private readonly ConsoleHub _hub;
    private IReadOnlyList<ConsoleUser> _consoleUsers = [];
    private ConsoleLink? _console;
    private bool _loadingUsers;

    /// <summary>Tên người dùng trên PS5 để chọn người nhận; chọn là điền cả mã tài khoản lẫn mã người dùng.</summary>
    [ObservableProperty] private IReadOnlyList<string> _receivers = [];

    [ObservableProperty] private int _receiverIndex = -1;

    public bool HasReceivers => Receivers.Count > 0;

    partial void OnReceiversChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasReceivers));

    partial void OnReceiverIndexChanged(int value)
    {
        if (value < 0 || value >= _consoleUsers.Count)
        {
            return;
        }

        var user = _consoleUsers[value];
        UserId = user.IdHex;
        if (user.AccountId != 0)
        {
            AccountId = user.AccountHex;
        }
        else
        {
            AccountId = string.Empty;
            SetStatus("Save.Status.NoAccount", SaveTone.Warn, user.Name);
        }
    }

    public void OnShown()
    {
        // Resign save đã giải mã không cần PS5: chỉ tự đọc danh sách người dùng khi máy đã sẵn sàng, không nạp helper chỉ vì mở thẻ này.
        if (_hub.Current?.Status?.State == ConsoleState.Ready && _consoleUsers.Count == 0)
        {
            _ = LoadReceiversAsync();
        }
    }

    public void OnHidden()
    {
    }

    /// <summary>Đọc người dùng từ PS5 đang dùng (nạp helper nếu cần).</summary>
    [RelayCommand]
    private async Task LoadReceiversAsync()
    {
        if (_loadingUsers || IsBusy)
        {
            return;
        }

        if (_hub.Current == null)
        {
            SetStatus("Save.Status.NoConsole", SaveTone.Warn);
            return;
        }

        _loadingUsers = true;
        SetStatus("Save.Status.Scanning", SaveTone.Info);
        try
        {
            var link = await _hub.EnsureAsync();
            _consoleUsers = await Task.Run(() => link.Client.UsersAsync());
            Receivers = _consoleUsers.Select(user => user.Name).ToList();
            var current = SaveResigner.NormalizeHex(UserId, 4);
            var index = _consoleUsers.ToList().FindIndex(user => user.IdHex == current);
            ReceiverIndex = -1;
            ReceiverIndex = index >= 0 ? index : _consoleUsers.ToList().FindIndex(user => user.IsForeground);
            SetStatus("Save.Status.Ready", SaveTone.Ok);
        }
        catch (Exception ex)
        {
            WriteLog("[!] " + _hub.Describe(ex));
            SetStatus("Save.Status.ScanFailed", SaveTone.Warn);
        }
        finally
        {
            _loadingUsers = false;
        }
    }

    /// <summary>Nối helper trên PS5 đang dùng cho SaveResigner. false = không nối được (đã báo).</summary>
    private async Task<bool> PrepareConsoleAsync()
    {
        if (_hub.Current == null)
        {
            SetStatus("Save.Status.NoConsole", SaveTone.Warn);
            return false;
        }

        try
        {
            SetStatus("Save.Status.Preparing", SaveTone.Info);
            _console = await _hub.EnsureAsync();
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("[!] " + _hub.Describe(ex));
            FormError = _hub.Describe(ex);
            SetStatus("Save.Status.NoService", SaveTone.Danger);
            return false;
        }
    }

    // ───────── Thanh việc ở đáy trang ─────────

    public double Percent => IsBusy && ProgressMaximum > 0 ? Progress * 100 / ProgressMaximum : 0;

    public string DetailText => IsBusy ? RunText : string.Empty;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsBusy) or nameof(HasJobs) or nameof(Progress) or nameof(ProgressMaximum) or nameof(RunText))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(Percent)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(DetailText)));
        }
    }
}
