namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// WINEPREFIX của ứng dụng chép sẵn mọi DLL có trong bản Wine đi kèm. Từ 3.4.0 Wine kèm theo app macOS chỉ còn 149 tệp Windows thật sự
/// cần (scripts/wine-keep.txt), nên prefix tạo bằng bản cũ — còn giữ hàng trăm DLL thừa mà phần mềm diệt virus hay báo nhầm — phải
/// được dựng lại một lần. Bản cắt gọn ghi mã danh sách vào tệp <c>.psviethoa-trim</c>; prefix ghi lại mã đó sau khi tạo.
/// Wine của hệ thống (Linux, WineHQ, Homebrew) không có tệp này: prefix không bao giờ bị đụng tới.
/// </summary>
public static class WinePrefixRevision
{
    public const string StampName = ".psviethoa-trim";

    /// <summary>Mã của bản Wine đi kèm (…/wine/bin/wine → …/wine/.psviethoa-trim); null nếu là Wine khác.</summary>
    public static string? OfWine(string? winePath)
    {
        try
        {
            var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(winePath ?? string.Empty)));
            var stamp = root == null ? null : Path.Combine(root, StampName);
            return stamp != null && File.Exists(stamp) && File.ReadAllText(stamp).Trim() is { Length: > 0 } revision ? revision : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Prefix đã tạo xong và khớp với Wine đang dùng (dùng tiếp được ngay).</summary>
    public static bool IsReady(string prefix, string? winePath) =>
        File.Exists(Path.Combine(prefix, "system.reg")) && !IsStale(prefix, winePath);

    /// <summary>Prefix có sẵn nhưng được tạo bằng bản Wine kèm theo khác (cũ hơn).</summary>
    public static bool IsStale(string prefix, string? winePath)
    {
        if (!File.Exists(Path.Combine(prefix, "system.reg")) || OfWine(winePath) is not { } revision)
        {
            return false;
        }

        try
        {
            var stamp = Path.Combine(prefix, StampName);
            return !File.Exists(stamp) || !string.Equals(File.ReadAllText(stamp).Trim(), revision, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Xoá prefix cũ. Bên trong có liên kết tới thư mục thật của người dùng (dosdevices/z: → "/", drive_c/users/…/Pictures → ~/Pictures, ổ
    /// ngoài): <see cref="RobustDelete.Tree"/> chỉ gỡ liên kết, không đi xuyên vào. Không xoá được thì giữ nguyên để dùng tiếp và trả về false.
    /// </summary>
    public static bool Reset(string prefix)
    {
        try
        {
            RobustDelete.Tree(prefix);
            return !Directory.Exists(prefix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Ghi mã Wine vào prefix vừa tạo.</summary>
    public static void Mark(string prefix, string? winePath)
    {
        try
        {
            if (OfWine(winePath) is { } revision)
            {
                File.WriteAllText(Path.Combine(prefix, StampName), revision);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
