using System.Net.Http.Headers;
using System.Security.Cryptography;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>PS5 đang coi một người dùng là gì đối với PSN.</summary>
public enum SignInState
{
    /// <summary>Chưa đăng nhập.</summary>
    None,

    /// <summary>Đã ghi (hoặc vừa trả lại), PS5 dùng tới sau khi khởi động lại.</summary>
    NeedsRestart,

    /// <summary>Đang đăng nhập giả.</summary>
    Fake,

    /// <summary>Đăng nhập PSN thật: không bao giờ đụng tới.</summary>
    Real,

    /// <summary>Đã khởi động lại mà PS5 không giữ lượt đăng nhập.</summary>
    Lost,

    /// <summary>PS5 chưa cho trả lại hết: khởi động lại rồi hoàn tác lần nữa.</summary>
    Partly,
}

/// <param name="HasBackup">Helper giữ bản sao của mọi thứ đã đổi: hoàn tác được.</param>
/// <param name="IsUndone">Chờ khởi động lại vì vừa hoàn tác, không phải vì vừa đăng nhập.</param>
/// <param name="HasRealAccount">Máy còn giữ tài khoản PSN thật của người này, đã đăng xuất. Đăng nhập giả thay thông tin của nó cho tới khi hoàn tác.</param>
public sealed record SignInStatus(uint UserId, SignInState State, bool HasBackup = false, bool IsUndone = false, bool HasRealAccount = false)
{
    internal static SignInStatus Parse(HelperReply r) => new((uint)r.Hex("uid"), r.Text("state") switch
    {
        "restart" => SignInState.NeedsRestart,
        "on" => SignInState.Fake,
        "real" => SignInState.Real,
        "lost" => SignInState.Lost,
        "partly" => SignInState.Partly,
        _ => SignInState.None,
    }, r.Number("backup") != 0, r.Number("undone") != 0, r.Number("linked") != 0);
}

/// <summary>
/// Đăng nhập PSN giả cho một người dùng. Helper làm mọi việc trên PS5; ở đây chỉ lo một thứ nó không tự tạo được: tệp phiên đăng nhập 1200 byte có chữ ký. Tệp đó là của np-fake-signin (earthonion), dự án
/// không ghi giấy phép nên không đóng kèm: lấy thẳng từ kho của tác giả khi người dùng bấm, ở đúng một commit và phải khớp mã băm, rồi giữ lại để lần sau không cần mạng.
/// </summary>
/// <remarks>Không dùng ELF phát hành của dự án đó: tệp phiên trong bản 1.5 trên GitHub được ký bằng khoá trống nên PS5 báo xong mà không nhận.</remarks>
public sealed class ConsoleSignIn(string folder, HttpMessageHandler? http = null)
{
    public const string SessionUrl = "https://raw.githubusercontent.com/earthonion/np-fake-signin/dcc8b68d4735c53915096ddcc3aa1caded6039cb/template/auth.dat";
    public const string SessionSha256 = "7C31D24AF6AA7682325C091087FE78DB75F1DEBED2FD15494A872E33B4B73CA8";
    private const int SessionSize = 1200;

    private string Kept => Path.Combine(folder, "psn-session.dat");

    /// <summary>Bài kiểm tra dùng một tệp bịa ra, vì tệp thật không nằm trong kho.</summary>
    internal string ExpectedSha256 { get; init; } = SessionSha256;

    public async Task<SignInStatus> SignInAsync(ConsoleLink link, uint userId, CancellationToken ct = default)
    {
        var session = await SessionAsync(ct).ConfigureAwait(false);
        var inbox = HelperFtp.InboxDir + "/signin-" + Guid.NewGuid().ToString("N");
        using (var ftp = await HelperFtp.ConnectAsync(link, disableSelf: false, ct).ConfigureAwait(false))
        {
            await HelperFtp.EnsureDirectoryAsync(ftp, HelperFtp.InboxDir, null, ct).ConfigureAwait(false);
            await ftp.WriteAllBytesAsync(inbox, session, ct).ConfigureAwait(false);
        }

        return await link.Client.SignInAsync(userId, inbox, ct).ConfigureAwait(false);
    }

    internal async Task<byte[]> SessionAsync(CancellationToken ct = default)
    {
        try
        {
            if (File.Exists(Kept) && await File.ReadAllBytesAsync(Kept, ct).ConfigureAwait(false) is var kept && IsRight(kept))
            {
                return kept;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Không đọc được bản đã giữ thì tải lại.
        }

        byte[] fresh;
        try
        {
            using var web = http is null ? new HttpClient() : new HttpClient(http, disposeHandler: false);
            web.Timeout = TimeSpan.FromSeconds(30);
            web.MaxResponseContentBufferSize = 64 * 1024;
            web.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PSVIETHOA-FPKG-Builder", "4"));
            fresh = await web.GetByteArrayAsync(SessionUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new IOException(Loc.F("SignIn.NoFile", ex is HttpRequestException { StatusCode: { } code } ? "HTTP " + (int)code : ex.Message), ex);
        }

        if (!IsRight(fresh))
        {
            throw new IOException(Loc.T("SignIn.WrongFile"));
        }

        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Kept, fresh, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Chỉ để lần sau khỏi tải.
        }

        return fresh;
    }

    private bool IsRight(byte[] data) => data.Length == SessionSize && Convert.ToHexString(SHA256.HashData(data)) == ExpectedSha256;
}
