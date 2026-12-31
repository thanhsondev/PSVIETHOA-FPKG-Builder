using System.Net;
using System.Net.Sockets;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>
/// Giữ một dãy cổng liền nhau cho máy giả lập. Khoá bằng tệp trong thư mục tạm nên nhiều tiến trình test chạy song song (hay một tiến trình
/// test khác trên cùng máy) không chọn trùng cổng trong khoảng thời gian helper chưa kịp mở cổng.
/// </summary>
internal sealed class PortLease : IDisposable
{
    private readonly FileStream _claim;

    private PortLease(int port, FileStream claim)
    {
        Port = port;
        _claim = claim;
    }

    public int Port { get; }

    /// <summary>Dãy <paramref name="count"/> cổng trống đầu tiên trong [first, last].</summary>
    public static PortLease Rent(int first, int last, int count = 2)
    {
        for (var port = first; port + count - 1 <= last; port += count)
        {
            FileStream claim;
            try
            {
                claim = new FileStream(Path.Combine(Path.GetTempPath(), $"psvh-port-{port}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (Enumerable.Range(port, count).All(IsFree))
            {
                return new PortLease(port, claim);
            }

            claim.Dispose();
        }

        throw new IOException($"Hết cổng trống trong dải {first}–{last}.");
    }

    public void Dispose() => _claim.Dispose();

    private static bool IsFree(int port)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Any, port);
            probe.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
