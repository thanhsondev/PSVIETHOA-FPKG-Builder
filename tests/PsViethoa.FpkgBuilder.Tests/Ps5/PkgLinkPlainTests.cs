using System.Runtime.CompilerServices;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Tải link như trình duyệt, cách mặc định: kho tệp đếm số yêu cầu và số kết nối, nên cả hai phải thật ít mà dữ liệu vẫn đủ và đúng.</summary>
public class PkgLinkPlainTests
{
    /// <summary>Các bài khác về link thử cách tự chọn số kết nối; bài ở đây đặt số luồng như người dùng.</summary>
    [ModuleInitializer]
    internal static void OthersChooseTheirOwnConnections() => LinkDownloads.Connections = 0;

    [Fact]
    public async Task OneConnectionAndFewRequestsCarryTheWholeFile()
    {
        var data = new byte[48 << 20];
        new Random(5).NextBytes(data);
        await using var host = new PkgLinkServer(data) { Rate = 60 << 20, FirstByteMs = 40 };
        using var http = new PkgLinkHttp(host.Link, connections: 1) { AnyFile = true };
        await http.ReadAsync(0, new byte[4096], CancellationToken.None);
        using var pipe = new PkgLinkCache(http, data.Length);
        long at = 0;
        await foreach (var part in pipe.StreamAsync(0, CancellationToken.None))
        {
            Assert.True(part.Span.SequenceEqual(data.AsSpan((int)at, part.Length)), "at " + at);
            at += part.Length;
        }

        Assert.Equal(data.Length, at);
        Assert.InRange(host.Peak, 1, 3);
        // Dò tệp, đầu, cuối, và phần giữa: tệp nhỏ dùng tệp đệm nhỏ nên chia làm vài khúc.
        Assert.True(host.Requests.Count <= 7, string.Join(" ", host.Requests.Select(request => $"{request.Start}-{request.Last}")));
    }

    /// <summary>Máy chủ chặn khi quá hai kết nối: cách mặc định không bao giờ chạm tới mức đó.</summary>
    [Fact]
    public async Task HostThatAllowsTwoConnectionsNeverRefuses()
    {
        var data = new byte[24 << 20];
        new Random(6).NextBytes(data);
        await using var host = new PkgLinkServer(data) { Rate = 60 << 20, FirstByteMs = 30, Most = (3, new PkgLinkServer.Reply(429)) };
        using var http = new PkgLinkHttp(host.Link, connections: 1) { AnyFile = true };
        await http.ReadAsync(0, new byte[4096], CancellationToken.None);
        using var pipe = new PkgLinkCache(http, data.Length);
        long at = 0;
        await foreach (var part in pipe.StreamAsync(0, CancellationToken.None))
        {
            at += part.Length;
        }

        Assert.Equal(data.Length, at);
        Assert.Contains("0 refused", http.Report);
    }

    /// <summary>Người dùng đặt bốn luồng: đúng chừng ấy kết nối (thêm một lúc giao ca và một cho đoạn PS5 đang đợi), và nhanh hơn hẳn một luồng.</summary>
    [Fact]
    public async Task UserChoosesHowManyConnectionsFlow()
    {
        var data = new byte[96 << 20];
        new Random(7).NextBytes(data);
        await using var host = new PkgLinkServer(data) { Rate = 12 << 20, FirstByteMs = 30 };
        using var http = new PkgLinkHttp(host.Link, connections: 4) { AnyFile = true };
        await http.ReadAsync(0, new byte[4096], CancellationToken.None);
        using var pipe = new PkgLinkCache(http, data.Length);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long at = 0;
        await foreach (var part in pipe.StreamAsync(0, CancellationToken.None))
        {
            Assert.True(part.Span.SequenceEqual(data.AsSpan((int)at, part.Length)), "at " + at);
            at += part.Length;
        }

        Assert.Equal(data.Length, at);
        Assert.InRange(host.Peak, 3, 6);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5.5), clock.Elapsed.ToString());
    }
}
