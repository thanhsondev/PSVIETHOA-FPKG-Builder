using System.Buffers.Binary;
using System.Diagnostics;
using LibProsperoPkg.PFS.Compression;
using LibProsperoPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// Kiểm tra một gói "chỉ update" cùng gói gốc của nó. Thư viện và img_verify đều không đọc được loại gói này, nên ở đây ghép hai tệp như máy sẽ làm (không ghi
/// gì ra đĩa) rồi xem mọi digest, các mục mã hoá và nội dung thật của game.
/// </summary>
public static class DeltaVerifier
{
    private const int Block = DeltaPackageImage.Block;
    private const int QuickSamples = 128;

    /// <param name="reference">Trạng thái mà bản cập nhật đứng trên: gói gốc, có thể kèm các bản cập nhật đã cài. Null = chỉ xem những gì nằm trong chính tệp cập nhật.</param>
    /// <param name="full">true: mọi khối của ảnh và mọi khối nội dung; false: vài trăm khối rải đều, ưu tiên dữ liệu mới.</param>
    public static ContentVerification Verify(string updatePath, DeltaReference? reference, string passcode, bool full, int workers, CancellationToken cancellationToken, Action<double>? progress = null)
    {
        var watch = Stopwatch.StartNew();
        var checks = new List<string>();
        var issues = new List<ContentVerificationIssue>();
        int files = 0, decoded = 0, counted = 0, verified = 0;
        long unpacked = 0;
        var blocks = 0;
        try
        {
            using var file = File.OpenHandle(updatePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var view = DeltaUpdateView.Open(file, ownsHandle: false);
            using var composite = reference == null ? DeltaPackageStack.OpenAlone(updatePath) : reference.Image.Stack.With(file);
            blocks = view.Table.Length;
            var fih = composite.Read(0, Block);
            var cnt = composite.Read((long)blocks * Block, checked((int)view.ContainerLength));
            Require(fih[0] == 0x7F && fih.AsSpan(1, 3).SequenceEqual("FIH"u8) && fih[5] == 0, "Update structure", "FIH header");
            Require(reference == null || fih.AsSpan(0xD0, 32).SequenceEqual(reference.Origin.Digest), "Base package", "the update was made for another base package");
            Require(reference == null || view.TargetDigest.AsSpan().SequenceEqual(reference.Image.Digest), "Base package", "the update was made for another state of the game");
            Require(BinaryPrimitives.ReadInt64LittleEndian(fih.AsSpan(0x58)) == (long)blocks * Block, "Update structure", "CNT position");
            if (issues.Count > 0)
            {
                return Result();
            }

            checks.Add(reference == null
                ? "Update container and relocation table are valid. The base package was not given: only the data in this file is checked."
                : "Update container, relocation table and base package digest are valid.");
            foreach (var error in DeltaCnt.FindDigestErrors(cnt, fih))
            {
                issues.Add(new ContentVerificationIssue("CNT digest", error));
            }

            var entries = DeltaCnt.ParseEntries(cnt);
            checks.Add($"CNT header and {entries.Count} entry digests were compared.");
            foreach (var (id, table) in new[] { (DeltaCnt.TargetRelocation, view.TargetTable), (DeltaCnt.OriginRelocation, view.OriginTable) })
            {
                Require(entries.FirstOrDefault(entry => entry.Id == id)?.Data is { Length: > 0 } head && table.AsSpan().StartsWith(head), "Relocation tables", $"CNT entry 0x{id:X} does not match its table");
            }
            PackageVerifier.AddProtectedEntries(read => ProtectedEntries.FindUnreadable((offset, size) => cnt.AsSpan(checked((int)offset), size).ToArray(), passcode, out read.Count), checks, issues);

            var superblock = composite.Read(BinaryPrimitives.ReadInt64LittleEndian(fih.AsSpan(0x20)), Block);
            Require(DeltaCnt.Sha3(superblock).AsSpan().SequenceEqual(fih.AsSpan(0x30, 32)), "Outer PFS", "superblock digest");
            var layoutSize = checked((int)BinaryPrimitives.ReadInt64LittleEndian(fih.AsSpan(0xA8)));
            var inner = BinaryPrimitives.ReadInt32LittleEndian(fih.AsSpan(0x90));
            var layout = composite.Read((inner + 1L) * Block, layoutSize);
            Require(DeltaCnt.Sha3(layout).AsSpan().SequenceEqual(fih.AsSpan(0xB0, 32)), "Outer PFS", "NAPS layout digest");
            var document = ProsperoNapsLayout.Parse(layout);
            var spans = ProsperoNapsImage.BuildPlan(document).Spans;
            files = document.Counts.NumFiles - 3;
            checks.Add("Outer-PFS superblock and NAPS layout are valid.");

            var data = CheckData(
                composite,
                entries,
                view.ReadSupplement(),
                document,
                spans,
                block => reference != null || IsNew(block),
                IsNew,
                full,
                workers,
                cancellationToken,
                progress);
            checks.AddRange(data.Checks);
            issues.AddRange(data.Issues);
            (counted, verified, decoded, unpacked) = (data.Total, data.Blocks, data.Files, data.Unpacked);

            bool IsNew(int block) => view.Table[block] >= DeltaRelocation.FromUpdate;
        }
        catch (AggregateException ex) when (!cancellationToken.IsCancellationRequested)
        {
            issues.Add(new ContentVerificationIssue("Update structure", ex.GetBaseException().Message));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            issues.Add(new ContentVerificationIssue("Update structure", ex.Message));
        }

        return Result();

        ContentVerification Result() => new(full, watch.Elapsed, checks.ToArray(), issues.ToArray(), files, decoded, counted, verified, unpacked);

        void Require(bool condition, string stage, string message)
        {
            if (!condition)
            {
                issues.Add(new ContentVerificationIssue(stage, message));
            }
        }
    }

    private sealed record DataCheck(List<string> Checks, List<ContentVerificationIssue> Issues, int Total, int Blocks, int Files, long Unpacked);

    /// <summary>
    /// Gói đầy đủ dạng rõ: mọi khối 64 KiB so với digest của gói, mọi khối nội dung được giải nén rồi so với SHA3-256 ghi lúc đọc nguồn. Thư viện chỉ thử xem
    /// có giải nén được không. Null khi gói không mang bảng SHA3 đọc được (gói mã hoá, gói rất cũ).
    /// </summary>
    internal static ContentVerification? VerifyFullPackage(string packagePath, int workers, CancellationToken cancellationToken, Action<double>? progress)
    {
        var watch = Stopwatch.StartNew();
        using var reference = OpenPlain(packagePath);
        if (reference?.Meta18?["ihsh"] is not { } hashes || DeltaMeta18.SpanOfRows(reference.Image.Naps, reference.Image.Spans, hashes.Length / 48) == null)
        {
            return null;
        }

        var image = reference.Image;
        var data = CheckData(image.Stack, image.Entries, image.Read(image.SupplementOffset, checked((int)(image.Length - image.SupplementOffset))), image.Naps, image.Spans, _ => true, _ => false, true, workers, cancellationToken, progress);
        return new ContentVerification(true, watch.Elapsed, data.Checks.ToArray(), data.Issues.ToArray(), image.Naps.Counts.NumFiles - 3, data.Files, data.Total, data.Blocks, data.Unpacked);

        static DeltaReference? OpenPlain(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (PackageVerifier.ReadFihSummary(stream).Marker != PackageVerifier.PlaintextMarker)
                    {
                        return null;
                    }
                }

                return DeltaReference.Open(path);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <param name="present">Khối (đếm từ khối FIH) có trong tay để đọc không.</param>
    /// <param name="preferred">Khối nên xem trước khi chỉ kiểm tra nhanh.</param>
    private static DataCheck CheckData(
        DeltaPackageStack package,
        IReadOnlyList<DeltaCntEntry> entries,
        byte[] supplement,
        NapsLayoutDocument document,
        IReadOnlyList<ProsperoNapsSpan> spans,
        Func<int, bool> present,
        Func<int, bool> preferred,
        bool full,
        int workers,
        CancellationToken cancellationToken,
        Action<double>? progress)
    {
        var checks = new List<string>();
        var issues = new List<ContentVerificationIssue>();
        int verified = 0, decoded = 0, badBlocks = 0, badSums = 0, badContent = 0;
        long unpacked = 0;
        var sums = Member(supplement, name => name.EndsWith("/playgo-chunk.crc", StringComparison.Ordinal));
        var stored = ProsperoImageDigests.ToStoredImageDigestTable(entries.First(entry => entry.Id == DeltaCnt.ImageDigests).Data);
        var blocks = stored.Length / 32;
        var picked = Pick(Enumerable.Range(1, blocks).Where(present).ToList(), preferred, full);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken };
        Parallel.ForEach(picked, options, () => new byte[Block], (index, _, buffer) =>
        {
            package.Read((long)index * Block, buffer);
            if (!DeltaCnt.Sha3(buffer).AsSpan().SequenceEqual(stored.AsSpan((index - 1) * 32, 32)))
            {
                Interlocked.Increment(ref badBlocks);
            }

            if (sums != null && (index + 1) * 4 <= sums.Length && Crc32C(buffer) != BinaryPrimitives.ReadUInt32LittleEndian(sums.AsSpan(index * 4)))
            {
                Interlocked.Increment(ref badSums);
            }

            progress?.Invoke(Interlocked.Increment(ref verified) * 30.0 / picked.Count);
            return buffer;
        }, _ => { });
        if (badBlocks > 0)
        {
            issues.Add(new ContentVerificationIssue("Image blocks", $"{badBlocks} of {picked.Count} blocks differ from their digest"));
        }

        if (badSums > 0)
        {
            issues.Add(new ContentVerificationIssue("PlayGo CRC", $"{badSums} of {picked.Count} blocks differ from playgo-chunk.crc"));
        }

        checks.Add($"{picked.Count} of {blocks} image blocks match their digests{(sums == null ? string.Empty : " and CRC32C values")}.");

        // Nội dung chưa nén so với SHA3-256 ghi trong naps_meta_18.
        var hashes = ReadContentHashes(supplement, document, spans);
        var inner = (long)document.Counts.NumOuterBlocks * Block;
        var whole = Enumerable.Range(1, blocks).All(present);
        var content = Pick(Enumerable.Range(0, spans.Count).Where(index => hashes[index] != null && present(FirstBlock(index)) && present(LastBlock(index))).ToList(), index => preferred(FirstBlock(index)), full);
        Parallel.ForEach(content, options, () => new DeltaWindowStream(whole ? new BufferedStream(package.OpenStream(), 1 << 17) : package.OpenStream(), Block, inner), (index, _, stream) =>
        {
            var data = NapsConstantBlocks.Decompress(stream, document, spans[index]);
            Interlocked.Add(ref unpacked, data.Length);
            if (!DeltaCnt.Sha3(data).AsSpan().SequenceEqual(hashes[index]))
            {
                Interlocked.Increment(ref badContent);
            }

            progress?.Invoke(30 + Interlocked.Increment(ref decoded) * 70.0 / content.Count);
            return stream;
        }, stream => stream.Dispose());
        if (badContent > 0)
        {
            issues.Add(new ContentVerificationIssue("Game data", $"{badContent} of {content.Count} blocks differ from the source"));
        }

        // Khối không có digest là phần mô tả của ảnh, không phải dữ liệu game: không tính, để lượt kiểm tra đầy đủ nói đúng là đã xem hết.
        checks.Add($"{content.Count} of {hashes.Count(hash => hash != null)} data blocks were unpacked and match the source.");
        return new DataCheck(checks, issues, blocks, verified, CountFiles(document, spans, Enumerable.Range(0, spans.Count).Where(index => hashes[index] != null).Except(content)), unpacked);

        int FirstBlock(int span) => (int)(1 + spans[span].StoredOffset / Block);
        int LastBlock(int span) => (int)(1 + (spans[span].StoredOffset + spans[span].CompressedLength - 1) / Block);
    }

    /// <summary>Số tệp đã đọc trọn: mọi tệp trừ những tệp có khối trong <paramref name="skipped"/>. Tệp rỗng không có khối nào nên luôn được tính.</summary>
    private static int CountFiles(NapsLayoutDocument document, IReadOnlyList<ProsperoNapsSpan> spans, IEnumerable<int> skipped)
    {
        var starts = document.FileOffsets.Take(document.Counts.NumFiles - 2).Select(file => (long)file.UncompressedOffsetStart).ToArray();
        var count = starts.Length - 1;
        var partly = new HashSet<int>();
        foreach (var span in skipped)
        {
            var start = (long)spans[span].UncompressedOffset;
            var end = start + (long)spans[span].UncompressedLength;
            var file = Array.BinarySearch(starts, start);
            for (file = file < 0 ? Math.Max(0, ~file - 1) : file; file < count && starts[file] < end; file++)
            {
                if (starts[file + 1] > Math.Max(start, starts[file]))
                {
                    partly.Add(file);
                }
            }
        }

        return count - partly.Count;
    }

    private static byte[]? Member(byte[] supplement, Func<string, bool> wanted)
    {
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(supplement), System.IO.Compression.ZipArchiveMode.Read);
        if (archive.Entries.FirstOrDefault(entry => wanted(entry.FullName)) is not { } member)
        {
            return null;
        }

        using var stream = member.Open();
        using var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }

