using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Trang Setup Remote Play: cách viết mã tài khoản, câu trả lời của lệnh REMOTEPLAY và một lượt ghép trọn vẹn với chính mã nguồn của helper.</summary>
public class RemotePlayTests
{
    /// <summary>Số liệu lấy từ Python: base64.b64encode(id.to_bytes(8, 'little')), đúng đoạn mã mà Chiaki phát kèm để tìm "Account ID".</summary>
    [Theory]
    [InlineData(0x4f1c0a77d2e6b913UL, "E7nm0ncKHE8=", "4f1c0a77d2e6b913", "5700442738099927315")]
    [InlineData(0x549c1b9a70211211UL, "ERIhcJobnFQ=", "549c1b9a70211211", "6096778345672938001")]
    [InlineData(1UL, "AQAAAAAAAAA=", "0000000000000001", "1")]
    [InlineData(ulong.MaxValue, "//////////8=", "ffffffffffffffff", "18446744073709551615")]
    public void AccountId_IsWrittenTheWayTheAppsAskForIt(ulong id, string base64, string hex, string number)
    {
        var user = new ConsoleUser(1, "User1", id, true);
        Assert.Equal(base64, user.AccountBase64);
        Assert.Equal(hex, user.AccountHex);
        Assert.Equal(number, user.AccountNumber);
        Assert.Equal(BitConverter.GetBytes(id), Convert.FromBase64String(user.AccountBase64));
    }

    /// <summary>PXPlay hỏi mã dạng số và chỉ nhận 19 chữ số. Mã suy từ tên bằng công cụ khác có thể lớn hơn: bỏ bit cao nhất là vừa.</summary>
    [Theory]
    [InlineData(4474834823397313449, true, 4474834823397313449)] // mã mẫu trong tài liệu của PXPlay
    [InlineData(9223372036854775807, true, 9223372036854775807)]
    [InlineData(9223372036854775808, false, 1)]
    [InlineData(0x9f1c0a77d2e6b913, false, 0x1f1c0a77d2e6b913)]
    public void PxPlay_TakesNineteenDigits(ulong id, bool fits, ulong shorter)
    {
        Assert.Equal(fits, PsnAccount.FitsPxPlay(id));
        Assert.Equal(shorter, PsnAccount.Shorten(id));
        Assert.True(PsnAccount.FitsPxPlay(PsnAccount.Shorten(id)));
        Assert.InRange(PsnAccount.Number(PsnAccount.Shorten(id)).Length, 1, 19);
    }

    /// <summary>Người dùng kích hoạt bằng helper luôn có mã mà PXPlay nhận. Tên này mà không bỏ bit cao nhất thì ra 20 chữ số.</summary>
    [Fact]
    public async Task Activation_GivesAnIdThatFitsPxPlay()
    {
        await using var sim = await HelperSimulator.Start(root => Directory.CreateDirectory(Path.Combine(root, "user", "home", "2b3c4d5e")));
        if (sim != null)
        {
            Assert.Equal(0x6e13c0b520695e07UL, await sim.Client.SetAccountAsync(0x2b3c4d5e, null));
            Assert.True(PsnAccount.FitsPxPlay((await sim.Client.UsersAsync()).Single(user => user.Id == 0x2b3c4d5e).AccountId));
        }
    }

    [Theory]
    [InlineData("state=waiting\tpin=04071985\tleft=271", PairingState.Waiting, "04071985", 271, PairingProblem.None, "")]
    [InlineData("state=paired", PairingState.Paired, "", 0, PairingProblem.None, "")]
    [InlineData("state=failed\twhy=pin", PairingState.Failed, "", 0, PairingProblem.WrongPin, "")]
    [InlineData("state=failed\twhy=account", PairingState.Failed, "", 0, PairingProblem.WrongAccount, "")]
    [InlineData("state=failed\twhy=stopped", PairingState.Failed, "", 0, PairingProblem.Stopped, "")]
    [InlineData("state=failed\twhy=network", PairingState.Failed, "", 0, PairingProblem.Network, "")]
    [InlineData("state=failed\twhy=0x80fc1012", PairingState.Failed, "", 0, PairingProblem.Unclear, "0x80fc1012")]
    [InlineData("state=expired", PairingState.Expired, "", 0, PairingProblem.None, "")]
    [InlineData("state=idle", PairingState.Idle, "", 0, PairingProblem.None, "")]
    public void Reply_IsReadAtEveryStep(string step, PairingState state, string pin, int left, PairingProblem problem, string code)
    {
        var status = RemotePlayStatus.Parse(HelperReply.Parse("OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\tdevices=0\t" + step + "\n"));
        Assert.Equal(new RemotePlayStatus(true, true, 0x1a2b3c4d, 0x4f1c0a77d2e6b913, state, pin, TimeSpan.FromSeconds(left), problem, code), status);
        Assert.True(status.HasAccount);
    }

