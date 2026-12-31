using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using LibProsperoPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>Mọi thứ cần để ghi một gói đầy đủ.</summary>
public sealed class NativePackageInput
{
    public required string ContentId { get; init; }

    public required string Passcode { get; init; }

    /// <summary>Dự án GP5 mà SDK Sony nhận (phần chunk_info).</summary>
    public required string ProjectPath { get; init; }

    /// <summary>Tệp của ảnh trong theo thứ tự ghi.</summary>
    public required IReadOnlyList<InnerFile> Files { get; init; }

    /// <summary>Thư mục phải có dù rỗng.</summary>
    public required IReadOnlyList<string> Folders { get; init; }

    /// <summary>CNT mẫu do LibProsperoPkg dựng: ảnh, license, khoá gói, bảng UCP… (<see cref="NativePackageBuilder"/>).</summary>
    public required byte[] ContainerTemplate { get; init; }

    public required byte[] ParamJson { get; init; }

    public required byte[] ScenarioJson { get; init; }

    public required int Level { get; init; }

    public int Threads { get; init; }

    public Func<int>? LiveThreads { get; init; }

    public required DateTimeOffset BuildTime { get; init; }

    public required string OutputPath { get; init; }

    /// <summary>Gọi khi ghi lỗi vì đĩa đầy: true = thử lại.</summary>
    public Func<string, bool>? DiskFull { get; init; }

    /// <summary>
    /// Gói nội dung thêm (DLC có dữ liệu). CNT mẫu đã là của một gói DLC nên param.json và license giữ nguyên; PlayGo chỉ có một chunk và không đọc dự án GP5 nào.
    /// </summary>
    public bool IsAddon { get; init; }

    /// <summary>Đã đọc, tổng cộng, đã ghi ra gói (byte). Gọi liên tục từ luồng xếp chỗ, người nhận tự giãn nhịp.</summary>
    public Action<long, long, long>? Progress { get; init; }
}

/// <summary>
/// Ghi gói PS5 đầy đủ dạng PLAINTEXT_NOAUTH với cùng cấu trúc Publishing Tools tạo ra: thứ tự tệp, chỗ của từng khối, bảng NAPS, PlayGo, CNT và phần
/// phụ. Ảnh trong đi thẳng vào tệp gói, không qua tệp tạm.
/// </summary>
public static class NativePackageWriter
{
    private const int Sector = InnerModel.Sector;
    private const uint UpgradableFlag = 0x08000000;
    /// <summary>Các mục đứng đầu thân CNT, theo thứ tự này; sau chúng là các mục mã hoá rồi mọi mục còn lại, mỗi nhóm theo số hiệu.</summary>
    private static readonly List<uint> SystemEntries = [DeltaCnt.EntryKeys, DeltaCnt.ImageKey, DeltaCnt.GeneralDigests, DeltaCnt.Metas, DeltaCnt.Digests, DeltaCnt.Names, DeltaCnt.ParamJson];

    private const uint LicenseInfo = 0x401;
    internal const uint PlayGoPaths = 0x2010;
    internal const uint PlayGoFileMap = 0x2011;

