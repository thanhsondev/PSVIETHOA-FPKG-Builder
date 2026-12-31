using System.Security.Cryptography;
using System.Text;
using LibOrbisPkg.PKG;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Tuỳ chọn của một lượt đóng gói bằng engine tự viết.</summary>
internal sealed record Ps4NativeOptions
{
    /// <summary>Digest toàn ảnh (chế độ đầy đủ). Tắt thì gói mang cờ "bỏ digest" như <c>--skip_digest</c>.</summary>
    public bool FullDigest { get; init; }

    public int Threads { get; init; } = Environment.ProcessorCount;

    /// <summary>sce_sys/about/right.sprx đưa vào game và bản update; null thì gói không có tệp này.</summary>
    public byte[]? RightModule { get; init; }

    /// <summary>Chỉ để so với gói của Publishing Tools: dùng đúng seed của gói kia thì mọi byte mã hoá so được.</summary>
    public byte[]? Seed { get; init; }

    /// <summary>Chỉ để kiểm thử đường đi của gói lớn hơn bộ nhớ.</summary>
    public long PendingLimit { get; init; } = Ps4ImageWriter.DefaultPendingLimit;

    public Action<string, string>? Log { get; init; }

    /// <summary>Không dời dữ liệu của gói lớn về đúng chỗ (<see cref="Ps4ImageWriter.KeepUnusedBlocks"/>).</summary>
    public bool KeepUnusedBlocks { get; init; }

    /// <summary>Lượt dời dữ liệu của gói lớn: (số byte đã xong, tổng).</summary>
    public Action<long, long>? MoveProgress { get; init; }

    /// <summary>Byte nguồn đã đọc.</summary>
    public Action<long>? Progress { get; init; }

    /// <summary>Bắt đầu tính digest toàn ảnh, rồi số byte đã đọc.</summary>
    public Action<long, long>? DigestProgress { get; init; }
}

/// <summary>
/// Đóng gói PS4 không cần orbis-pub-cmd: đọc GP4, dựng ảnh PFS nén, metadata, digest và chữ ký gói giả theo đúng những gì đo được từ Publishing
/// Tools 3.87. Một lượt đọc nguồn, dùng mọi nhân, không có tệp tạm.
/// </summary>
internal static class Ps4NativeBuilder
{
    private const string SystemFolder = "sce_sys/";
    private const string RightPath = "sce_sys/about/right.sprx";

    /// <summary>Thứ tự các mục trong thân gói: (id đầu, id cuối).</summary>
    private static readonly (uint First, uint Last)[] BodyOrder =
    [
        (0x1001, 0x1003), (0x1008, 0x100A), (0x400, 0x401), (0x408, 0x408), (0x407, 0x407), (0x1000, 0x1000), (0x1200, 0x121F), (0x1220, 0x1220), (0x1006, 0x1006),
        (0x1241, 0x125F), (0x1280, 0x129F), (0x12A0, 0x12A0), (0x12C0, 0x12DF), (0x1240, 0x1240), (0x100D, 0x100D), (0x1004, 0x1005), (0x1260, 0x127F), (0x1400, 0x14FF),
        (0x100B, 0x100C), (0x100E, 0x100E), (0x1600, 0x17FF), (0x402, 0x403), (0x409, 0x409),
    ];

