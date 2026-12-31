using System.Diagnostics;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Dựng bản helper chạy trên máy tính, mỗi lúc một tiến trình. Bộ kiểm thử thường được chia --filter chạy song song: mã helper vừa đổi thì mấy lệnh make cùng ghi một thư mục, và chương trình bị ghi đè
/// ngay khi bài của tiến trình khác đang chạy nó (hàng chục bài báo "helper giả không trả lời"). Ai tới sau thì chờ, rồi thấy không còn gì để dựng.
/// </summary>
internal static class HostBuild
{
    public static void Make(string helperFolder, Action make)
    {
        var folder = Directory.CreateDirectory(Path.Combine(helperFolder, "build")).FullName;
        var patience = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var held = new FileStream(Path.Combine(folder, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                make();
                return;
            }
            catch (IOException) when (patience.Elapsed < TimeSpan.FromMinutes(3))
            {
                Thread.Sleep(200);
            }
        }
    }
}
