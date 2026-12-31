using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Kết cục của một lượt chạy, nằm trong tên tệp nhật ký.</summary>
public enum JobOutcome
{
    Done,
    Failed,
    Stopped,
}

/// <summary>Một nhật ký đã lưu.</summary>
public sealed record SavedLog(string Path, DateTime Time, JobOutcome Outcome, string Title)
{
    public string TimeText => Words.When(Time);

    public bool IsProblem => Outcome != JobOutcome.Done;
}

/// <summary>Nhật ký của các lượt đã chạy, 20 lượt gần nhất cho mỗi trang, nằm trong thư mục dữ liệu của ứng dụng để xem lại hoặc gửi cho người giúp.</summary>
public static class LogHistory
{
    private const int KeepPerPage = 20;

    public static string Root => System.IO.Path.Combine(SettingsService.Directory, "job-logs");

    private static string FolderOf(string page) => System.IO.Path.Combine(Root, page);

    public static void Save(string page, string title, JobOutcome outcome, IReadOnlyList<LogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        try
        {
            var folder = FolderOf(page);
            System.IO.Directory.CreateDirectory(folder);
            var name = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + outcome.ToString().ToLowerInvariant() + ".log";
            var text = new StringBuilder(title).AppendLine();
            foreach (var entry in entries)
            {
                text.Append(entry.TimeText).Append(' ').Append(entry.Level.ToString().ToUpperInvariant()).Append(' ').AppendLine(entry.Message);
            }

            File.WriteAllText(System.IO.Path.Combine(folder, name), Core.Localization.Loc.Plain(text.ToString()));
            foreach (var old in List(page).Skip(KeepPerPage))
            {
                File.Delete(old.Path);
            }
        }
        catch (Exception ex)
        {
            // Không lưu được nhật ký thì việc của người dùng vẫn xong như thường.
            DebugLog.Write("LogHistory: " + ex.Message);
        }
    }

    /// <summary>Mới nhất trước.</summary>
    public static IReadOnlyList<SavedLog> List(string page)
    {
        try
        {
            return !System.IO.Directory.Exists(FolderOf(page)) ? [] : System.IO.Directory.EnumerateFiles(FolderOf(page), "*.log").Where(path => !System.IO.Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal))
                .Select(Describe).OfType<SavedLog>().OrderByDescending(log => log.Time).ToList();
        }
        catch (Exception ex)
        {
            DebugLog.Write("LogHistory: " + ex.Message);
            return [];
        }
    }

    private static SavedLog? Describe(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (name.Length < 17 || !DateTime.TryParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return null;
        }

        using var reader = new StreamReader(path);
        return new SavedLog(path, time, Enum.TryParse<JobOutcome>(name[16..], ignoreCase: true, out var outcome) ? outcome : JobOutcome.Done, reader.ReadLine() ?? string.Empty);
    }

    public static IReadOnlyList<LogEntry> Read(SavedLog log)
    {
        var entries = new List<LogEntry>();
        foreach (var line in File.ReadLines(log.Path).Skip(1))
        {
            var parts = line.Split(' ', 3);
            if (parts.Length == 3 && TimeSpan.TryParseExact(parts[0], @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var time) && Enum.TryParse<LogLevel>(parts[1], ignoreCase: true, out var level))
            {
                entries.Add(new LogEntry(log.Time.Date + time, level, parts[2]));
            }
            else if (entries.Count > 0)
            {
                // Dòng tiếp theo của một thông điệp nhiều dòng.
                entries.Add(new LogEntry(entries[^1].Time, entries[^1].Level, line));
            }
        }

        return entries;
    }
}
