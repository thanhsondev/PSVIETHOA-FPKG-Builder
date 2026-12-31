using System.Runtime.CompilerServices;
using PsViethoa.FpkgBuilder.Core.Ps4;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Log của mọi tác vụ PS4 trong lúc thử nằm ở một thư mục tạm, xoá khi tiến trình thử kết thúc.</summary>
internal static class Ps4TestLogs
{
    [ModuleInitializer]
    internal static void UseTemporaryFolder()
    {
        var folder = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "psviethoa-ps4-test-logs-" + Environment.ProcessId);
        Ps4JobRunner.LogRoot = folder;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception)
            {
            }
        };
    }
}
