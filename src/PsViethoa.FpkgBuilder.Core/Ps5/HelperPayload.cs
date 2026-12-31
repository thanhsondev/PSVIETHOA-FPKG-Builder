using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// PSVIETHOA Helper nhúng trong ứng dụng (payload/psviethoa-helper): payload duy nhất chạy trên PS5, gồm cài FPKG kiểu stream, FTP, quản lý save và
/// quản lý máy. Helper có số phiên bản riêng (HelperVersion trong Directory.Build.props), đọc từ chuỗi nhận dạng trong ELF.
/// </summary>
public static class HelperPayload
{
    private static readonly Lazy<(string Version, string Build)> BannerValue = new(Banner);

    public static string Version => BannerValue.Value.Version;

    /// <summary>Mã dựng tám ký tự của ELF. Đọc một lần từ banner để hai bản dựng cùng phiên bản cũng được phân biệt.</summary>
    public static string Build => BannerValue.Value.Build;

    /// <summary>
    /// Bản helper này mới hơn bản kia. Các bản thử trước khi phát hành mang số của ứng dụng (3.5.0-test1 tới 4.0.0); từ khi có số riêng, helper bắt đầu lại từ 1.0.0, nên mọi số kiểu đó đều cũ hơn.
    /// Cùng quy tắc với helper_order trong payload/psviethoa-helper/src/main.c.
    /// </summary>
    public static bool IsNewer(string version, string other)
    {
        static bool HasAppNumber(string text) => text.StartsWith("3.5.0", StringComparison.Ordinal) || text.StartsWith("4.0.0", StringComparison.Ordinal);
        var isOther = HasAppNumber(other);
        return HasAppNumber(version) == isOther ? Services.UpdateChecker.IsNewer(version, other) : isOther;
    }

    /// <summary>Số hiệu giao thức cổng điều khiển. Khác số này thì helper trên máy phải được thay.</summary>
    public const int Protocol = 1;

    /// <summary>Nơi nhận tệp tải lên của các lệnh cần tới tệp; helper chỉ đưa tệp từ đây vào chỗ thật khi đã đủ.</summary>
    public const string Inbox = "/data/psviethoa/helper/inbox";

    public const int ControlPort = 9145;
    public const int FtpPort = 9146;

    /// <summary>Cổng ELF loader mặc định của các bản jailbreak.</summary>
    public const int LoaderPort = 9021;

    private const string Resource = "PsViethoa.FpkgBuilder.Core.PsviethoaHelper.elf";

    /// <summary>Nội dung ELF. Bản dựng thiếu tài nguyên là lỗi đóng gói nên ném lỗi thay vì trả về null.</summary>
    public static byte[] Elf()
    {
        using var stream = typeof(HelperPayload).Assembly.GetManifestResourceStream(Resource) ?? throw new InvalidOperationException(Loc.T("Install.MissingHelper"));
        var elf = new byte[stream.Length];
        stream.ReadExactly(elf);
        return elf;
    }

    private static (string Version, string Build) Banner()
    {
        using var stream = typeof(HelperPayload).Assembly.GetManifestResourceStream(Resource) ?? throw new InvalidOperationException(Loc.T("Install.MissingHelper"));
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var text = System.Text.Encoding.ASCII.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        var marker = "PSVIETHOA-HELPER/";
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException(Loc.T("Install.MissingHelper"));
        var value = text[(at + marker.Length)..].Split('\0', ';', '\r', '\n')[0];
        var plus = value.IndexOf('+');
        return plus > 0 && plus + 1 < value.Length ? (value[..plus], value[(plus + 1)..]) : (value, string.Empty);
    }
}
