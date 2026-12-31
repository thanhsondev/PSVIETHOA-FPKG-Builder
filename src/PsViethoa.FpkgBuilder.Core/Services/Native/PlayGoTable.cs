using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using LibProsperoPkg.PFS;

namespace PsViethoa.FpkgBuilder.Core.Services.Native;

/// <summary>
/// Các tệp PlayGo của gói, dựng từ phần <c>chunk_info</c> của dự án GP5 mà SDK Sony nhận. Ghi được tới 800 chunk như Publishing Tools (số chunk là
/// 16 bit trong mọi bảng).
/// </summary>
public sealed class PlayGoTable
{
    private const int HeaderSize = 256;
    private const int PathHeaderSize = 56;

    private sealed record Chunk(ulong Languages, string Label);

    private sealed record Scenario(int Initial, IReadOnlyList<int> Order, string Label);

    private readonly List<Chunk> _chunks;
    private readonly List<Scenario> _scenarios;
    private readonly ulong _languages;
    private readonly int _defaultLanguage;
    private readonly int _defaultScenario;

    public int ChunkCount => _chunks.Count;

    public int ScenarioCount => _scenarios.Count;

    private PlayGoTable(XElement info)
    {
        var chunks = info.Element("chunks") ?? throw new InvalidDataException("GP5: chunk_info has no chunks.");
        _languages = Mask((string?)chunks.Attribute("supported_languages"), ulong.MaxValue);
        _defaultLanguage = (string?)chunks.Attribute("default_language") is { Length: > 0 } language ? LanguageId(language) : LanguageId("en-US");
        _chunks = chunks.Elements("chunk")
            .OrderBy(chunk => (int)chunk.Attribute("id")!)
            .Select(chunk => new Chunk(Mask((string?)chunk.Attribute("languages"), _languages), (string?)chunk.Attribute("label") ?? string.Empty))
            .ToList();
        var scenarios = info.Element("scenarios") ?? throw new InvalidDataException("GP5: chunk_info has no scenarios.");
        _defaultScenario = (int?)scenarios.Attribute("default_id") ?? 0;
        _scenarios = scenarios.Elements("scenario")
            .OrderBy(scenario => (int)scenario.Attribute("id")!)
            .Select(scenario => new Scenario((int)scenario.Attribute("initial_chunk_count")!, Order(scenario.Value), (string?)scenario.Attribute("label") ?? string.Empty))
            .ToList();
        if (_chunks.Count == 0 || _scenarios.Count == 0 || _defaultScenario >= _scenarios.Count ||
            _scenarios.Exists(scenario => scenario.Initial < 1 || scenario.Initial > scenario.Order.Count || scenario.Order.Any(chunk => chunk >= _chunks.Count)))
        {
            throw new InvalidDataException("GP5: chunk_info is inconsistent.");
        }
    }

    /// <summary>Một chunk cho mọi ngôn ngữ, một kịch bản: gói DLC, thứ không có phần chunk_info trong dự án của SDK Sony.</summary>
    public static PlayGoTable Single() => new(XElement.Parse("""
        <chunk_info>
          <chunks default_language="en-US"><chunk id="0" label="Chunk #0" /></chunks>
          <scenarios default_id="0"><scenario id="0" type="playmode" initial_chunk_count="1" label="Scenario #0">0</scenario></scenarios>
        </chunk_info>
        """));

    public static PlayGoTable Read(string gp5Path)
    {
        var project = XDocument.Load(gp5Path);
        return new PlayGoTable(project.Descendants("chunk_info").FirstOrDefault() ?? throw new InvalidDataException("GP5: no chunk_info."));
    }

