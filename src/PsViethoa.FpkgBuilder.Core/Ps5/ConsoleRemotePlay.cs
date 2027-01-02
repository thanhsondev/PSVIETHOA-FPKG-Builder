using System.Buffers.Binary;
using System.Globalization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Việc nhờ máy làm với Remote Play (lệnh REMOTEPLAY của helper).</summary>
public enum RemotePlayCommand
{
    Read,
    NewPin,
    Cancel,
    TurnOn,
    TurnOff,
}

/// <summary>Lượt ghép một thiết bị đang ở bước nào.</summary>
public enum PairingState
{
    /// <summary>Không có mã PIN nào đang dùng được.</summary>
    Idle,

    /// <summary>Có mã PIN, đang chờ thiết bị gõ vào.</summary>
    Waiting,
    Paired,
    Failed,

    /// <summary>Hết năm phút mà không thiết bị nào dùng mã.</summary>
    Expired,
}

/// <summary>Vì sao lượt ghép hỏng.</summary>
public enum PairingProblem
{
    None,
    WrongPin,
    WrongAccount,

    /// <summary>Thiết bị ngắt hoặc im lặng giữa chừng.</summary>
    Network,

    /// <summary>Chính PS5 dừng lượt ghép.</summary>
    Stopped,

    /// <summary>Mã chưa biết nghĩa. Không nhất thiết là bị từ chối: trên firmware 10.20, sau mã 0x80fc1012 thiết bị vẫn kết nối được.</summary>
    Unclear,
}

/// <summary>Remote Play của máy và lượt ghép đang chạy.</summary>
/// <param name="IsOn">Máy bật Remote Play và (từ firmware 10.00) người dùng này được phép dùng. Không đọc được thì coi như bật: lệnh tạo mã sẽ nói rõ.</param>
/// <param name="UserId">Người dùng mà thiết bị sẽ được ghép với: người đang đăng nhập. 0 = không ai đang đăng nhập có mã tài khoản.</param>
/// <param name="Pin">Tám chữ số, rỗng khi không có mã nào dùng được.</param>
/// <param name="Code">Mã lỗi của Sony khi <paramref name="Problem"/> là <see cref="PairingProblem.Unclear"/>.</param>
public sealed record RemotePlayStatus(bool IsSupported, bool IsOn, uint UserId, ulong AccountId, PairingState State, string Pin, TimeSpan Left, PairingProblem Problem, string Code)
{
    /// <summary>Đang có thiết bị chơi từ xa. False cả khi chưa biết: helper chỉ hỏi được sau khi nó đã tạo một mã PIN.</summary>
    public bool InSession { get; init; }

    public bool HasAccount => AccountId != 0;

    internal static RemotePlayStatus Parse(HelperReply r)
    {
        var why = r.Text("why");
        return new RemotePlayStatus(
            r.Number("supported") != 0,
            r.Number("on") != 0 && r.Number("allowed") != 0,
            (uint)r.Hex("uid"),
            r.Hex("account"),
            r.Text("state") switch { "waiting" => PairingState.Waiting, "paired" => PairingState.Paired, "failed" => PairingState.Failed, "expired" => PairingState.Expired, _ => PairingState.Idle },
            r.Text("pin"),
            TimeSpan.FromSeconds(r.Number("left")),
            why switch { "" => PairingProblem.None, "pin" => PairingProblem.WrongPin, "account" => PairingProblem.WrongAccount, "network" => PairingProblem.Network, "stopped" => PairingProblem.Stopped, _ => PairingProblem.Unclear },
            why.StartsWith("0x", StringComparison.Ordinal) ? why : string.Empty)
        {
            InSession = r.Number("session") == 1,
        };
    }
}

/// <summary>Mã tài khoản PSN theo ba cách viết mà các ứng dụng và trang tra cứu dùng. Cùng một con số 64 bit.</summary>
public static class PsnAccount
{
    /// <summary>16 chữ số hex của con số: công cụ save, offact, thẻ Resign.</summary>
    public static string Hex(ulong id) => id.ToString("x16", CultureInfo.InvariantCulture);

    /// <summary>Chính con số đó viết thập phân, tối đa 20 chữ số: thứ PXPlay hỏi, và các trang tra mã theo tên PSN trả về.</summary>
    public static string Number(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Ô của PXPlay chỉ nhận 19 chữ số. Mã thật của PSN luôn dưới 2^63 nên vừa; mã suy từ tên (offact, và helper tới bản 1.2) thì một nửa lớn hơn thế.
    /// </summary>
    public static bool FitsPxPlay(ulong id) => id <= long.MaxValue;

    /// <summary>Mã gần nhất mà PXPlay nhận: bỏ bit cao nhất, như helper làm với mã mới.</summary>
    public static ulong Shorten(ulong id) => Math.Max(1, id & long.MaxValue);

    /// <summary>Tám byte, byte thấp đứng trước, viết kiểu base64: thứ Chiaki, chiaki-ng và Pylux gọi là "Account ID".</summary>
    public static string Base64(ulong id)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, id);
        return Convert.ToBase64String(bytes);
    }
}
