using System.Buffers.Binary;
using System.IO.Compression;

namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// Gói mà bản cập nhật đứng trên đó: gói gốc, hoặc trạng thái sau một bản cập nhật (gói đầy đủ đi kèm bản đó). Trong trường hợp sau mọi bảng còn
/// phải nhắc tới gói gốc đầu tiên, và các khối giữ số lưu trữ đã có từ những lần trước.
/// </summary>
public sealed class DeltaReference : IDisposable
{
    private readonly Dictionary<string, byte[]> _supplement;

    private DeltaReference(DeltaPackageImage image)
    {
        Image = image;
        _supplement = ReadSupplement(image);
        Meta18 = DeltaMeta18.Read(_supplement.GetValueOrDefault("common/etc/naps_meta_18.dat"));
        Generation = (int)BinaryPrimitives.ReadUInt32BigEndian(image.Cnt.AsSpan(0x8C));
        ContentId = System.Text.Encoding.ASCII.GetString(image.Cnt, 0x40, 36);
        ContentDigest = image.Entry(DeltaCnt.GeneralDigests).AsSpan(0x20, 32).ToArray();
        Param = image.Entry(DeltaCnt.ParamJson);
        PlayGo = image.Entry(DeltaCnt.PlayGoChunkDat);
        Scenario = image.Entry(DeltaCnt.PlayGoScenarioJson);
        if (Generation == 0)
        {
            Origin = new First(image.Digest, image.PackedVersion, image.ImageBlocks, ContentDigest, Param, PlayGo, Scenario);
            OriginBlocks = Enumerable.Range(0, image.ImageBlocks).Select(block => (uint)block).ToArray();
            Storage = Enumerable.Range(0, image.InnerBlocks).Select(block => (uint)block).ToArray();
            StorageTotal = image.InnerBlocks;
            LayerStarts = [0];
            Between = [];
            return;
        }

        // Đọc từ vùng SI, nơi tên tệp nói rõ bảng nào là của ai.
        var header = Member("common/origin-relocinfo.dat");
        var digests = image.Entry(DeltaCnt.GeneralDigests);
        Origin = new First(
            image.Fih.AsSpan(0xD0, 32).ToArray(),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x140)),
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x144)),
            digests.AsSpan(0x140, 32).ToArray(),
            image.Entry(DeltaCnt.OriginParamJson),
            Member("common/etc/origin-playgo-chunk.dat"),
            Member($"config/{ContentId}/origin-playgo-scenario.json"));
        OriginBlocks = DeltaRelocation.ReadTable(header);
        var states = DeltaRelocation.ReadSet(Member("common/etc/relocinfoset.dat"));
        Between = states.Skip(1).ToList();
        if (states.Count != Generation || states.Any(state => state.Table.Length != image.ImageBlocks))
        {
            throw new InvalidDataException("relocinfoset.dat does not match its package.");
        }

        var tweak = Meta18?["twek"] ?? throw new InvalidDataException("naps_meta_18.dat is missing or unreadable.");
        StorageTotal = BinaryPrimitives.ReadInt32LittleEndian(tweak.AsSpan(4));
        Storage = new uint[image.InnerBlocks];
        foreach (var span in image.Spans)
        {
            var first = (int)(span.StoredOffset / DeltaPackageImage.Block);
            var last = (int)((span.StoredOffset + span.CompressedLength - 1) / DeltaPackageImage.Block);
            for (var block = first; block <= last; block++)
            {
                Storage[block] = span.TweakIndex + (uint)(block - first);
            }
        }

        LayerStarts = ReadLayers();
        if (OriginBlocks.Length != image.ImageBlocks)
        {
            throw new InvalidDataException("The relocation table does not match its package.");
        }
    }

    /// <summary>Những gì mọi bản cập nhật nhắc lại về gói gốc đầu tiên.</summary>
    public sealed record First(byte[] Digest, uint Version, int Blocks, byte[] ContentDigest, byte[] Param, byte[] PlayGo, byte[] Scenario);

    public DeltaPackageImage Image { get; }

    /// <summary>0 = gói đầy đủ thường, 1 = sau bản cập nhật thứ nhất, …</summary>
    public int Generation { get; }

    public string ContentId { get; }

    public First Origin { get; }

    public byte[] ContentDigest { get; }

    public byte[] Param { get; }

    public byte[] PlayGo { get; }

    public byte[] Scenario { get; }

    public DeltaMeta18? Meta18 { get; }

    /// <summary>Theo khối của gói này (tính cả khối FIH): số khối trong gói gốc đầu tiên, hoặc <see cref="DeltaRelocation.Hole"/>.</summary>
    public uint[] OriginBlocks { get; }

    /// <summary>Các trạng thái giữa gói gốc đầu tiên và gói này (từ thế hệ 2), theo khối của gói này.</summary>
    public IReadOnlyList<DeltaRelocation.State> Between { get; }

    /// <summary>Số lưu trữ của từng khối ảnh trong.</summary>
    public uint[] Storage { get; }

    /// <summary>Số lưu trữ kế tiếp chưa dùng: khối mới đánh số từ đây.</summary>
    public int StorageTotal { get; }

    /// <summary>Số lưu trữ đầu tiên của từng lớp (gói gốc, rồi từng bản cập nhật).</summary>
    public IReadOnlyList<int> LayerStarts { get; }

    /// <param name="updates">Các bản cập nhật đang cài trên gói gốc đó.</param>
    public static DeltaReference Open(string path, IReadOnlyCollection<string>? updates = null)
    {
        var image = DeltaPackageImage.Open(path, updates);
        try
        {
            return new DeltaReference(image);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public byte[]? Supplement(string name) => _supplement.GetValueOrDefault(name);

    /// <summary>Lớp (1 = gói gốc) của một số lưu trữ và vị trí của nó trong lớp đó.</summary>
    public (int Layer, long Block) LayerOf(uint storage)
    {
        var layer = LayerStarts.Count - 1;
        while (layer > 0 && storage < LayerStarts[layer])
        {
            layer--;
        }

        return (layer + 1, storage - LayerStarts[layer]);
    }

    public void Dispose() => Image.Dispose();

    private byte[] Member(string name) => _supplement.GetValueOrDefault(name) ?? throw new InvalidDataException($"The package lacks {name}.");

    /// <summary>Đầu mỗi lớp suy từ hai bảng của naps_meta_18: số lưu trữ trừ vị trí trong lớp.</summary>
    private List<int> ReadLayers()
    {
        var starts = new SortedDictionary<int, int> { [1] = 0 };
        var blocks = Meta18!["i2ob"]!;
        var places = Meta18["i2op"]!;
        for (var row = 0; row < blocks.Length / 40; row++)
        {
            var layer = BinaryPrimitives.ReadInt32LittleEndian(blocks.AsSpan(row * 40 + 32));
            var place = BinaryPrimitives.ReadInt64LittleEndian(places.AsSpan(row * 16)) / DeltaPackageImage.Block;
            var storage = BinaryPrimitives.ReadInt64LittleEndian(places.AsSpan(row * 16 + 8));
            starts[layer] = checked((int)(storage - place));
        }

        if (starts.Keys.Last() > Generation + 1 || starts.Values.First() != 0)
        {
            throw new InvalidDataException("naps_meta_18.dat has unexpected layers.");
        }

        // Lớp không còn khối nào trong ảnh vẫn chiếm số của nó: đầu lớp đó không ai hỏi tới, chỉ cần giữ thứ tự.
        var result = new List<int>();
        for (var layer = 1; layer <= Generation + 1; layer++)
        {
            result.Add(starts.TryGetValue(layer, out var start) ? start : starts.Where(item => item.Key > layer).Select(item => item.Value).FirstOrDefault(StorageTotal));
        }

        return result;
    }

    private static Dictionary<string, byte[]> ReadSupplement(DeltaPackageImage image)
    {
        var result = new Dictionary<string, byte[]>();
        var length = image.Length - image.SupplementOffset;
        if (length <= 0)
        {
            return result;
        }

        try
        {
            using var archive = new ZipArchive(new MemoryStream(image.Read(image.SupplementOffset, checked((int)length))), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                using var data = new MemoryStream();
                using (var stream = entry.Open())
                {
                    stream.CopyTo(data);
                }

                result[entry.FullName] = data.ToArray();
            }
        }
        catch (InvalidDataException) when (BinaryPrimitives.ReadUInt32BigEndian(image.Cnt.AsSpan(0x8C)) == 0)
        {
            // Gói đầy đủ có vùng SI hỏng vẫn làm gói gốc được: mọi thứ cần đều nằm trong ảnh và CNT.
        }

        return result;
    }
}