    /// <summary>chunk_info của một dự án .gp5 cùng chunk của từng tệp (theo mã băm đường dẫn), ở dạng mà bước dựng dự án nhận.</summary>
    internal static PlayGoStructure Structure(XElement chunkInfo, IReadOnlyDictionary<ulong, int> fileChunks)
    {
        var table = new PlayGoTable(chunkInfo);
        if (fileChunks.Values.Any(chunk => chunk < 0 || chunk >= table.ChunkCount))
        {
            throw new InvalidDataException("GP5: a file belongs to a chunk that chunk_info does not list.");
        }

        return new PlayGoStructure(
            table._languages,
            table._defaultLanguage,
            table._defaultScenario,
            table._chunks.Select((chunk, index) => new PlayGoChunk(index, chunk.Languages, chunk.Label)).ToList(),
            table._scenarios.Select((scenario, index) => new PlayGoScenario(index, scenario.Initial, scenario.Order, scenario.Label)).ToList(),
            fileChunks);
    }

    /// <summary>
    /// playgo-chunk.dat. <paramref name="extents"/>: các đoạn liền nhau phủ kín ảnh từ byte 0 (kể cả khối FIH) tới CNT, mỗi đoạn thuộc một chunk;
    /// một chunk có thể có nhiều đoạn hoặc không đoạn nào.
    /// </summary>
    public byte[] Build(string contentId, IReadOnlyList<ChunkExtent> extents)
    {
        var chunkRows = new byte[_chunks.Count * 32];
        var references = new List<int>();
        using var labels = new MemoryStream();
        for (var index = 0; index < _chunks.Count; index++)
        {
            var owned = Enumerable.Range(0, extents.Count).Where(extent => extents[extent].Chunk == index).ToList();
            var row = chunkRows.AsSpan(index * 32);
            row[0] = 0x80;
            BinaryPrimitives.WriteUInt16LittleEndian(row[2..], 3);
            BinaryPrimitives.WriteUInt16LittleEndian(row[4..], checked((ushort)owned.Count));
            BinaryPrimitives.WriteUInt32LittleEndian(row[8..], 0x11);
            BinaryPrimitives.WriteUInt64LittleEndian(row[16..], _chunks[index].Languages);
            BinaryPrimitives.WriteInt32LittleEndian(row[24..], references.Count * 4);
            BinaryPrimitives.WriteInt32LittleEndian(row[28..], (int)labels.Length);
            references.AddRange(owned);
            labels.Write(Encoding.UTF8.GetBytes(_chunks[index].Label + "\0"));
        }

        var referenceTable = new byte[references.Count * 4];
        for (var index = 0; index < references.Count; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(referenceTable.AsSpan(index * 4), references[index]);
        }

        var extentTable = new byte[extents.Count * 16];
        for (var index = 0; index < extents.Count; index++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(extentTable.AsSpan(index * 16), extents[index].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(extentTable.AsSpan(index * 16 + 8), extents[index].Size);
        }

        var scenarioRows = new byte[_scenarios.Count * 32];
        using var orders = new MemoryStream();
        using var names = new MemoryStream();
        for (var index = 0; index < _scenarios.Count; index++)
        {
            var scenario = _scenarios[index];
            var row = scenarioRows.AsSpan(index * 32);
            row[0] = 0x21;
            BinaryPrimitives.WriteUInt16LittleEndian(row[20..], checked((ushort)scenario.Initial));
            BinaryPrimitives.WriteUInt16LittleEndian(row[22..], checked((ushort)scenario.Order.Count));
            BinaryPrimitives.WriteInt32LittleEndian(row[24..], (int)orders.Length);
            BinaryPrimitives.WriteInt32LittleEndian(row[28..], (int)names.Length);
            foreach (var chunk in scenario.Order)
            {
                orders.WriteByte((byte)chunk);
                orders.WriteByte((byte)(chunk >> 8));
            }

            names.Write(Encoding.UTF8.GetBytes(scenario.Label + "\0"));
        }

        byte[][] sections = [chunkRows, referenceTable, labels.ToArray(), extentTable, scenarioRows, orders.ToArray(), names.ToArray()];
        var size = sections.Aggregate(HeaderSize, (total, section) => total + Align16(section.Length));
        var data = new byte[size];
        "plgx"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), 0x1000);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), checked((ushort)_chunks.Count));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)_scenarios.Count));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), size);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(20), (ushort)_defaultScenario);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(22), 1);
        data[30] = 0x85;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32), extents.Count);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(36), _defaultLanguage);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(48), 0x11);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(56), _languages);
        Encoding.ASCII.GetBytes(contentId).CopyTo(data, 64);
        var offset = HeaderSize;
        for (var index = 0; index < sections.Length; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0xC0 + index * 8), offset);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0xC4 + index * 8), sections[index].Length);
            sections[index].CopyTo(data, offset);
            offset += Align16(sections[index].Length);
        }

        return data;
    }

    /// <summary>playgo-ficm.dat và playgo-hash-table.dat: chunk của từng tệp, xếp theo mã băm đường dẫn.</summary>
    public static (byte[] FileMap, byte[] Paths) BuildFileMap(IEnumerable<InnerFile> files)
    {
        var rows = files.Select(file => (Hash: ProsperoPs5FlatPathTable.HashPath("/" + file.Path), file.Chunk)).OrderBy(row => row.Hash).ToList();
        var map = new byte[16 + rows.Count * 2];
        BinaryPrimitives.WriteInt32LittleEndian(map, 1);
        BinaryPrimitives.WriteInt32LittleEndian(map.AsSpan(8), 16);
        BinaryPrimitives.WriteInt32LittleEndian(map.AsSpan(12), rows.Count * 2);
        var paths = new byte[PathHeaderSize + rows.Count * 8];
        BinaryPrimitives.WriteInt32LittleEndian(paths, 1);
        paths[7] = 8;
        BinaryPrimitives.WriteInt32LittleEndian(paths.AsSpan(8), PathHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(paths.AsSpan(12), rows.Count * 8);
        "\u007fFLT"u8.CopyTo(paths.AsSpan(24));
        BinaryPrimitives.WriteInt32LittleEndian(paths.AsSpan(36), rows.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(paths.AsSpan(40), 0x92CA8AAB26A24F51);
        BinaryPrimitives.WriteUInt64LittleEndian(paths.AsSpan(48), 0x09BBB761A41BC44D);
        for (var index = 0; index < rows.Count; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(map.AsSpan(16 + index * 2), checked((ushort)rows[index].Chunk));
            BinaryPrimitives.WriteUInt64LittleEndian(paths.AsSpan(PathHeaderSize + index * 8), rows[index].Hash);
        }

        return (map, paths);
    }

    /// <summary>
    /// Kiểm tra ba bảng PlayGo của một gói: mọi đoạn phủ kín dữ liệu tới CNT, mỗi đoạn thuộc đúng một chunk, kịch bản và bảng tệp chỉ nhắc tới chunk có
    /// thật. Bộ kiểm tra của LibProsperoPkg từ chối gói trên 255 chunk dù Publishing Tools vẫn tạo được chúng.
    /// </summary>
    /// <returns>Một dòng tóm tắt; bảng sai thì ném <see cref="InvalidDataException"/>.</returns>
    public static string Verify(ReadOnlySpan<byte> table, ReadOnlySpan<byte> fileMap, ReadOnlySpan<byte> paths, long containerOffset)
    {
        Require(table.Length >= HeaderSize && table.StartsWith("plgx"u8) && BinaryPrimitives.ReadInt32LittleEndian(table[16..]) == table.Length, "header");
        var chunks = BinaryPrimitives.ReadUInt16LittleEndian(table[10..]);
        var scenarios = BinaryPrimitives.ReadUInt16LittleEndian(table[14..]);
        var extents = BinaryPrimitives.ReadInt32LittleEndian(table[32..]);
        var chunkRows = Section(table, 0, chunks * 32);
        var references = Section(table, 1, extents * 4);
        var extentRows = Section(table, 3, extents * 16);
        var scenarioRows = Section(table, 4, scenarios * 32);
        var orders = Section(table, 5, 0);
        long position = 0;
        for (var index = 0; index < extents; index++)
        {
            Require(BinaryPrimitives.ReadInt64LittleEndian(extentRows[(index * 16)..]) == position, "extent " + index);
            var size = BinaryPrimitives.ReadInt64LittleEndian(extentRows[(index * 16 + 8)..]);
            Require(size > 0, "extent " + index);
            position += size;
        }

        Require(position == containerOffset, "end of the last extent");
        var owned = new bool[extents];
        for (var chunk = 0; chunk < chunks; chunk++)
        {
            var row = chunkRows[(chunk * 32)..];
            var count = BinaryPrimitives.ReadUInt16LittleEndian(row[4..]);
            var first = BinaryPrimitives.ReadInt32LittleEndian(row[24..]) / 4;
            for (var index = first; index < first + count; index++)
            {
                var extent = BinaryPrimitives.ReadInt32LittleEndian(references[(index * 4)..]);
                Require((uint)extent < (uint)extents && !owned[extent], "chunk " + chunk);
                owned[extent] = true;
            }
        }

        Require(owned.All(value => value), "extent without a chunk");
        for (var index = 0; index < scenarios; index++)
        {
            var row = scenarioRows[(index * 32)..];
            var count = BinaryPrimitives.ReadUInt16LittleEndian(row[22..]);
            Require(count > 0 && BinaryPrimitives.ReadUInt16LittleEndian(row[20..]) <= count, "scenario " + index);
            var order = orders.Slice(BinaryPrimitives.ReadInt32LittleEndian(row[24..]), count * 2);
            for (var at = 0; at < count; at++)
            {
                Require(BinaryPrimitives.ReadUInt16LittleEndian(order[(at * 2)..]) < chunks, "scenario " + index);
            }
        }

        var files = BinaryPrimitives.ReadInt32LittleEndian(fileMap[12..]) / 2;
        Require(BinaryPrimitives.ReadInt32LittleEndian(paths[12..]) / 8 == files, "file table");
        ulong previous = 0;
        for (var index = 0; index < files; index++)
        {
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(paths[(PathHeaderSize + index * 8)..]);
            Require(BinaryPrimitives.ReadUInt16LittleEndian(fileMap[(16 + index * 2)..]) < chunks && hash >= previous, "file " + index);
            previous = hash;
        }

        return string.Create(CultureInfo.InvariantCulture, $"PlayGo layout is valid ({chunks:N0} chunks, {scenarios:N0} scenarios, {extents:N0} extents, {files:N0} file mappings).");

        static ReadOnlySpan<byte> Section(ReadOnlySpan<byte> table, int index, int size)
        {
            var row = table[(0xC0 + index * 8)..];
            var section = table.Slice(BinaryPrimitives.ReadInt32LittleEndian(row), BinaryPrimitives.ReadInt32LittleEndian(row[4..]));
            Require(section.Length >= size, "section " + index);
            return section;
        }

        static void Require(bool valid, string what)
        {
            if (!valid)
            {
                throw new InvalidDataException("PlayGo: " + what);
            }
        }
    }

    private static int Align16(int value) => (value + 15) & ~15;

    private static int LanguageId(string code)
    {
        for (var index = 0; index < SonySdkPlayGo.LanguageCodes.Count; index++)
        {
            if (string.Equals(SonySdkPlayGo.LanguageCodes[index], code, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        throw new InvalidDataException("GP5: unknown PlayGo language " + code);
    }

    private static ulong Mask(string? codes, ulong fallback) =>
        codes?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } list
            ? list.Aggregate(0UL, (mask, code) => mask | SonySdkPlayGo.LanguageBit(LanguageId(code)))
            : fallback;

    /// <summary>"0-34", "0 2 1", "0-3 7": thứ tự tải chunk của một kịch bản.</summary>
    private static List<int> Order(string text)
    {
        var order = new List<int>();
        foreach (var part in text.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = part.IndexOf('-');
            var first = int.Parse(cut < 0 ? part : part[..cut], CultureInfo.InvariantCulture);
            var last = cut < 0 ? first : int.Parse(part[(cut + 1)..], CultureInfo.InvariantCulture);
            for (var chunk = first; chunk <= last; chunk++)
            {
                order.Add(chunk);
            }
        }

        return order;
    }
}
