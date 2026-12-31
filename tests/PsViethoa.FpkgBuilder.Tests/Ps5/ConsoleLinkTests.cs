using System.Diagnostics;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Nối tới PS5: không bao giờ để máy mất helper đang chạy, không bao giờ đợi mãi một loader đứng, và nói đúng chuyện gì đang xảy ra.</summary>
public sealed class ConsoleLinkTests
{
    private const string Old = "0.9.0";

    private static CancellationToken Soon => new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token;

    [Fact]
    public async Task ConsoleWithoutHelperIsNotOffline()
    {
        // Windows mất khoảng 2 giây mới báo một cổng đóng; test7 đợi đúng 2 giây nên coi máy đang bật là không trả lời và không bao giờ gửi helper.
        await using var console = new FakeConsole(FakeLoader.Working);
        Assert.Equal(ConsoleState.NoHelper, (await console.Link.ProbeAsync(Soon)).State);
        Assert.Equal(0, console.Connections);
        Assert.Equal(HelperPayload.Version, (await console.Link.EnsureAsync(ct: Soon)).Version);
        Assert.Equal(["run " + HelperPayload.Version], console.Story);
    }

    [Fact]
    public async Task OldHelperStopsOnlyWhenTheNewOneIsNearlyThere()
    {
        await using var console = new FakeConsole(FakeLoader.Working) { ExitTakes = TimeSpan.FromSeconds(1) }.StartHelper(Old);
        var stages = new List<LinkStage>();
        var hello = await console.Link.EnsureAsync(new Immediate<LinkStage>(stages.Add), Soon);
        Assert.Equal((HelperPayload.Version, HelperPayload.Build), (hello.Version, hello.Build));
        Assert.True(console.ReadBeforeStop > HelperPayload.Elf().Length / 2, $"loader mới đọc {console.ReadBeforeStop}");
        // Bản mới chỉ được chạy khi tiến trình cũ đã thoát hẳn (FakeConsole.Load kiểm tra), không phải khi cổng điều khiển vừa đóng.
        Assert.Equal(["run " + Old, "stop", "gone", "run " + HelperPayload.Version], console.Story);
        Assert.Equal([LinkStage.Checking, LinkStage.Sending, LinkStage.StoppingOld, LinkStage.Waiting, LinkStage.Ready], stages);
        Assert.Null(console.Link.UpdateProblem);
        Assert.Equal(1, console.Connections);
    }

    [Theory]
    [InlineData((int)FakeLoader.Stuck, (int)LoaderProblem.Stuck)]
    [InlineData((int)FakeLoader.Closed, (int)LoaderProblem.Closed)]
    public async Task OldHelperKeepsWorkingWhenItCannotBeReplaced(int loader, int problem)
    {
        await using var console = new FakeConsole((FakeLoader)loader, manager: "0.6.3").StartHelper(Old);
        var hello = await console.Link.EnsureAsync(ct: Soon);
        Assert.Equal(Old, hello.Version);
        Assert.Equal((LoaderProblem)problem, Assert.IsType<LoaderException>(console.Link.UpdateProblem).Problem);
        // Các lần dùng sau không gửi lại từ đầu, và máy vẫn được coi là đang nối.
        var watch = Stopwatch.StartNew();
        Assert.Equal(Old, (await console.Link.EnsureAsync(ct: Soon)).Version);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(ConsoleState.Ready, (await console.Link.ProbeAsync(Soon)).State);
        // Không bao giờ thay một helper đang chạy qua Payload Manager.
        Assert.Equal(["run " + Old], console.Story);
        // Người dùng bấm gửi lại thì thử thật, và nói thật là không được.
        Assert.Equal((LoaderProblem)problem, (await Assert.ThrowsAsync<LoaderException>(() => console.Link.RestartAsync(ct: Soon))).Problem);
        Assert.Equal(Old, (await console.Link.ProbeAsync(Soon)).Hello?.Version);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("save_open")]
    public async Task BusyHelperIsNotInterrupted(string reason)
    {
        await using var console = new FakeConsole(FakeLoader.Working) { Busy = reason }.StartHelper(Old);
        Assert.Equal(Old, (await console.Link.EnsureAsync(ct: Soon)).Version);
        Assert.Equal(reason, Assert.IsType<HelperException>(console.Link.UpdateProblem).Code);
        await Until(() => console.Story.Contains("dropped"));
        Assert.Equal(["run " + Old, "dropped"], console.Story);
        console.Busy = null;
        Assert.Equal(HelperPayload.Version, (await console.Link.RestartAsync(ct: Soon)).Version);
        Assert.Null(console.Link.UpdateProblem);
    }

