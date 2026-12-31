using System.Diagnostics;
using System.Globalization;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Nối engine tự viết với một tác vụ PS4: chọn engine, tiến độ, nhật ký. Dùng cùng GP4 và cùng thư mục tác vụ như orbis-pub-cmd.</summary>
internal static class Ps4NativeEngine
{
    /// <summary>
    /// Engine cho một yêu cầu. macOS và Linux luôn dùng engine tự viết, kể cả khi cài đặt cũ còn lưu lựa chọn khác hoặc đường dẫn một orbis-pub-cmd riêng.
    /// Windows dùng orbis-pub-cmd trừ khi yêu cầu nói rõ engine tự viết.
    /// </summary>
    public static bool IsSelected(Ps4JobRequest request) => IsDefault || request.Engine == Ps4EngineKind.Native;

    /// <summary>Máy này đóng gói PS4 bằng engine tự viết.</summary>
    public static bool IsDefault => !OperatingSystem.IsWindows();

    public static void Build(Ps4JobRequest request, Ps4PreparedProject project, Ps4JobContext job, bool fullDigest)
    {
        job.Save("engine.json", new { engine = "native", full_digest = fullDigest });
        job.Log(Loc.T("Ps4.Native.Selected"));
        job.Log(Loc.T(fullDigest ? "Ps4.Native.ModeFull" : "Ps4.Native.ModeFast"));
        var watch = Stopwatch.StartNew();
        var meter = new Ps4RateMeter();
        double last = -1;
        void Report(string phase, string detail, double from, double to, long done, long total)
        {
            var now = watch.Elapsed.TotalSeconds;
            if (now - last < 0.2)
            {
                return;
            }

            last = now;
            var rate = meter.Update(done, total);
            var percent = from + (to - from) * Math.Clamp(done / (double)Math.Max(1, total), 0, 1);
            job.Progress(new Ps4Progress(Loc.T(phase), Loc.T(detail), job.BuildProgressStart + (100 - job.BuildProgressStart) * percent / 100, Math.Min(done, total), total, rate.Speed, rate.Eta));
        }

        var digesting = false;
        try
        {
            Ps4NativeBuilder.Build(project.Path, job.Folder, new Ps4NativeOptions
            {
                FullDigest = fullDigest,
                RightModule = request.Kind == Ps4JobKind.Dlc ? null : Ps4RightModule.Load(),
                Log = job.Log,
                Progress = done => Report("Ps4.Phase.Writing", "Ps4.Native.WritingDetail", 4, fullDigest ? 72 : 88, done, project.TotalBytes),
                MoveProgress = (done, total) => Report("Ps4.Phase.Writing", "Ps4.Native.MovingDetail", fullDigest ? 72 : 88, fullDigest ? 79 : 97, done, total),
                DigestProgress = (done, total) =>
                {
                    if (!digesting)
                    {
                        digesting = true;
                        meter = new Ps4RateMeter();
                    }

                    Report("Ps4.Phase.Digest", "Ps4.Run.DigestDetail", 79, 97, done, total);
                },
            }, job.Token);
        }
        catch (Ps4RejectedException ex)
        {
            // Lời từ chối ghi như dòng của engine trước đây, để nhật ký cũ và mới tra cứu giống nhau.
            foreach (var message in ex.Messages)
            {
                job.Log("[Error]\t" + message, Ps4LogLevel.Error);
            }

            throw new InvalidOperationException(Loc.F("Ps4.Native.Rejected", string.Join(" ", ex.Messages)), ex);
        }

        job.Log(Loc.F("Ps4.Native.Finished", watch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)), Ps4LogLevel.Ok);
    }
}
