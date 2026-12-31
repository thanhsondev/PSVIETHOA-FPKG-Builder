using System.Text.RegularExpressions;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Thuộc tính tính ra (=>) mà giao diện dùng phải có chỗ báo khi thứ nó dựa vào đổi. Thiếu thì không có lỗi nào hiện ra, chỉ là nút cứ mờ và màn hình đứng yên:
/// 3.5.0-test4 kẹt ở màn "đã xong", không quay lại được, vì một lần dọn mã xoá nhầm các dòng báo này.
/// </summary>
public sealed partial class ViewModelNotificationTests
{
    /// <summary>Không bao giờ đổi trong đời của đối tượng, dù phép tính có nhắc tới thứ đổi được.</summary>
    private static readonly HashSet<string> Constant =
    [
        // Trạng thái của cheat thay bằng bản mới, còn tên, loại và gợi ý thì giữ nguyên.
        "CheatRow.Name", "CheatRow.AutoName", "CheatRow.Hint", "CheatRow.HasHint", "CheatRow.IsToggle", "CheatRow.IsButton",
        // Bảng các bước tạo một lần, tự báo phần bên trong.
        "ExtractionViewModel.Job", "Ps4ViewModel.Job", "ZstdViewModel.Job",
    ];

    [GeneratedRegex(@"\bclass (\w+)")]
    private static partial Regex Class();

    [GeneratedRegex(@"\[ObservableProperty\](?:\s*\[[^\]]*\])*\s*(?:private|internal|protected)\s+[^\n;=]+?\s_(\w+)\s*[=;]")]
    private static partial Regex Observable();

    [GeneratedRegex(@"public (?:override )?[^\n;={(]+?\s(\w+)\s*=>\s*(.*?);\r?\n", RegexOptions.Singleline)]
    private static partial Regex Arrow();

    [GeneratedRegex(@"public (?:override )?[^\n;={(]+?\s(\w+)\s*\r?\n    \{\s*\r?\n\s*get\s*\r?\n\s*\{(.*?)\r?\n        \}", RegexOptions.Singleline)]
    private static partial Regex Getter();

    [GeneratedRegex(@"nameof\((?:\w+\.)?(\w+)\)")]
    private static partial Regex Told();

    [GeneratedRegex(@"\[RelayCommand[^\]]*\]")]
    private static partial Regex Command();

    [GeneratedRegex(@"Binding\s+!?(?:\$[^.}]*\.)?(?:\(\([^)]*\)[^)]*\)\.)?([\w.]+)")]
    private static partial Regex Bound();

    [GeneratedRegex(@"(?<![\w.""])\w+")]
    private static partial Regex Word();

    [Fact]
    public void EveryBoundComputedProperty_IsAnnounced()
    {
        if (AppRoot() is not { } app)
        {
            return;   // chạy ngoài kho mã: không có mã nguồn để quét
        }

        var bound = Sources(app, "*.axaml").SelectMany(text => Bound().Matches(text)).SelectMany(match => match.Groups[1].Value.Split('.')).ToHashSet();
        var classes = new Dictionary<string, string>();
        foreach (var text in Sources(Path.Combine(app, "ViewModels"), "*.cs"))
        {
            var heads = Class().Matches(text);
            for (var i = 0; i < heads.Count; i++)
            {
                var end = i + 1 < heads.Count ? heads[i + 1].Index : text.Length;
                var name = heads[i].Groups[1].Value;
                classes[name] = classes.GetValueOrDefault(name) + text[heads[i].Index..end];
            }
        }

        var silent = new List<string>();
        foreach (var (name, text) in classes)
        {
            var observable = Observable().Matches(text).Select(match => char.ToUpperInvariant(match.Groups[1].Value[0]) + match.Groups[1].Value[1..]).ToHashSet();
            var computed = new Dictionary<string, HashSet<string>>();
            foreach (var match in Arrow().Matches(text).Concat(Getter().Matches(text)))
            {
                computed[match.Groups[1].Value] = Word().Matches(match.Groups[2].Value).Select(word => word.Value).ToHashSet();
            }

            var told = Told().Matches(Command().Replace(text, string.Empty)).Select(match => match.Groups[1].Value).ToHashSet();
            bool Changes(string property, HashSet<string> seen) => computed[property].Overlaps(observable)
                || computed[property].Any(word => computed.ContainsKey(word) && seen.Add(word) && Changes(word, seen));
            silent.AddRange(computed.Keys.Where(property => bound.Contains(property) && !told.Contains(property) && Changes(property, [property]))
                .Select(property => name + "." + property).Where(property => !Constant.Contains(property)));
        }

        Assert.True(classes.Count > 40, "quét không thấy đủ lớp");
        Assert.Empty(silent.Order());
    }

    private static IEnumerable<string> Sources(string folder, string pattern) => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
        .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
        .Select(File.ReadAllText);

    private static string? AppRoot()
    {
        for (var at = AppContext.BaseDirectory; at != null; at = Path.GetDirectoryName(at))
        {
            var app = Path.Combine(at, "src", "PsViethoa.FpkgBuilder.App");
            if (Directory.Exists(app))
            {
                return app;
            }
        }

        return null;
    }
}