    [Fact]
    public async Task LoaderThatGaveUpWaitingGetsTheHelperAgain()
    {
        await using var console = new FakeConsole(FakeLoader.Impatient) { ExitTakes = TimeSpan.FromSeconds(2) }.StartHelper(Old);
        Assert.Equal(HelperPayload.Version, (await console.Link.EnsureAsync(ct: Soon)).Version);
        // Máy đang bận thì loader có thể bỏ cuộc hơn một lần; miễn là bản cũ dừng hẳn rồi bản mới mới chạy.
        Assert.Contains("dropped", console.Story);
        Assert.Equal(["run " + Old, "stop", "gone", "run " + HelperPayload.Version], console.Story.Where(step => step != "dropped"));
    }

    [Fact]
    public async Task HelperWithAnotherProtocolCannotBeKept()
    {
        await using var console = new FakeConsole(FakeLoader.Stuck).StartHelper(Old, protocol: 99);
        await Assert.ThrowsAsync<LoaderException>(() => console.Link.EnsureAsync(ct: Soon));
        Assert.Equal(["run " + Old], console.Story);
    }

    [Fact]
    public async Task StuckLoaderIsNamedQuickly()
    {
        await using var console = new FakeConsole(FakeLoader.Stuck);
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<LoaderException>(() => console.Link.EnsureAsync(ct: Soon));
        Assert.Equal(LoaderProblem.Stuck, ex.Problem);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), watch.Elapsed.ToString());
    }

    [Theory]
    [InlineData((int)FakeLoader.Closed)]
    [InlineData((int)FakeLoader.Stuck)]
    public async Task PayloadManagerTakesOverWhenTheLoaderDoesNot(int loader)
    {
        await using var console = new FakeConsole((FakeLoader)loader, manager: "0.6.3");
        console.Stored["local/kstuff"] = ("kstuff.elf", [1]);
        console.Boot.AddRange(["local/kstuff", "!5000"]);
        var stages = new List<LinkStage>();
        Assert.Equal(HelperPayload.Version, (await console.Link.EnsureAsync(new Immediate<LinkStage>(stages.Add), Soon)).Version);
        Assert.Equal([LinkStage.Checking, LinkStage.Sending, LinkStage.SendingByManager, LinkStage.Waiting, LinkStage.Ready], stages);
        // Bản gửi lên chỉ để chạy một lần: xoá đi, và không đụng tới thứ khác của người dùng.
        var once = $"psviethoa-helper-once-{HelperPayload.Version}.elf";
        Assert.Equal(["upload " + once, "launch local/psviethoa-helper-once", "run " + HelperPayload.Version, "delete local/psviethoa-helper-once"], console.Story);
        Assert.Equal(["local/kstuff"], console.Stored.Keys);
        Assert.Equal(["local/kstuff", "!5000"], console.Boot);
    }

    [Fact]
    public async Task BothWaysFailingSaysSoAndLeavesNothingBehind()
    {
        await using var console = new FakeConsole(FakeLoader.Closed, manager: "0.6.3") { ManagerFails = true };
        var ex = await Assert.ThrowsAsync<LoaderException>(() => console.Link.EnsureAsync(ct: Soon));
        Assert.Equal(LoaderProblem.Closed, ex.Problem);
        Assert.Contains("Payload Manager", ex.Message);
        Assert.Empty(console.Stored);
        Assert.Equal(string.Empty, console.Running);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
        {
            await Task.Delay(50);
        }
    }

    private sealed class Immediate<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
