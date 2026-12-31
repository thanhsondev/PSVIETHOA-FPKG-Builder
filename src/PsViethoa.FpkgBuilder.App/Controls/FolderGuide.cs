using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Media;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Controls;

/// <summary>Một dòng của hình vẽ cây thư mục.</summary>
/// <param name="Note">Lời ở cuối dòng của thư mục nên chọn ("chọn thư mục này").</param>
public sealed record GuideRow(int Depth, string Name, bool IsFolder, string? Note = null)
{
    public bool IsMarked => Note != null;

    public Thickness Indent => new(12 + Depth * 20, 0, 12, 0);
}

/// <summary>Hình cây thư mục nhỏ trả lời câu "chọn thư mục nào?": những dòng chọn được thì sáng lên.</summary>
public sealed class FolderGuide : TemplatedControl
{
    public static readonly StyledProperty<IReadOnlyList<GuideRow>?> RowsProperty = AvaloniaProperty.Register<FolderGuide, IReadOnlyList<GuideRow>?>(nameof(Rows));

    public IReadOnlyList<GuideRow>? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    // ───────── Các hình của ứng dụng ─────────

    private static string This => Loc.T("Guide.This");

    private static string Or => Loc.T("Guide.Or");

    /// <summary>Thư mục đã xả của PS4: thư mục ngoài, hoặc image0 bên trong.</summary>
    public static IReadOnlyList<GuideRow> Ps4(string suffix) =>
    [
        new(0, "CUSA12345-" + suffix, true, This), new(1, "image0", true, Or), new(2, "eboot.bin", false), new(2, "sce_sys", true), new(3, "param.sfo", false), new(1, "Sc0", true),
    ];

    public static IReadOnlyList<GuideRow> Dlc => [new(0, "CUSA12345-dlc", true, This), new(1, "image0", true, Or), new(2, "sce_sys", true), new(3, "param.sfo", false), new(1, "Sc0", true), new(1, "dlc_rebuild.json", false)];

    public static IReadOnlyList<GuideRow> Ps5 => [new(0, "PPSA12345-app", true, This), new(1, "eboot.bin", false), new(1, "sce_module", true), new(1, "sce_sys", true), new(2, "param.json", false), new(2, "icon0.png", false)];

    public static IReadOnlyList<GuideRow> Zstd => [new(0, "PPSA12345-app_zstd", true, This), new(1, "ampr_zstd.index", false), new(1, "ampr_zstd-000.pak", false), new(1, "eboot.bin", false), new(1, "sce_sys", true)];
}
