using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Một PS5 tự trả lời trong mạng.</summary>
/// <param name="Host">Địa chỉ IPv4 của máy.</param>
/// <param name="Name">Tên đặt trong cài đặt của PS5, vd "PS5-054".</param>
/// <param name="Id">Dấu để nhận ra máy khi địa chỉ đổi: băm của mã máy, không phải chính mã đó.</param>
/// <param name="Firmware">Vd "10.20"; trống khi máy không nói.</param>
/// <param name="IsAwake">false = đang ở chế độ nghỉ.</param>
public sealed record FoundConsole(string Host, string Name, string Id, string Firmware, bool IsAwake);

/// <summary>Kết quả một lượt tìm.</summary>
/// <param name="IsBlocked">Hệ điều hành không cho ứng dụng gửi gì vào mạng cục bộ (macOS: quyền "Mạng cục bộ" đang tắt).</param>
public sealed record ConsoleSearch(IReadOnlyList<FoundConsole> Consoles, bool IsBlocked);

/// <summary>
/// Tìm PS5 trong mạng bằng câu hỏi mà Remote Play vẫn dùng (UDP 9302): máy đang bật hoặc đang nghỉ trả lời tên, phiên bản hệ thống và trạng thái. Chỉ hỏi: không ghép
/// đôi, không đánh thức máy, không đụng tới cổng 9021. Máy tắt hẳn, khác mạng hoặc bộ phát chặn các máy thấy nhau thì không trả lời; khi đó người dùng gõ địa chỉ.
/// </summary>
public static class ConsoleFinder
{
    public const int Port = 9302;

    private static readonly byte[] Question = "SRCH * HTTP/1.1\ndevice-discovery-protocol-version:00030010\n\n"u8.ToArray();

    /// <summary>Hỏi mọi mạng máy tính đang nối. <paramref name="found"/> được gọi ngay khi có máy trả lời, trên luồng nền.</summary>
    public static Task<ConsoleSearch> FindAsync(TimeSpan? wait = null, Action<FoundConsole>? found = null, CancellationToken ct = default) =>
        AskAsync(Routes(), wait ?? TimeSpan.FromSeconds(1.6), untilFirst: false, found, ct);

    /// <summary>Hỏi riêng một máy đã biết: đang bật, đang nghỉ, hay không phải PS5 (null).</summary>
    public static async Task<FoundConsole?> AskAsync(string host, TimeSpan? wait = null, CancellationToken ct = default)
    {
        IPAddress? address;
        try
        {
            address = IPAddress.TryParse(host, out var direct) ? direct : (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false)).FirstOrDefault();
        }
        catch (SocketException)
        {
            return null;
        }

        if (address is not { AddressFamily: AddressFamily.InterNetwork })
        {
            return null;
        }