    /// <summary>Đóng gói vào <paramref name="folder"/>, trả về đường dẫn PKG. Lỗi hay huỷ thì tệp dở bị xoá.</summary>
    public static string Build(string projectPath, string folder, Ps4NativeOptions options, CancellationToken token)
    {
        var project = Ps4NativeProject.Load(projectPath);
        Ps4SourceCheck.Paths(project.Files, project.Directories);
        Ps4SourceCheck.SourcesExist(project.Files);
        var isApplication = project.Kind is Ps4VolumeKind.Application or Ps4VolumeKind.Patch;
        var isPatch = project.Kind == Ps4VolumeKind.Patch;
        var reference = isPatch ? Ps4BaseReference.Read(project.ApplicationPath, project.Passcode) : null;
        if (reference != null && Ps4SourceCheck.PlayGoOfPatch(reference.PlayGoChunkDat, project.PlayGo) is { } warning)
        {
            options.Log?.Invoke("[Warn]\t" + warning, Ps4LogLevel.Warn);
        }

        var unixTime = new DateTimeOffset(project.Timestamp.ToUniversalTime()).ToUnixTimeSeconds();

        var systemFiles = new SortedDictionary<uint, (string Name, string Source)>();
        var imageFiles = new List<Ps4ImageFile>();
        uint sdk = 0;
        foreach (var file in project.Files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Target.StartsWith(SystemFolder, StringComparison.Ordinal) && EntryNames.NameToId.TryGetValue(file.Target[SystemFolder.Length..], out var id))
            {
                systemFiles.Add((uint)id, (file.Target[SystemFolder.Length..], file.Source));
                continue;
            }

            var length = new FileInfo(file.Source).Length;
            Ps4Content content = new Ps4FileContent(file.Source, length);
            var kind = Ps4SelfFile.Kind.Other;
            if (length >= 4)
            {
                var head = new byte[4];
                using (var cache = new Ps4ReadCache())
                {
                    content.Read(0, head, cache);
                }

                kind = Ps4SelfFile.Identify(head);
                if (kind != Ps4SelfFile.Kind.Other)
                {
                    var data = content.ReadAll();
                    sdk = Math.Max(sdk, Ps4SelfFile.SdkVersion(data));
                    if (kind == Ps4SelfFile.Kind.Elf)
                    {
                        if (!Ps4SelfFile.CanConvert(data))
                        {
                            throw Ps4SourceCheck.Elf(file.Target);
                        }

                        content = new Ps4MemoryContent(Ps4SelfFile.MakeFakeSelf(data));
                        options.Log?.Invoke(Loc.F("Ps4.Native.ElfConverted", file.Target), Ps4LogLevel.Info);
                    }
                }
            }

            imageFiles.Add(new Ps4ImageFile(file.Target, content)
            {
                Compress = file.Compress && kind == Ps4SelfFile.Kind.Other && length > 0,
                Chunks = file.Chunks,
            });
        }

        if (!systemFiles.TryGetValue(0x1000, out var sfoFile))
        {
            throw new FileNotFoundException(Loc.T("Ps4.Project.NoSfo"));
        }

        Ps4SystemParameters parameters;
        try
        {
            parameters = new Ps4SystemParameters(File.ReadAllBytes(sfoFile.Source));
        }
        catch (InvalidDataException)
        {
            throw new Ps4RejectedException("Specified path does not exist. (param.sfo)");
        }

        Ps4SourceCheck.Parameters(parameters, project);
        // Tệp công cụ tự thêm vào ảnh, đứng trước tệp của game; discmap được tạo sau, khi đã biết phiên bản hệ thống.
        var generated = new List<Ps4ImageFile>();
        if (isApplication)
        {
            if (options.RightModule != null && imageFiles.All(f => f.Path != RightPath))
            {
                generated.Add(new Ps4ImageFile(RightPath, new Ps4MemoryContent(options.RightModule)));
            }

            if (reference != null)
            {
                generated.Add(new Ps4ImageFile(Ps4DiscMap.BaseName, new Ps4MemoryContent(reference.DiscMap)) { Compress = true });
            }

            parameters.ApplyApplication(sdk, reference?.SdkVersion ?? sdk, new[] { Ps4Requirements.SystemVersion(systemFiles.Keys, parameters), project.PlayGo.RequiredVersion, Ps4DiscMap.RequiredVersion([.. generated, .. imageFiles]), isPatch ? Ps4SystemParameters.PatchVersion : 0, reference?.SystemVersion ?? 0 }.Max(), project.ApplicationType);
            if (parameters.SdkVersion != 0)
            {
                options.Log?.Invoke(Loc.F("Ps4.Native.SdkVersion", $"{parameters.SdkVersion >> 24:x2}.{parameters.SdkVersion >> 12 & 0xFFF:x3}"), Ps4LogLevel.Info);
            }
        }

        parameters.SetToolInfo(project.Created, project.StorageType, 0, 0, 0);

