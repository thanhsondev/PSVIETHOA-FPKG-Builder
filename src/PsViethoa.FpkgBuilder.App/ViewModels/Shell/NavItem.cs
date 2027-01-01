using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Shell;

/// <summary>
/// Các trang của ứng dụng. Save là một mục có hai thẻ; mỗi thẻ vẫn là một trang riêng để mở thẳng được.
/// Tên trang được lưu trong cài đặt (LastPage) và dùng cho PSVIETHOA_PAGE: đổi tên thì thêm tên cũ vào <see cref="AppPages"/>.
/// </summary>
public enum AppPage
{
    Install,
    Console,
    Games,
    Files,
    Storage,
    Saves,
    SaveResign,
    Cheats,
    RemotePlay,
    Payloads,
    Accounts,
    Backup,
    Cleanup,
    Ps5Build,
    Ps5Update,
    Ps5Extract,
    Ps5Queue,
    Ps4Extract,
    Ps4Base,
    Ps4Patch,
    Ps4Dlc,
    Ps4Merge,
    ZstdPack,
    ZstdUnpack,
    ZstdPatch,
}

public static class AppPages
{
    /// <summary>Tên trang của các bản trước 4.0 và tên gọi tắt của mục có nhiều thẻ.</summary>
    private static readonly Dictionary<string, AppPage> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ftp"] = AppPage.Files,
        ["RemotePkg"] = AppPage.Games,
        ["Ps4"] = AppPage.Ps4Base,
        ["Zstd"] = AppPage.ZstdPack,
    };

    public static bool TryParse(string? name, out AppPage page)
    {
        page = AppPage.Install;
        var text = name?.Trim() ?? string.Empty;
        return text.Length > 0 && (Aliases.TryGetValue(text, out page) || (!char.IsAsciiDigit(text[0]) && Enum.TryParse(text, ignoreCase: true, out page) && Enum.IsDefined(page)));
    }
}

/// <summary>Một thẻ trong mục có nhiều trang.</summary>
public sealed partial class PageTab(AppPage page, string titleKey) : ObservableObject
{
    public AppPage Page { get; } = page;

    public string Title => Loc.T(titleKey);

    /// <summary>Vá ZSTD chỉ có trong giao diện tiếng Việt.</summary>
    public bool IsAllowed => Page != AppPage.ZstdPatch || Loc.Current.Language == Loc.Vietnamese;

    public void RefreshTexts() => OnPropertyChanged(nameof(Title));
}

/// <summary>Một trang của vùng: mục trên thanh chọn nhỏ hoặc biểu tượng trên màn hình chính của máy PS5.</summary>
public sealed partial class NavItem : ObservableObject
{
    private readonly string _titleKey;
    private readonly string _iconKey;

    public NavItem(string titleKey, string iconKey, params PageTab[] tabs)
    {
        _titleKey = titleKey;
        _iconKey = iconKey;
        Tabs = tabs;
        LastPage = tabs[0].Page;
    }

    public NavItem(AppPage page, string titleKey, string iconKey)
        : this(titleKey, iconKey, new PageTab(page, titleKey))
    {
    }

    public IReadOnlyList<PageTab> Tabs { get; }

    public IReadOnlyList<PageTab> VisibleTabs => Tabs.Where(tab => tab.IsAllowed).ToList();

    public bool HasTabs => Tabs.Count > 1;

    /// <summary>Trang mở khi bấm mục: thẻ dùng gần nhất.</summary>
    public AppPage LastPage { get; private set; }

    public string Title => Loc.T(_titleKey);

    /// <summary>Các từ khác người dùng có thể gõ để tìm ("ftp", "resign"…).</summary>
    private string Keywords => Loc.T(_titleKey + ".Find");

    public Geometry? Icon => Avalonia.Application.Current?.TryGetResource(_iconKey, null, out var value) == true ? value as Geometry : null;

    [ObservableProperty] private bool _isSelected;

    /// <summary>Trang đang chạy việc nền (tạo gói, cài, truyền tệp…).</summary>
    [ObservableProperty]
    private bool _isBusy;

    public bool Contains(AppPage page) => Tabs.Any(tab => tab.Page == page);

    /// <summary>"Tạo PKG" hoặc "Tạo PKG: DLC" khi mục có nhiều thẻ.</summary>
    public string TitleOf(AppPage page) => HasTabs && page != Tabs[0].Page && Tabs.FirstOrDefault(tab => tab.Page == page) is { } tab ? Title + ": " + tab.Title : Title;

    public void Select(AppPage page)
    {
        IsSelected = Contains(page);
        if (IsSelected)
        {
            LastPage = page;
        }
    }

