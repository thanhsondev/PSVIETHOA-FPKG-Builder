namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Cách tải từ liên kết web, chung cho trang Cài game và trang Tệp.</summary>
public static class LinkDownloads
{
    /// <summary>Nhiều luồng nhất người dùng đặt được.</summary>
    public const int Most = 32;

    /// <summary>
    /// Số luồng (kết nối) tới kho tệp, do người dùng đặt; đổi được cả khi đang tải. Mặc định 1, như trình duyệt (chủ dự án quyết định ngày 2026-12-31): nhiều kho giới hạn hoặc chặn hẳn địa chỉ
    /// mạng của người dùng khi thấy nhiều yêu cầu, và lượt cài đứng lại giữa chừng. 0 = tự chọn theo máy chủ, cách của các bản thử trước; không có trên giao diện.
    /// </summary>
    public static int Connections { get; set; } = 1;
}
