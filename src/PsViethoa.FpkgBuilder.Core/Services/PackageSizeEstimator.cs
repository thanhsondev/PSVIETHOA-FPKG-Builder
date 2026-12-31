using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using LibProsperoPkg.PFS.Compression;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Ps4.Native;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Gói sẽ lớn chừng nào.</summary>
/// <param name="Bytes">Cỡ tệp .pkg dự kiến.</param>
/// <param name="SourceBytes">Dữ liệu sẽ đi vào gói, chưa nén.</param>
/// <param name="Spread">Sai số chuẩn của <paramref name="Bytes"/>.</param>
/// <param name="IsFinal">Đã nén thử đủ; số trước đó còn nhích thêm.</param>
public sealed record PackageEstimate(long Bytes, long SourceBytes, long Spread, bool IsFinal)
{
    /// <summary>Ổ xuất nên còn trống chừng này: thêm hai lần sai số và một phần trăm để không hụt ở những byte cuối.</summary>
    public long SpaceNeeded => Math.Min(Bytes + Math.Max(2 * Spread, Bytes / 100) + (64L << 20), (long)(SourceBytes * DiskSpaceAdvisor.OutputFactor) + (64L << 20));
}

/// <summary>
/// Đoán cỡ gói trước khi đóng, bằng cách nén thử những khối rải đều khắp nguồn với đúng bộ nén và mức nén sẽ dùng. Dữ liệu game nén được từ gần như không tới còn một phần ba,
/// nên không có hệ số cố định nào nói đúng cho mọi game; nén thử vài nghìn khối thì sai một hai phần trăm và chỉ mất một hai giây. Khối trùng nhau được gói lưu một lần, ở đây thì không biết tới, nên số đoán hay cao hơn thật một chút. Nguồn chỉ được đọc.
/// </summary>
public static class PackageSizeEstimator
{
    private const int FewestSamples = 1024;
    private const int MostSamples = 4096;

    /// <summary>Ít mẫu hơn thế này thì con số còn nhảy cả chục phần trăm: chưa đáng đưa cho người dùng xem.</summary>
    private const int FirstAnswer = 128;

    /// <summary>Một khối nén thử cho chừng này dữ liệu, trong giới hạn hai hằng số trên.</summary>
    private const long BytesPerSample = 12L << 20;

    /// <summary>Đủ mẫu để tin được thì dừng ở mốc đầu; ổ cứng quay hay ổ mạng đọc nhảy cóc rất chậm, hết mốc sau thì trả lời bằng những gì đã đo.</summary>
    private static readonly TimeSpan Enough = TimeSpan.FromSeconds(2.5), Patience = TimeSpan.FromSeconds(8);

    private sealed record Item(string Path, long Length, Func<Stream> Open);