    public static void Write(NativePackageInput input, Action<string> report, CancellationToken cancellationToken)
    {
        var seconds = input.BuildTime.ToUnixTimeSeconds();
        var nanoseconds = (uint)(input.BuildTime.Millisecond * 1_000_000);
        var playGo = input.IsAddon ? PlayGoTable.Single() : PlayGoTable.Read(input.ProjectPath);
        var tree = new InnerTree(input.Files, input.Folders);
        var folder = Path.GetDirectoryName(Path.GetFullPath(input.OutputPath))!;
        var staging = Path.Combine(folder, "." + Path.GetFileName(input.OutputPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".build.tmp");
        try
        {
            using (var output = File.OpenHandle(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.None))
            {
                FastNative.BypassCache(output);
                using var writer = new InnerImageWriter(
                    output, Sector, input.Level, input.Threads, input.LiveThreads,
                    ex => IsDiskFull(ex) && input.DiskFull?.Invoke(input.OutputPath) == true, cancellationToken);
                report("[inner] Inner data compression and write: started.");
                var placer = new SequentialPlacer();
                var percent = -1;
                var data = writer.Write(tree.Files, placer, (done, total) =>
                {
                    input.Progress?.Invoke(done, total, Sector + placer.Position);
                    var now = (int)(done * 100 / Math.Max(1, total));
                    if (now != percent)
                    {
                        percent = now;
                        report($"[inner]   data {now,3}%");
                    }
                });
                report("[inner] Inner data compression and write: complete.");
                report("[stage 2/5] Writing the file system tables and the block map...");
                var model = Complete(tree, data, input.Level, seconds, nanoseconds);
                var (blockInfo, metadata, length) = placer.Finish(model);
                writer.PadTo(blockInfo);
                writer.Append(NapsTables.PaddingBytes(model));
                writer.PadTo(metadata);
                writer.Append(model.StoredMetadata);
                writer.Finish(length);
                cancellationToken.ThrowIfCancellationRequested();

                var plan = new PhysicalPlan([.. data.Offsets], blockInfo, metadata, length);
                var layout = NapsTables.Layout(model, plan);
                report("[stage 3/5] Writing the outer file system...");
                var outer = OuterImage.Build(writer.Digests, model.LogicalSize, layout, seconds, nanoseconds);
                writer.WriteAt(outer.Tail, Sector + length);

                report("[stage 4/5] Sealing the package metadata...");
                var containerOffset = Sector + outer.Size;
                var fih = BuildHeader(model, plan, outer, layout, input.ParamJson);
                List<ChunkExtent> chunks = [.. placer.Extents, new(InnerModel.MetadataChunk, blockInfo, length - blockInfo)];
                var chunkTable = playGo.Build(input.ContentId, PackageExtents(placer.Extents, blockInfo, containerOffset));
                var container = BuildContainer(input, fih, outer, chunkTable, tree);
                writer.WriteAt(fih, 0);
                writer.WriteAt(container, containerOffset);

                report("[stage 5/5] Writing the supplement...");
                var extents = NapsTables.Meta300(chunks);
                var members = new List<(string Path, byte[] Data)>
                {
                    ("common/etc/naps_meta_18.dat", NapsTables.Meta18(model, plan, extents, extents, extents, writer.Digests, writer.Crcs)),
                    ("common/etc/naps_meta_300.dat", extents),
                    ("common/etc/naps_meta_301.dat", extents),
                    ("common/etc/naps_meta_302.dat", extents),
                    ("common/etc/naps_meta_308.dat", extents),
                    ("common/etc/playgo-chunk.dat", chunkTable),
                    ("config/" + input.ContentId + "/playgo-chunk.crc", [.. SectorCrcs(fih), .. writer.Crcs, .. SectorCrcs(outer.Tail), .. SectorCrcs(container)]),
                };
                if (!input.IsAddon)
                {
                    members.Add(("config/" + input.ContentId + "/playgo-scenario.json", input.ScenarioJson));
                }

                var supplement = SupplementZip.Write(members, input.BuildTime);
                writer.WriteAt(supplement, containerOffset + container.Length);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, input.OutputPath, true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    /// <summary>Hết chỗ hoặc hết hạn mức ổ đĩa.</summary>
    internal static bool IsDiskFull(IOException error) =>
        OperatingSystem.IsWindows() ? (error.HResult & 0xFFFF) is 0x70 or 0x27 : error.HResult is 28 || error.HResult == (OperatingSystem.IsMacOS() ? 69 : 122);

    /// <summary>Biết vị trí vật lý của mọi khối rồi mới gán số thứ tự tệp, dựng và nén metadata.</summary>
    internal static InnerModel Complete(InnerTree tree, InnerData data, int level, long seconds, uint nanoseconds)
    {
        tree.AssignSlots(NapsTables.EntryCounts(data.StartsRun), data.Blocks);
        var blocks = new List<InnerBlock>(data.Blocks.Count);
        foreach (var file in tree.Files)
        {
            for (long offset = 0; offset < file.Length; offset += blocks[^1].PlainSize)
            {
                blocks.Add(data.Blocks[blocks.Count] with { Afid = file.Afid, LogicalOffset = file.LogicalOffset + offset });
            }
        }

        var metadata = tree.BuildMetadata(seconds, nanoseconds);
        var parts = new (InnerBlock Block, byte[] Stored)[(metadata.Length + InnerModel.Unit - 1) / InnerModel.Unit];
        Parallel.For(0, parts.Length, () => new BlockEncoder(level), (index, _, encoder) =>
        {
            var plain = metadata.AsMemory(index * InnerModel.Unit, Math.Min(InnerModel.Unit, metadata.Length - index * InnerModel.Unit));
            var encoded = encoder.Encode(plain);
            var (checksum, rolling) = BlockSums.Compute(plain.Span);
            parts[index] = (new InnerBlock(0, string.Empty, 0, tree.MetaBase + (long)index * InnerModel.Unit, plain.Length, encoded.StoredSize, encoded.FirstPartSize, encoded.Even, encoded.Odd, false, NapsTables.Sha3(plain.Span), checksum, rolling), encoded.Stored.ToArray());
            return encoder;
        }, encoder => encoder.Dispose());
        return new InnerModel
        {
            Files = tree.Files,
            Blocks = blocks,
            SlotOffsets = tree.SlotOffsets,
            Holes = tree.Holes,
            Metadata = metadata,
            StoredMetadata = parts.SelectMany(part => part.Stored).ToArray(),
            MetadataBlocks = parts.Select(part => part.Block).ToList(),
            Uncompressed = level == 0,
            DataEnd = tree.DataEnd,
            MetaBase = tree.MetaBase,
            EmptyFiles = tree.EmptyFiles.Count,
            AppFiles = tree.Files.Concat(tree.EmptyFiles).Count(file => !file.Path.StartsWith("sce_sys/", StringComparison.Ordinal)),
        };
    }

    /// <summary>Các đoạn của playgo-chunk.dat phủ cả gói tới CNT: khối FIH đi với đoạn đầu, metadata và lớp ngoài thuộc chunk 0.</summary>
    internal static List<ChunkExtent> PackageExtents(IReadOnlyList<ChunkExtent> chunks, long blockInfo, long end)
    {
        var extents = chunks.Select(extent => extent with { Offset = extent.Offset + Sector }).ToList();
        extents[0] = extents[0] with { Offset = 0, Size = extents[0].Size + Sector };
        extents.Add(new ChunkExtent(0, blockInfo + Sector, end - blockInfo - Sector));
        return extents;
    }

    /// <summary>Khối FIH 64 KiB đầu gói.</summary>
    internal static byte[] BuildHeader(InnerModel model, PhysicalPlan plan, OuterImage outer, byte[] layout, byte[] paramJson)
    {
        var header = new byte[Sector];
        "\u007fFIH"u8.CopyTo(header);
        header[4] = 1;
        header[6] = 3;
        header[8] = 1;
        W64(0x10, Sector);
        W64(0x18, outer.Size);
        W64(0x20, Sector + (long)outer.SuperblockIndex * Sector);
        W64(0x28, Sector);
        W64(0x50, model.MetaBase / Sector);
        W64(0x58, Sector + outer.Size);
        W64(0x60, Sector);
        W64(0x68, 1L << 47);
        var superblock = outer.Digests.AsSpan(outer.SuperblockIndex * 32, 32);
        foreach (var offset in new[] { 0x30, 0x70, 0xD0 })
        {
            superblock.CopyTo(header.AsSpan(offset));
        }

        var slots = model.SlotOffsets.Count + 2;
        W32(0x90, plan.SectorCount);
        W32(0x94, slots);
        W32(0x98, slots + model.EmptyFiles);
        W32(0x9C, PackedVersion(paramJson));
        W64(0xA0, plan.ImageLength);
        W64(0xA8, layout.Length);
        NapsTables.Sha3(layout).CopyTo(header, 0xB0);
        W32(0xF0, model.AppFiles);
        W32(0xF4, model.Holes.Count);
        W32(0xF8, 2);
        W32(0xFC, model.EmptyFiles);
        return header;

        void W32(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), value);
        void W64(int offset, long value) => BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(offset), value);
    }

    /// <summary>contentVersion "01.006.000" → 0x01006000.</summary>
    private static int PackedVersion(byte[] paramJson)
    {
        var version = (string?)JsonNode.Parse(paramJson)?["contentVersion"] ?? "01.000.000";
        return int.Parse(version.Replace(".", string.Empty, StringComparison.Ordinal), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    private static byte[] BuildContainer(NativePackageInput input, byte[] fih, OuterImage outer, byte[] chunkTable, InnerTree tree)
    {
        var (template, entries) = ReplaceEntries(input, outer, chunkTable, tree);
        return DeltaCnt.Build(template, entries, fih, null, 0, input.Passcode);
    }

    /// <summary>CNT mẫu và các mục của nó, với mọi mục phụ thuộc nội dung game đã thay bằng bản thật.</summary>
    internal static (byte[] Template, List<DeltaCntEntry> Entries) ReplaceEntries(NativePackageInput input, OuterImage outer, byte[] chunkTable, InnerTree tree)
    {
        var template = input.ContainerTemplate.ToArray();
        if (!input.IsAddon)
        {
            // Bộ công cụ kèm theo đặt DRM "standard" trong param.json nhưng giữ dấu "upgradable" của CNT.
            BinaryPrimitives.WriteUInt32BigEndian(template.AsSpan(0x78), BinaryPrimitives.ReadUInt32BigEndian(template.AsSpan(0x78)) | UpgradableFlag);
            BinaryPrimitives.WriteUInt32BigEndian(template.AsSpan(0x9C), 1);
        }

        var (fileMap, paths) = PlayGoTable.BuildFileMap(tree.Files.Concat(tree.EmptyFiles));
        var replacements = new Dictionary<uint, byte[]>
        {
            [DeltaCnt.ImageDigests] = ProsperoImageDigests.ToStoredImageDigestTable(outer.Digests),
            [DeltaCnt.PlayGoChunkDat] = chunkTable,
            [DeltaCnt.ParamJson] = input.ParamJson,
            [PlayGoFileMap] = fileMap,
            [PlayGoPaths] = paths,
            [DeltaCnt.PlayGoScenarioJson] = input.ScenarioJson,
        };
        var entries = DeltaCnt.ParseEntries(template)
            .Select(entry => replacements.Remove(entry.Id, out var data) ? entry with { Data = data } : entry.Id == LicenseInfo && !input.IsAddon ? entry with { Data = CompleteLicense(input, template, entry) } : entry)
            .OrderBy(entry => SystemEntries.Contains(entry.Id) ? 0 : (entry.Flags1 & DeltaCntEntry.EncryptedFlag) != 0 ? 1 : 2)
            .ThenBy(entry => SystemEntries.IndexOf(entry.Id))
            .ThenBy(entry => entry.Id)
            .ToList();
        return replacements.Count == 0
            ? (template, entries)
            : throw new InvalidDataException("The container template lacks entries: " + string.Join(", ", replacements.Keys.Select(id => id.ToString("X"))));
    }

    /// <summary>
    /// license.info ở 0x50 mang phiên bản hệ thống thấp nhất (số lớn, BCD) mà các tính năng trong <c>attribute3</c> của param.json đòi hỏi; thư viện để
    /// trống. Đo từng bit bằng Publishing Tools: bit 30 cần 10.00, bit 24 cần 8.00, các bit 22–29 còn lại cần 9.00, mọi bit khác không đòi gì.
    /// </summary>
    private static byte[] CompleteLicense(NativePackageInput input, byte[] template, DeltaCntEntry entry)
    {
        var rows = template.AsSpan((int)BinaryPrimitives.ReadUInt32BigEndian(template.AsSpan(0x18)));
        while (BinaryPrimitives.ReadUInt32BigEndian(rows) != entry.Id)
        {
            rows = rows[32..];
        }

        var plain = ProtectedEntries.Transform(rows[..32], entry.Data, input.ContentId, input.Passcode, false);
        var features = (JsonNode.Parse(input.ParamJson)?["attribute3"] as JsonValue)?.TryGetValue(out long value) == true ? value : 0;
        plain[0x50] = (features & 0x40000000) != 0 ? (byte)0x10 : (features & 0x3EC00000) != 0 ? (byte)0x09 : (features & 0x01000000) != 0 ? (byte)0x08 : (byte)0;
        return ProtectedEntries.Transform(rows[..32], plain, input.ContentId, input.Passcode, true);
    }

    internal static byte[] SectorCrcs(ReadOnlySpan<byte> data)
    {
        var result = new byte[data.Length / Sector * 4];
        for (var index = 0; index < result.Length / 4; index++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(index * 4), BlockSums.Crc32C(data.Slice(index * Sector, Sector)));
        }

        return result;
    }

    /// <summary>
    /// param.json như Publishing Tools ghi vào gói: khoá xếp theo tên, thụt 2 khoảng trắng, CRLF; thêm vài khoá bắt buộc, bỏ hai khoá của bản cập nhật,
    /// ghi lại pubtools. Khoá nào nguồn không có thì không tự đặt giá trị.
    /// </summary>
    /// <param name="source">param.json đã chuẩn hoá của dự án.</param>
    /// <param name="hasSound">Gói có sce_sys/snd0.at9: giữ độ lớn âm thanh đã đo của nguồn.</param>
    public static byte[] BuildParamJson(byte[] source, DateTimeOffset buildTime, bool hasSound)
    {
        var param = JsonNode.Parse(source) as JsonObject ?? throw new InvalidDataException("sce_sys/param.json is not a JSON object.");
        param["versionFileUri"] = ((string?)param["versionFileUri"] ?? string.Empty).PadRight(255);
        param["contentVersion"] ??= "01.000.000";
        param["masterVersion"] ??= "01.00";
        param.Remove("originContentVersion");
        param.Remove("targetContentVersion");
        param["addcont"] = new JsonObject { ["serviceIdForSharing"] = new JsonArray(Enumerable.Range(0, 7).Select(_ => (JsonNode?)new string(' ', 19)).ToArray()) };
        var loudness = hasSound ? (string?)(param["pubtools"] as JsonObject)?["loudnessSnd0"] : null;
        var tool = new JsonObject { ["creationDate"] = buildTime.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) };
        if (loudness != null)
        {
            tool["loudnessSnd0"] = loudness;
        }

        tool["toolVersion"] = "2.79";
        param["pubtools"] = tool;
        return new UTF8Encoding(false).GetBytes(PythonJson.Serialize(Sorted(param)).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n");
    }

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject map => new JsonObject(map.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => KeyValuePair.Create(item.Key, Sorted(item.Value)))),
        JsonArray list => new JsonArray(list.Select(Sorted).ToArray()),
        _ => node?.DeepClone(),
    };
}

/// <summary>Tệp ZIP không nén nằm cuối gói (phần phụ), cùng khung với Publishing Tools.</summary>
public static class SupplementZip
{
    public static byte[] Write(IReadOnlyList<(string Path, byte[] Data)> members, DateTimeOffset time)
    {
        var utc = time.UtcDateTime;
        var clock = (ushort)(utc.Hour << 11 | utc.Minute << 5 | utc.Second / 2);
        var date = (ushort)(utc.Year - 1980 << 9 | utc.Month << 5 | utc.Day);
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream);
        var directory = new List<(byte[] Name, uint Crc, int Size, uint Offset)>();
        foreach (var (path, data) in members)
        {
            var name = Encoding.ASCII.GetBytes(path);
            var crc = SonySdkConverter.ZipCrc32(data);
            directory.Add((name, crc, data.Length, checked((uint)stream.Position)));
            output.Write(0x04034B50u);
            output.Write((ushort)20);
            Common(crc, data.Length, name.Length);
            output.Write(name);
            output.Write(data);
        }

        var start = checked((uint)stream.Position);
        foreach (var (name, crc, size, offset) in directory)
        {
            output.Write(0x02014B50u);
            output.Write((ushort)0);
            output.Write((ushort)20);
            Common(crc, size, name.Length);
            output.Write((ushort)0);
            output.Write((ushort)0);
            output.Write((ushort)0);
            output.Write(0u);
            output.Write(offset);
            output.Write(name);
        }

        var length = checked((uint)(stream.Position - start));
        output.Write(0x06054B50u);
        output.Write(0u);
        output.Write((ushort)directory.Count);
        output.Write((ushort)directory.Count);
        output.Write(length);
        output.Write(start);
        output.Write((ushort)0);
        output.Flush();
        return stream.ToArray();

        void Common(uint crc, int size, int nameLength)
        {
            output.Write((ushort)0);
            output.Write((ushort)0);
            output.Write(clock);
            output.Write(date);
            output.Write(crc);
            output.Write(size);
            output.Write(size);
            output.Write((ushort)nameLength);
            output.Write((ushort)0);
        }
    }
}
