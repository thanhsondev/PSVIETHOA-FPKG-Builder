using System.Diagnostics;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Cỡ gói đoán trước, chỗ trống cần có, và số GB đã đóng trong lúc chạy.</summary>
public sealed class PackageSizeEstimatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psviethoa-size-" + Guid.NewGuid().ToString("N"));

    public PackageSizeEstimatorTests() => Directory.CreateDirectory(_root);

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

    /// <summary>Một nửa dữ liệu không nén được, một nửa nén còn khoảng một phần tư; đủ tệp nhỏ lẫn tệp lớn.</summary>
    private string MakeGame(string name, int megabytes)
    {
        var game = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        Directory.CreateDirectory(Path.Combine(game, "small"));
        File.WriteAllText(Path.Combine(game, "sce_sys", "param.json"), "{}");
        var random = new Random(3);
        for (var index = 0; index < megabytes / 4; index++)
        {
            var data = new byte[4 << 20];
            random.NextBytes(data);
            if (index % 2 == 0)
            {
                for (var at = 0; at < data.Length; at++)
                {
                    data[at] &= 3;
                }
            }

            File.WriteAllBytes(Path.Combine(game, $"data{index:00}.bin"), data);
        }

        for (var index = 0; index < 60; index++)
        {
            File.WriteAllBytes(Path.Combine(game, "small", $"{index}.txt"), Enumerable.Range(0, 3000).Select(value => (byte)(value % (index + 2))).ToArray());
        }

        return game;
    }

    [Fact]
    public void Estimate_IsCloseToTheBlocksThatWouldBeWritten()
    {
        var game = MakeGame("half", 64);
        var shown = new List<PackageEstimate>();
        var estimate = PackageSizeEstimator.Estimate(game, 4, item =>
        {
            lock (shown)
            {
                shown.Add(item);
            }
        }, CancellationToken.None)!;

        // 32 MB nguyên vẹn, 32 MB còn khoảng 8 MB, tệp nhỏ gần như không còn gì, và 1 MB cho các bảng.
        Assert.True(estimate.IsFinal);
        Assert.InRange(estimate.Bytes / 1048576.0, 38, 46);
        Assert.InRange(estimate.SpaceNeeded, estimate.Bytes, (long)(estimate.SourceBytes * 1.1) + (64L << 20));
        Assert.All(shown, item => Assert.False(item.IsFinal));
    }

    [Fact]
    public void Estimate_OfAnUncompressedPackageIsTheSource()
    {
        var game = MakeGame("plain", 8);
        var estimate = PackageSizeEstimator.Estimate(game, 0, null, CancellationToken.None)!;
        Assert.Equal(Directory.EnumerateFiles(game, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length), estimate.SourceBytes);
        Assert.InRange(estimate.Bytes, estimate.SourceBytes, (long)(estimate.SourceBytes * 1.2));
        Assert.Equal(0, estimate.Spread);
    }

    /// <summary>Module chạy được nằm nguyên trong gói, và tệp công cụ tự bỏ thì không được tính.</summary>
    [Fact]
    public void Estimate_CountsModulesWholeAndLeavesOutWhatThePackageLeavesOut()
    {
        var game = Path.Combine(_root, "module");
        Directory.CreateDirectory(Path.Combine(game, "fakelib"));
        var module = new byte[6 << 20];
        new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(module, 0);
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), module);
        File.WriteAllBytes(Path.Combine(game, "fakelib", "libSceAmpr.sprx"), new byte[3 << 20]);
        File.WriteAllBytes(Path.Combine(game, ".DS_Store"), new byte[2 << 20]);
        var estimate = PackageSizeEstimator.Estimate(game, 4, null, CancellationToken.None)!;
        Assert.Equal(module.Length, estimate.SourceBytes);
        Assert.InRange(estimate.Bytes, module.Length, module.Length + (2 << 20));
    }

    [Fact]
    public void Estimate_StopsWhenAskedAndSaysNothingAboutNothing()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => PackageSizeEstimator.Estimate(MakeGame("stop", 8), 4, null, stop.Token));
        Assert.Null(PackageSizeEstimator.Estimate(Directory.CreateDirectory(Path.Combine(_root, "nothing")).FullName, 4, null, CancellationToken.None));
        Assert.Null(PackageSizeEstimator.Estimate(Path.Combine(_root, "missing"), 4, null, CancellationToken.None));
    }

    [Fact]
    public void Ps4Estimate_ReadsTheImageFolder()
    {
        var game = Path.Combine(_root, "CUSA00001-base");
        Directory.CreateDirectory(Path.Combine(game, "Sc0"));
        File.WriteAllBytes(Path.Combine(game, "Sc0", "license.dat"), new byte[1 << 20]);
        Directory.Move(MakeGame("ps4", 32), Path.Combine(game, "image0"));
        var estimate = PackageSizeEstimator.EstimatePs4(game, null, CancellationToken.None)!;
        Assert.InRange(estimate.Bytes / 1048576.0, 19, 24);
    }

    [Fact]
    public void Space_FollowsTheEstimate()
    {
        var report = DiskSpaceAdvisor.Check(_root, _root, 100_000_000_000, sonySdk: true, outputBytes: 60_000_000);
        Assert.Equal(60_000_000, report.EstimatedOutputBytes);
        Assert.Equal(0, report.EstimatedTemporaryBytes);
        Assert.True(report.Sufficient);
        Assert.Contains(Formatters.Size(60_000_000), report.Summary);
        // Engine cũ còn cần ảnh trung gian cỡ bằng gói.
        Assert.Equal(60_000_000, DiskSpaceAdvisor.Check(_root, _root, 100_000_000_000, outputBytes: 60_000_000).EstimatedTemporaryBytes);
    }

    [Theory]
    [InlineData("/Volumes/Extreme SSD", "Extreme SSD")]
    [InlineData("D:\\", "D:")]
    [InlineData("/run/media/deck/Games", "Games")]
    [InlineData("/home", "/home")]
    public void Drive_IsCalledByItsName(string mount, string name) => Assert.Equal(name, DiskSpaceAdvisor.NameOf(mount));

    [Fact]
    public void Pair_UsesTheUnitOfTheTotal()
    {
        Assert.Equal((0.5).ToString("0.0", Loc.Numbers) + " / " + Formatters.Size(204L << 30), Formatters.Pair(1L << 29, 204L << 30));
        Assert.Equal("0 / " + Formatters.Size(500), Formatters.Pair(0, 500));
        Assert.StartsWith((2.0).ToString("0.0", Loc.Numbers) + " / ", Formatters.Pair(9L << 30, 2L << 30));
    }

    /// <summary>Số byte quyết định phần trăm, tốc độ và thời gian còn lại của phần nén, và ở lại khi các bước sau chạy.</summary>
    [Fact]
    public void Bytes_DriveTheProgress()
    {
        var tracker = new ProgressTracker(Stopwatch.StartNew(), PhaseCatalog.Sequence(false, native: true));
        var first = tracker.ReportBytes(0, 1000 << 20, 0)!;
        Assert.Equal(0, first.PhasePercent);
        Assert.Null(tracker.ReportBytes(1 << 20, 1000 << 20, 1 << 19));
        Thread.Sleep(1200);
        var half = tracker.ReportBytes(500 << 20, 1000 << 20, 300 << 20)!;
        Assert.Equal(50, half.PhasePercent);
        Assert.Equal((500L << 20, 1000L << 20, 300L << 20), (half.DoneBytes, half.TotalBytes, half.WrittenBytes));
        Assert.InRange(half.Eta!.Value.TotalSeconds, 0.8, 4);
        Assert.NotNull(half.Throughput);
        Assert.InRange(half.OverallPercent, 45, 55);

        Assert.True(tracker.TryUpdate("[stage 3/5] Writing the outer file system...", out var later));
        Assert.Equal(1000L << 20, tracker.ReportBytes(1000 << 20, 1000 << 20, 600 << 20)!.DoneBytes);
        Assert.Equal(PhaseCatalog.Outer.Name, later.Phase);
    }

    /// <summary>Publishing Tools và engine cũ chỉ cho biết phần trăm: số GB được suy từ đó.</summary>
    [Fact]
    public void Bytes_AreDerivedWhenOnlyThePercentIsKnown()
    {
        var sony = new ProgressTracker(Stopwatch.StartNew(), PhaseCatalog.Sequence(false, sonySdk: true));
        sony.SetSizes(1000, 400);
        Assert.Equal((500L, 1000L, 400L), Sizes(sony.Report(PhaseCatalog.SdkImage, 50, null)));
        Assert.Equal((1000L, 1000L, 400L), Sizes(sony.Report(PhaseCatalog.SdkConvert, 10, null)));

        var library = new ProgressTracker(Stopwatch.StartNew(), PhaseCatalog.Sequence(false));
        library.TryUpdate("[+0]  [inner] Preparing 3 inner files (2,000 bytes)...", out _);
        Assert.True(library.TryUpdate("[+0]  [inner]   data 40% (1/2): /a -> 1 bytes (Kraken, ratio 1 %)", out var now));
        Assert.Equal((800L, 2000L, 0L), Sizes(now));

        static (long, long, long) Sizes(BuildProgress progress) => (progress.DoneBytes, progress.TotalBytes, progress.WrittenBytes);
    }
}
