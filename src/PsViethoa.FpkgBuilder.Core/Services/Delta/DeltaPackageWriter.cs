using System.Buffers.Binary;
using LibProsperoPkg.PKG;
using Microsoft.Win32.SafeHandles;
using PsViethoa.FpkgBuilder.Core.Services.Native;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>Số liệu của một bản cập nhật vừa ghi.</summary>
public sealed record DeltaWriteResult(long UpdateSize, int Sectors, int ReusedSectors, long NewData, int Entries);

/// <summary>
/// Ghi gói "chỉ update" (và gói đầy đủ đi kèm khi cần) thẳng từ tệp nguồn của phiên bản mới: đọc và băm mọi tệp một lần, tra nội dung nào gói trước đã có, chỉ
/// nén phần còn lại. Khối lấy lại không phải đọc: digest và CRC của chúng nằm sẵn trong gói trước.
/// </summary>
public static class DeltaPackageWriter
{
    private const int Sector = InnerModel.Sector;

    // Hai khối đầu của tệp cập nhật: header của nó và khối FIH của gói mới.
    private const long DataOrigin = 2L * Sector;

    public static DeltaWriteResult Write(NativePackageInput input, DeltaReference reference, string? updatePath, string? fullPath, DeltaOptions options, Action<string> report, CancellationToken cancellationToken)
    {
        var target = updatePath ?? fullPath ?? throw new ArgumentException("Nothing to write.");
        var folder = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var token = Guid.NewGuid().ToString("N")[..8];
        var staging = Path.Combine(folder, "." + Path.GetFileName(target) + "." + token + ".update.tmp");
        var fullStaging = Path.Combine(folder, "." + Path.GetFileName(target) + "." + token + ".build.tmp");
        try
        {
            DeltaWriteResult result;
            using (var output = File.OpenHandle(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                result = WriteUpdate(input, reference, output, target, options, report, cancellationToken);
                if (fullPath != null)
                {
                    report("[stage 5/5] Writing the full package...");
                    using var full = File.OpenHandle(fullStaging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    Compose(reference.Image.Stack, output, full, input, fullPath, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (fullPath != null)
            {
                File.Move(fullStaging, fullPath, true);
            }

            if (updatePath != null)
            {
                File.Move(staging, updatePath, true);
            }

            return result;
        }
        finally
        {
            File.Delete(staging);
            File.Delete(fullStaging);
        }
    }

    private static DeltaWriteResult WriteUpdate(NativePackageInput input, DeltaReference reference, SafeFileHandle output, string path, DeltaOptions options, Action<string> report, CancellationToken cancellationToken)
    {
        var image = reference.Image;
        var seconds = input.BuildTime.ToUnixTimeSeconds();
        var nanoseconds = (uint)(input.BuildTime.Millisecond * 1_000_000);
        var paramJson = WithBaseVersions(input.ParamJson, reference);
        var playGo = PlayGoTable.Read(input.ProjectPath);
        var tree = new InnerTree(input.Files, input.Folders);
        using var writer = new InnerImageWriter(
            output, DataOrigin, input.Level, input.Threads, input.LiveThreads,
            ex => NativePackageWriter.IsDiskFull(ex) && input.DiskFull?.Invoke(path) == true, cancellationToken);
        report("[inner] Inner data compression and write: started.");
        var workers = input.Threads > 0 ? input.Threads : Environment.ProcessorCount;
        var index = DeltaContentIndex.Create(reference, options, workers, cancellationToken);
        var grid = InnerImageWriter.Scan(tree.Files, workers, Progress(report, 0, 60, (done, total) => input.Progress?.Invoke(done, total, -1)), cancellationToken);
        var known = new DeltaCutter(reference, index, options, workers, cancellationToken).Cut(tree.Files, grid).ToArray();
        var pieces = Pieces(tree.Files, known);
        var selection = DeltaSelection.Create(reference, pieces, index, options);
        for (var block = 0; block < known.Length; block++)
        {
            if (selection.Spans[block] is >= 0 and var span)
            {
                var shape = image.Spans[span];
                known[block] = known[block] with { Reuse = new BlockShape(shape.CompressedLength, shape.FirstChunkCompressedLength, shape.Even, shape.Odd, 0) };
            }
        }

        var placer = new UpdatePlacer(reference, selection);
        var data = writer.Write(tree.Files, placer, Progress(report, 60, 100, (done, total) => input.Progress?.Invoke(done, total, placer.NewLength)), known);
        report("[inner] Inner data compression and write: complete.");
        report("[stage 2/5] Writing the file system tables and the block map...");
        placer.Finish();
        var baseSectors = placer.Sectors;
        var model = NativePackageWriter.Complete(tree, data, input.Level, seconds, nanoseconds);

        // Phần đuôi: bảng khối đệm rồi metadata, luôn ghi mới.
        var newData = placer.NewLength;
        var padding = NapsTables.PaddingBytes(model);
        var metadataAt = InnerModel.AlignSector(newData + padding.Length);
        var newLength = InnerModel.AlignSector(metadataAt + model.StoredMetadata.Length);
        writer.PadTo(newData);
        writer.Append(padding);
        writer.PadTo(metadataAt);
        writer.Append(model.StoredMetadata);
        writer.Finish(newLength);
        cancellationToken.ThrowIfCancellationRequested();

        var blockInfo = (long)baseSectors.Count * Sector;
        baseSectors.AddRange(Enumerable.Repeat(-1, (int)((newLength - newData) / Sector)));
        var next = (uint)reference.StorageTotal;
        var storage = baseSectors.Select(sector => sector >= 0 ? reference.Storage[sector] : next++).ToArray();
        var layer = reference.Generation + 2;
        var plan = new PhysicalPlan([.. data.Offsets], blockInfo, blockInfo + metadataAt - newData, (long)storage.Length * Sector, null, storage, new UpdateLayers(
            layer,
            next,
            offset =>
            {
                var number = storage[offset / Sector];
                var (owner, sector) = number < reference.StorageTotal ? reference.LayerOf(number) : (layer, number - reference.StorageTotal);
                return (owner, sector * Sector + offset % Sector);
            },
            // Khối lấy lại không phải mã máy ghi 0 trong bảng "ibcl".
            row => row < pieces.Length && selection.Spans[row] >= 0 && !pieces[row].Executable ? (byte)0 : null));
        var naps = NapsTables.Layout(model, plan);
        var (digests, crcs) = SectorSums(reference, baseSectors, writer);

        report("[stage 3/5] Writing the outer file system...");
        var outer = OuterImage.Build(digests, model.LogicalSize, naps, seconds, nanoseconds);
        writer.WriteAt(outer.Tail, DataOrigin + newLength);

        report("[stage 4/5] Sealing the package metadata...");
        var fih = NativePackageWriter.BuildHeader(model, plan, outer, naps, paramJson);
        reference.Origin.Digest.CopyTo(fih, 0xD0);
        var containerOffset = Sector + outer.Size;
        var chunkTable = playGo.Build(input.ContentId, NativePackageWriter.PackageExtents(placer.Extents, blockInfo, containerOffset));
        var map = BuildMap(reference, baseSectors, fih, outer);
        var fromOrigin = DeltaRelocation.BuildTable(DeltaRelocation.Kind.Origin, map);
        var fromTarget = DeltaRelocation.BuildTable(DeltaRelocation.Kind.Target, map);
        var (template, entries) = NativePackageWriter.ReplaceEntries(input, outer, chunkTable, tree);
        entries = UpdateEntries(entries, reference, paramJson, fromOrigin, fromTarget);
        var container = DeltaCnt.Build(template, entries, fih, reference, map.Reused, input.Passcode, map.ReusedFromOrigin);

        report("[stage 5/5] Writing the supplement...");
        var supplement = BuildSupplement(input, reference, model, plan, placer.Extents, baseSectors, map, fromOrigin, fromTarget, chunkTable, digests, crcs,
            [.. NativePackageWriter.SectorCrcs(fih), .. crcs, .. NativePackageWriter.SectorCrcs(outer.Tail), .. NativePackageWriter.SectorCrcs(container)]);
        var containerAt = DataOrigin + newLength + outer.Tail.Length;
        writer.WriteAt(container, containerAt);
        writer.WriteAt(supplement, containerAt + container.Length);
        writer.WriteAt(fih, Sector);
        writer.WriteAt(DeltaRelocation.BuildContainerHeader(map.UpdateBlocks, container.Length, supplement.Length), 0);
        return new DeltaWriteResult(containerAt + container.Length + supplement.Length, map.Table.Length, map.Reused, newData, entries.Count);
    }

    private static DeltaPiece[] Pieces(IReadOnlyList<InnerFile> files, KnownBlock[] known)
    {
        var result = new DeltaPiece[known.Length];
        var index = 0;
        foreach (var file in files)
        {
            for (long offset = 0; offset < file.Length; offset += known[index++].Size)
            {
                result[index] = new DeltaPiece(file.Chunk, file.Executable, known[index].Size, known[index].PlainSha3, file.Path, offset, file.Length);
            }
        }

        return result;
    }

    /// <summary>
    /// Xếp chỗ các khối của bản cập nhật: từng chunk theo thứ tự tệp, trong chunk khối 64 KiB cũ đứng trước (giữ thứ tự), dữ liệu mới đứng sau và nối nhau
    /// trong tệp cập nhật.
    /// </summary>
    private sealed class UpdatePlacer(DeltaReference reference, DeltaSelection selection) : IBlockPlacer
    {
        private readonly Dictionary<(ulong, ulong, ulong, ulong), BlockPlace> _seen = [];
        private readonly List<ChunkExtent> _extents = [];
        private readonly int[] _place = new int[reference.Image.InnerBlocks];
        private int _chunk = -1;
        private int _chunkStart;
        private long _imageShift;
        private long _newStart;
        private bool _executable;

        /// <summary>Theo khối 64 KiB của ảnh mới: khối của gói trước, hoặc -1.</summary>
        public List<int> Sectors { get; } = [];

        /// <summary>Độ dài dữ liệu mới đã ghi, làm tròn tới khối 64 KiB sau khi gọi <see cref="Finish"/>.</summary>
        public long NewLength { get; private set; }

        public IReadOnlyList<ChunkExtent> Extents => _extents;

        public BlockPlace Place(InnerBlock block, int index)
        {
            if (block.Chunk != _chunk)
            {
                Finish();
                _chunk = block.Chunk;
                _chunkStart = Sectors.Count;
                foreach (var sector in selection.Kept.GetValueOrDefault(_chunk) ?? [])
                {
                    _place[sector] = Sectors.Count;
                    Sectors.Add(sector);
                }

                _newStart = NewLength;
                _imageShift = (long)Sectors.Count * Sector - NewLength;
                _executable = false;
                _seen.Clear();
            }

            if (selection.Spans[index] is >= 0 and var span)
            {
                var stored = reference.Image.Spans[span].StoredOffset;
                var sector = (int)(stored / Sector);
                return new BlockPlace((long)_place[sector] * Sector + stored % Sector, 0, reference.Storage[sector], false);
            }

            // Module đứng trên khối 64 KiB riêng như trong gói đầy đủ.
            if (block.Executable != _executable)
            {
                NewLength = InnerModel.AlignSector(NewLength);
                _executable = block.Executable;
            }

            var key = SequentialPlacer.Key(block.PlainSha3);
            if (!block.Executable && _seen.TryGetValue(key, out var existing))
            {
                return existing with { Stored = false };
            }

            var place = new BlockPlace(NewLength + _imageShift, NewLength, (uint)(reference.StorageTotal + NewLength / Sector), true);
            NewLength += block.StoredSize;
            if (!block.Executable)
            {
                _seen.Add(key, place);
            }

            return place;
        }

        /// <summary>Đóng chunk đang xếp.</summary>
        public void Finish()
        {
            if (_chunk < 0)
            {
                return;
            }

            NewLength = InnerModel.AlignSector(NewLength);
            Sectors.AddRange(Enumerable.Repeat(-1, (int)((NewLength - _newStart) / Sector)));
            if (Sectors.Count > _chunkStart)
            {
                _extents.Add(new ChunkExtent(_chunk, (long)_chunkStart * Sector, (long)(Sectors.Count - _chunkStart) * Sector));
            }

            _chunk = -1;
        }
    }

    /// <summary>SHA3-256 và CRC-32C của từng khối 64 KiB của ảnh mới; khối lấy lại dùng giá trị ghi sẵn trong gói trước.</summary>
    private static (byte[] Digests, byte[] Crcs) SectorSums(DeltaReference reference, List<int> sectors, InnerImageWriter writer)
    {
        var stored = ProsperoImageDigests.ToStoredImageDigestTable(reference.Image.Entry(DeltaCnt.ImageDigests));
        var storedCrcs = reference.Supplement($"config/{reference.ContentId}/playgo-chunk.crc");
        var digests = new byte[sectors.Count * 32];
        var crcs = new byte[sectors.Count * 4];
        var added = 0;
        var missing = storedCrcs == null || storedCrcs.Length < (reference.Image.InnerBlocks + 1) * 4;
        for (var index = 0; index < sectors.Count; index++)
        {
            if (sectors[index] is >= 0 and var sector)
            {
                stored.AsSpan(sector * 32, 32).CopyTo(digests.AsSpan(index * 32));
                if (missing)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(crcs.AsSpan(index * 4), BlockSums.Crc32C(reference.Image.Read(reference.Image.PfsOffset + (long)sector * Sector, Sector)));
                }
                else
                {
                    storedCrcs.AsSpan((sector + 1) * 4, 4).CopyTo(crcs.AsSpan(index * 4));
                }
            }
            else
            {
                writer.Digests.AsSpan(added * 32, 32).CopyTo(digests.AsSpan(index * 32));
                writer.Crcs.AsSpan(added * 4, 4).CopyTo(crcs.AsSpan(index * 4));
                added++;
            }
        }

        return (digests, crcs);
    }

    private static DeltaRelocation.Map BuildMap(DeltaReference reference, List<int> sectors, byte[] fih, OuterImage outer)
    {
        var table = new uint[1 + outer.Size / Sector];
        var updateBlocks = 1u;
        for (var index = 0; index < table.Length; index++)
        {
            var source = index == 0 || index > sectors.Count ? -1 : sectors[index - 1];
            table[index] = source >= 0 ? (uint)source + 1 : DeltaRelocation.FromUpdate | updateBlocks++;
        }

        var image = reference.Image;
        return new DeltaRelocation.Map(
            new DeltaRelocation.Stamp(BinaryPrimitives.ReadUInt32LittleEndian(fih.AsSpan(0x9C)), table.Length, fih.AsSpan(0x30, 32).ToArray()),
            new DeltaRelocation.Stamp(reference.Origin.Version, reference.Origin.Blocks, reference.Origin.Digest),
            new DeltaRelocation.Stamp(image.PackedVersion, image.ImageBlocks, image.Digest),
            table,
            Follow(table, reference.OriginBlocks),
            reference.Generation + 1,
            sectors.Count,
            (int)updateBlocks,
            reference.Between.Select(state => state with { Table = Follow(table, state.Table) }).ToList());

        static uint[] Follow(uint[] table, uint[] earlier) => table.Select(value => value < DeltaRelocation.FromUpdate ? earlier[value] : DeltaRelocation.Hole).ToArray();
    }

    /// <summary>Thêm bốn mục mà chỉ gói đứng trên gói khác mới có, đúng chỗ Publishing Tools đặt chúng (trước bảng digest ảnh, theo số hiệu).</summary>
    private static List<DeltaCntEntry> UpdateEntries(List<DeltaCntEntry> entries, DeltaReference reference, byte[] paramJson, byte[] fromOrigin, byte[] fromTarget)
    {
        var result = entries.Select(entry => entry.Id == DeltaCnt.ParamJson ? entry with { Data = paramJson } : entry).ToList();
        DeltaCntEntry[] added =
        [
            new(DeltaCnt.TargetRelocation, string.Empty, 0, 0, fromTarget[..0x1000]),
            new(DeltaCnt.OriginRelocation, string.Empty, 0, 0, fromOrigin[..0x1000]),
            new(DeltaCnt.OriginParamJson, "origin-param.json", 0, 0, reference.Origin.Param),
            new(DeltaCnt.TargetParamJson, "target-param.json", 0, 0, reference.Param),
        ];
        var first = result.FindIndex(entry => entry.Id == DeltaCnt.ParamJson) + 1;
        foreach (var entry in added)
        {
            var end = result.FindIndex(item => item.Id == DeltaCnt.ImageDigests);
            var at = result.FindIndex(first, end - first, item => item.Id > entry.Id);
            result.Insert(at < 0 ? end : at, entry);
        }

        return result;
    }

    /// <summary>
    /// param.json của bản cập nhật ghi thêm originContentVersion (gói gốc đầu tiên) và targetContentVersion (trạng thái ngay trước), đúng chỗ theo thứ tự
    /// chữ cái như Publishing Tools. Chèn theo dòng để phần còn lại không đổi một byte nào.
    /// </summary>
    internal static byte[] WithBaseVersions(byte[] param, DeltaReference reference)
    {
        var lines = System.Text.Encoding.UTF8.GetString(param).Split("\r\n").ToList();
        foreach (var (key, version) in new[] { ("originContentVersion", Version(reference.Origin.Param)), ("targetContentVersion", Version(reference.Param)) })
        {
            lines.RemoveAll(line => line.StartsWith($"  \"{key}\"", StringComparison.Ordinal));
            var index = lines.FindIndex(line => line.StartsWith("  \"", StringComparison.Ordinal) && string.CompareOrdinal(line[3..line.IndexOf('"', 3)], key) > 0);
            if (index < 0)
            {
                throw new InvalidDataException("Unexpected param.json layout.");
            }

            lines.Insert(index, $"  \"{key}\": \"{version}\",");
        }

        return System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n", lines));

        static string Version(byte[] data) =>
            System.Text.Json.Nodes.JsonNode.Parse(data)?["contentVersion"]?.GetValue<string>() ?? throw new InvalidDataException("The base package has no contentVersion.");
    }

    private static byte[] BuildSupplement(NativePackageInput input, DeltaReference reference, InnerModel model, PhysicalPlan plan, IReadOnlyList<ChunkExtent> extents, List<int> baseSectors, DeltaRelocation.Map map, byte[] fromOrigin, byte[] fromTarget, byte[] chunkTable, byte[] digests, byte[] crcs, byte[] packageCrcs)
    {
        List<ChunkExtent> all = [.. extents, new(InnerModel.MetadataChunk, plan.BlockInfoOffset, plan.ImageLength - plan.BlockInfoOffset)];
        var added = new List<ChunkExtent>();
        var addedInImage = new List<ChunkExtent>();
        long newOffset = 0;
        foreach (var extent in all)
        {
            var first = Enumerable.Range((int)(extent.Offset / Sector), (int)(extent.Size / Sector)).FirstOrDefault(sector => baseSectors[sector] < 0, -1);
            if (first >= 0)
            {
                var size = extent.Offset + extent.Size - (long)first * Sector;
                added.Add(new ChunkExtent(extent.Chunk, newOffset, size));
                addedInImage.Add(new ChunkExtent(extent.Chunk, (long)first * Sector, size));
                newOffset += size;
            }
        }

        var meta300 = NapsTables.Meta300(all);
        var meta301 = NapsTables.Meta300(added);
        var meta302 = NapsTables.Meta300(addedInImage);
        var config = $"config/{input.ContentId}/";
        return SupplementZip.Write(
        [
            ("common/etc/naps_meta_18.dat", NapsTables.Meta18(model, plan, meta300, meta301, meta302, digests, crcs)),
            ("common/etc/naps_meta_300.dat", meta300),
            ("common/etc/naps_meta_301.dat", meta301),
            ("common/etc/naps_meta_302.dat", meta302),
            ("common/etc/naps_meta_304.dat", DeltaRelocation.BuildReleased(Released(reference, baseSectors))),
            ("common/etc/naps_meta_308.dat", meta300),
            ("common/etc/origin-playgo-chunk.dat", reference.Origin.PlayGo),
            ("common/etc/playgo-chunk.dat", chunkTable),
            ("common/etc/relocinfoset.dat", DeltaRelocation.BuildSet(map, fromOrigin, fromTarget)),
            ("common/etc/target-playgo-chunk.dat", reference.PlayGo),
            ("common/gathered-relocinfo.dat", DeltaRelocation.BuildTable(DeltaRelocation.Kind.Gathered, map)),
            ("common/origin-relocinfo.dat", fromOrigin),
            ("common/target-relocinfo.dat", fromTarget),
            ("common/update-relocinfo.dat", DeltaRelocation.BuildTable(DeltaRelocation.Kind.Update, map)),
            (config + "origin-playgo-scenario.json", reference.Origin.Scenario),
            (config + "playgo-chunk.crc", packageCrcs),
            (config + "playgo-scenario.json", input.ScenarioJson),
            (config + "target-playgo-scenario.json", reference.Scenario),
        ], input.BuildTime);
    }

    /// <summary>Khối của gói trước mà gói mới không dùng nữa, theo chunk PlayGo của gói trước.</summary>
    private static List<DeltaBlockRange> Released(DeltaReference reference, List<int> baseSectors)
    {
        var image = reference.Image;
        var used = baseSectors.Where(sector => sector >= 0).ToHashSet();
        var tail = image.Spans.Where(span => span.UncompressedOffset >= (long)image.Naps.FileOffsets[^3].UncompressedOffsetStart).Min(span => span.StoredOffset) / Sector;
        var result = new List<DeltaBlockRange>();
        for (var sector = 0; sector < image.InnerBlocks; sector++)
        {
            if (used.Contains(sector))
            {
                continue;
            }

            var chunk = sector >= tail ? InnerModel.MetadataChunk : int.Parse(image.ChunksOfInnerBlock(sector).Split(',')[0]);
            if (result.Count > 0 && result[^1] is var last && last.Chunk == chunk && last.Start + last.Count == sector)
            {
                result[^1] = last with { Count = last.Count + 1 };
            }
            else
            {
                result.Add(new DeltaBlockRange(chunk, sector, 1));
            }
        }

        return result;
    }

    /// <summary>Gói đầy đủ đi kèm (….remastered.pkg): ghép gói trước với tệp cập nhật vừa ghi, đúng như máy sẽ làm.</summary>
    private static void Compose(DeltaPackageStack state, SafeFileHandle update, SafeFileHandle output, NativePackageInput input, string path, CancellationToken cancellationToken)
    {
        using var composed = state.With(update);
        composed.CopyTo(output, input.Threads, ex => NativePackageWriter.IsDiskFull(ex) && input.DiskFull?.Invoke(path) == true, null, cancellationToken);
    }

    /// <summary>Báo tiến độ của một đoạn việc bằng dòng "data N%" mà bộ theo dõi tiến độ đã hiểu.</summary>
    private static Action<long, long> Progress(Action<string> report, int from, int to, Action<long, long> bytes)
    {
        var shown = -1;
        return (done, total) =>
        {
            bytes(done, total);
            var percent = from + (int)(done * (to - from) / Math.Max(1, total));
            if (percent != shown)
            {
                shown = percent;
                report($"[inner]   data {percent,3}%");
            }
        };
    }
}
