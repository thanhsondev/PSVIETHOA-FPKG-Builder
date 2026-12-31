using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.ViewModels;

/// <summary>Một ngôn ngữ trong menu cờ ở góc phải trên và trong Cài đặt.</summary>
public sealed partial class LanguageChoice(LanguageOption option) : ObservableObject
{
    public string Code { get; } = option.Code;

    public string Name { get; } = option.Name;

    /// <summary>Tiếng Việt và tiếng Anh đứng trên, sau đó là một đường kẻ.</summary>
    public bool IsMain { get; } = option.IsMain;

    public IImage? Flag => Avalonia.Application.Current?.TryGetResource("Flag." + Code, null, out var flag) == true ? flag as IImage : null;

    [ObservableProperty] private bool _isCurrent;
}

/// <summary>Ngôn ngữ của giao diện: một lựa chọn trong <see cref="Loc.Languages"/>, đổi là có tác dụng ngay ở mọi nơi.</summary>
public sealed partial class MainViewModel
{
    public IReadOnlyList<LanguageChoice> Languages { get; } = Loc.Languages.OrderByDescending(option => option.Code == Loc.English).ThenByDescending(option => option.IsMain).Select(option => new LanguageChoice(option)).ToList();

    /// <summary>Trang ủng hộ nhóm khác nhau theo ngôn ngữ: psviethoa.com cho tiếng Việt, Ko-fi cho các tiếng khác.</summary>
    public bool IsVietnameseUi => Loc.Current.Language == Loc.Vietnamese;

    public LanguageChoice CurrentLanguage => Languages.FirstOrDefault(choice => choice.Code == Loc.Current.Language) ?? Languages[0];

    [RelayCommand]
    private void PickLanguage(LanguageChoice? choice)
    {
        if (choice != null && choice.Code != Loc.Current.Language)
        {
            _settings.Language = choice.Code;
            Loc.Current.SetLanguage(choice.Code);
            Services.SettingsService.Save(_settings);
        }

        MarkLanguage();
    }

    private void MarkLanguage()
    {
        foreach (var choice in Languages)
        {
            choice.IsCurrent = choice.Code == Loc.Current.Language;
        }

        OnPropertyChanged(nameof(CurrentLanguage));
        OnPropertyChanged(nameof(IsVietnameseUi));
    }
}