    [Theory]
    [InlineData("session=1", true)]
    [InlineData("session=0", false)]
    [InlineData("session=-1", false)]
    [InlineData("devices=0", false)]
    public void Session_IsOnlyClaimedWhenTheConsoleSaysSo(string field, bool expected) =>
        Assert.Equal(expected, RemotePlayStatus.Parse(HelperReply.Parse($"OK\tsupported=1\ton=1\tallowed=1\tuid=1a2b3c4d\taccount=4f1c0a77d2e6b913\t{field}\tstate=idle\n")).InSession);

    /// <summary>Từ firmware 10.00 máy hỏi riêng từng người dùng: máy bật mà người này chưa được phép thì vẫn là đang tắt. Không đọc được hay firmware cũ (-1) thì không coi là tắt.</summary>
    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(0, 1, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, -1, true)]
    [InlineData(-1, -1, true)]
    public void Switch_NeedsTheConsoleAndTheUser(int on, int allowed, bool expected) =>
        Assert.Equal(expected, RemotePlayStatus.Parse(HelperReply.Parse($"OK\tsupported=1\ton={on}\tallowed={allowed}\tuid=00000000\taccount=0000000000000000\tstate=idle\n")).IsOn);

    [Fact]
    public async Task Pairing_RunsThroughOnTheSimulatedConsole()
    {
        await using var sim = await HelperSimulator.Start(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "sim"));
            Directory.CreateDirectory(Path.Combine(root, "user", "home", "1a2b3c4d"));
        });
        if (sim == null)
        {
            return;
        }

        var client = sim.Client;
        var before = await client.RemotePlayAsync();
        Assert.Equal((true, false, PairingState.Idle), (before.IsSupported, before.IsOn, before.State));
        var off = await Assert.ThrowsAsync<HelperException>(() => client.RemotePlayAsync(RemotePlayCommand.NewPin));
        Assert.Equal(("remote_off", Loc.T("Ps5.Error.remote_off")), (off.Code, off.Message));

        Assert.True((await client.RemotePlayAsync(RemotePlayCommand.TurnOn)).IsOn);
        var waiting = await client.RemotePlayAsync(RemotePlayCommand.NewPin);
        Assert.Equal(PairingState.Waiting, waiting.State);
        Assert.Matches("^[0-9]{8}$", waiting.Pin);
        Assert.InRange(waiting.Left.TotalSeconds, 295, 300);
        // Thiết bị được ghép với người đang dùng máy: mã của chính người đó phải được đưa ra.
        Assert.Equal((await client.UsersAsync()).Single(user => user.IsForeground).AccountId, waiting.AccountId);

        var cancelled = await client.RemotePlayAsync(RemotePlayCommand.Cancel);
        Assert.Equal((PairingState.Idle, string.Empty), (cancelled.State, cancelled.Pin));

        await client.RemotePlayAsync(RemotePlayCommand.NewPin);
        await File.WriteAllTextAsync(Path.Combine(sim.Root, "sim", "remoteplay"), "2 0");
        var end = DateTime.UtcNow.AddSeconds(10);
        RemotePlayStatus after;
        while ((after = await client.RemotePlayAsync()).State == PairingState.Waiting && DateTime.UtcNow < end)
        {
            await Task.Delay(100);
        }

        Assert.Equal((PairingState.Paired, string.Empty), (after.State, after.Pin));
        Assert.False((await client.RemotePlayAsync(RemotePlayCommand.TurnOff)).IsOn);
    }

    /// <summary>Mọi lý do helper có thể từ chối đều có câu nói cho người dùng biết phải làm gì.</summary>
    [Theory]
    [InlineData("remote_off")]
    [InlineData("remote_no_account")]
    [InlineData("remote_in_use")]
    [InlineData("remote_pin")]
    [InlineData("remote_switch")]
    public void Refusal_HasItsOwnSentence(string code) => Assert.NotEqual(Loc.F("Ps5.Error.Other", code, "0x80fc0001"), new HelperException(code, "0x80fc0001").Message);
}
