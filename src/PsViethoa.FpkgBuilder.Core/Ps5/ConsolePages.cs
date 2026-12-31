using System.Globalization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Trang của helper trên PS5: icon trong Đa phương tiện và việc mở cho điện thoại (lệnh PAGE).</summary>
/// <param name="Lan">Máy khác trong mạng mở được trang.</param>
/// <param name="Address">Địa chỉ điện thoại mở, rỗng khi <paramref name="Lan"/> tắt.</param>
/// <param name="Tile">Người dùng muốn có icon.</param>
/// <param name="TileState">"shown", "adding", "removing", "hidden" (gỡ trên máy), "failed" hoặc "off".</param>
/// <param name="TileError">Mã ngắn của helper hoặc mã lỗi Sony (8 chữ số hệ 16) khi <paramref name="TileState"/> là "failed".</param>
public sealed record ConsolePage(int Port, bool Lan, string Address, bool Tile, string TileState, string TileError)
{
    /// <summary>Đang thêm hoặc đang gỡ trên máy: hỏi lại sau một lúc sẽ có kết quả.</summary>
    public bool IsChanging => TileState is "adding" or "removing";

    /// <summary>Vì sao không thêm được icon, đã dịch; rỗng khi không hỏng.</summary>
    public string Reason => TileState != "failed" || TileError.Length == 0
        ? string.Empty
        : TileError.TrimStart('0', 'x', 'X') is { Length: 8 } hex && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var sony)
            ? new HelperException("tile", string.Empty, sony).Message
            : new HelperException(TileError, string.Empty).Message.Replace(" ()", string.Empty, StringComparison.Ordinal);
}

public static class ConsolePages
{
    internal static ConsolePage Parse(HelperReply r) => new((int)r.Number("port"), r.Number("lan") != 0, r.Text("address"), r.Number("tile") != 0, r.Text("tile_state"), r.Text("tile_error"));
}
