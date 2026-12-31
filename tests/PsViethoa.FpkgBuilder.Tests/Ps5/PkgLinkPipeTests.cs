using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed partial class PkgLinkTests
{
    private sealed class Observer(Action<InstallProgress> report) : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => report(value);
    }

    [Fact]
    public async Task ConcurrentRequestsShareBlocksAndResumeOnlyMissingBytes()
    {
        var data = Sample(7 * MiB + 99);
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        host.Requests.Clear();
        const int cut = 177733;
        host.Answer = r => r.Start == Edge ? new(DropAfter: cut) : new();
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            var start = i * 123;
            var count = data.Length - 2 * start;
            var bytes = await RangeAsync(served.Url, start, count);
            Assert.True(data.AsSpan(start, count).SequenceEqual(bytes));
        }));
        Assert.True(served.Stats.IsComplete);
        Assert.Null(served.Failure);
        Assert.All(host.Requests.GroupBy(r => r.Start), group => Assert.Single(group));
        var resumed = Assert.Single(host.Requests, r => r.Start == Edge + cut);
        // Một yêu cầu kéo liền nhiều khối; đứt thì chỉ xin phần còn lại của đoạn đó.
        Assert.True(resumed.Last > 3 * MiB, resumed.ToString());
        Assert.Equal(data.LongLength, host.Requests.Sum(r => r.Start == Edge ? cut : r.Last + 1 - r.Start));
        var calls = host.Requests.Count;
        Assert.Equal(data[..Edge], await RangeAsync(served.Url, 0, Edge));
        Assert.Equal(data[^Edge..], await RangeAsync(served.Url, data.LongLength - Edge, Edge));
        Assert.Equal(calls, host.Requests.Count);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(410)]
    public async Task RenewsExpiredRedirectOnceAcrossParallelReaders(int status)
    {
        var data = Sample(10 * MiB);
        await using var host = new PkgLinkServer(data);
        var issued = 0;
        host.Answer = r => r.Path switch
        {
            "/test.pkg" => new(302, "/signed?key=" + Interlocked.Increment(ref issued)),
            "/signed?key=2" when r.Start >= Edge => new(status),
            _ => new(),
        };
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        Assert.Equal(data[..Edge], await RangeAsync(served.Url, 0, Edge));
        var bytes = await Client.GetByteArrayAsync(served.Url);
        Assert.True(data.AsSpan().SequenceEqual(bytes));
        Assert.Equal(3, issued);
        Assert.Contains(host.Requests, r => r.Path == "/signed?key=3" && r.Start >= Edge);
    }

    [Theory]
    [InlineData("etag")]
    [InlineData("size")]
    [InlineData("modified")]
    public async Task FileChangeAbortsThePipe(string kind)
    {
        var data = Sample(4 * MiB);
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        Assert.Equal(data[..Edge], await RangeAsync(served.Url, 0, Edge));
        host.Answer = _ => kind switch
        {
            "size" => new(Total: data.Length + 8),
            "modified" => new(Modified: "Thu, 04 Jan 2024 01:23:45 GMT"),
            _ => new(ETag: "v2"),
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => Client.GetByteArrayAsync(served.Url));
        Assert.Equal(Loc.T("Install.LinkChanged"), served.Failure);
        Assert.Equal(Edge, served.Stats.Covered);
        using var after = await Client.GetAsync(served.Url);
        Assert.Equal(HttpStatusCode.InternalServerError, after.StatusCode);
    }

    [Fact]
    public async Task StalledBodyRetriesWithAnIndependentDeadline()
    {
        var data = Sample();
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        using var source = new PkgLinkHttp(host.Link, pkg) { Stall = TimeSpan.FromMilliseconds(250) };
        var count = 0;
        host.Answer = _ => Interlocked.Increment(ref count) == 1 ? new(StallMs: 10000) : new();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var header = new byte[4096];
        await source.ReadAsync(0, header, deadline.Token);
        Assert.Equal(data[..4096], header);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task RedirectCanAlreadyBeStaleAtProbeTime()
    {
        await using var host = new PkgLinkServer(Sample());
        var issued = 0;
        host.Answer = r => r.Path switch
        {
            "/test.pkg" => new(302, "/file?token=" + Interlocked.Increment(ref issued)),
            "/file?token=1" => new(410),
            _ => new(),
        };
        Assert.Equal(TestPackage.Title, (await PkgProbe.ReadLinkAsync(host.Link)).Title);
        Assert.Equal(2, issued);
    }

    [Fact]
    public async Task SimulatorReportsSourceChangedBetweenQueueAndHandover()
    {
        await using var sim = await HelperSimulator.Start();
        if (sim == null) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new PkgLinkServer(Sample());
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        host.Answer = _ => new(ETag: "other");
        await using var installer = new PkgInstaller();
        var ex = await Assert.ThrowsAsync<IOException>(() => installer.InstallAsync(sim.Link, pkg, null, deadline.Token));
        Assert.Equal(Loc.T("Install.LinkChanged"), ex.Message);
        Assert.Null((await sim.Client.TitleAsync(pkg.TitleId, ct: deadline.Token)).Base);
    }

    [Fact]
    public async Task ReducesConcurrencyAndRecoversAfterBusyResponses()
    {
        var data = Sample();
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        using var source = new PkgLinkHttp(host.Link, pkg);
        var calls = 0;
        host.Answer = _ => Interlocked.Increment(ref calls) <= 2 ? new(503) : new();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        var initial = source.Parallelism;
        await source.ReadAsync(0, buffer, deadline.Token);
        Assert.Equal(data[..4096], buffer);
        Assert.Equal(3, calls);
        var reduced = source.Parallelism;
        Assert.True(reduced < initial);
        for (var i = 0; i < 12; i++)
        {
            await source.ReadAsync(0, buffer, deadline.Token);
        }
        Assert.True(source.Parallelism >= initial, $"{reduced} → {source.Parallelism}");
    }

    [Fact]
    public async Task CancellationClosesBlockedDownloads()
    {
        await using var host = new PkgLinkServer(Sample());
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        host.Requests.Clear();
        host.Answer = _ => new(StallMs: 60000);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        var download = Client.GetByteArrayAsync(served.Url);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (host.Requests.IsEmpty)
        {
            await Task.Delay(10, deadline.Token);
        }
        served.Dispose();
        await Assert.ThrowsAsync<HttpRequestException>(() => download.WaitAsync(deadline.Token));
        using var gone = await Client.GetAsync(served.Url, deadline.Token);
        Assert.Equal(HttpStatusCode.Gone, gone.StatusCode);
    }

    [Fact]
    public async Task SimulatorInstallsExactBytesAfterAnOutage()
    {
        await using var sim = await HelperSimulator.Start();
        if (sim == null)
        {
            output.WriteLine("Không có trình giả lập.");
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var data = Sample(35 * MiB + 13);
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link, deadline.Token);
        await using var installer = new PkgInstaller();
        Assert.Empty(await installer.CheckAsync(sim.Link, pkg, deadline.Token));
        var calls = 0;
        host.Answer = r => Interlocked.Increment(ref calls) == 1 ? new(503, Extra: "Retry-After: 3\r\n")
            : r.Start == Edge ? new(DropAfter: 392231) : new();
        var progress = new List<InstallProgress>();
        var outcome = await installer.InstallAsync(sim.Link, pkg, new Observer(progress.Add), deadline.Token);
        Assert.True(outcome.Verified, sim.Log);
        Assert.Contains(progress, p => p.Stage == InstallStage.Waiting && p.BytesPerSecond == 0);
        Assert.Contains(progress, p => p.Stage == InstallStage.Streaming);
        Assert.Equal(InstallStage.Done, progress.Last().Stage);
        Assert.Contains("[sony] icon -> 200", sim.Log);
        Assert.Contains("[sony] crc -> 404", sim.Log);
        var installed = await File.ReadAllBytesAsync(Path.Combine(sim.Root, "user", "app", pkg.TitleId, "app.pkg"), deadline.Token);
        Assert.True(data.AsSpan().SequenceEqual(installed));
        output.WriteLine($"Trình giả lập đã xác nhận {installed.Length} byte trùng khớp.");
    }

    private static async Task DrainAsync(string url, long start, long length)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, start + length - 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(length, response.Content.Headers.ContentLength);
        await response.Content.CopyToAsync(Stream.Null, deadline.Token);
    }

    [Fact]
    public async Task BeatsPerConnectionLimit()
    {
        const int rate = 5_000_000;
        const int length = 32 * MiB;
        await using var host = new PkgLinkServer(Sample(), length);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        host.Rate = rate;
        var watch = Stopwatch.StartNew();
        await DrainAsync(host.Link, 0, rate);
        var single = rate / watch.Elapsed.TotalSeconds;
        watch.Restart();
        await DrainAsync(served.Url, 0, length);
        var parallel = length / watch.Elapsed.TotalSeconds;
        output.WriteLine($"Một kết nối {single / 1e6:F2} MB/s, qua máy tính {parallel / 1e6:F2} MB/s, tối đa {host.Peak} kết nối.");
        Assert.InRange(host.Peak, 4, PkgLinkHttp.MostConnections + 1);
        Assert.True(parallel > rate * 2 && parallel > single * 2);
        Assert.True(served.Stats.IsComplete);
    }

    /// <summary>PS5 tải bằng bốn kết nối, mỗi kết nối xin từng đoạn 16 MiB nối tiếp nhau.</summary>
    private static async Task<double> PullLikeConsoleAsync(string url, long size, byte[]? expected = null, int piece = 16 * MiB)
    {
        long next = 0;
        var watch = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            while (Interlocked.Add(ref next, piece) - piece is var start && start < size)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(start, Math.Min(size, start + piece) - 1);
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
                if (expected == null)
                {
                    await response.Content.CopyToAsync(Stream.Null, deadline.Token);
                    continue;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
                Assert.True(expected.AsSpan((int)start, bytes.Length).SequenceEqual(bytes), $"sai dữ liệu ở đoạn {start / MiB} MiB");
            }
        }));
        return size / watch.Elapsed.TotalSeconds;
    }

    [Fact]
    public async Task SlowFirstByteDoesNotLimitTheSpeed()
    {
        // Kho tệp thật (Cloudflare): gần một giây mới có byte đầu. Xin từng 1 MiB bằng 8 kết nối thì được chừng 10 MB/s dù đường truyền nhanh gấp mười.
        const int rate = 10_000_000, wait = 400;
        const long length = 320L * MiB;
        await using var host = new PkgLinkServer(Sample(), length);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        (host.Rate, host.FirstByteMs) = (rate, wait);
        var speed = await PullLikeConsoleAsync(served.Url, length);
        var before = 8 * MiB / (wait / 1000.0 + (double)MiB / rate);
        output.WriteLine($"{speed / 1e6:F0} MB/s với {host.Peak} kết nối; cách cũ tối đa {before / 1e6:F0} MB/s.");
        Assert.True(served.Stats.IsComplete);
        Assert.True(speed > before * 2, $"{speed / 1e6:F0} MB/s");
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(200)]
    public async Task HostThatAllowsFewConnectionsIsRespected(int status)
    {
        var data = Sample(90 * MiB + 17);
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        (host.Rate, host.FirstByteMs) = (40_000_000, 20);
        host.Most = (3, status == 200 ? new(200, Page: "<html>Too many connections</html>") : new(status, Extra: status == 429 ? "Retry-After: 300\r\n" : ""));
        host.Requests.Clear();
        await PullLikeConsoleAsync(served.Url, data.Length, data);
        Assert.Null(served.Failure);
        Assert.True(served.Stats.IsComplete);
        output.WriteLine($"{host.Requests.Count} yêu cầu, nhiều nhất {host.Peak} kết nối cùng lúc.");
        Assert.True(host.Requests.Count < 60, $"{host.Requests.Count} yêu cầu");
    }

    [Fact]
    public async Task OneSlowConnectionDoesNotHoldUpTheRest()
    {
        const long length = 200L * MiB;
        await using var host = new PkgLinkServer(Sample(), length);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        host.Rate = 20_000_000;
        var calls = 0;
        // Cứ bảy kết nối thì một cái rất chậm: tự nó cần hơn nửa phút cho đoạn của mình.
        host.Answer = _ => Interlocked.Increment(ref calls) % 7 == 3 ? new(Rate: 300_000) : new();
        var watch = Stopwatch.StartNew();
        await PullLikeConsoleAsync(served.Url, length);
        output.WriteLine($"{watch.Elapsed.TotalSeconds:F1} giây, {calls} yêu cầu.");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task BytesStayRightWhenConnectionsKeepBreaking()
    {
        var data = new byte[120 * MiB + 4321];
        Random.Shared.NextBytes(data);
        Sample().AsSpan(0, 2 * Edge).CopyTo(data);
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        host.Answer = _ => Random.Shared.Next(3) switch { 0 => new(DropAfter: Random.Shared.Next(1, 6 * MiB)), 1 => new(DropAfter: Random.Shared.Next(1, 90000)), _ => new() };
        await PullLikeConsoleAsync(served.Url, data.Length, data, piece: 11 * MiB + 7);
        Assert.True(served.Stats.IsComplete);
        Assert.Null(served.Failure);
    }

    [Fact]
    public async Task BigFileNeedsOnlyAFewLongRequests()
    {
        // Kho tệp đếm yêu cầu: xin từng đoạn ngắn thì nó chặn cả địa chỉ mạng của người dùng.
        const long length = 1536L * MiB;
        await using var host = new PkgLinkServer(Sample(), length);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        (host.Rate, host.FirstByteMs) = (40_000_000, 300);
        host.Requests.Clear();
        var speed = await PullLikeConsoleAsync(served.Url, length);
        output.WriteLine($"{speed / 1e6:F0} MB/s, {host.Requests.Count} yêu cầu, nhiều nhất {host.Peak} kết nối.");
        Assert.True(served.Stats.IsComplete);
        Assert.True(host.Requests.Count <= 48, $"{host.Requests.Count} yêu cầu");
        Assert.True(host.Bytes < length * 1.15, $"tải thừa: {host.Bytes / MiB} MiB cho {length / MiB} MiB");
    }

    [Fact]
    public async Task HostThatBansIsLeftAloneUntilItLetsGo()
    {
        const int banMs = 6000;
        var data = Sample(260 * MiB + 11);
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        (host.Rate, host.FirstByteMs) = (15_000_000, 20);
        host.Requests.Clear();
        int calls = 0, refused = 0;
        var banned = 0L;
        host.Answer = _ =>
        {
            // Yêu cầu thứ chín làm máy chủ chặn mọi yêu cầu mới trong sáu giây; kết nối đang chạy vẫn chạy.
            if (Interlocked.Increment(ref calls) == 9)
            {
                Volatile.Write(ref banned, Environment.TickCount64 + banMs);
            }

            if (Environment.TickCount64 >= Volatile.Read(ref banned))
            {
                return new();
            }

            Interlocked.Increment(ref refused);
            return new(429, Page: "<html>error code: 1015</html>", Extra: "Retry-After: 6\r\n");
        };
        var held = TimeSpan.Zero;
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                held = served.SourceHeldFor > held ? served.SourceHeldFor : held;
                await Task.Delay(50);
            }
        });
        await PullLikeConsoleAsync(served.Url, data.Length, data);
        await stop.CancelAsync();
        await watch;
        output.WriteLine($"{host.Requests.Count} yêu cầu, {refused} bị từ chối, báo chặn lâu nhất {held.TotalSeconds:F0} giây.");
        Assert.True(served.Stats.IsComplete);
        Assert.Null(served.Failure);
        Assert.InRange(refused, 1, 6);
        Assert.InRange(held.TotalSeconds, 1, 30);
    }

    /// <summary>Mấy lần đầu ném lỗi socket thô như .NET trên macOS khi máy chủ ngắt ngay lúc vừa nối xong.</summary>
    private sealed class HangsUpFirst(int times) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        internal int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Interlocked.Increment(ref Calls) <= times ? throw new SocketException((int)SocketError.InvalidArgument) : base.SendAsync(request, ct);
    }

    [Fact]
    public async Task HostThatHangsUpRightAfterConnectingIsTriedAgain()
    {
        var data = Sample();
        await using var host = new PkgLinkServer(data);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        using var handler = new HangsUpFirst(3);
        using var source = new PkgLinkHttp(host.Link, pkg, handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        await source.ReadAsync(0, buffer, deadline.Token);
        Assert.Equal(data[..4096], buffer);
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task SilentConnectionIsDroppedLongBeforeTheTimeout()
    {
        const long length = 200L * MiB;
        await using var host = new PkgLinkServer(Sample(), length);
        var pkg = await PkgProbe.ReadLinkAsync(host.Link);
        await using var server = new PkgStreamServer();
        using var served = server.Serve(pkg, Local);
        host.Rate = 20_000_000;
        var calls = 0;
        // Kết nối thứ ba không bao giờ đưa byte nào.
        host.Answer = _ => Interlocked.Increment(ref calls) == 3 ? new(StallMs: 120_000) : new();
        var watch = Stopwatch.StartNew();
        await PullLikeConsoleAsync(served.Url, length);
        output.WriteLine($"{watch.Elapsed.TotalSeconds:F1} giây, {calls} yêu cầu.");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task BigFileUsesDiskNotMemoryAndLeavesNothingBehind()
    {
        const long size = (64L << 30) + 137;
        var folder = Directory.CreateTempSubdirectory("psvh-link-");
        var chosen = PkgSpool.Folder;
        PkgSpool.Folder = () => folder.FullName;
        try
        {
            await using var host = new PkgLinkServer(Sample(), size);
            var pkg = await PkgProbe.ReadLinkAsync(host.Link);
            host.Requests.Clear();
            await using (var server = new PkgStreamServer())
            {
                using var a = server.Serve(pkg, Local);
                using var b = server.Serve(pkg, Local);
                await DrainAsync(a.Url, 0, Edge);
                await DrainAsync(a.Url, size - Edge, Edge);
                var before = GC.GetTotalMemory(true);
                long peak = 0;
                for (var total = 0; total < 768; total += 32)
                {
                    var start = (long)(total + 1) * MiB;
                    await Task.WhenAll(DrainAsync(a.Url, start, 16 * MiB), DrainAsync(b.Url, start + (32L << 30), 16 * MiB));
                    peak = Math.Max(peak, GC.GetTotalMemory(false) - before);
                }

                output.WriteLine($"Nguồn thưa 64 GiB, đã truyền 1,5 GiB qua hai phiên, RAM .NET tăng nhiều nhất {peak / (double)MiB:F0} MiB.");
                Assert.InRange(peak, 0, 160L * MiB);
                await DrainAsync(a.Url, 0, Edge);
                await DrainAsync(a.Url, size - Edge, Edge);
                Assert.Single(host.Requests, r => r.Start == 0);
                Assert.Single(host.Requests, r => r.Start == size - Edge);
            }

            Assert.Empty(folder.GetFileSystemInfos());
        }
        finally
        {
            PkgSpool.Folder = chosen;
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SpoolReturnsWhatWasWrittenAndFallsBackFromABadFolder()
    {
        var chosen = PkgSpool.Folder;
        // Một tệp chứ không phải thư mục: không tạo được gì ở đó.
        var file = Path.GetTempFileName();
        PkgSpool.Folder = () => file;
        try
        {
            using var spool = PkgSpool.Open(3L << 30);
            var data = new byte[PkgSpool.SlotSize];
            Random.Shared.NextBytes(data);
            var (first, second) = (spool.Take(), spool.Take());
            Assert.NotEqual(first, second);
            await spool.WriteAsync(second, data, default);
            await spool.WriteAsync(first, new byte[PkgSpool.SlotSize], default);
            var back = new byte[1000];
            await spool.ReadAsync(second, 5000, back, default);
            Assert.True(back.AsSpan().SequenceEqual(data.AsSpan(5000, 1000)));
        }
        finally
        {
            PkgSpool.Folder = chosen;
            File.Delete(file);
        }
    }
}
