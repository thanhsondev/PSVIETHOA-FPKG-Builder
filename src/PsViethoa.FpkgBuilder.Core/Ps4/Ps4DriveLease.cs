using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps4;

/// <summary>
/// Quyền dùng các ổ tạm m:…y: trong WINEPREFIX của PS4 giữa nhiều tiến trình (hai cửa sổ ứng dụng, hoặc ứng dụng và fpkg-cli). Mỗi ổ có một
/// tệp ghi PID của tiến trình đang giữ.
/// </summary>
public static class Ps4DriveLease
{
    public const string Letters = "mnopqrstuvwxy";

    /// <summary>Tệp ghi tiến trình đang giữ một ổ (PID), cạnh dosdevices trong prefix riêng của ứng dụng.</summary>
    public static string OwnerPath(string prefix, char letter) => Path.Combine(prefix, $".psviethoa-drive-{letter}");

    /// <summary>
    /// Nhận ổ cho tiến trình này (tạo tệp độc quyền nên hai tiến trình không thể cùng nhận một ổ). Ổ đang do tiến trình khác còn sống giữ
    /// thì trả về false.
    /// </summary>
    public static bool Claim(string prefix, char letter)
    {
        var path = OwnerPath(prefix, letter);
        try
        {
            if (File.Exists(path) && !HeldByAnotherProcess(prefix, letter))
            {
                File.Delete(path);
            }

            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.Write(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void Release(string prefix, char letter)
    {
        try
        {
            File.Delete(OwnerPath(prefix, letter));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Ổ do một tiến trình khác còn chạy giữ (mở hai cửa sổ ứng dụng, hoặc ứng dụng và fpkg-cli cùng lúc).</summary>
    public static bool HeldByAnotherProcess(string prefix, char letter)
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(OwnerPath(prefix, letter)).Trim(), out var id) || id == Environment.ProcessId)
            {
                return false;
            }

            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false; // không có tệp, hoặc tiến trình đã kết thúc
        }
    }

    /// <summary>Có tiến trình khác đang chạy tác vụ PS4 trên cùng prefix không (nếu có thì không được tắt wineserver dùng chung).</summary>
    public static bool AnyHeldByAnotherProcess(string prefix) => Letters.Any(letter => HeldByAnotherProcess(prefix, letter));
}