    /// <summary>
    /// Trang khớp chuỗi tìm, null khi không khớp. Khớp tên một thẻ ("gộp") thì mở thẳng thẻ đó. Không phân biệt dấu và hoa thường.
    /// </summary>
    public AppPage? Match(string filter)
    {
        var needle = Fold(filter.Trim());
        if (needle.Length == 0 || Fold(Title).Contains(needle, StringComparison.Ordinal))
        {
            return LastPage;
        }

        return VisibleTabs.FirstOrDefault(tab => Fold(tab.Title).Contains(needle, StringComparison.Ordinal))?.Page
               ?? (Fold(Keywords).Contains(needle, StringComparison.Ordinal) ? LastPage : null);
    }

    /// <summary>Bỏ dấu tiếng Việt + chữ thường để "dong" khớp "Đóng".</summary>
    internal static string Fold(string text)
    {
        var normalized = text.Replace('đ', 'd').Replace('Đ', 'D').Normalize(System.Text.NormalizationForm.FormD);
        var builder = new System.Text.StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(VisibleTabs));
        foreach (var tab in Tabs)
        {
            tab.RefreshTexts();
        }
    }
}

/// <summary>Năm nơi trên thanh chọn đầu cửa sổ.</summary>
public enum ZoneKind
{
    Ps5,
    Zstd,
    Ps4,

    // Hai nơi cần máy PS5 đứng cạnh nhau ở cuối, sau một vạch.
    Install,
    Manage,
}

/// <summary>Một mục trên thanh chọn đầu cửa sổ: các trang của nó và trang mở lần trước.</summary>
public sealed partial class NavZone(ZoneKind kind, params NavItem[] items) : ObservableObject
{
    public ZoneKind Kind { get; } = kind;

    public IReadOnlyList<NavItem> Items { get; } = items;

    /// <summary>"PS5 Đóng gói": tên đầy đủ, cho kết quả tìm và trình đọc màn hình.</summary>
    public string Title => Loc.T("Zone." + Kind);

    /// <summary>Chữ trên mục; chữ PS5 / PS4 đứng trước nó là hình (<see cref="Word"/>).</summary>
    public string Label => Loc.T("Zone." + Kind + ".Short");

    /// <summary>Thanh hẹp dần thì chữ bớt đi: 1 = Cài game và Máy PS5 chỉ còn biểu tượng, 2 = hai vùng Đóng gói chỉ còn chữ PS5 / PS4. Mục đang chọn luôn đủ chữ.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownLabel), nameof(ItemPadding))]
    private int _squeeze;

    public string? ShownLabel => !IsSelected && (Icon != null ? Squeeze >= 1 : Kind != ZoneKind.Zstd && Squeeze >= 2) ? null : Label;

    /// <summary>Chỉ còn hình thì bỏ khoảng cách vốn dành cho chữ.</summary>
    public Avalonia.Thickness ItemPadding => ShownLabel == null ? new(14, 0, 5, 0) : new(14, 0);

    public string? Platform => Kind switch { ZoneKind.Ps5 or ZoneKind.Zstd => "PS5", ZoneKind.Ps4 => "PS4", _ => null };

    /// <summary>Chữ PS5 / PS4 vẽ theo logo (Styles/Logos.axaml).</summary>
    public Geometry? Word => Platform != null && Avalonia.Application.Current?.TryGetResource("LogoP" + Platform[1..2].ToLowerInvariant() + Platform[2..] + "Word", null, out var word) == true ? word as Geometry : null;

    /// <summary>Hai nơi không có chữ PS5 / PS4 thì mang biểu tượng.</summary>
    public Geometry? Icon => Kind switch { ZoneKind.Install => Items[0].Icon, ZoneKind.Manage => Items[1].Icon, _ => null };

    public string Tip => Title + "  " + (OperatingSystem.IsMacOS() ? "⌘" : "Ctrl ") + ((int)Kind + 1);

    /// <summary>Các trang mở được lúc này ("Vá ZSTD" chỉ có trong giao diện tiếng Việt).</summary>
    public IReadOnlyList<NavItem> VisibleItems => Items.Where(item => item.VisibleTabs.Count > 0).ToList();

    /// <summary>Hai nơi cần máy PS5 đứng cuối, sau một vạch.</summary>
    public bool HasDivider => Kind == ZoneKind.Install;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownLabel), nameof(ItemPadding))]
    private bool _isSelected;

    /// <summary>Có trang trong vùng đang chạy việc nền.</summary>
    [ObservableProperty] private bool _isBusy;

    /// <summary>Trang mở khi bấm ô: trang dùng gần nhất của vùng.</summary>
    public AppPage LastPage { get; set; } = items[0].LastPage;

    public bool Contains(AppPage page) => Items.Any(item => item.Contains(page));

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(ShownLabel));
        OnPropertyChanged(nameof(Tip));
        OnPropertyChanged(nameof(VisibleItems));
        foreach (var item in Items)
        {
            item.RefreshTexts();
        }
    }
}

/// <summary>Một kết quả của ô tìm trang (Ctrl+K).</summary>
public sealed record PageHit(AppPage Page, string Title, NavZone Zone, Geometry? Icon);
