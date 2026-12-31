using System.Diagnostics;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ftp;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Tiện ích nội bộ dùng chung giữa <see cref="SaveVault"/> và <see cref="ConsoleBackup"/>:
/// kết nối FTP tới helper (tắt SELF để sao lưu nguyên byte), duyệt cây thư mục, tạo thư mục đích,
/// chuẩn hoá tên tệp hợp lệ trên Windows và đo tiến độ có làm mượt tốc độ.
/// </summary>
internal static class HelperFtp
{
    public const string InboxDir = HelperPayload.Inbox;
    public const int MaxWalkDepth = 32;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Đảm bảo <see cref="ConsoleLink.Hello"/> đã được nạp để <see cref="ConsoleLink.Ftp"/> dùng đúng cổng của helper.</summary>
    public static async Task EnsureHelloAsync(ConsoleLink link, CancellationToken ct)
    {
        if (link.Hello is null)
        {
            await link.ProbeAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Mở một kết nối <see cref="Ps5Ftp"/> tới helper. Khi <paramref name="disableSelf"/> bật và máy chủ quảng bá lệnh SELF trong FEAT,
    /// tắt chế độ chuyển đổi SELF→ELF để tệp tải về luôn nguyên byte.
    /// </summary>
    public static async Task<Ps5Ftp> ConnectAsync(ConsoleLink link, bool disableSelf, CancellationToken ct)
    {
        await EnsureHelloAsync(link, ct).ConfigureAwait(false);
        var info = link.Ftp;
        var ftp = new Ps5Ftp();
        try
        {
            await ftp.ConnectAsync(info.Host, info.Port, info.User, info.Pass, ct).ConfigureAwait(false);
            if (disableSelf && ftp.Features.Any(f => f.Equals("SELF", StringComparison.OrdinalIgnoreCase)))
            {
                // ftpsrv bật self2elf mặc định trên mỗi kết nối; lệnh SELF đảo trạng thái và trả lời "... disabled" / "... enabled".
                var reply = await ftp.SendRawAsync("SELF", ct).ConfigureAwait(false);
                if (reply.Ok && reply.Text.Contains("enabled", StringComparison.OrdinalIgnoreCase))
                {
                    await ftp.SendRawAsync("SELF", ct).ConfigureAwait(false);
                }
            }

            return ftp;
        }
        catch
        {
            ftp.Dispose();
            throw;
        }
    }

    /// <summary>Đảm bảo đường dẫn thư mục trên PS5 tồn tại, tạo dần từng cấp và nhớ lại vào <paramref name="knownDirs"/>.</summary>
    public static async Task EnsureDirectoryAsync(Ps5Ftp ftp, string remoteDir, HashSet<string>? knownDirs, CancellationToken ct)
    {
        var normalized = Ps5Ftp.NormalizeDir(remoteDir);
        if (normalized == "/")
        {
            return;
        }

        if (knownDirs is not null && knownDirs.Contains(normalized))
        {
            return;
        }

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current += "/" + part;
            if (knownDirs is not null && knownDirs.Contains(current))
            {
                continue;
            }

            var reply = await ftp.SendRawAsync("MKD " + current, ct).ConfigureAwait(false);
            if (!reply.Ok)
            {
                // MKD trả 550 nếu thư mục đã có (hoặc hai kết nối cùng tạo một lúc): kiểm tra lại bằng CWD để không nuốt lỗi thật.
                if (!await ftp.DirectoryExistsAsync(current, ct).ConfigureAwait(false))
                {
                    throw new FtpException(reply.Code, reply.Text.Trim());
                }
            }

            knownDirs?.Add(current);
        }
    }

    /// <summary>Đối chiếu với kích thước đã đọc khi liệt kê, kể cả khi FTP trả về 226.</summary>
    public static async Task DownloadCheckedAsync(Ps5Ftp ftp, string path, long expected, Stream output, Action<long>? progress, CancellationToken ct)
    {
        long received = 0;
        await ftp.DownloadAsync(path, output, 0, bytes =>
        {
            received = bytes;
            progress?.Invoke(bytes);
        }, ct).ConfigureAwait(false);
        if (received != expected)
        {
            throw new IOException(Loc.T("Files.Error.TransferIncomplete"));
        }
    }

    /// <summary>Một tệp tìm thấy khi duyệt cây thư mục trên PS5.</summary>
    public sealed record RemoteFile(string FullPath, string RelativePath, long Size);

    /// <summary>Một mục bị bỏ qua khi duyệt cây (liên kết tượng trưng hoặc không đọc được).</summary>
    public sealed record SkippedRemoteItem(string Path, string Reason);

    /// <summary>
    /// Duyệt toàn bộ cây dưới <paramref name="rootDir"/> bằng <see cref="Ps5Ftp.ListAsync"/> (CWD + MLSD/LIST).
    /// Bỏ qua liên kết tượng trưng (và thư mục không đọc được khi <paramref name="skipUnreadable"/> bật) rồi ghi lại vào <paramref name="skipped"/>.
    /// </summary>
    public static async Task<(List<RemoteFile> Files, List<string> Directories)> WalkTreeAsync(
        Ps5Ftp ftp,
        string rootDir,
        bool skipUnreadable,
        List<SkippedRemoteItem>? skipped,
        CancellationToken ct)
    {
        var files = new List<RemoteFile>();
        var dirs = new List<string>();
        var root = Ps5Ftp.NormalizeDir(rootDir);
        var queue = new Queue<(string Dir, string Rel, int Depth)>();
        queue.Enqueue((root, string.Empty, 0));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, rel, depth) = queue.Dequeue();
            IReadOnlyList<FtpEntry> entries;
            try
            {
                entries = await ftp.ListAsync(dir, ct).ConfigureAwait(false);
            }
            catch (FtpException ex) when (skipUnreadable)
            {
                skipped?.Add(new SkippedRemoteItem(dir, ex.Message));
                continue;
            }

            foreach (var entry in entries)
            {
                var childRel = string.IsNullOrEmpty(rel) ? entry.Name : rel + "/" + entry.Name;
                switch (entry.Kind)
                {
                    case FtpEntryKind.Link:
                        skipped?.Add(new SkippedRemoteItem(entry.FullPath, "symlink"));
                        break;
                    case FtpEntryKind.Directory:
                        if (depth >= MaxWalkDepth)
                        {
                            skipped?.Add(new SkippedRemoteItem(entry.FullPath, "max_depth"));
                            break;
                        }

                        dirs.Add(childRel);
                        queue.Enqueue((entry.FullPath, childRel, depth + 1));
                        break;
                    case FtpEntryKind.File:
                        files.Add(new RemoteFile(entry.FullPath, childRel, Math.Max(0, entry.Size)));
                        break;
                }
            }
        }

