using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Bộ công cụ PS4 của Windows (runtime VC++ x86), dòng "PS4" của bảng thành phần và chỗ để log.</summary>
public sealed class Ps4RuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-ps4rt-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    [Fact]
    public void ResolveImage_RejectsPackageFileWithClearMessage()
    {
        Directory.CreateDirectory(_root);
        var package = Path.Combine(_root, "UP0000-CUSA00000_00-TEST000000000000-A0101-V0100.pkg");
        File.WriteAllBytes(package, new byte[64]);
        var error = Assert.Throws<InvalidDataException>(() => Ps4ProjectBuilder.ResolveImage(package));
        Assert.Contains(package, error.Message);
        Assert.DoesNotContain("Ps4.Project", error.Message);
        Assert.Throws<DirectoryNotFoundException>(() => Ps4ProjectBuilder.ResolveImage(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void VcRuntimeCheck_IsNotApplicableOffWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Empty(Ps4Engine.MissingVcRuntimes());
        }
    }

    [Fact]
    public void ComponentRow_MatchesTheEngineOfThisComputer()
    {
        var row = ComponentProbe.Run().Single(r => r.Id == "ps4");
        var runtime = Ps4Engine.Resolve(out _);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(runtime);
            Assert.Equal(ComponentState.Ok, row.State);
            Assert.Equal(Loc.T("Ps4.Native.Component"), row.Detail);
        }
        else if (runtime == null)
        {
            Assert.Equal(ComponentState.Missing, row.State);
        }
        else
        {
            Assert.NotEqual(ComponentState.Missing, row.State);
            Assert.Contains(runtime.ToolDirectory, row.Detail);
        }
    }

    /// <summary>Các phép thử không để log trong thư mục dữ liệu thật của người dùng (<see cref="Ps4TestLogs"/>).</summary>
    [Fact]
    public void LogsOfTests_StayInTheTemporaryFolder() =>
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Ps4JobRunner.LogRoot, StringComparison.Ordinal);
}
