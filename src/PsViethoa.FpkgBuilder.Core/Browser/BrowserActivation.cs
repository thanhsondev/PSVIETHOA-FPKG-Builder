using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace PsViethoa.FpkgBuilder.Core.Browser;

/// <summary>Chuyển riêng địa chỉ psviethoa: giữa hai lần mở ứng dụng của cùng người dùng, kể cả khi bộ nhận HTTP đang tắt.</summary>
public sealed class BrowserActivation : IDisposable
{
    private const int MaxBytes = 64 << 10;
    private readonly CancellationTokenSource _stop = new();
    private Mutex? _owner;
    private NamedPipeServerStream? _server;
    public bool Forwarded { get; private set; }

    internal BrowserActivation() { }

    public BrowserActivation(BrowserBridge bridge, string[] args)
    {
        if (OperatingSystem.IsWindows() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PSVIETHOA_FPKG_SETTINGS"))
            && Environment.ProcessPath is { } path && !Path.GetFileName(path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var scheme = Registry.CurrentUser.CreateSubKey(@"Software\Classes\psviethoa");
                scheme.SetValue("", "URL:PSVIETHOA");
                scheme.SetValue("URL Protocol", "");
                using var open = scheme.CreateSubKey(@"shell\open\command");
                open.SetValue("", $"\"{path}\" --protocol \"%1\"");
            }
            catch (Exception)
            {
                // Máy có thể cấm ghi registry. Vẫn cho phép dán liên kết.
            }
        }

        var address = args switch
        {
            [var url] => url,
            ["--protocol", var url] => url,
            _ => null,
        };
        if (address?.StartsWith("psviethoa://install", StringComparison.OrdinalIgnoreCase) != true)
        {
            address = null;
        }
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Forwarded = TryForward(bridge, address);
        }
        if (!Forwarded && address != null)
        {
            bridge.HandleAddress(address);
        }
    }

    internal bool TryForward(BrowserBridge bridge, string? address)
    {
        var scope = Environment.UserName + "\n" + Path.GetFullPath(bridge.Extension.Folder);
        var pipeName = "psviethoa-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..24];
        const PipeOptions options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;
        try
        {
            _owner = new Mutex(false, pipeName, out var first);
            if (first)
            {
                _server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options);
                _ = ListenAsync(_server, bridge, _stop.Token);
                return false;
            }
            _owner.Dispose();
            _owner = null;
            if (address == null || Encoding.UTF8.GetByteCount(address) > MaxBytes)
            {
                return false;
            }

            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, options);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            client.Connect(2000);
            var bytes = Encoding.UTF8.GetBytes(address);
            client.WriteAsync(BitConverter.GetBytes(bytes.Length), timeout.Token).AsTask().GetAwaiter().GetResult();
            client.WriteAsync(bytes, timeout.Token).AsTask().GetAwaiter().GetResult();
            var accepted = new byte[1];
            client.ReadExactlyAsync(accepted, timeout.Token).AsTask().GetAwaiter().GetResult();
            return accepted[0] == 1;
        }
        catch (Exception)
        {
            // Bản đang chạy có thể vừa thoát. Xử lý trong phiên mới để không mất liên kết.
            return false;
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream server, BrowserBridge bridge, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                var length = new byte[4];
                await server.ReadExactlyAsync(length, timeout.Token).ConfigureAwait(false);
                var count = BitConverter.ToInt32(length);
                if (count is > 0 and <= MaxBytes)
                {
                    var bytes = new byte[count];
                    await server.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                    var address = Encoding.UTF8.GetString(bytes);
                    var ok = address is "psviethoa://install" or "psviethoa://install/" || bridge.HandleAddress(address);
                    await server.WriteAsync(new byte[] { ok ? (byte)1 : (byte)0 }, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Máy khách đã đóng hoặc gửi thiếu dữ liệu.
            }
            finally
            {
                try { if (server.IsConnected) server.Disconnect(); }
                catch (Exception) { }
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _server?.Dispose();
        _owner?.Dispose();
        _stop.Dispose();
    }
}
