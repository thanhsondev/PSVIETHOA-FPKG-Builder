using System.Text.Json;
using System.Text.Json.Nodes;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Một DLC của game và dữ liệu riêng của nó.</summary>
/// <param name="OwnName">Tên thật của nó, đọc từ bản dump DLC hoặc từ ini; null khi không nơi nào ghi.</param>
/// <param name="Folder">Thư mục dữ liệu, tính từ gốc game; null = DLC chỉ là quyền.</param>
/// <param name="IsSeparable">Thư mục đó chỉ có dữ liệu DLC, nên gói game không cần nó khi DLC thành gói riêng.</param>
public sealed record DlcItem(DlcEmuEntry Entry, string? OwnName, string? Folder, long Bytes, bool IsSeparable)
{
    /// <summary>Tên hiện trên PS5 khi người dùng không đặt tên nào khác.</summary>
    public string NameFor(string? gameTitle) => OwnName ?? DlcPlan.DefaultName(Entry, gameTitle);
}

/// <summary>Những gì dlc_emu.ini của một game khai báo.</summary>
/// <param name="Items">Các DLC đóng thành gói được.</param>
/// <param name="EmulatorOnly">Những quyền không gói nào thay được: chỉ bộ giả lập cấp được chúng.</param>
public sealed record DlcList(IReadOnlyList<DlcItem> Items, IReadOnlyList<string> EmulatorOnly)
{
    public static readonly DlcList Empty = new([], []);
}

/// <summary>Các DLC của một game chưa đóng gói (thư mục hoặc ảnh đĩa), theo dlc_emu.ini của nó.</summary>
public static class DlcPlan
{
    private const long MaxParamBytes = 4L << 20;

    /// <summary>Rỗng khi game không có dlc_emu.ini, hoặc nguồn là dự án .gp5 (nó tự khai báo từng tệp của gói).</summary>
    public static DlcList Read(string? sourcePath, CancellationToken cancellationToken)
    {
        using var tree = GameTree.Open(sourcePath);
        if (tree == null)
        {
            return DlcList.Empty;
        }

        var entries = DlcEmuIni.Read(tree).Where(entry => entry.IsAdditionalContent).ToList();
        var folders = DlcEmuInspector.MatchData(entries, tree);
        var items = entries.Select((entry, index) => folders[index] is { } folder
            ? new DlcItem(entry, OwnName(entry, tree.Read(folder + "/sce_sys/param.json", MaxParamBytes)), folder, tree.SizeOf(folder, cancellationToken), IsOnlyDlc(tree, folder))
            : new DlcItem(entry, OwnName(entry, null), null, 0, false)).ToList();
        return new DlcList(items, DlcEmuIni.EmulatorOnly(tree));
    }

    /// <param name="only"><see cref="Models.BuildRequest.DlcOnly"/>.</param>
    public static bool IsChosen(DlcEmuEntry entry, IReadOnlyCollection<string>? only) =>
        only == null || only.Contains(entry.ContentId, StringComparer.OrdinalIgnoreCase) || only.Contains(entry.Label, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Các thư mục không cần có trong gói game khi mỗi DLC thành một gói riêng: PS5 gắn dữ liệu từ gói DLC, không từ đây. Ini cũng có thể trỏ vào một thư mục của chính game (dữ
    /// liệu DLC đã trộn vào đó); bỏ thư mục ấy là hỏng game, nên chỉ bỏ những thư mục chắc chắn là của DLC.
    /// </summary>
    internal static IReadOnlyList<string> FoldersToLeaveOut(GameTree tree)
    {
        var entries = DlcEmuIni.Read(tree).Where(entry => entry.IsAdditionalContent).ToList();
        return entries.Count == 0 ? [] : DlcEmuInspector.MatchData(entries, tree).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Where(folder => IsOnlyDlc(tree, folder)).ToList();
    }

    /// <summary>Thư mục lấy ra từ một gói DLC có sce_sys riêng; công cụ dump và ShadowMount+ đặt tên dlc00, addcont0, PLDLC…</summary>
    private static bool IsOnlyDlc(GameTree tree, string folder)
    {
        var name = folder[(folder.LastIndexOf('/') + 1)..];
        return name.Contains("dlc", StringComparison.OrdinalIgnoreCase) || name.Contains("addcont", StringComparison.OrdinalIgnoreCase) || tree.HasFiles(folder + "/sce_sys");
    }

    /// <summary>Tên trong param.json của bản dump DLC, rồi tới dòng chú thích của khối trong ini.</summary>
    internal static string? OwnName(DlcEmuEntry entry, byte[]? ownParam) => TitleIn(ownParam) ?? entry.Name;

    /// <summary>"God of War Ragnarök — GOWRDLCCONTENT00": không nơi nào ghi tên thật.</summary>
    internal static string DefaultName(DlcEmuEntry entry, string? gameTitle) => string.IsNullOrWhiteSpace(gameTitle) ? entry.Label : gameTitle.Trim() + " — " + entry.Label;

    private static string? TitleIn(byte[]? param)
    {
        try
        {
            var names = param == null ? null : JsonNode.Parse(param)?["localizedParameters"];
            return names?["defaultLanguage"]?.GetValue<string>() is { } language && names[language]?["titleName"]?.GetValue<string>() is { } title && !string.IsNullOrWhiteSpace(title) ? title.Trim() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
