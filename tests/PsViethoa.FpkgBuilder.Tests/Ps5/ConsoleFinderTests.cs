using System.Net;
using System.Net.Sockets;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Tìm PS5 trong mạng: đọc câu trả lời, hỏi lại khi gói rơi, và không bao giờ nhận nhầm máy khác.</summary>
public sealed class ConsoleFinderTests
{
    private const string Awake = "HTTP/1.1 200 Ok\nhost-id:0123456789AB\nhost-type:PS5\nhost-name:PS5-054\nhost-request-port:997\ndevice-discovery-protocol-version:00030010\nsystem-version:10200006\n";

    [Fact]
    public void ReadsAnAnswer()
    {
        var console = ConsoleFinder.Parse(Encoding.UTF8.GetBytes(Awake), IPAddress.Parse("192.168.1.20"));
        Assert.Equal(("192.168.1.20", "PS5-054", "10.20", true), (console!.Host, console.Name, console.Firmware, console.IsAwake));
        Assert.Equal(16, console.Id.Length);
        Assert.DoesNotContain("0123456789ab", console.Id, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TellsRestModeFromAwake()
    {
        var resting = ConsoleFinder.Parse(Encoding.UTF8.GetBytes(Awake.Replace("200 Ok", "620 Server Standby", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal)), IPAddress.Loopback);
        Assert.False(resting!.IsAwake);
        Assert.Equal(ConsoleFinder.Parse(Encoding.UTF8.GetBytes(Awake), IPAddress.Loopback)!.Id, resting.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SRCH * HTTP/1.1\ndevice-discovery-protocol-version:00030010\n")]
    [InlineData("HTTP/1.1 200 Ok\nhost-type:PS4\nhost-name:Cũ\n")]
    [InlineData("HTTP/1.1 200 Ok\nServer: tivi\n")]
    public void IgnoresEverythingElse(string text) => Assert.Null(ConsoleFinder.Parse(Encoding.UTF8.GetBytes(text), IPAddress.Loopback));

    [Fact]
    public void CleansTheName()
    {
        var bare = ConsoleFinder.Parse(Encoding.UTF8.GetBytes("HTTP/1.1 200 Ok\nhost-type:PS5\nhost-name:\u0007 \u001b\nsystem-version:abc\n"), IPAddress.Loopback);
        Assert.Equal(("PS5", string.Empty, string.Empty), (bare!.Name, bare.Id, bare.Firmware));
        Assert.Equal(40, ConsoleFinder.Parse(Encoding.UTF8.GetBytes("HTTP/1.1 200 Ok\nhost-type:PS5\nhost-name:" + new string('x', 400) + "\n"), IPAddress.Loopback)!.Name.Length);
    }

    [Theory]
    [InlineData("192.168.50.40", 24, "192.168.50.255")]
    [InlineData("10.1.2.3", 20, "10.1.15.255")]
    [InlineData("172.16.5.9", 30, "172.16.5.11")]
    [InlineData("100.72.1.1", 32, null)]
    public void KnowsTheBroadcastAddress(string address, int prefix, string? expected) => Assert.Equal(expected, ConsoleFinder.Broadcast(IPAddress.Parse(address), prefix)?.ToString());

    [Fact]
    public async Task AsksAgainWhenTheFirstQuestionIsLostAndListsEachConsoleOnce()
    {
        using var console = new Responder(answerFrom: 2, copies: 3);
        var seen = new List<string>();
        var search = await ConsoleFinder.AskAsync([(IPAddress.Loopback, console.EndPoint)], TimeSpan.FromSeconds(1.2), untilFirst: false, c => { lock (seen) { seen.Add(c.Name); } }, default);
        var found = Assert.Single(search.Consoles);
        Assert.Equal("PS5-054", found.Name);
        Assert.Equal(["PS5-054"], seen);
        Assert.False(search.IsBlocked);
        Assert.True(console.Questions >= 2);
        Assert.StartsWith("SRCH * HTTP/1.1\n", console.LastQuestion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopsAtTheFirstAnswerWhenOneConsoleIsAsked()
    {
        using var console = new Responder(answerFrom: 1, copies: 1);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var search = await ConsoleFinder.AskAsync([(IPAddress.Loopback, console.EndPoint)], TimeSpan.FromSeconds(8), untilFirst: true, null, default);
        Assert.Single(search.Consoles);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task FindsNothingQuietlyAndCanBeCancelled()
    {
        using var silent = new Responder(answerFrom: int.MaxValue, copies: 0);
        Assert.Empty((await ConsoleFinder.AskAsync([(IPAddress.Loopback, silent.EndPoint)], TimeSpan.FromMilliseconds(400), untilFirst: false, null, default)).Consoles);
        using var stop = new CancellationTokenSource(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConsoleFinder.AskAsync([(IPAddress.Loopback, silent.EndPoint)], TimeSpan.FromSeconds(20), untilFirst: false, null, stop.Token));
    }

    /// <summary>PS5 giả trên máy này: chỉ trả lời từ câu hỏi thứ n.</summary>
    private sealed class Responder : IDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));

        public Responder(int answerFrom, int copies) => _ = RunAsync(answerFrom, copies);

        public IPEndPoint EndPoint => (IPEndPoint)_socket.Client.LocalEndPoint!;

        public int Questions { get; private set; }

        public string LastQuestion { get; private set; } = string.Empty;

        private async Task RunAsync(int answerFrom, int copies)
        {
            try
            {
                while (true)
                {
                    var asked = await _socket.ReceiveAsync();
                    LastQuestion = Encoding.ASCII.GetString(asked.Buffer);
                    if (++Questions >= answerFrom)
                    {
                        for (var i = 0; i < copies; i++)
                        {
                            await _socket.SendAsync(Encoding.UTF8.GetBytes(Awake), asked.RemoteEndPoint);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        public void Dispose() => _socket.Dispose();
    }
}
