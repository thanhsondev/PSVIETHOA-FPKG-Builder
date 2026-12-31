using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Dung lượng đã đo của một mục bên trong thư mục trên PS5.</summary>
public sealed record EntrySpaceUsage(
    ConsoleEntry Entry,
    long Bytes,
    long Files,
    long Folders,
    bool Partial,
    string? Error = null);

/// <summary>Ảnh chụp tiến độ đo dung lượng một thư mục trên PS5, các mục đã đo luôn xếp từ lớn nhất xuống nhỏ nhất.</summary>
public sealed record FolderSpaceSnapshot(
    string Folder,
    IReadOnlyList<EntrySpaceUsage> Entries,
    long TotalBytes,
    int MeasuredCount,
    int TotalCount,
    bool IsComplete);

public sealed partial class ConsoleFiles
{
    /// <summary>
    /// Đo dung lượng toàn bộ các mục trong <paramref name="folder"/> ngay trên PS5 (gọi nhiều lệnh DU song song có giới hạn để không làm nghẽn máy).
    /// Tệp thường trả về ngay sau khi liệt kê; thư mục được cập nhật dần ngay khi từng kết quả DU về tới, luôn sắp xếp từ lớn nhất xuống nhỏ nhất; hỗ trợ huỷ.
    /// </summary>
    public async IAsyncEnumerable<FolderSpaceSnapshot> MeasureFolderSpaceAsync(
        string folder,
        int maxConcurrency = 4,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(folder);
        var concurrency = Math.Clamp(maxConcurrency, 1, 6);

        var entries = await ListAsync(norm, ct).ConfigureAwait(false);
        var totalCount = entries.Count;
        if (totalCount == 0)
        {
            yield return new FolderSpaceSnapshot(norm, [], 0, 0, 0, IsComplete: true);
            yield break;
        }

        var measured = new List<EntrySpaceUsage>(totalCount);
        var folders = new List<ConsoleEntry>();
        long totalBytes = 0;

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Kind == EntryKind.Folder)
            {
                folders.Add(entry);
            }
            else if (entry.Kind == EntryKind.File)
            {
                var size = Math.Max(0, entry.Size);
                measured.Add(new EntrySpaceUsage(entry, size, Files: 1, Folders: 0, Partial: false));
                totalBytes += size;
            }
            else
            {
                // Liên kết tượng trưng và mục đặc biệt không đi theo nội dung đích.
                measured.Add(new EntrySpaceUsage(entry, Bytes: 0, Files: 0, Folders: 0, Partial: false));
            }
        }

        if (measured.Count > 0)
        {
            SortSpaceUsageDescending(measured);
            yield return new FolderSpaceSnapshot(
                norm,
                measured.ToArray(),
                totalBytes,
                measured.Count,
                totalCount,
                IsComplete: folders.Count == 0);
        }

        if (folders.Count == 0)
        {
            yield break;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workCt = linkedCts.Token;
        var results = Channel.CreateUnbounded<EntrySpaceUsage>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        // Chạy tối đa concurrency lệnh DU cùng lúc để đo nhanh mà vẫn chừa đủ kết nối và băng thông ổ đĩa cho PS5.
        var workerTask = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            var tasks = new List<Task>(folders.Count);
            try
            {
                foreach (var dir in folders)
                {
                    await gate.WaitAsync(workCt).ConfigureAwait(false);
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var usage = await RetryTransientAsync(
                                token => Link.Client.MeasureAsync(dir.Path, token),
                                workCt).ConfigureAwait(false);
                            results.Writer.TryWrite(new EntrySpaceUsage(dir, Math.Max(0, usage.Bytes), usage.Files, usage.Folders, usage.Partial));
                        }
                        catch (OperationCanceledException) when (workCt.IsCancellationRequested)
                        {
                        }
                        catch (Exception ex) when (ex is HelperException or IOException)
                        {
                            results.Writer.TryWrite(new EntrySpaceUsage(dir, 0, 0, 0, Partial: false, Error: ex.Message));
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, workCt));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (workCt.IsCancellationRequested)
            {
            }
            finally
            {
                results.Writer.TryComplete();
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var item in results.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                measured.Add(item);
                totalBytes += item.Bytes;
                SortSpaceUsageDescending(measured);
                yield return new FolderSpaceSnapshot(
                    norm,
                    measured.ToArray(),
                    totalBytes,
                    measured.Count,
                    totalCount,
                    IsComplete: measured.Count >= totalCount);
            }
        }
        finally
        {
            await linkedCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await workerTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static void SortSpaceUsageDescending(List<EntrySpaceUsage> list) =>
        list.Sort(static (a, b) =>
        {
            var cmp = b.Bytes.CompareTo(a.Bytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Entry.Name, b.Entry.Name);
        });
}