        // ── Mục metadata ngoài PFS ──
        var entries = new List<Ps4Entry>();
        void Add(uint id, string name, byte[] data, uint flags1 = 0, uint flags2 = 0) => entries.Add(new Ps4Entry(id, name, data) { Flags1 = flags1, Flags2 = flags2 });
        foreach (var (id, (name, source)) in systemFiles)
        {
            token.ThrowIfCancellationRequested();
            var hidden = id is 0x402 or 0x403;
            var data = id == 0x1000 ? parameters.ToBytes() : File.ReadAllBytes(source);
            switch (id)
            {
                case 0x402:
                    Ps4SourceCheck.NpTitle(data, project.ContentId, null);
                    break;
                case 0x1240:
                    Ps4SourceCheck.Sound(data);
                    break;
                default:
                    if (Ps4Dds.TargetId(id) != null)
                    {
                        Ps4SourceCheck.Picture(id, name, data);
                    }

                    break;
            }

            Add(id, hidden ? string.Empty : name, data, hidden ? 0x80000000 : 0, hidden ? 0x3000u : 0);
            if (isApplication && parameters.SystemVersion >= Ps4SystemParameters.DdsVersion && Ps4Dds.TargetId(id) is { } dds)
            {
                Add(dds, Path.ChangeExtension(name, ".dds"), Ps4Dds.Encode(data, name, token));
            }
        }

        Add(0x409, string.Empty, new byte[0x2000]);
        if (isPatch && options.FullDigest)
        {
            Add(0x408, string.Empty, []);
        }

        var contentType = project.Kind switch { Ps4VolumeKind.AddContent => 0x1B, Ps4VolumeKind.AddContentNoData => 0x1C, _ => 0x1A };
        if (!isPatch)
        {
            var key = project.EntitlementKey.Length == 32 ? Convert.FromHexString(project.EntitlementKey) : null;
            Add(0x400, string.Empty, Ps4PackageBody.License(project.ContentId, contentType, key), 0x80000000, 0x3000);
            Add(0x401, string.Empty, Ps4PackageBody.LicenseInfo(project.ContentId, contentType, key), 0x80000000, 0x2000);
        }

        // ── Ảnh bên trong ──
        var systemVersion = parameters.SystemVersion;
        Ps4ImageFile? discMap = null;
        var discMapBytes = 0;
        if (isApplication)
        {
            var name = isPatch ? Ps4DiscMap.PatchName : Ps4DiscMap.BaseName;
            var records = Ps4DiscMap.RecordBytes([.. generated, .. imageFiles]);
            discMap = new Ps4ImageFile(name, new Ps4ZeroContent(Ps4DiscMap.FileSize(systemVersion, records)));
            discMapBytes = records + Ps4DiscMap.RecordBytes([discMap]) - Ps4DiscMap.HeaderSize; // tệp này có bản ghi của chính nó
            generated.Add(discMap);
            imageFiles.InsertRange(0, generated);
        }

        // Bản update theo SDK cao hơn trong hai SDK của nó và của base.
        var newestSdk = Math.Max(parameters.SdkVersion, reference?.SdkVersion ?? 0);
        var dataVersion = newestSdk >= Ps4SystemParameters.PlayGoSdkVersion ? newestSdk : 0;
        var image = Ps4InnerImage.Build(imageFiles, project.Directories, unixTime, dataVersion != 0);
        var extents = isApplication ? Extents(image) : [];
        var patchGo = isPatch && systemVersion >= Ps4SystemParameters.PatchGoVersion;
        if (isApplication)
        {
            Add(0x1001, "playgo-chunk.dat", project.PlayGo.BuildChunkDat(project.ContentId, extents.Select(e => new Ps4PlayGoExtent(e.Chunks, 0, 0, 0, 0)).ToArray(), dataVersion, patchGo));
            Add(0x1002, "playgo-chunk.sha", []);
            Add(0x1003, "playgo-manifest.xml", project.PlayGo.BuildManifest());
            if (reference != null)
            {
                Add(0x1008, "app/playgo-chunk.dat", reference.PlayGoChunkDat);
            }
        }

