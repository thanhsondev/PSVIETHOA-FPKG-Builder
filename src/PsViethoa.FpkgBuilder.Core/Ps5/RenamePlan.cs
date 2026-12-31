using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Chuyển đổi chữ hoa / chữ thường khi đổi tên hàng loạt.</summary>
public enum RenameCase
{
    Keep,
    Lower,
    Upper,
}

/// <summary>Vấn đề của một mục trong kế hoạch đổi tên hàng loạt.</summary>
public enum RenameProblem
{
    None,
    Unchanged,
    NotAllowed,
    Duplicate,
    AlreadyExists,
}

/// <summary>Thông tin đầu vào của một mục cần đổi tên.</summary>
public sealed record RenameSource(
    string Name,
    bool IsFolder = false,
    string? Title = null,
    string? TitleId = null,
    string? Version = null);

/// <summary>Quy tắc đổi tên theo mẫu: hỗ trợ {name}, {ext}, {n}, {n:000}, {title}, {id}, {version}, tìm và thay thế, đổi hoa thường.</summary>
public sealed record RenameRule(
    string Pattern = "{name}{ext}",
    string? Find = null,
    string? Replace = null,
    bool FindIgnoreCase = false,
    RenameCase Case = RenameCase.Keep,
    int StartNumber = 1,
    int Step = 1,
    bool CaseInsensitive = false,
    bool ExFat = false);

/// <summary>Một bước trong kế hoạch đổi tên cùng trạng thái vấn đề (nếu có).</summary>
public sealed record RenameStep(
    string OldName,
    string NewName,
    RenameProblem Problem,
    string? ProblemMessage);

/// <summary>Kế hoạch đổi tên hàng loạt do hàm thuần tính ra.</summary>
public sealed partial record RenamePlan(IReadOnlyList<RenameStep> Steps)
{
    private const string ExFatForbiddenChars = "<>:\"|?*";

