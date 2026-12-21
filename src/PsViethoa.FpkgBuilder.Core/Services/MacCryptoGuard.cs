using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Chặn macOS giết app khi LibProsperoPkg dò OpenSSL (issue #20 "sập ngay sau khi tạo gói", #27 "sập khi chọn gói ở Giải nén").
/// <para>
/// .NET trên macOS không có SHA3-256 nên ProsperoSha3 của engine thử nạp OpenSSL theo thứ tự: libcrypto.3.dylib, các đường dẫn
/// Homebrew, cuối cùng là "libcrypto.dylib" trần. Tên trần đó rơi vào /usr/lib/libcrypto.dylib của hệ thống — bản chặn của Apple gọi
/// abort() ngay khi ứng dụng bên ngoài nạp nó ("is loading libcrypto in an unsafe way"), không bắt được. Mac nào không cài
/// Homebrew openssl@3 (Intel lẫn Apple Silicon) đều sập ở lần đầu engine băm SHA3: đọc gói để giải nén, kiểm tra gói vừa tạo.
/// </para>
/// <para>
/// Cách chặn: nạp trước một thư viện rỗng có install name "libcrypto.dylib" (Native/macos/crypto-guard.c, nhúng trong Core.dll) bằng
/// đường dẫn đầy đủ. dyld trả mọi dlopen("libcrypto.dylib") sau đó về thư viện đã nạp này; nó không có hàm EVP nên engine bỏ qua
/// (EntryPointNotFoundException được engine bắt) và dùng SHA3 managed — kết quả băm giống hệt. OpenSSL thật (Homebrew) đứng trước
/// trong danh sách nên vẫn được ưu tiên nếu có. Không sửa gì trong libs/.
/// </para>
/// </summary>
public static class MacCryptoGuard
{
    /// <summary>Tên tệp kèm trong app / fpkg-cli của bản phát hành (install name bên trong vẫn là "libcrypto.dylib").</summary>
    public const string BundledFileName = "libcrypto-guard.dylib";

    private const string ResourceName = "PsViethoa.FpkgBuilder.Core.MacCryptoGuard.dylib";
    private static readonly object Gate = new();
    private static nint _handle;

    /// <summary>Đường dẫn thư viện chặn đã nạp (null nếu không phải macOS hoặc chưa nạp được).</summary>
    public static string? LoadedPath { get; private set; }

    /// <summary>
    /// Gọi một lần, sớm nhất có thể (đầu Main của app và fpkg-cli), trước khi engine đọc gói. Không phải macOS: không làm gì, trả về false.
    /// Không bao giờ ném lỗi; lần gọi sau trả về kết quả của lần đầu.
    /// </summary>
    public static bool Install()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        lock (Gate)
        {
            if (_handle != 0)
            {
                return true;
            }

            try
            {
                // Bản phát hành macOS kèm sẵn thư viện cạnh tệp chạy (scripts/publish-macos.sh) và đã ký cùng app: nạp thẳng, không ghi
                // tệp nào ra máy người dùng — một "libcrypto.dylib" tự sinh trong Application Support dễ bị phần mềm diệt virus nghi ngờ.
                var path = Path.Combine(AppContext.BaseDirectory, BundledFileName);
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                {
                    DeleteExtractedCopies(); // 3.3.0 từng ghi libcrypto.dylib vào Application Support
                }
                else
                {
                    path = Extract();
                    if (path == null || !NativeLibrary.TryLoad(path, out handle))
                    {
                        return false;
                    }
                }

                // Giữ handle suốt đời tiến trình: engine Free() handle của nó sau khi dò, thư viện vẫn còn nạp nhờ tham chiếu này.
                _handle = handle;
                LoadedPath = path;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Thư mục chứa bản giải ra: &lt;LocalApplicationData&gt;/PSVIETHOA FPKG Builder/crypto-guard.</summary>
    private static string ExtractRoot()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        return Path.Combine(string.IsNullOrEmpty(root) ? Path.GetTempPath() : root, "PSVIETHOA FPKG Builder", "crypto-guard");
    }

    private static void DeleteExtractedCopies()
    {
        try
        {
            if (Directory.Exists(ExtractRoot()))
            {
                Directory.Delete(ExtractRoot(), recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Chạy từ mã nguồn (không có tệp kèm): giải bản nhúng ra &lt;LocalApplicationData&gt;/PSVIETHOA FPKG Builder/crypto-guard/&lt;sha256 12 ký tự&gt;/libcrypto.dylib (tên theo mã băm
    /// nên bản mới không đè bản đang được tiến trình khác nạp; ghi tệp tạm rồi đổi tên để không để lại tệp dở dang).
    /// </summary>
    private static string? Extract()
    {
        using var resource = typeof(MacCryptoGuard).Assembly.GetManifestResourceStream(ResourceName);
        if (resource == null)
        {
            return null;
        }

        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
        var dir = Path.Combine(ExtractRoot(), hash);
        var target = Path.Combine(dir, "libcrypto.dylib");
        if (File.Exists(target) && new FileInfo(target).Length == bytes.Length)
        {
            return target;
        }

        Directory.CreateDirectory(dir);
        var temp = target + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(temp, bytes);
        try
        {
            File.Move(temp, target, true);
        }
        catch (IOException) when (File.Exists(target) && new FileInfo(target).Length == bytes.Length)
        {
            File.Delete(temp); // tiến trình khác vừa giải xong cùng bản
        }

        return target;
    }
}
