using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Một tệp của thư mục update, đọc lại từ gói đang cài ghép với bản update vừa tạo.</summary>
/// <param name="Path">Đường dẫn trong gói, dấu "/".</param>
/// <param name="Size">Cỡ tệp trong thư mục update.</param>
/// <param name="Changed">Khác tệp đang cài (hoặc là tệp mới). False = giống hệt: bản update không có gì để mang cho tệp này.</param>
/// <param name="Inside">Ghép lại ra đúng từng byte của tệp trong thư mục update.</param>
public sealed record UpdatedFile(string Path, long Size, bool Changed, bool Inside);

/// <summary>
/// Bản update chỉ chứa phần đã đổi nên nhỏ hơn nhiều so với các tệp người dùng đưa vào, và nhìn vào nó thì không thấy tệp nào "nằm trong" cả. Ở đây ghép nó với
/// gói đang cài, đúng như PS5 làm, rồi so từng byte với thư mục update: tệp nào đã vào, tệp nào vốn giống bản đang cài nên chẳng đổi được gì.
/// </summary>
public static class UpdateFolderCheck
{
    private const int Chunk = 4 << 20;

    /// <summary>Tổng cỡ được so trọn; quá mức này thì tệp lớn chỉ so các đoạn rải đều, để một thư mục update hàng trăm GB không bắt người dùng đợi thêm nửa giờ.</summary>
    internal const long WholeLimit = 12L << 30;

    /// <summary>
    /// So các tệp dữ liệu. Bỏ qua sce_sys (param.json, ảnh và bảng của SDK luôn được viết lại) và tệp chương trình (đầu và đuôi SELF có thể được sửa).
    /// </summary>
    /// <param name="basePackage">Gói gốc đang cài; <paramref name="installed"/>: các bản update đã cài trên nó.</param>
    /// <param name="taken">Những tệp của thư mục update mà lượt tạo này thật sự đưa vào gói nguyên vẹn: tên trong gói và tệp nguồn.</param>
    public static IReadOnlyList<UpdatedFile> Run(string basePackage, IReadOnlyCollection<string> installed, string update, IEnumerable<(string Name, string Source)> taken, string passcode, string? temporaryFolder, CancellationToken cancellationToken, Action<double>? percent = null)
    {
        using var before = PackageReader.OpenInstalled(basePackage, installed, passcode, temporaryFolder, cancellationToken);
        using var after = PackageReader.OpenInstalled(basePackage, [.. installed, update], passcode, temporaryFolder, cancellationToken);
        var old = Index(before);
        var now = Index(after);
        var files = taken
            .Select(file => (file.Source, Name: file.Name.Replace('\\', '/').TrimStart('/'), Size: new FileInfo(file.Source).Length))
            .Where(file => !file.Name.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase) && !IsProgram(file.Source))
            .OrderBy(file => file.Size).ThenBy(file => file.Name, StringComparer.Ordinal)
            .ToList();
        var total = Math.Max(1, files.Sum(file => file.Size));
        var found = new List<UpdatedFile>(files.Count);
        long spent = 0, passed = 0;
        foreach (var (source, name, size) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var whole = spent + size <= WholeLimit;
            var mark = passed;
            found.Add(now.TryGetValue(name, out var entry)
                ? Compare(source, name, size, before, old.GetValueOrDefault(name), after, entry, whole, cancellationToken, done => percent?.Invoke((mark + done) * 100.0 / total))
                : new UpdatedFile(name, size, true, false));
            spent += whole ? size : 0;
            passed += size;
        }

        return found.OrderBy(file => file.Path, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, PackageEntry> Index(PackageReader reader)
    {
        var index = new Dictionary<string, PackageEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in reader.Entries.Where(entry => !entry.IsDirectory))
        {
            index.TryAdd(entry.Path.Replace('\\', '/').TrimStart('/'), entry);
        }

        return index;
    }

    private static UpdatedFile Compare(string source, string name, long size, PackageReader before, PackageEntry? old, PackageReader after, PackageEntry now, bool whole, CancellationToken cancellationToken, Action<long> progress)
    {
        if (now.Size != size)
        {
            return new UpdatedFile(name, size, true, false);
        }

        var changed = old == null || old.Size != size;
        using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        byte[] wanted = new byte[Chunk], given = new byte[Chunk], was = new byte[Chunk];
        // So thưa thì cứ 64 MB lấy một đoạn 4 MB, luôn có đoạn đầu và đoạn cuối.
        var step = whole ? Chunk : 16L * Chunk;
        for (long offset = 0; offset < size; offset = offset + step < size || offset + Chunk >= size ? offset + step : size - Chunk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(Chunk, size - offset);
            var at = offset;
            stream.Position = at;
            stream.ReadExactly(wanted, 0, count);
            var compareOld = !changed;
            Parallel.Invoke(
                () => Fill(after, now, at, given, count),
                () =>
                {
                    if (compareOld)
                    {
                        Fill(before, old!, at, was, count);
                    }
                });
            if (!wanted.AsSpan(0, count).SequenceEqual(given.AsSpan(0, count)))
            {
                return new UpdatedFile(name, size, true, false);
            }

            changed = changed || !wanted.AsSpan(0, count).SequenceEqual(was.AsSpan(0, count));
            progress(at + count);
        }

        // So thưa mà chưa thấy khác thì chưa kết luận được là giống: cứ coi như có đổi, để không báo nhầm với người dùng.
        return new UpdatedFile(name, size, changed || !whole, true);
    }

    private static void Fill(PackageReader reader, PackageEntry entry, long offset, byte[] buffer, int count)
    {
        var read = reader.ReadRange(entry, offset, buffer, count);
        if (read != count)
        {
            throw new EndOfStreamException(entry.Path);
        }
    }

    private static bool IsProgram(string path)
    {
        Span<byte> head = stackalloc byte[4];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        return stream.ReadAtLeast(head, 4, throwOnEndOfStream: false) == 4 &&
            (head.SequenceEqual("\u007fELF"u8) || head.SequenceEqual(new byte[] { 0x4F, 0x15, 0x3D, 0x1D }) || head.SequenceEqual(new byte[] { 0x54, 0x14, 0xF5, 0xEE }));
    }
}
