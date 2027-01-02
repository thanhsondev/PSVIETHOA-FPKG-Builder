using System.Net;
using System.Security.Cryptography;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Ps5;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Đăng nhập PSN giả: tệp phiên lấy từ mạng phải đúng từng byte, và cả đường đi từ ứng dụng tới helper. Việc ghi trên PS5 có bài riêng (host/test_signin.py).</summary>
public sealed class SignInTests : IDisposable
{
    private const uint First = 0x1a2b3c4d;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "psvh-signin-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    /// <summary>Cùng hình dạng với tệp thật; nội dung bịa ra, vì tệp thật không có giấy phép nên không nằm trong kho.</summary>
    private static byte[] Session()
    {
        var data = new byte[1200];
        data[0] = data[0x488] = 1;
        "0123456789ABCDEF0123456789ABCDEF"u8.CopyTo(data.AsSpan(0x490));
        return data;
    }

    private ConsoleSignIn Create(Web web) => new(_folder, web) { ExpectedSha256 = Convert.ToHexString(SHA256.HashData(Session())) };

    [Fact]
    public async Task Session_IsDownloadedOnce()
    {
        var web = new Web(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Session()) });
        Assert.Equal(Session(), await Create(web).SessionAsync());
        Assert.Equal(Session(), await Create(web).SessionAsync());
        Assert.Equal([ConsoleSignIn.SessionUrl], web.Asked);

        // Bản giữ trên máy bị hỏng thì không dùng, tải lại.
        await File.WriteAllBytesAsync(Directory.GetFiles(_folder).Single(), [1, 2, 3]);
        Assert.Equal(Session(), await Create(web).SessionAsync());
        Assert.Equal(2, web.Asked.Count);
    }

    [Fact]
    public async Task Session_ThatIsNotTheCheckedOne_IsNeverUsed()
    {
        var other = Session();
        other[0x44] ^= 1;
        var refused = await Assert.ThrowsAsync<IOException>(() => Create(new Web(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(other) })).SessionAsync());
        Assert.Equal(Loc.T("SignIn.WrongFile"), refused.Message);
        var missing = await Assert.ThrowsAsync<IOException>(() => Create(new Web(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).SessionAsync());
        Assert.Equal(Loc.F("SignIn.NoFile", "HTTP 404"), missing.Message);
        Assert.False(Directory.Exists(_folder));
    }

    /// <summary>Đăng nhập, thấy chờ khởi động lại, hoàn tác: tệp phiên tới PS5 nguyên vẹn và không còn sót trong inbox.</summary>
    [Fact]
    public async Task SignIn_ThenUndo()
    {
        await using var sim = await HelperSimulator.Start(root =>
        {
            var registry = Directory.CreateDirectory(Path.Combine(root, "sim", "reg")).FullName;
            Directory.CreateDirectory(Path.Combine(root, "user", "home", "1a2b3c4d"));
            Directory.CreateDirectory(Path.Combine(root, "system_data", "priv", "home", "1a2b3c4d"));
            foreach (var key in Keys)
            {
                File.WriteAllText(Path.Combine(registry, key.ToString()), key is 125874183 ? "np" : string.Empty);
            }
        }, new Dictionary<string, string> { ["PSVH_SESSION_HASH"] = Convert.ToHexStringLower(SHA256.HashData(Session())) });
        if (sim == null)
        {
            return;
        }

        var client = sim.Client;
        Assert.Equal(new SignInStatus(First, SignInState.None), await client.SignInStatusAsync(First));
        var signIn = Create(new Web(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Session()) }));
        Assert.Equal(new SignInStatus(First, SignInState.NeedsRestart, HasBackup: true), await signIn.SignInAsync(sim.Link, First));
        var auth = Path.Combine(sim.Root, "system_data", "priv", "home", "1a2b3c4d", "np", "auth.dat");
        Assert.Equal(Session(), await File.ReadAllBytesAsync(auth));
        Assert.Empty(Directory.GetFiles(Path.Combine(sim.Root, "data", "psviethoa", "helper", "inbox"), "signin-*"));
        Assert.Equal("PSVIETHOA", await File.ReadAllTextAsync(Path.Combine(sim.Root, "sim", "reg", "125874188")));

        Assert.Equal(new SignInStatus(First, SignInState.None), await client.UndoSignInAsync(First));
        Assert.False(File.Exists(auth));
        var nothing = await Assert.ThrowsAsync<HelperException>(() => client.UndoSignInAsync(First));
        Assert.Equal(("signin_no_backup", Loc.T("Ps5.Error.signin_no_backup")), (nothing.Code, nothing.Message));
    }

    private static readonly int[] Keys =
    [
        125830656, 125874188, 125874183, 125874190, 125874191, 125874192, 125874189, 125874193, 125874195, 125830144, 125831424, 125831168, 125832960, 125874194, 125874185, 125874186,
        125830912, 125831936, 125832704, 125882625, 125854723, 125833216,
    ];

    /// <summary>Mọi lý do helper có thể từ chối đều có câu riêng ở cả mười thứ tiếng, không hiện mã lỗi trần.</summary>
    [Theory]
    [InlineData("signin_no_account")]
    [InlineData("signin_already")]
    [InlineData("signin_file")]
    [InlineData("signin_backup")]
    [InlineData("signin_failed")]
    [InlineData("signin_partly")]
    [InlineData("signin_no_backup")]
    public void EveryRefusal_HasItsOwnText(string code) => Assert.NotEqual("Ps5.Error." + code, Loc.T("Ps5.Error." + code));

    private sealed class Web(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(answer(request));
        }
    }
}
