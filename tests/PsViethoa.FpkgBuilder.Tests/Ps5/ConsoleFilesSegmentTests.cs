using System.Net;
using System.Net.Sockets;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Tệp từ 64 MB trở lên được tải bằng nhiều kết nối: nội dung phải đúng từng byte dù mạng cắt giữa chừng, và không để lại tệp tạm.</summary>
public sealed class ConsoleFilesSegmentTests
{
    private const int Size = 150 * 1024 * 1024 + 12_345;

    [Fact]
    public async Task LargeFile_SurvivesDroppedConnections()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var data = CreateFile(sim, "/data/big/game.exfat");
        using var network = new CuttingProxy(sim.ControlPort, cuts: 5, after: 7 * 1024 * 1024);
        var files = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: network.Port));
        var folder = sim.CreateLocalDir("segments");
        FileJobProgress? last = null;
        var result = await files.DownloadAsync([(await files.StatAsync("/data/big/game.exfat"))!], folder, ConflictChoice.Replace, new Watcher(p => last = p), CancellationToken.None);
        Assert.Empty(result.Failed);
        Assert.Equal((1, Size), (result.Files, result.Bytes));
        Assert.Equal(0, network.CutsLeft);
        Assert.True(Same(data, Path.Combine(folder, "game.exfat")));
        Assert.Equal(Size, last!.Bytes);
        Assert.Single(Directory.GetFiles(folder));
    }

    /// <summary>Tệp đổi cỡ giữa lúc liệt kê và lúc tải: tải lại bản hiện có, tiến độ không vượt quá tổng.</summary>
    [Fact]
    public async Task LargeFile_ChangedSinceListing_IsReadAgain()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        var data = CreateFile(sim, "/data/big/log.bin");
        var files = new ConsoleFiles(sim.Link);
        var stale = (await files.StatAsync("/data/big/log.bin"))! with { Size = Size - 40_000_000 };
        var folder = sim.CreateLocalDir("changed");
        var result = await files.DownloadAsync([stale], folder, ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Empty(result.Failed);
        Assert.Equal((1, Size), (result.Files, result.Bytes));
        Assert.True(Same(data, Path.Combine(folder, "log.bin")));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task LargeFile_Gone_IsOneProblemAndLeavesNothing()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        CreateFile(sim, "/data/big/gone.bin");
        var files = new ConsoleFiles(sim.Link);
        var entry = (await files.StatAsync("/data/big/gone.bin"))!;
        File.Delete(sim.HostPath("/data/big/gone.bin"));
        var folder = sim.CreateLocalDir("gone");
        var result = await files.DownloadAsync([entry], folder, ConflictChoice.Replace, null, CancellationToken.None);
        Assert.Equal(0, result.Files);
        Assert.Equal("/data/big/gone.bin", Assert.Single(result.Failed).Item);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task LargeFile_Cancelled_LeavesNothing()
    {
        using var sim = await ConsoleFilesSimulator.TryStartAsync();
        if (sim is null)
        {
            return;
        }

        CreateFile(sim, "/data/big/stop.bin");
        using var network = new CuttingProxy(sim.ControlPort, cuts: 0, after: long.MaxValue, pauseMs: 15);
        var files = new ConsoleFiles(new ConsoleLink("127.0.0.1", controlPort: network.Port));
        var folder = sim.CreateLocalDir("stop");
        using var stop = new CancellationTokenSource();
        var entry = (await files.StatAsync("/data/big/stop.bin"))!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            files.DownloadAsync([entry], folder, ConflictChoice.Replace, new Watcher(p => { if (p.Bytes > 0) { stop.Cancel(); } }), stop.Token));
        Assert.Empty(Directory.GetFiles(folder));
    }

    private static bool Same(byte[] expected, string path) => expected.AsSpan().SequenceEqual(File.ReadAllBytes(path));

    private static byte[] CreateFile(ConsoleFilesSimulator sim, string path)
    {
        var data = new byte[Size];
        new Random(path.Length).NextBytes(data);
        Directory.CreateDirectory(Path.GetDirectoryName(sim.HostPath(path))!);
        File.WriteAllBytes(sim.HostPath(path), data);
        return data;
    }

    private sealed class Watcher(Action<FileJobProgress> action) : IProgress<FileJobProgress>
    {
        public void Report(FileJobProgress value) => action(value);
    }

    /// <summary>Chuyển tiếp tới helper giả; vài kết nối đầu bị cắt sau một số byte, như Wi-Fi chập chờn.</summary>
    private sealed class CuttingProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _cuts;

        public CuttingProxy(int target, int cuts, long after, int pauseMs = 0)
        {
            _cuts = cuts;
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = ForwardAsync(client, target, after, pauseMs);
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int CutsLeft => Math.Max(0, Volatile.Read(ref _cuts));

        private async Task ForwardAsync(TcpClient client, int target, long after, int pauseMs)
        {
            using (client)
            using (var helper = new TcpClient())
            {
                try
                {
                    await helper.ConnectAsync(IPAddress.Loopback, target, _stop.Token);
                    var up = client.GetStream().CopyToAsync(helper.GetStream(), _stop.Token);
                    var buffer = new byte[256 * 1024];
                    long sent = 0;
                    int read;
                    while ((read = await helper.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
                    {
                        await client.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                        sent += read;
                        if (pauseMs > 0)
                        {
                            await Task.Delay(pauseMs, _stop.Token);
                        }

                        if (sent > after && Interlocked.Decrement(ref _cuts) >= 0)
                        {
                            client.LingerState = new LingerOption(true, 0);
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