    /// <summary>CRC-32C bằng lệnh của CPU, có trên mọi hệ điều hành (thư viện C thì không).</summary>
    private static uint Crc32C(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var word in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data))
        {
            crc = System.Numerics.BitOperations.Crc32C(crc, word);
        }

        return ~crc;
    }

    private static List<int> Pick(List<int> all, Func<int, bool> isNew, bool full)
    {
        if (full)
        {
            return all;
        }

        return Spread(all.Where(isNew).ToList()).Concat(Spread(all.Where(index => !isNew(index)).ToList())).ToList();

        static IEnumerable<int> Spread(List<int> items)
        {
            var step = Math.Max(1, (items.Count + QuickSamples - 1) / QuickSamples);
            return items.Where((_, position) => position % step == 0);
        }
    }

    /// <summary>SHA3-256 nội dung theo từng span; null cho phần đuôi (bảng khối đệm, metadata) không phải dữ liệu game.</summary>
    private static byte[]?[] ReadContentHashes(byte[] supplement, NapsLayoutDocument document, IReadOnlyList<ProsperoNapsSpan> spans)
    {
        var table = Member(supplement, name => name == "common/etc/naps_meta_18.dat") ?? throw new InvalidDataException("naps_meta_18.dat is missing.");
        var hashes = DeltaMeta18.Read(table)?["ihsh"] ?? throw new InvalidDataException("naps_meta_18.dat is unreadable.");
        var files = document.FileOffsets;
        var dataEnd = (long)files[^3].UncompressedOffsetStart;
        var rows = DeltaMeta18.SpanOfRows(document, spans, hashes.Length / 48) ?? throw new InvalidDataException("naps_meta_18.dat does not match the layout.");
        var result = new byte[]?[spans.Count];
        for (var row = 0; row < rows.Length; row++)
        {
            if (rows[row] is >= 0 and var span && spans[span].UncompressedOffset < dataEnd)
            {
                result[span] = hashes.AsSpan(row * 48 + 8, 32).ToArray();
            }
        }

        return result;
    }
}
