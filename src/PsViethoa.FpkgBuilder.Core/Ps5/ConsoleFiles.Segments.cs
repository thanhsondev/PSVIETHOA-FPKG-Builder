using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Tải một tệp lớn bằng nhiều kết nối. Nhân PS5 chỉ cho vùng đệm gửi 512 KB, nên qua Wi-Fi (trễ khoảng 14 ms) một kết nối đo được 25 MB/s, sáu kết nối 61 MB/s; nhiều hơn
/// thì thất thường. Các đoạn được phát theo thứ tự, nên tệp trên máy tính luôn được ghi gần như nối tiếp.
/// </summary>
public sealed partial class ConsoleFiles
{
    private const int DownloadConnections = 6;
    private const long SegmentedFrom = 64L << 20;
    private const long SegmentBytes = 32L << 20;

    private sealed class SegmentedFile(DownloadFileItem item, string temp, long segments)
    {
        public DownloadFileItem Item { get; } = item;
        public string Temp { get; } = temp;
        public Lock Gate { get; } = new();
        public SafeFileHandle? Handle { get; set; }
        public long SegmentsLeft { get; set; } = segments;
        public long Reported { get; set; }
        public long ModifiedUnix { get; set; } = -1;
        public bool Abandoned { get; set; }
    }

    private sealed record SegmentWork(SegmentedFile File, long Offset, long Length);

    private sealed class LocalWriteException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Ghi nối tiếp từ một vị trí của tệp đang mở, để nhiều đoạn dùng chung một tệp.</summary>
    private sealed class OffsetWriter(SafeFileHandle handle, long offset) : Stream
    {
        private long _at = offset;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _at; set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await RandomAccess.WriteAsync(handle, buffer, _at, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Lỗi của ổ trên máy tính (đầy, bị rút) không phải lỗi mạng: thử lại chỉ mất thời gian.
                throw new LocalWriteException(ex);
            }

            _at += buffer.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static IEnumerable<SegmentWork> SplitIntoSegments(DownloadFileItem item, ConcurrentDictionary<string, byte> activeTemps)
    {
        var folder = Path.GetDirectoryName(item.LocalPath) ?? ".";
        var file = new SegmentedFile(item, Path.Combine(folder, $".psvh-dl-{Guid.NewGuid():N}.part"), (item.Size + SegmentBytes - 1) / SegmentBytes);
        activeTemps[file.Temp] = 0;
        for (long at = 0; at < item.Size; at += SegmentBytes)
        {
            yield return new SegmentWork(file, at, Math.Min(SegmentBytes, item.Size - at));
        }
    }

    /// <summary>
    /// Tải một đoạn. Đoạn cuối cùng xong thì tệp được đặt vào chỗ. Tệp trên PS5 không còn như lúc liệt kê thì trả về qua <paramref name="again"/> để tải lại theo cách một kết nối.
    /// </summary>
    private async Task<(long Files, long Bytes)> DownloadSegmentAsync(
        SegmentWork work,
        FileProgressReporter reporter,
        ConcurrentBag<BackupProblem> problems,
        ConcurrentBag<DownloadFileItem> again,
        ConcurrentDictionary<string, byte> activeTemps,
        CancellationToken ct)
    {
        var (file, item) = (work.File, work.File.Item);
        var quiet = Stopwatch.StartNew();
        var attempt = 0;
        long done = 0;
        while (true)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                SafeFileHandle handle;
                lock (file.Gate)
                {
                    if (file.Abandoned)
                    {
                        return (0, 0);
                    }

                    // Giữ chỗ trước cho cả tệp: ổ không đủ chỗ thì biết ngay, không phải sau vài chục GB.
                    handle = file.Handle ??= OpenLocal(file.Temp, item.Size);
                }

                if (done < work.Length)
                {
                    var (_, stream) = await ConsoleFilesProtocol.ConnectAsync(Link.Client, bulkTransfer: true, ct).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                    {
                        var request = string.Join('\t', new[] { "GET", item.RemotePath, Number(work.Offset + done), Number(work.Length - done) }.Select(HelperReply.Encode)) + "\n";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(request), ct).ConfigureAwait(false);
                        using var reader = new ConsoleFilesProtocol.BufferedStreamReader(stream, ConsoleFilesProtocol.StreamChunkBytes);
                        var (tag, fields) = ConsoleFilesProtocol.ParseSingleLine(await reader.ReadLineAsync(ct).ConfigureAwait(false));
                        if (tag == "ERR")
                        {
                            var reason = ConsoleFilesProtocol.LocalizeError(fields.GetValueOrDefault("error", "io"), fields.GetValueOrDefault("detail", string.Empty));
                            return Abandon(new BackupProblem(item.RemotePath, reason));
                        }

                        if (tag != "OK")
                        {
                            throw new IOException(Loc.T("Ps5.Error.Cut"));
                        }

                        var (size, modified, sending) = (Field(fields, "size"), Field(fields, "mtime"), Field(fields, "send"));
                        lock (file.Gate)
                        {
                            file.ModifiedUnix = file.ModifiedUnix < 0 ? modified : file.ModifiedUnix;
                            if (size != item.Size || modified != file.ModifiedUnix || sending != work.Length - done)
                            {
                                if (!file.Abandoned)
                                {
                                    again.Add(item);
                                }

                                return Abandon(null);
                            }
                        }

                        await reader.CopyExactToAsync(
                            new OffsetWriter(handle, work.Offset + done),
                            work.Length - done,
                            bytes =>
                            {
                                quiet.Restart();
                                attempt = 0;
                                done += bytes;
                                lock (file.Gate)
                                {
                                    if (!file.Abandoned)
                                    {
                                        file.Reported += bytes;
                                        reporter.AddDelta(item.RemotePath, bytes);
                                    }
                                }
                            },
                            ct).ConfigureAwait(false);
                    }
                }

