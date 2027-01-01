using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Helper nhúng trong ứng dụng phải là bản dựng từ đúng mã nguồn đang có, và mang số phiên bản ghi trong HelperVersion: quên `make` thì bài này hỏng.</summary>
public sealed class HelperBuildTests
{
    private static string? Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Directory.Build.props")) && Directory.Exists(Path.Combine(folder.FullName, "payload", "psviethoa-helper", "src")))
            {
                return folder.FullName;
            }
        }

        return null;
    }

    [Fact]
    public void Helper_CarriesItsOwnVersion()
    {
        if (Root() is not { } root)
        {
            return;
        }

        var version = Regex.Match(File.ReadAllText(Path.Combine(root, "Directory.Build.props")), "<HelperVersion>([^<]+)</HelperVersion>").Groups[1].Value;
        Assert.Equal(version, HelperPayload.Version);
    }

    /// <summary>Các bản thử trước khi phát hành mang số của ứng dụng, lớn hơn 1.0.0: chúng vẫn phải bị thay.</summary>
    [Theory]
    [InlineData("1.0.0", "3.5.0-test14", true)]
    [InlineData("1.0.0", "4.0.0", true)]
    [InlineData("3.5.0-test14", "1.0.0", false)]
    [InlineData("4.0.0", "1.0.0", false)]
    [InlineData("3.5.0-test10", "3.5.0-test9", true)]
    [InlineData("1.0.1", "1.0.0", true)]
    [InlineData("1.2.0", "1.0.1", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.0", "2.0.0", false)]
    [InlineData("1.0.0", "0.9.0", true)]
    public void Numbers_OfTheTestBuildsAreOlder(string version, string other, bool expected) => Assert.Equal(expected, HelperPayload.IsNewer(version, other));

    [Fact]
    public void Helper_IsBuiltFromTheSourcesInThisTree()
    {
        // Trên Windows git có thể đổi xuống dòng của mã nguồn, mã băm khi đó khác mà helper vẫn đúng.
        if (OperatingSystem.IsWindows() || Root() is not { } root)
        {
            return;
        }

        // Cùng cách tính với PSVH_BUILD trong Makefile: shasum của từng tệp, tên theo thứ tự byte, rồi băm cả danh sách.
        var home = Path.Combine(root, "payload", "psviethoa-helper");
        var list = new StringBuilder();
        foreach (var name in Sources(home, "src").Concat(Sources(home, "page").Where(name => !name.StartsWith("page/tests/", StringComparison.Ordinal) && !name.StartsWith("page/demo/", StringComparison.Ordinal) && name != "page/README.md"))
            .Concat(Sources(home, "third_party/sdk-crt")))
        {
            list.Append(Hash(File.ReadAllBytes(Path.Combine(home, name)))).Append("  ").Append(name).Append('\n');
        }

        Assert.Equal(Hash(Encoding.UTF8.GetBytes(list.ToString()))[..8], HelperPayload.Build);
    }

    /// <summary>
    /// Firmware nằm ngoài bảng của mã khởi động thì helper tắt trước cả dòng đầu tiên. Bài này hỏng khi tệp được build bằng mã khởi động cũ của SDK,
    /// hoặc khi thay third_party/sdk-crt mà làm rơi một bản.
    /// </summary>
    [Theory]
    [InlineData("10.20")]
    [InlineData("13.60")]
    [InlineData("14.20")]
    [InlineData("14.22")]
    [InlineData("14.23")]
    [InlineData("14.40")]
    [InlineData("14.42")]
    public void Helper_KnowsTheFirmware(string firmware)
    {
        var number = Convert.ToUInt32(firmware.Replace(".", string.Empty, StringComparison.Ordinal) + "0000", 16);
        Assert.True(HelperPayload.Elf().AsSpan().IndexOf(BitConverter.GetBytes(number)) > 0, firmware);
    }

    private static IEnumerable<string> Sources(string home, string folder) =>
        Directory.EnumerateFiles(Path.Combine(home, folder), "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(home, path).Replace('\\', '/'))
            .Where(name => !name.Contains("/__pycache__/", StringComparison.Ordinal) && !name.EndsWith(".pyc", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
