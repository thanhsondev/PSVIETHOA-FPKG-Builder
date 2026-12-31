using PsViethoa.FpkgBuilder.App.ViewModels.Shell;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.App.Services;

/// <summary>Thứ vừa chọn không phải nguồn của trang: nó là gì, thuộc về đâu, và trang mở được nó (null = không trang nào).</summary>
public sealed record SourceMismatch(string Title, string Text, AppPage? Target = null, string? TargetText = null);

/// <summary>Các kiểu nguồn của trang Tạo PKG PS5 nói bằng lời của người dùng, và lời giải thích khi chọn nhầm tệp.</summary>
public static class SourceFormats
{
    private const string RawPfs = ".ffpfs", Pfs = ".ffpfsc", Ufs = ".ffpkg";

    private static readonly string[] Archives = [".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".001"];

    /// <summary>Mọi kiểu trang này nhận, dạng thẻ nhỏ: "Thư mục", ".exfat"…</summary>
    public static IReadOnlyList<string> Build => [Loc.T("Source.Kind.Folder"), ExFatImage.Extension, Pfs, RawPfs, Ufs, SourceLocator.Gp5Extension];

    /// <summary>Đuôi của ảnh đĩa theo kiểu thật, kể cả khi tệp mang tên khác (pfs_image.dat, .bin).</summary>
    public static string ImageExtension(string path) => SourceLocator.Detect(path) switch
    {
        SourceKind.UfsImage => Ufs,
        SourceKind.ExFatImage when Path.GetExtension(path).Equals(RawPfs, StringComparison.OrdinalIgnoreCase) => RawPfs,
        SourceKind.ExFatImage when SourceLocator.HasPfsContainerExtension(path) || (!SourceLocator.HasExFatExtension(path) && PfsContainer.IsContainer(path)) => Pfs,
        _ => ExFatImage.Extension,
    };

    /// <summary>"Thư mục", "Ảnh .exfat", "Dự án .gp5"…; trống khi không nhận ra.</summary>
    public static string KindOf(string path) => SourceLocator.Detect(path) switch
    {
        SourceKind.Folder => Loc.T("Source.Kind.Folder"),
        SourceKind.Gp5Project => Loc.F("Source.Kind.Project", SourceLocator.Gp5Extension),
        SourceKind.None => string.Empty,
        _ => Loc.F("Source.Kind.Image", ImageExtension(path)),
    };

    /// <summary>Tên tệp hoặc thư mục đang chọn; gốc ổ đĩa thì là chính đường dẫn.</summary>
    public static string NameOf(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path.Trim());
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : trimmed;
    }

    /// <summary>Ảnh hay dự án mở không được: nói theo đúng kiểu của nó, câu kỹ thuật của bộ đọc để ở nhật ký.</summary>
    public static string BadText(string path, Exception error) => SourceLocator.Detect(path) switch
    {
        SourceKind.ExFatImage or SourceKind.UfsImage when error is InvalidDataException or EndOfStreamException => Loc.F("Source.BadImage", ImageExtension(path)),
        SourceKind.Gp5Project when error is not (IOException or UnauthorizedAccessException) => Loc.T("Val.Gp5Invalid"),
        _ => error.Message,
    };

    /// <summary>Đọc không được thì nói vướng ở tệp nào và làm gì tiếp: thiếu quyền (câu của hệ thống luôn là tiếng Anh), hay tệp hỏng, thiếu.</summary>
    public static string ReadError(string path, Exception error)
    {
        if (error is UnauthorizedAccessException)
        {
            // Trong một thư mục đọc được vẫn có thể có tệp con bị khoá: câu của hệ thống mang tên nó giữa hai dấu nháy.
            var quoted = error.Message.Split('\'');
            return Loc.F("Source.NoPermission", quoted.Length > 2 ? NameOf(quoted[1]) : NameOf(path));
        }

        return CopyAgain(path, error.Message);
    }

    /// <summary>Câu nói hỏng ở đâu, rồi câu bảo chép hay tải lại đúng thứ đó.</summary>
    public static string CopyAgain(string path, string why)
    {
        why = why.TrimEnd();
        return (why.Length > 0 && char.IsPunctuation(why[^1]) && why[^1] != ')' ? why : why + ".") + " " + Loc.F("Source.CopyAgain", NameOf(path));
    }

    /// <summary>Lỗi khi mở chính thư mục này, null khi đọc được. Thiếu nó thì thư mục bị khoá trông như thư mục không có game.</summary>
    public static Exception? CannotOpen(string folder)
    {
        try
        {
            using var items = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            items.MoveNext();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }
    }

    /// <summary>Tên để chọn giữa nhiều thư mục; hai cái trùng tên thì kèm thư mục chứa nó, không thì các nút giống hệt nhau.</summary>
    public static IReadOnlyList<string> NamesOf(IReadOnlyList<string> paths)
    {
        var names = paths.Select(NameOf).ToList();
        return names.Select((name, i) => names.Count(other => other.Equals(name, StringComparison.OrdinalIgnoreCase)) > 1 && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(paths[i])) is { Length: > 0 } parent
            ? NameOf(parent) + "/" + name : name).ToList();
    }

    /// <summary>Nguồn mà trang Tạo PKG không dùng được: gói đã đóng, tệp nén, tệp khác, hoặc không còn ở đó.</summary>
    public static SourceMismatch Explain(string path)
    {
        if (!File.Exists(path))
        {
            return new(Loc.T("Source.Missing.Title"), Loc.F("Source.Missing.Text", path));
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".pkg" or ".fpkg")
        {
            var ps4 = ContentPlatform.Detect(path) == SavePlatform.Ps4;
            return new(Loc.F("Source.Package.Title", ps4 ? "PS4" : "PS5"), Loc.F("Source.Package.Text", Loc.T("Nav.Ps5Extract")), ps4 ? AppPage.Ps4Extract : AppPage.Ps5Extract,
                Loc.F("Source.OpenIn", (ps4 ? "PS4 " : string.Empty) + Loc.T("Nav.Ps5Extract")));
        }

        return Archives.Contains(extension)
            ? new(Loc.T("Source.Archive.Title"), Loc.F("Source.Archive.Text", Loc.T("Nav.Install")), AppPage.Install, Loc.F("Source.OpenIn", Loc.T("Nav.Install")))
            : new(Loc.T("Source.Other.Title"), Loc.F("Source.Other.Text", string.Join(", ", Build.Skip(1))));
    }
}