                lock (file.Gate)
                {
                    if (file.Abandoned || --file.SegmentsLeft > 0)
                    {
                        return (0, 0);
                    }

                    file.Handle?.Dispose();
                    file.Handle = null;
                    try
                    {
                        if (file.ModifiedUnix > 0)
                        {
                            File.SetLastWriteTimeUtc(file.Temp, DateTimeOffset.FromUnixTimeSeconds(file.ModifiedUnix).UtcDateTime);
                        }

                        ct.ThrowIfCancellationRequested();
                        if (!item.Publish(file.Temp, problems))
                        {
                            return Abandon(null);
                        }
                    }
                    catch (IOException ex)
                    {
                        throw new LocalWriteException(ex);
                    }

                    activeTemps.TryRemove(file.Temp, out _);
                    reporter.AddDelta(item.RemotePath, 0, deltaFiles: 1);
                    return (1, item.Size);
                }
            }
            catch (Exception ex) when (ex is LocalWriteException or UnauthorizedAccessException)
            {
                return Abandon(new BackupProblem(item.RemotePath, Loc.F("Files.Error.LocalWriteFailed", item.LocalPath, ex.Message)));
            }
            catch (Exception ex) when (ConsoleFilesProtocol.IsTransientNetworkError(ex) && !ct.IsCancellationRequested)
            {
                if (quiet.Elapsed >= NetworkRetryWindow)
                {
                    Abandon(null);
                    throw new IOException(Loc.T("Files.Error.NetworkLost"), ex);
                }

                try
                {
                    await DelayForRetryAsync(++attempt, quiet, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Abandon(null);
                    throw;
                }
            }
            catch (ObjectDisposedException) when (file.Abandoned)
            {
                // Một đoạn khác đã dừng cả tệp và đóng handle chung.
                ct.ThrowIfCancellationRequested();
                return (0, 0);
            }
            catch (OperationCanceledException)
            {
                Abandon(null);
                throw;
            }
        }

        static SafeFileHandle OpenLocal(string path, long size)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                return File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, size);
            }
            catch (IOException ex)
            {
                throw new LocalWriteException(ex);
            }
        }

        // Bỏ cả tệp: các đoạn khác của nó thôi ngay, phần đã tính vào tiến độ được trừ lại và tệp tạm bị xoá.
        (long, long) Abandon(BackupProblem? problem)
        {
            lock (file.Gate)
            {
                if (!file.Abandoned)
                {
                    file.Abandoned = true;
                    if (problem is not null)
                    {
                        problems.Add(problem);
                    }

                    reporter.AddDelta(item.RemotePath, -file.Reported);
                    file.Handle?.Dispose();
                    file.Handle = null;
                    HelperFtp.TryDeleteFile(file.Temp);
                    activeTemps.TryRemove(file.Temp, out _);
                }

                return (0, 0);
            }
        }

        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
        static long Field(IReadOnlyDictionary<string, string> fields, string key) => long.TryParse(fields.GetValueOrDefault(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1;
    }
}
