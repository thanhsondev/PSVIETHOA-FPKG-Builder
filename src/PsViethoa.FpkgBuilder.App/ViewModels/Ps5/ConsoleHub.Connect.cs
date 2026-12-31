using PsViethoa.FpkgBuilder.App.Services;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Phần của màn hình "Kết nối PS5": chọn máy tìm thấy trong mạng, đổi địa chỉ, ghi nhớ đời máy.</summary>
public sealed partial class ConsoleHub
{
    private ConnectViewModel? _connect;

    public ConnectViewModel Connect => _connect ??= new ConnectViewModel(this);

    internal int LoaderPort => _settings.LoaderPort;

    /// <summary>Lưu (nếu chưa có) rồi chuyển sang máy ở địa chỉ này. Trả về false khi đó đã là máy đang dùng, tức là không có gì đổi và người gọi tự yêu cầu nối lại.</summary>
    public bool Choose(string host, FoundConsole? found)
    {
        var before = Current;
        Save(host);
        if (Current is { } console && found != null && console.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
        {
            Remember(console, string.Empty, found);
        }

        return Current != before;
    }

    /// <summary>Máy đổi địa chỉ: giữ tên và mọi thứ đã nhớ, chỉ thay IP.</summary>
    public void MoveTo(ConsoleEntry console, FoundConsole found)
    {
        var index = Consoles.IndexOf(console);
        if (index < 0 || SwitchGuard?.Invoke() != null)
        {
            return;
        }

        // Địa chỉ mới có thể đã được lưu thành một mục riêng: gộp về mục cũ.
        foreach (var same in Consoles.Where(c => c != console && c.Host.Equals(found.Host, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Consoles.Remove(same);
            _settings.Consoles.Remove(same.Setting);
        }

        console.Setting.Host = found.Host;
        index = Consoles.IndexOf(console);
        var moved = new ConsoleEntry(this, console.Setting, index, _settings.LoaderPort);
        Consoles[index] = moved;
        SetCurrent(moved);
        _settings.CurrentConsole = moved.Host;
        SettingsService.Save(_settings);
        CurrentChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void Remember(ConsoleEntry console, string model, FoundConsole? asked)
    {
        var setting = console.Setting;
        var before = (setting.Model, setting.Id, setting.Name);
        if (model.Length > 0)
        {
            setting.Model = model;
        }

        if (asked is { Id.Length: > 0 })
        {
            setting.Id = asked.Id;
        }

        if (setting.Name.Length == 0 && asked is { Name.Length: > 0 })
        {
            console.Rename(asked.Name);
        }

        if (before != (setting.Model, setting.Id, setting.Name))
        {
            SettingsService.Save(_settings);
        }
    }

    internal void OpenLink(string url) => _ = _dialogs.OpenUriAsync(url);
}