        return await AskAsync(new IPEndPoint(address, Port), wait, ct).ConfigureAwait(false) is { } console ? console with { Host = host } : null;
    }

    /// <summary>Hỏi đúng một cổng (chạy thử với máy giả).</summary>
    public static async Task<FoundConsole?> AskAsync(IPEndPoint target, TimeSpan? wait = null, CancellationToken ct = default) =>
        (await AskAsync([(IPAddress.Any, target)], wait ?? TimeSpan.FromSeconds(1), untilFirst: true, null, ct).ConfigureAwait(false)).Consoles.FirstOrDefault();

    /// <summary>Địa chỉ quảng bá của từng mạng; mạng chỉ có một máy (đường hầm VPN) thì bỏ qua.</summary>
    private static List<(IPAddress Local, IPEndPoint Target)> Routes()
    {
        var routes = new List<(IPAddress, IPEndPoint)>();
        try
        {
            foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (card.OperationalStatus != OperationalStatus.Up || card.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                {
                    continue;
                }

                foreach (var address in card.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && Broadcast(address.Address, address.PrefixLength) is { } all)
                    {
                        routes.Add((address.Address, new IPEndPoint(all, Port)));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // Không liệt kê được card mạng: hỏi quảng bá chung.
        }

        if (routes.Count == 0)
        {
            routes.Add((IPAddress.Any, new IPEndPoint(IPAddress.Broadcast, Port)));
        }

        return routes;
    }

    internal static IPAddress? Broadcast(IPAddress address, int prefix)
    {
        if (prefix is < 8 or > 30)
        {
            return null;
        }

        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < 32; bit++)
        {
            bytes[bit / 8] |= (byte)(0x80 >> (bit % 8));
        }

        return new IPAddress(bytes);
    }

    internal static async Task<ConsoleSearch> AskAsync(IReadOnlyList<(IPAddress Local, IPEndPoint Target)> routes, TimeSpan wait, bool untilFirst, Action<FoundConsole>? found, CancellationToken ct)
    {
        var seen = new ConcurrentDictionary<string, FoundConsole>(StringComparer.Ordinal);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        var blocked = await Task.WhenAll(routes.Select(route => AskOneAsync(route.Local, route.Target, console =>
        {
            if (seen.TryAdd(console.Host, console))
            {
                found?.Invoke(console);
                if (untilFirst)
                {
                    limit.Cancel();
                }
            }
        }, limit.Token))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new ConsoleSearch(seen.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Host, StringComparer.Ordinal).ToList(), seen.IsEmpty && blocked.Length > 0 && blocked.All(b => b));
    }

    /// <summary>Trả về true khi mọi lần gửi đều bị hệ điều hành chặn.</summary>
    private static async Task<bool> AskOneAsync(IPAddress local, IPEndPoint target, Action<FoundConsole> found, CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            if (OperatingSystem.IsWindows())
            {
                // Windows: một máy trả lời "không có cổng này" không được làm hỏng các lần nhận sau (SIO_UDP_CONNRESET).
                socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            }

            socket.Bind(new IPEndPoint(local, 0));
            var listening = ListenAsync(socket, found, ct);
            var sends = 0;
            var refused = 0;
            // Gói UDP có thể rơi giữa đường nên hỏi ba lần.
            foreach (var pause in (int[])[0, 220, 500])
            {
                await Task.Delay(pause, ct).ConfigureAwait(false);
                try
                {
                    sends++;
                    await socket.SendToAsync(Question, SocketFlags.None, target, ct).ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    refused += ex.SocketErrorCode is SocketError.HostUnreachable or SocketError.AccessDenied ? 1 : 0;
                }
            }

            if (sends == refused && OperatingSystem.IsMacOS())
            {
                return true;
            }

            await listening.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Hết giờ chờ, hoặc card mạng vừa rút.
        }

        return false;
    }

    private static async Task ListenAsync(Socket socket, Action<FoundConsole> found, CancellationToken ct)
    {
        var buffer = new byte[2048];
        while (true)
        {
            try
            {
                var got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                if (got.RemoteEndPoint is IPEndPoint from && Parse(buffer.AsSpan(0, got.ReceivedBytes), from.Address) is { } console)
                {
                    found(console);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // Hết giờ, hoặc nơi gọi đã thôi hỏi và đóng socket: không ai còn đợi kết quả ở đây nên không được ném tiếp.
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Đọc một câu trả lời; không phải của PS5 thì null.</summary>
    internal static FoundConsole? Parse(ReadOnlySpan<byte> reply, IPAddress from)
    {
        var lines = Encoding.UTF8.GetString(reply).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/1.1 ", StringComparison.Ordinal))
        {
            return null;
        }

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                fields[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        if (!fields.GetValueOrDefault("host-type", string.Empty).Equals("PS5", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = new string(fields.GetValueOrDefault("host-name", string.Empty).Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
        var id = fields.GetValueOrDefault("host-id", string.Empty).ToUpperInvariant();
        return new FoundConsole(
            from.ToString(),
            name.Length > 0 ? name : "PS5",
            id.Length > 0 ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("psviethoa:" + id)))[..16] : string.Empty,
            Version(fields.GetValueOrDefault("system-version", string.Empty)),
            lines[0].AsSpan(9).StartsWith("200"));
    }

    /// <summary>"10200006" thành "10.20".</summary>
    private static string Version(string raw) => raw.Length >= 4 && raw.All(char.IsAsciiDigit) ? $"{int.Parse(raw[..2], System.Globalization.CultureInfo.InvariantCulture)}.{raw[2..4]}" : string.Empty;
}
