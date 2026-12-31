using System.Runtime.CompilerServices;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit.Abstractions;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Các phép thử cần một engine thật: thiếu thì nói rõ trong kết quả là đã bỏ qua, vì xUnit vẫn tính một lượt "return" là đạt.</summary>
internal static class SonyTool
{
    /// <summary>true khi không có Publishing Tools (chỉ chạy trên Windows). Nơi khác, các bản mẫu đã lưu (golden) giữ cho gói bằng gói của nó.</summary>
    public static bool Missing(ITestOutputHelper output, [CallerMemberName] string test = "") =>
        SonySdkToolchain.Resolve(out var problem) == null && Skip(output, test, "Publishing Tools: " + problem);

    /// <summary>true khi máy này không tạo được gói chuẩn SDK Sony: Windows cần Publishing Tools, nơi khác cần engine của ứng dụng.</summary>
    public static bool StandardMissing(ITestOutputHelper output, [CallerMemberName] string test = "") =>
        SonySdkToolchain.IsSupported ? Missing(output, test) : EngineMissing(output, test);

    /// <summary>true khi engine của ứng dụng không chạy được ở đây (thiếu khoá debug hay thư viện C).</summary>
    public static bool EngineMissing(ITestOutputHelper output, [CallerMemberName] string test = "") =>
        !(BuildEngine.KeysAvailable && FastNative.IsAvailable) && Skip(output, test, "PS5 debug keys / native library");

    private static bool Skip(ITestOutputHelper output, string test, string what)
    {
        output.WriteLine($"SKIPPED: {test} did not run, missing here: {what}");
        return true;
    }
}
