using CommunityToolkit.Mvvm.ComponentModel;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.App.ViewModels.Files;

/// <summary>Tấm đổi tên nhiều mục: gõ mẫu, thấy ngay tên mới của từng mục và mục nào không đổi được.</summary>
public sealed partial class RenameViewModel : ObservableObject
{
    private readonly IReadOnlyList<Core.Ps5.ConsoleEntry> _entries;
    private readonly IReadOnlyList<string> _existing;

    public RenameViewModel(IReadOnlyList<Core.Ps5.ConsoleEntry> entries, IReadOnlyList<string> existing)
    {
        _entries = entries;
        _existing = existing;
        _plan = Build();
    }

    [ObservableProperty] private string _pattern = "{name}{ext}";

    [ObservableProperty] private string _find = string.Empty;

    [ObservableProperty] private string _replace = string.Empty;

    [ObservableProperty] private int _caseIndex;

    [ObservableProperty] private decimal? _startNumber = 1;

    public IReadOnlyList<string> CaseOptions => [Loc.T("Files.RenameMany.Case.Keep"), Loc.T("Files.RenameMany.Case.Lower"), Loc.T("Files.RenameMany.Case.Upper")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary), nameof(CanApply))]
    private RenamePlan _plan;

    public bool CanApply => Plan is { ChangeCount: > 0, HasErrors: false };

    public string Summary => Plan.HasErrors ? Loc.T("Files.RenameMany.Problems") : Loc.F("Files.RenameMany.Changes", Plan.ChangeCount, Plan.Steps.Count);

    partial void OnPatternChanged(string value) => Plan = Build();

    partial void OnFindChanged(string value) => Plan = Build();

    partial void OnReplaceChanged(string value) => Plan = Build();

    partial void OnCaseIndexChanged(int value) => Plan = Build();

    partial void OnStartNumberChanged(decimal? value) => Plan = Build();

    private RenamePlan Build() => RenamePlan.Build(_entries,
        new RenameRule(Pattern, Find.Length > 0 ? Find : null, Replace, FindIgnoreCase: true, (RenameCase)Math.Clamp(CaseIndex, 0, 2), (int)(StartNumber ?? 1)), _existing);
}

public static class RenameSheetConverters
{
    /// <summary>Tên không đổi thì không phải lỗi, không cần nhắc.</summary>
    public static readonly Avalonia.Data.Converters.IValueConverter IsError = new Avalonia.Data.Converters.FuncValueConverter<RenameProblem, bool>(problem => problem is not (RenameProblem.None or RenameProblem.Unchanged));
}