    /// <summary>
    /// Trả về null khi nguồn không đọc được hoặc không có gì để đóng. <paramref name="progress"/> nhận con số tạm sau mỗi lần số mẫu tăng gấp đôi.
    /// </summary>
    /// <param name="level">Mức Kraken; 0 = không nén.</param>
    /// <param name="without">Các thư mục (tính từ gốc game) không vào gói nào: dữ liệu của những DLC không chọn.</param>
    /// <param name="only">Chỉ tính những thư mục này: các gói DLC tách riêng, không kể gói game.</param>
    public static PackageEstimate? Estimate(string source, int level, Action<PackageEstimate>? progress, CancellationToken cancellationToken, IReadOnlyCollection<string>? without = null, IReadOnlyCollection<string>? only = null)
    {
        var format = level == 0 ? null : new Format(InnerModel.Unit, () => new KrakenSizer(level), 0.00107, 0.0008);
        switch (SourceLocator.Detect(source))
        {
            case SourceKind.Folder:
                return Measure(Kept(FolderItems(source, cancellationToken)), format, progress, cancellationToken);
            case SourceKind.Gp5Project:
                return Measure(Gp5ProjectInfo.Load(source).EnumerateFiles().Select(file => new Item(file.DestinationPath, file.Length, () => OpenFile(file.SourcePath))), format, progress, cancellationToken);
            case SourceKind.ExFatImage:
            {
                using var image = ExFatImage.Open(source);
                var root = SourceLocator.FindAppRoot(image) ?? image.Root;
                return Measure(Kept(image.Walk(root, child => !JunkFileFinder.IsJunkDirectoryName(child.Name)).Where(entry => !entry.IsDirectory).Select(entry => new Item(entry.RelativeTo(root), entry.Length, () => image.OpenRead(entry)))), format, progress, cancellationToken);
            }

            case SourceKind.UfsImage:
            {
                using var image = UfsImage.Open(source);
                var root = SourceLocator.FindAppRoot(image) ?? image.Root;
                return Measure(Kept(image.Walk(root, child => !JunkFileFinder.IsJunkDirectoryName(child.Name)).Where(entry => !entry.IsDirectory).Select(entry => new Item(entry.RelativeTo(root), entry.Length, () => image.OpenRead(entry)))), format, progress, cancellationToken);
            }

            default:
                return null;
        }

        IEnumerable<Item> Kept(IEnumerable<Item> items) =>
            items.Where(item => (without is not { Count: > 0 } || !IsIn(item, without)) && (only is not { Count: > 0 } || IsIn(item, only)));

        static bool IsIn(Item item, IReadOnlyCollection<string> folders) => folders.Any(folder => item.Path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Gói PS4 từ một thư mục game đã giải nén (có hoặc không có image0): mọi tệp trừ module đều được nén zlib từng khối 64 KiB.</summary>
    public static PackageEstimate? EstimatePs4(string folder, Action<PackageEstimate>? progress, CancellationToken cancellationToken)
    {
        var image = Path.Combine(folder, "image0");
        return Measure(FolderItems(Directory.Exists(image) ? image : folder, cancellationToken), new Format(Ps4InnerImage.BlockSize, () => new DeflateSizer(), 0.0012, 0.0001), progress, cancellationToken);
    }

    /// <summary>Cách một loại gói nén dữ liệu.</summary>
    /// <param name="Unit">Cỡ khối được nén riêng.</param>
    /// <param name="ImageTables">Các bảng và chữ ký chiếm chừng này phần của ảnh đã nén.</param>
    /// <param name="SourceTables">Các bảng chiếm thêm chừng này phần của dữ liệu chưa nén.</param>
    private sealed record Format(int Unit, Func<IBlockSizer> CreateSizer, double ImageTables, double SourceTables);

    /// <summary>Cỡ của một khối sau khi nén. Mỗi luồng một đối tượng.</summary>
    private interface IBlockSizer : IDisposable
    {
        int Size(ReadOnlyMemory<byte> plain);
    }

    private static FileStream OpenFile(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);

    private static IEnumerable<Item> FolderItems(string folder, CancellationToken cancellationToken)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo child)
                {
                    if (!JunkFileFinder.IsJunkDirectoryName(child.Name))
                    {
                        pending.Push(child);
                    }
                }
                else if (entry is FileInfo file)
                {
                    yield return new Item(Path.GetRelativePath(root, file.FullName).Replace('\\', '/'), file.Length, () => OpenFile(file.FullName));
                }
            }
        }
    }

    private static PackageEstimate? Measure(IEnumerable<Item> source, Format? format, Action<PackageEstimate>? progress, CancellationToken cancellationToken)
    {
        var files = new List<Item>();
        long stored = 0;
        foreach (var item in source)
        {
            var isSystem = item.Path.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase);
            if (item.Length == 0 || JunkFileFinder.IsJunkFileName(item.Path[(item.Path.LastIndexOf('/') + 1)..]) || (!isSystem && SonySdkProject.SkipReason(item.Path, NoExceptions) != null))
            {
                continue;
            }

            if (isSystem)
            {
                // Ảnh, cúp, license nằm nguyên trong phần đầu gói. Ảnh thiếu bản DDS thì gói thêm một bản cỡ một byte mỗi điểm ảnh.
                stored += item.Length;
            }
            else if (IsModule(item))
            {
                // Module chạy được không bao giờ bị nén.
                stored += item.Length;
            }
            else
            {
                files.Add(item);
            }
        }

        var data = files.Sum(file => file.Length);
        if (data + stored == 0)
        {
            return null;
        }

        if (format == null || data == 0)
        {
            return Result(data, 1, 0, true);
        }

        var unit = format.Unit;
        files.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
        var starts = new long[files.Count + 1];
        for (var index = 0; index < files.Count; index++)
        {
            starts[index + 1] = starts[index] + files[index].Length;
        }

        var count = (int)Math.Clamp(data / BytesPerSample, FewestSamples, MostSamples);
        count = (int)Math.Min(count, Math.Max(1, data / unit + files.Count));
        var order = Scattered(count);
        var clock = Stopwatch.StartNew();
        var gate = new object();
        double sum = 0, squares = 0;
        int next = 0, measured = 0, announced = FirstAnswer;
        Exception? failure = null;
        // Hàng chờ có thể đang đóng một game khác: chỉ mượn nửa số nhân, và nhường khi máy bận.
        var workers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount / 2, 1, 8)).Select(_ => new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "fpkg-estimate" }).ToList();
        workers.ForEach(worker => worker.Start());
        workers.ForEach(worker => worker.Join());
        cancellationToken.ThrowIfCancellationRequested();
        if (measured == 0)
        {
            throw failure ?? new IOException("No sample could be read.");
        }

        return Current(true);

        PackageEstimate Current(bool isFinal)
        {
            var mean = sum / measured;
            var variance = measured > 1 ? Math.Max(0, (squares - measured * mean * mean) / (measured - 1)) : 0;
            return Result(data, mean, Math.Sqrt(variance / measured), isFinal);
        }

        PackageEstimate Result(long bytes, double ratio, double error, bool isFinal)
        {
            // Gói PS5: digest mỗi sector 64 KiB của ảnh, và khoảng 210 byte cho mỗi khối 256 KiB của nguồn (đo trên gói thật).
            var image = bytes * ratio + stored;
            var tables = image * (format?.ImageTables ?? 0.001) + (bytes + stored) * (format?.SourceTables ?? 0.001) + (1 << 20);
            return new PackageEstimate((long)(image + tables), bytes + stored, (long)(bytes * error), isFinal);
        }

        void Work()
        {
            try
            {
                using var sizer = format.CreateSizer();
                var buffer = new byte[unit];
                while (!cancellationToken.IsCancellationRequested && Interlocked.Increment(ref next) - 1 is var turn && turn < count && (clock.Elapsed < (Volatile.Read(ref measured) >= FewestSamples ? Enough : Patience) || Volatile.Read(ref measured) == 0))
                {
                    // Mẫu thứ k đại diện cho đoạn thứ k trong count đoạn bằng nhau của toàn bộ dữ liệu; lấy khối chứa điểm giữa đoạn.
                    var position = (long)((order[turn] + 0.5) * data / count);
                    var file = Array.BinarySearch(starts, position) is >= 0 and var exact ? exact : ~Array.BinarySearch(starts, position) - 1;
                    while (files[file].Length == 0)
                    {
                        file++;
                    }

                    double ratio;
                    try
                    {
                        var offset = (position - starts[file]) / unit * unit;
                        var size = (int)Math.Min(unit, files[file].Length - offset);
                        using var stream = files[file].Open();
                        stream.Position = offset;
                        stream.ReadExactly(buffer, 0, size);
                        ratio = (double)sizer.Size(buffer.AsMemory(0, size)) / size;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        // Khối hỏng thì bỏ qua: lúc đóng gói thật nó sẽ được báo đúng tên.
                        failure = ex;
                        continue;
                    }

                    lock (gate)
                    {
                        sum += ratio;
                        squares += ratio * ratio;
                        measured++;
                        if (measured == announced && measured < count)
                        {
                            announced *= 2;
                            progress?.Invoke(Current(false));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }
    }

    private static readonly HashSet<string> NoExceptions = [];

    private static readonly HashSet<string> ModuleExtensions = new(StringComparer.OrdinalIgnoreCase) { ".prx", ".sprx", ".self", ".elf", ".bin", ".exe" };

    /// <summary>Module SELF, nhận theo nội dung như engine. Chỉ mở những tệp có đuôi của module, và chỉ khi đủ lớn để đáng kể.</summary>
    private static bool IsModule(Item item)
    {
        var name = item.Path[(item.Path.LastIndexOf('/') + 1)..];
        if (item.Length < 64 << 10 || !ModuleExtensions.Contains(Path.GetExtension(name)) || (Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase) && !name.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        try
        {
            using var stream = item.Open();
            Span<byte> magic = stackalloc byte[4];
            return stream.ReadAtLeast(magic, 4, false) == 4 && BinaryPrimitives.ReadUInt32LittleEndian(magic) is 0xEEF51454 or 0x1D3D154F or 0x464C457F;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return true;
        }
    }

    /// <summary>0..count-1 theo thứ tự đảo bit: dừng ở đâu thì những số đã qua cũng rải đều khắp dãy.</summary>
    private static int[] Scattered(int count)
    {
        var bits = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Max(1, count - 1));
        return Enumerable.Range(0, 1 << bits).Select(value =>
        {
            var reversed = 0;
            for (var bit = 0; bit < bits; bit++)
            {
                reversed |= (value >> bit & 1) << (bits - 1 - bit);
            }

            return reversed;
        }).Where(value => value < count).ToArray();
    }

    /// <summary>Bộ nén nhanh của ứng dụng, hoặc bộ nén .NET của LibProsperoPkg ở nơi không có nó (Windows).</summary>
    private sealed class KrakenSizer(int level) : IBlockSizer
    {
        /// <summary>Phần đầu và bảng khối mà vỏ PFSC thêm quanh một khối duy nhất.</summary>
        private static readonly int Overhead = CompressedPfsFileWriter.WriteStored(new byte[InnerModel.Unit], 7, InnerModel.Unit, ProsperoPfsCompressionFormat.Version2).Length - InnerModel.Unit;

        private readonly BlockEncoder? _fast = FastNative.IsAvailable ? new BlockEncoder(level) : null;

        public int Size(ReadOnlyMemory<byte> plain) => _fast != null
            ? _fast.Encode(plain).StoredSize
            : Math.Clamp(CompressedPfsFileWriter.WriteCompressed(plain.Span, level, InnerModel.Unit, true, ProsperoPfsCompressionFormat.Version2).Length - Overhead, 0, plain.Length);

        public void Dispose() => _fast?.Dispose();
    }

    private sealed class DeflateSizer : IBlockSizer
    {
        private readonly Ps4Deflate _deflate = new();
        private readonly byte[] _scratch = new byte[Ps4ImageWriter.CompressLimit + 0x14000];

        public int Size(ReadOnlyMemory<byte> plain) => _deflate.Compress(plain.Span, _scratch, Ps4ImageWriter.CompressLimit) is > 0 and var size ? Math.Min(size, plain.Length) : plain.Length;

        public void Dispose() => _deflate.Dispose();
    }
}
