using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Helper trong Payload Manager: tự chạy sau jailbreak mà không đổi gì khác trong danh sách của người dùng.</summary>
public sealed class PayloadManagerTests
{
    private const string Slot = "local/psviethoa-helper";

    // Danh sách kiểu của người dùng thật: mục từ kho, mục tải lên, quãng nghỉ.
    private static readonly string[] Users = ["repo/kstuff-ng@e8cce5d1", "!5000", "local/ftpsrv", "!1000", "local/elfldr", "!5000", "repo/shadowmountplus@e8cce5d1", "local/ps5upload"];

    private static CancellationToken Soon => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    [Fact]
    public async Task StartsAtBootAfterEverythingElseAndCanBeTakenOut()
    {
        await using var console = new FakeConsole(FakeLoader.Closed, manager: "0.6.3");
        console.Boot.AddRange(Users);
        console.Stored["local/ftpsrv"] = ("ftpsrv-ps5.elf", [1]);
        Assert.Equal(new ManagerHelper("0.6.3", null, false, true), await console.Manager.LookAsync(Soon));

        var on = await console.Manager.SetBootAsync(true, HelperPayload.Elf(), HelperPayload.Version, Soon);
        Assert.Equal(new ManagerHelper("0.6.3", HelperPayload.Version, true, true), on);
        Assert.Equal([.. Users, Slot], console.Boot);
        Assert.Equal(HelperPayload.Elf(), console.Stored[Slot].Bytes);
        Assert.Equal($"psviethoa-helper-{HelperPayload.Version}.elf", console.Stored[Slot].File);

        // Bật lần nữa chỉ thay bản lưu, không thêm dòng thứ hai.
        await console.Manager.SetBootAsync(true, HelperPayload.Elf(), "9.9.9", Soon);
        Assert.Equal([.. Users, Slot], console.Boot);
        Assert.Equal("9.9.9", (await console.Manager.LookAsync(Soon))?.Stored);

        Assert.Equal(new ManagerHelper("0.6.3", null, false, true), await console.Manager.SetBootAsync(false, HelperPayload.Elf(), HelperPayload.Version, Soon));
        Assert.Equal(Users, console.Boot);
        Assert.Equal(["local/ftpsrv"], console.Stored.Keys);
    }

    [Theory]
    [InlineData("local/elfldr", "local/elfldr,!5000," + Slot)]
    [InlineData("local/elfldr,!3000", "local/elfldr,!3000," + Slot)]
    [InlineData("local/ftpsrv", "local/ftpsrv," + Slot)]
    [InlineData("", Slot)]
    public void PausesOnlyRightAfterTheLoader(string list, string wanted) =>
        Assert.Equal(wanted, string.Join(',', PayloadManager.WithHelper(list.Split(',', StringSplitOptions.RemoveEmptyEntries))));

    [Theory]
    [InlineData("psviethoa-helper-3.5.0-test8.elf", "3.5.0-test8")]
    [InlineData("PSVIETHOA-HELPER_v3.5.0.elf", "3.5.0")]
    [InlineData("psviethoa-helper-once-3.5.0.elf", "3.5.0")]
    [InlineData("psviethoa-helper.elf", "")]
    [InlineData("ps5upload-14.0.15.elf", "")]
    public void ReadsTheVersionFromTheStoredName(string file, string version) => Assert.Equal(version, PayloadManager.VersionIn(file));

    [Fact]
    public async Task ListThatWasNotSavedIsReported()
    {
        await using var console = new FakeConsole(FakeLoader.Closed, manager: "0.6.3") { ManagerForgetsList = true };
        await Assert.ThrowsAsync<IOException>(() => console.Manager.SetBootAsync(true, HelperPayload.Elf(), HelperPayload.Version, Soon));
        Assert.False((await console.Manager.LookAsync(Soon))?.StartsAtBoot);
    }

    [Fact]
    public async Task AnotherServiceOnThePortIsNotPayloadManager()
    {
        await using var console = new FakeConsole(FakeLoader.Closed, manager: "<html>router</html>");
        Assert.Null(await console.Manager.LookAsync(Soon));
        await using var nothing = new FakeConsole(FakeLoader.Closed);
        Assert.Null(await nothing.Manager.LookAsync(Soon));
    }
}
