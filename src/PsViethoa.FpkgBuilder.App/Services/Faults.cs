using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Lỗi của hệ điều hành và của bộ đọc, nói lại cho người dùng: tệp nào, hỏng gì, làm gì tiếp. Câu gốc vẫn nằm trong nhật ký.</summary>
public static partial class Faults
{
    /// <summary>Đọc hỏng ở tầng ổ đĩa: EIO (macOS, Linux), ERROR_CRC và ERROR_IO_DEVICE (Windows).</summary>
    private static readonly int[] ReadErrors = [5, unchecked((int)0x80070017), unchecked((int)0x8007045D)];

    [GeneratedRegex("'([^']+)'")]
    private static partial Regex Quoted();

    /// <param name="source">Nguồn người dùng đã chọn. Nó là một tệp (ảnh đĩa, gói) thì lỗi đọc bên trong nói về chính tệp đó, không nói về đường dẫn tạm.</param>
    public static string Say(Exception ex, string? source = null)
    {
        // Tầng dưới đã nói bằng lời của ứng dụng, kèm đúng tệp.
        if (ex.InnerException is { } inner && inner.GetType() == ex.GetType())
        {
            return ex.Message;
        }

        var isFile = !string.IsNullOrEmpty(source) && File.Exists(source);
        var path = ex is FileNotFoundException { FileName: { Length: > 0 } name } ? name : Quoted().Match(ex.Message) is { Success: true } match ? match.Groups[1].Value : source;
        return ex switch
        {
            InvalidDataException when ex.Message.Contains("param.json is not valid JSON", StringComparison.Ordinal) => Loc.T("Fault.BadParam"),
            EndOfStreamException when isFile => Loc.F("Fault.Cut", Path.GetFileName(source)),
            UnauthorizedAccessException when path != null => Loc.F("Fault.NoAccess", path),
            FileNotFoundException or DirectoryNotFoundException when path != null => Loc.F("Fault.Missing", path),
            IOException when ReadErrors.Contains(ex.HResult) && path != null => Loc.F("Fault.Unreadable", isFile ? Path.GetFileName(source) : path),
            _ => ex.Message,
        };
    }

    /// <summary>Gói vừa chọn không mở được: rỗng, cụt giữa chừng, hay không phải gói.</summary>
    public static string SayPackage(Exception ex, string path)
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: 0 })
            {
                return Loc.F("Fault.Empty", Path.GetFileName(path));
            }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return Say(problem, path);
        }

        // Có đúng chữ ký của gói mà bộ đọc bỏ dở: thiếu phần cuối hoặc hỏng ở giữa.
        return ex is InvalidDataException { InnerException: not null } ? Loc.F("Fault.Cut", Path.GetFileName(path)) : Say(ex, path);
    }
}