        return (files, dirs);
    }

    /// <summary>Đổi chuỗi thành tên tệp/thư mục hợp lệ trên cả Windows, macOS và Linux; giữ nguyên tiếng Việt có dấu.</summary>
    public static string SanitizeWindowsSegment(string raw, string fallback = "unknown", int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        var lastSpace = false;
        foreach (var ch in raw.Trim())
        {
            char mapped;
            if (ch < 0x20 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
            {
                mapped = '_';
            }
            else
            {
                mapped = ch;
            }

            if (mapped == ' ')
            {
                if (lastSpace)
                {
                    continue;
                }

                lastSpace = true;
            }
            else
            {
                lastSpace = false;
            }

            sb.Append(mapped);
            if (sb.Length >= maxLength)
            {
                break;
            }
        }

        // Windows cấm dấu cách và dấu chấm ở cuối tên tệp/thư mục.
        // Không cắt đôi cặp UTF-16 của emoji ngay sát giới hạn tên.
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
        {
            sb.Length--;
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0)
        {
            return fallback;
        }

        var dot = cleaned.IndexOf('.');
        var stem = dot >= 0 ? cleaned[..dot] : cleaned;
        if (WindowsReservedNames.Contains(stem.TrimEnd(' ')))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    /// <summary>Kiểm tra một tệp cục bộ có phải tệp AppleDouble của macOS (._*) không.</summary>
    public static bool IsAppleDouble(string path) =>
        Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal);

    /// <summary>Tạo đường dẫn duy nhất chưa tồn tại bằng cách thêm hậu tố " (2)", " (3)"… nếu trùng.</summary>
    public static string UniqueFilePath(string directory, string baseName, string extension)
    {
        var candidate = Path.Combine(directory, baseName + extension);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        for (var i = 2; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{baseName} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{baseName} ({Guid.NewGuid():N}){extension}");
    }

    /// <summary>Tạo đường dẫn thư mục duy nhất chưa tồn tại bằng cách thêm hậu tố " (2)", " (3)"… nếu trùng.</summary>
    public static string UniqueDirectoryPath(string root, string baseName)
    {
        var candidate = Path.Combine(root, baseName);
        if (!Directory.Exists(candidate))
        {
            return candidate;
        }

        for (var i = 2; i < 10_000; i++)
        {
            candidate = Path.Combine(root, $"{baseName} ({i})");
            if (!Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(root, $"{baseName} ({Guid.NewGuid():N})");
    }

    /// <summary>Xoá tệp tạm mà không ném lỗi nếu đã biến mất hoặc không xoá được.</summary>
    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Bỏ qua khi dọn tệp tạm.
        }
    }
}

/// <summary>
/// Gom tiến độ byte của nhiều tệp (kể cả từ nhiều kết nối FTP song song) và làm mượt tốc độ bằng trung bình trượt hàm mũ (EMA).
/// </summary>
internal sealed class CopyProgressTracker
{
    private const double SmoothingTauSeconds = 0.5;
    private static readonly long MinReportIntervalTicks = Stopwatch.Frequency / 20; // ~50 ms

    private readonly IProgress<CopyProgress>? _progress;
    private readonly object _gate = new();
    private readonly long _startTicks = Stopwatch.GetTimestamp();

    private long _total;
    private long _completed;
    private long _lastSampleTicks;
    private long _lastSampleBytes;
    private long _lastReportTicks;
    private double _smoothedSpeed;

    public CopyProgressTracker(long totalBytes, IProgress<CopyProgress>? progress)
    {
        _total = Math.Max(0, totalBytes);
        _progress = progress;
        _lastSampleTicks = _startTicks;
    }

    public void AddTotal(long additionalBytes)
    {
        if (additionalBytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            _total += additionalBytes;
        }
    }

    /// <summary>Tạo hàm báo tiến độ cho một tệp đơn (chuyển số byte tích luỹ của tệp thành phần tăng thêm vào tổng chung).</summary>
    public Action<long> CreateFileCallback(string fileLabel)
    {
        long previous = 0;
        return transferred =>
        {
            var delta = transferred - previous;
            if (delta > 0)
            {
                previous = transferred;
                Advance(fileLabel, delta, force: false);
            }
        };
    }

    /// <summary>Cộng thêm <paramref name="deltaBytes"/> và phát báo cáo (có tiết lưu trừ khi <paramref name="force"/> = true).</summary>
    public void Advance(string fileLabel, long deltaBytes, bool force = false)
    {
        CopyProgress? snapshot = null;
        lock (_gate)
        {
            if (deltaBytes > 0)
            {
                _completed += deltaBytes;
            }

            if (_progress is null)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var sampleDt = (double)(now - _lastSampleTicks) / Stopwatch.Frequency;
            if (sampleDt >= 0.05)
            {
                var instant = (_completed - _lastSampleBytes) / sampleDt;
                if (instant >= 0)
                {
                    if (_smoothedSpeed <= 0)
                    {
                        _smoothedSpeed = instant;
                    }
                    else
                    {
                        var alpha = 1.0 - Math.Exp(-sampleDt / SmoothingTauSeconds);
                        _smoothedSpeed = alpha * instant + (1.0 - alpha) * _smoothedSpeed;
                    }
                }

                _lastSampleTicks = now;
                _lastSampleBytes = _completed;
            }
            else if (_smoothedSpeed <= 0 && _completed > 0)
            {
                var totalDt = (double)(now - _startTicks) / Stopwatch.Frequency;
                if (totalDt > 0.001)
                {
                    _smoothedSpeed = _completed / totalDt;
                }
            }

            if (!force && now - _lastReportTicks < MinReportIntervalTicks)
            {
                return;
            }

            _lastReportTicks = now;
            var total = Math.Max(_total, _completed);
            snapshot = new CopyProgress(fileLabel, _completed, total, _smoothedSpeed);
        }

        _progress?.Report(snapshot);
    }

    public void BeginFile(string fileLabel) => Advance(fileLabel, 0, force: true);

    public void Complete(string fileLabel) => Advance(fileLabel, 0, force: true);
}