        entries.Sort((a, b) => Rank(a.Id).CompareTo(Rank(b.Id)));
        var newKeys = systemVersion >= Ps4SystemParameters.NewKeysVersion;
        var seed = options.Seed ?? SHA256.HashData(Encoding.UTF8.GetBytes($"PSVIETHOA|{project.ContentId}|{project.Kind}|{parameters["APP_VER"]}|{parameters["VERSION"]}"))[..16];
        var body = new Ps4PackageBody(project.ContentId, project.Passcode, entries, isPatch, newKeys ? seed : null);
        var keys = new Ps4OuterKeys(body.Ekpfs, seed, newKeys);
        var chunkHashes = isApplication ? body.Find(0x1002) : null;
        Ps4OuterLayout LayoutFor(long dataLength)
        {
            var blocks = (dataLength + Ps4InnerImage.BlockSize - 1) / Ps4InnerImage.BlockSize;
            var layout = new Ps4OuterLayout(0, Ps4ImageWriter.IndirectBlocksFor(blocks));
            long offset = 0;
            while (true)
            {
                var packageBlocks = offset / Ps4InnerImage.BlockSize + layout.DataBlock + blocks;
                var next = body.OffsetWith(e => e.Id switch { 0x1002 => 4 * packageBlocks, 0x408 => Ps4DeltaInfo.FileSize(layout.DataBlock + blocks), _ => e.Data.Length });
                if (next == offset)
                {
                    break;
                }

                offset = next;
            }

            return layout with { PfsOffset = offset };
        }

