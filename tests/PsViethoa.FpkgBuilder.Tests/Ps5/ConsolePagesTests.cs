using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Lệnh PAGE: đúng những gì gửi đi trên dây và đọc đúng câu trả lời.</summary>
public class ConsolePagesTests
{
    /// <summary>Trả lời từng kết nối một câu, ghi lại dòng đã nhận.</summary>
    private static async Task<(T Result, string[] Asked)> With<T>(Func<HelperClient, Task<T>> act, params string[] replies)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var asked = new ConcurrentQueue<string>();
        var serving = Task.Run(async () =>
        {
            foreach (var reply in replies)
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                asked.Enqueue(await reader.ReadLineAsync() ?? string.Empty);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"));
            }
        });
        var result = await act(new HelperClient("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port));
        await serving;
        return (result, [.. asked]);
    }

    [Fact]
    public async Task GetPage_ReadsEveryField()
    {
        var (page, asked) = await With(c => c.GetPageAsync(), "OK\tport=9144\tlan=1\taddress=http://192.168.1.20:9144/\ttile=1\ttile_state=shown\ttile_error=");

        Assert.Equal(["PAGE"], asked);
        Assert.Equal(new ConsolePage(9144, true, "http://192.168.1.20:9144/", true, "shown", string.Empty), page);
        Assert.False(page.IsChanging);
        Assert.Equal(string.Empty, page.Reason);
    }

    [Fact]
    public async Task SetPage_SendsOnlyWhatChanges()
    {
        var (page, asked) = await With(c => c.SetPageAsync(tile: true), "OK\tport=9144\tlan=0\taddress=\ttile=1\ttile_state=adding");
        Assert.Equal(["PAGE\ttile\ton"], asked);
        Assert.True(page.IsChanging);

        (page, asked) = await With(c => c.SetPageAsync(tile: false, lan: false), "OK\tport=9144\tlan=1\ttile=0\ttile_state=removing", "OK\tport=9144\tlan=0\ttile=0\ttile_state=removing");
        Assert.Equal(["PAGE\ttile\toff", "PAGE\tlan\toff"], asked);
        Assert.False(page.Lan);
    }

    [Theory]
    [InlineData("not_ready")]
    [InlineData("80990015")]
    [InlineData("0x80990015")]
    [InlineData("something_new")]
    public void Reason_SaysSomethingOnlyWhenFailed(string error)
    {
        var failed = new ConsolePage(9144, false, string.Empty, true, "failed", error);

        Assert.NotEqual(string.Empty, failed.Reason);
        Assert.DoesNotContain("Ps5.", failed.Reason);
        Assert.DoesNotContain("()", failed.Reason);
        Assert.Equal(string.Empty, (failed with { TileState = "shown" }).Reason);
    }
}
