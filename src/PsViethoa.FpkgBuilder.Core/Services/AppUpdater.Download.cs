using System.Net.Sockets;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Tải bản phát hành: chỉ từ GitHub, vừa tải vừa băm, không bao giờ để lại tệp chưa kiểm.</summary>
public static partial class AppUpdater
{
    private const string DownloadsFolderName = "downloads";
    private const string PartSuffix = ".part";
    private const int MaxRedirects = 5;

    // Tự xử lý chuyển hướng để xét địa chỉ ở từng bước; không giới hạn tổng thời gian (tệp ~220 MB), chỉ giới hạn lúc đứng im.
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(20) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PSVIETHOA-FPKG-Builder", "2"));
        return client;
    }

    /// <summary>https tới github.com hoặc *.githubusercontent.com (nơi GitHub chuyển hướng tệp phát hành tới), cổng mặc định.</summary>
    public static bool IsTrustedDownload(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
        (url.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         url.IdnHost.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Tải tệp của <paramref name="info"/> vào <paramref name="folder"/>/downloads và trả về đường dẫn. Ghi vào tệp ".part" và băm ngay khi
    /// nhận; chỉ đổi sang tên thật khi đủ dung lượng và khớp SHA-256. Lỗi hay huỷ thì tệp dở bị xoá. Tệp đã tải lần trước mà còn khớp thì
    /// dùng lại; bản tải của phiên bản khác bị xoá.
    /// </summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, string folder, IProgress<UpdateProgress>? progress, CancellationToken cancellationToken, UpdaterOptions? options = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= UpdaterOptions.Default;
        if (info.AssetSha256 is not { Length: 64 } sha256)
        {
            throw new UpdateException(UpdateFailure.NoDigest, Loc.T("Updater.Why.NoDigest"));
        }

        if (info.AssetUrl == null || info.AssetSize <= 0 || !IsPlainFileName(info.AssetName) || !Uri.TryCreate(info.AssetUrl, UriKind.Absolute, out var url))
        {
            throw new UpdateException(UpdateFailure.NoAsset, Loc.T("Updater.Why.NoAsset"));
        }

        var downloads = Path.Combine(folder, DownloadsFolderName);
        var target = Path.Combine(downloads, info.AssetName!);
        var part = target + PartSuffix;
        try
        {
            CreatePrivateFolder(downloads);
            foreach (var file in Directory.EnumerateFiles(downloads).Where(file => !string.Equals(file, target, PathComparison)).ToArray())
            {
                File.Delete(file);
            }

            if (File.Exists(target))
            {
                if (await MatchesAsync(target, info.AssetSize, sha256, cancellationToken).ConfigureAwait(false))
                {
                    progress?.Report(new UpdateProgress(info.AssetSize, info.AssetSize));
                    return target;
                }

                File.Delete(target);
            }

            RequireSpace(downloads, info.AssetSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException(UpdateFailure.Storage, Loc.F("Updater.Error.Storage", ex.Message), ex);
        }

        try
        {
            await FetchAsync(url, part, info.AssetSize, sha256, progress, options, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(part, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException(UpdateFailure.Storage, Loc.F("Updater.Error.Storage", ex.Message), ex);
        }
        finally
        {
            TryDeleteFile(part);
        }
    }

    private static async Task FetchAsync(Uri url, string part, long expectedSize, string expectedSha256, IProgress<UpdateProgress>? progress, UpdaterOptions options, CancellationToken cancellationToken)
    {
        // Hẹn giờ đứng im: đặt lại sau mỗi lần nhận được dữ liệu.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(options.StallTimeout);

        long received = 0;
        string sha256;
        try
        {
            using var response = await OpenAsync(url, options, stall.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is { } length && length != expectedSize)
            {
                throw SizeMismatch(length, expectedSize);
            }

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 17];
            var reportedAt = 0L;
            while (true)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    // Máy chủ đóng kết nối giữa chừng: lỗi mạng, đừng để lẫn với lỗi ghi đĩa ở DownloadAsync.
                    throw new UpdateException(UpdateFailure.Network, Loc.F("Update.Network", ex.Message), ex);
                }

                if (read == 0)
                {
                    break;
                }

                stall.CancelAfter(options.StallTimeout);
                received += read;
                if (received > expectedSize)
                {
                    throw SizeMismatch(received, expectedSize);
                }

                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                if (Environment.TickCount64 - reportedAt >= 150)
                {
                    reportedAt = Environment.TickCount64;
                    progress?.Report(new UpdateProgress(received, expectedSize));
                }
            }

            sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException)
        {
            throw new UpdateException(UpdateFailure.Network, Loc.F("Update.Network", ex.Message), ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException(UpdateFailure.Network, Loc.F("Update.Network", Loc.T("Update.Timeout")), ex);
        }

        if (received != expectedSize)
        {
            throw SizeMismatch(received, expectedSize);
        }

        if (sha256 != expectedSha256)
        {
            throw new UpdateException(UpdateFailure.HashMismatch, Loc.T("Updater.Error.Hash"));
        }

        progress?.Report(new UpdateProgress(received, expectedSize));
    }

    /// <summary>GET và tự đi theo chuyển hướng; mọi địa chỉ trên đường đi đều phải được phép.</summary>
    private static async Task<HttpResponseMessage> OpenAsync(Uri url, UpdaterOptions options, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            if (hop > MaxRedirects || !options.AllowUrl(url))
            {
                throw new UpdateException(UpdateFailure.HostNotAllowed, Loc.F("Updater.Error.Host", url.Authority));
            }

            var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            using (response)
            {
                var redirected = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
                if (!redirected || response.Headers.Location is not { } location)
                {
                    throw new UpdateException(UpdateFailure.Network, Loc.F("Update.Network", "HTTP " + (int)response.StatusCode));
                }

                url = new Uri(url, location);
            }
        }
    }

    private static UpdateException SizeMismatch(long received, long expected) =>
        new(UpdateFailure.SizeMismatch, Loc.F("Updater.Error.Size", Formatters.Count(received), Formatters.Count(expected)));

    /// <summary>Tệp đúng dung lượng và đúng SHA-256.</summary>
    private static async Task<bool> MatchesAsync(string path, long size, string sha256, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await MatchesAsync(stream, size, sha256, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> MatchesAsync(Stream stream, long size, string sha256, CancellationToken cancellationToken) =>
        stream.Length == size && Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)) == sha256;

    /// <summary>Tên tệp do GitHub trả về được dùng làm tên tệp trên máy: chỉ nhận chữ, số và ". _ -", không nhận đường dẫn.</summary>
    private static bool IsPlainFileName(string? name) =>
        name is { Length: > 0 and <= 200 } && char.IsAsciiLetterOrDigit(name[0]) && name[^1] != '.' &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static void RequireSpace(string folder, long bytes)
    {
        if (DiskSpaceAdvisor.Probe(folder) is { } volume && volume.FreeBytes < bytes)
        {
            throw new UpdateException(UpdateFailure.Storage, Loc.F("Updater.Error.Space", volume.MountPoint, Formatters.Size(bytes), Formatters.Size(volume.FreeBytes)));
        }
    }

    /// <summary>Thư mục chỉ chủ nhân đọc / ghi được: tệp đã kiểm không bị tài khoản khác trên máy tráo trước khi chạy.</summary>
    private static void CreatePrivateFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