    [GeneratedRegex(@"\{(?<token>[a-zA-Z]+)(?::(?<fmt>[^}]+))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"(?:PPSA|CUSA)\d{5}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TitleIdRegex();

    [GeneratedRegex(@"(?<![0-9A-Za-z])v?(?<ver>\d{1,2}\.\d{2,3}(?:\.\d{2,3})?)(?![0-9A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    public bool HasErrors => Steps.Any(s => s.Problem is RenameProblem.NotAllowed or RenameProblem.Duplicate or RenameProblem.AlreadyExists);

    public int ChangeCount => Steps.Count(s => s.Problem == RenameProblem.None);

    /// <summary>Tính tên mới và mọi vấn đề (đã tồn tại, trùng nhau, không hợp lệ, không đổi) mà không đụng tới PS5.</summary>
    public static RenamePlan Build(
        IReadOnlyList<RenameSource> sources,
        RenameRule rule,
        IReadOnlyCollection<string>? existingNames = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(rule);

        if (sources.Count == 0)
        {
            return new RenamePlan([]);
        }

        var pattern = string.IsNullOrEmpty(rule.Pattern) ? "{name}{ext}" : rule.Pattern;
        var caseInsensitive = rule.CaseInsensitive || rule.ExFat;
        var comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var newNames = new string[sources.Count];
        var problems = new RenameProblem[sources.Count];

        // 1. Tạo tên mới cho từng mục và kiểm tra tính hợp lệ / không đổi.
        for (var i = 0; i < sources.Count; i++)
        {
            var src = sources[i];
            var number = rule.StartNumber + (i * rule.Step);
            var candidate = RenderName(src, pattern, number, rule);
            newNames[i] = candidate;

            if (!IsAllowedName(candidate, rule.ExFat))
            {
                problems[i] = RenameProblem.NotAllowed;
            }
            else if (string.Equals(candidate, src.Name, StringComparison.Ordinal))
            {
                problems[i] = RenameProblem.Unchanged;
            }
        }

        // 2. Phát hiện hai mục cùng đổi sang một tên giống nhau (Duplicate).
        var counts = new Dictionary<string, int>(comparer);
        for (var i = 0; i < sources.Count; i++)
        {
            if (problems[i] == RenameProblem.None)
            {
                counts[newNames[i]] = counts.GetValueOrDefault(newNames[i]) + 1;
            }
        }

        for (var i = 0; i < sources.Count; i++)
        {
            if (problems[i] == RenameProblem.None && counts.GetValueOrDefault(newNames[i]) > 1)
            {
                problems[i] = RenameProblem.Duplicate;
            }
        }

        // 3. Kiểm tra xung đột với các mục đang có trong thư mục bằng thuật toán điểm bất động:
        //    cho phép đổi tên nối đuôi (A->B, B->C) và hoán đổi tên (A->B, B->A), nhưng chặn nếu đích không nhường chỗ.
        var existingSet = new HashSet<string>(comparer);
        if (existingNames is not null)
        {
            foreach (var name in existingNames)
            {
                if (!string.IsNullOrEmpty(name))
                {
                    existingSet.Add(name);
                }
            }
        }

        foreach (var src in sources)
        {
            if (!string.IsNullOrEmpty(src.Name))
            {
                existingSet.Add(src.Name);
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            var vacating = new HashSet<string>(comparer);
            for (var i = 0; i < sources.Count; i++)
            {
                if (problems[i] == RenameProblem.None)
                {
                    vacating.Add(sources[i].Name);
                }
            }

            for (var i = 0; i < sources.Count; i++)
            {
                if (problems[i] != RenameProblem.None)
                {
                    continue;
                }

                var target = newNames[i];
                if (!existingSet.Contains(target))
                {
                    continue;
                }

                // Đổi hoa/thường chính mình (foo.txt -> FOO.TXT) luôn hợp lệ.
                if (caseInsensitive && comparer.Equals(target, sources[i].Name))
                {
                    continue;
                }

                // Nếu tên đích thuộc một mục khác cũng đang chuyển đi hợp lệ thì cho phép (nối đuôi hoặc hoán đổi).
                if (vacating.Contains(target))
                {
                    continue;
                }

                problems[i] = RenameProblem.AlreadyExists;
                changed = true;
            }
        }

        var steps = new RenameStep[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            steps[i] = new RenameStep(
                sources[i].Name,
                newNames[i],
                problems[i],
                DescribeProblem(problems[i]));
        }

        return new RenamePlan(steps);
    }

    /// <summary>Tính kế hoạch đổi tên trực tiếp từ danh sách <see cref="ConsoleEntry"/>.</summary>
    public static RenamePlan Build(
        IReadOnlyList<ConsoleEntry> entries,
        RenameRule rule,
        IReadOnlyCollection<string>? existingNames = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sources = entries.Select(e => new RenameSource(e.Name, e.IsFolder)).ToList();
        return Build(sources, rule, existingNames);
    }

    private static string RenderName(RenameSource source, string pattern, int number, RenameRule rule)
    {
        var (stem, ext) = SplitStemAndExtension(source.Name, source.IsFolder);
        var title = source.Title ?? string.Empty;
        var titleId = source.TitleId ?? ExtractTitleId(source.Name);
        var version = source.Version ?? ExtractVersion(source.Name);

        var rendered = TokenRegex().Replace(pattern, match =>
        {
            var token = match.Groups["token"].Value.ToLowerInvariant();
            var fmt = match.Groups["fmt"].Success ? match.Groups["fmt"].Value : null;
            return token switch
            {
                "name" => stem,
                "ext" => ext,
                "n" => FormatNumber(number, fmt),
                "title" => title,
                "id" => titleId,
                "version" => version,
                _ => match.Value,
            };
        });

        if (!string.IsNullOrEmpty(rule.Find))
        {
            rendered = rendered.Replace(
                rule.Find,
                rule.Replace ?? string.Empty,
                rule.FindIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        rendered = rule.Case switch
        {
            RenameCase.Lower => rendered.ToLowerInvariant(),
            RenameCase.Upper => rendered.ToUpperInvariant(),
            _ => rendered,
        };

        return rendered;
    }

    private static (string Stem, string Ext) SplitStemAndExtension(string name, bool isFolder)
    {
        if (isFolder || string.IsNullOrEmpty(name))
        {
            return (name, string.Empty);
        }

        var dot = name.LastIndexOf('.');
        // Tệp ẩn bắt đầu bằng dấu chấm (ví dụ ".gitignore") không có phần mở rộng.
        if (dot <= 0)
        {
            return (name, string.Empty);
        }

        return (name[..dot], name[dot..]);
    }

    private static string FormatNumber(int number, string? format)
    {
        if (string.IsNullOrEmpty(format))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        try
        {
            return number.ToString(format, CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string ExtractTitleId(string name)
    {
        var m = TitleIdRegex().Match(name);
        return m.Success ? m.Value.ToUpperInvariant() : string.Empty;
    }

    private static string ExtractVersion(string name)
    {
        var m = VersionRegex().Match(name);
        return m.Success ? m.Groups["ver"].Value : string.Empty;
    }

    private static bool IsAllowedName(string name, bool exFat)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return false;
        }

        if (Encoding.UTF8.GetByteCount(name) > 255)
        {
            return false;
        }

        foreach (var ch in name)
        {
            if (ch is '/' or '\\' or '\0' || ch < 0x20)
            {
                return false;
            }

            if (exFat && ExFatForbiddenChars.Contains(ch))
            {
                return false;
            }
        }

        if (exFat && (name[^1] is '.' or ' '))
        {
            return false;
        }

        return true;
    }

    private static string? DescribeProblem(RenameProblem problem) => problem switch
    {
        RenameProblem.None => null,
        RenameProblem.Unchanged => Loc.T("Files.Rename.Unchanged"),
        RenameProblem.NotAllowed => Loc.T("Files.Rename.NotAllowed"),
        RenameProblem.Duplicate => Loc.T("Files.Rename.Duplicate"),
        RenameProblem.AlreadyExists => Loc.T("Files.Rename.AlreadyExists"),
        _ => null,
    };
}