        var target = Path.Combine(folder, FileName(project, parameters));
        try
        {
            using var output = File.OpenHandle(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            Ps4ImageResult? result = null;
            UInt128[]? hashes = null;
            if (project.Kind != Ps4VolumeKind.AddContentNoData)
            {
                var writer = new Ps4ImageWriter(image, output, keys, LayoutFor, unixTime, options.Threads, options.Progress, token)
                {
                    PendingLimit = options.PendingLimit,
                    KeepUnusedBlocks = options.KeepUnusedBlocks,
                    MoveProgress = options.MoveProgress,
                    BlockHashes = isPatch && options.FullDigest ? new UInt128[image.TotalBlocks] : null,
                };
                result = writer.Run(discMap, discMapBytes, discMap == null ? null : (offsets, layout, blocks) =>
                    Ps4DiscMap.Build(imageFiles, offsets, layout.PfsOffset + layout.DataBlock * Ps4InnerImage.BlockSize, layout.PfsOffset / Ps4InnerImage.BlockSize + blocks, systemVersion));
                hashes = writer.BlockHashes;
            }

            token.ThrowIfCancellationRequested();
            Finish(project, options, parameters, reference, body, chunkHashes, extents, dataVersion, result, hashes, seed, newKeys, contentType, output, token);
            return target;
        }
        catch
        {
            try
            {
                File.Delete(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    /// <summary>Phần chỉ biết sau khi ảnh đã ghi xong: kích thước trong param.sfo, PlayGo, digest, header.</summary>
    private static void Finish(Ps4NativeProject project, Ps4NativeOptions options, Ps4SystemParameters parameters, Ps4BaseReference? reference, Ps4PackageBody body, Ps4Entry? chunkHashes,
        IReadOnlyList<(int[] Chunks, long First, long Count)> extents, uint dataVersion, Ps4ImageResult? result, UInt128[]? hashes, byte[] seed, bool newKeys, int contentType, SafeFileHandle output, CancellationToken token)
    {
        var patchGo = reference != null && parameters.SystemVersion >= Ps4SystemParameters.PatchGoVersion;
        var pfsOffset = result?.Layout.PfsOffset ?? body.BareSize;
        byte[] signed = new byte[32], full = new byte[32];
        var referable = 0;
        if (result != null)
        {
            parameters.SetToolInfo(project.Created, project.StorageType, result.PackageSize, pfsOffset, result.CacheSize);
            body.Find(0x1000).Data = parameters.ToBytes();
            if (chunkHashes != null)
            {
                chunkHashes.Data = result.ChunkHashes;
                body.Find(0x1001).Data = project.PlayGo.BuildChunkDat(project.ContentId, PackageExtents(extents, result), dataVersion, patchGo);
            }

            var first = new byte[Ps4InnerImage.BlockSize];
            RandomAccess.Read(output, first, pfsOffset);
            signed = SHA256.HashData(first);
            if (options.FullDigest)
            {
                full = ImageDigest(output, pfsOffset, result.PfsSize, options.DigestProgress, token);
            }

            if (hashes != null && reference != null)
            {
                using var origin = new Ps4NativePackage(project.ApplicationPath, project.Passcode);
                var delta = Ps4DeltaInfo.Build(origin, result, hashes, Ps4PackageBody.ContentDigest(project.ContentId, contentType, full, parameters.MajorDigest()), reference.ContentDigest, seed,
                    options.Threads, options.DigestProgress, token);
                referable = delta.Blocks;
                if (referable > 0)
                {
                    body.Find(0x408).Data = delta.Data;
                }
                else
                {
                    body.Remove(0x408); // không có khối nào dùng lại được: gói không mang bảng này
                }

                options.Log?.Invoke(Loc.F("Ps4.Native.Referable", Formatters.Size((long)referable * Ps4InnerImage.BlockSize), Formatters.Size(result.PackageSize)), Ps4LogLevel.Info);
            }
        }

        body.Place();
        var info = new Ps4HeaderInfo(contentType,
            project.Kind switch { Ps4VolumeKind.Patch => patchGo ? 0x62300000u : 0x62100000u, Ps4VolumeKind.AddContentNoData => 0x08000000, _ => 0x0A000000 },
            options.FullDigest || result == null, contentType == 0x1A, reference?.ContentDigest, reference?.GameDigest, referable);
        RandomAccess.Write(output, body.Build(info, parameters, result, newKeys ? seed : null, signed, full, pfsOffset), 0);
    }

    internal static byte[] ImageDigest(SafeFileHandle file, long offset, long length, Action<long, long>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var current = new byte[8 << 20];
        var next = new byte[8 << 20];
        long done = 0;
        var reading = Task.Run(() => RandomAccess.Read(file, current.AsSpan(0, (int)Math.Min(current.Length, length)), offset), token);
        while (done < length)
        {
            token.ThrowIfCancellationRequested();
            var read = reading.GetAwaiter().GetResult();
            if (read <= 0)
            {
                throw new EndOfStreamException();
            }

            (current, next) = (next, current);
            done += read;
            if (done < length)
            {
                var from = done;
                var into = current;
                reading = Task.Run(() => RandomAccess.Read(file, into.AsSpan(0, (int)Math.Min(into.Length, length - from)), offset + from), token);
            }

            hash.AppendData(next, 0, read);
            progress?.Invoke(done, length);
        }

        return hash.GetHashAndReset();
    }

    /// <summary>Các đoạn PlayGo: dãy tệp liền nhau có cùng tập chunk; metadata của ảnh và tệp hệ thống thuộc chunk 0.</summary>
    private static List<(int[] Chunks, long First, long Count)> Extents(Ps4InnerImage image)
    {
        var extents = new List<(int[] Chunks, long First, long Count)> { ([0], 0, image.MetadataBlocks) };
        foreach (var file in image.Files)
        {
            var last = extents[^1];
            if (last.Chunks.SequenceEqual(file.Chunks))
            {
                extents[^1] = last with { Count = last.Count + file.Blocks };
            }
            else
            {
                extents.Add((file.Chunks, file.StartBlock, file.Blocks));
            }
        }

        return extents;
    }

    private static Ps4PlayGoExtent[] PackageExtents(IReadOnlyList<(int[] Chunks, long First, long Count)> extents, Ps4ImageResult result)
    {
        var start = result.Layout.PfsOffset + result.Layout.DataBlock * Ps4InnerImage.BlockSize;
        return extents.Select((extent, i) =>
        {
            var from = i == 0 ? 0 : (start + result.BlockOffsets[extent.First]) >> 16;
            var to = i == extents.Count - 1 ? result.PackageSize >> 16 : ((start + result.BlockOffsets[extent.First + extent.Count] - 1) >> 16) + 1;
            return new Ps4PlayGoExtent(extent.Chunks, from, to - from, extent.First, extent.Count);
        }).ToArray();
    }

    private static int Rank(uint id)
    {
        for (var i = 0; i < BodyOrder.Length; i++)
        {
            if (id >= BodyOrder[i].First && id <= BodyOrder[i].Last)
            {
                return (i << 16) + (int)(id - BodyOrder[i].First);
            }
        }

        return int.MaxValue;
    }

    /// <summary>Tên tệp như Publishing Tools đặt: CONTENT_ID-A0100-V0100.pkg.</summary>
    private static string FileName(Ps4NativeProject project, Ps4SystemParameters parameters)
    {
        static string Digits(string version) => version.Length == 5 ? version.Remove(2, 1) : "0000";
        return $"{project.ContentId}-A{Digits(parameters["APP_VER"])}-V{Digits(parameters["VERSION"])}.pkg";
    }
}
