using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Cli;

// macOS: chặn libcrypto hệ thống trước khi engine dò OpenSSL — nếu không tiến trình bị abort() khi đọc / kiểm tra gói (#20, #27).
PsViethoa.FpkgBuilder.Core.Services.MacCryptoGuard.Install();
Console.OutputEncoding = Encoding.UTF8;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
return await CommandLine.RunAsync(args);
