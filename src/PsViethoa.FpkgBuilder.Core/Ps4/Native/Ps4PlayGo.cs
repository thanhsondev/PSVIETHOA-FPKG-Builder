using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Một đoạn liên tục của gói thuộc cùng các chunk: khoảng khối 64 KiB trong PKG và trong ảnh PFS bên trong.</summary>
internal readonly record struct Ps4PlayGoExtent(int[] Chunks, long PackageStart, long PackageCount, long ImageStart, long ImageCount);

/// <summary>Chunk và kịch bản PlayGo của GP4; ghi ra playgo-chunk.dat và playgo-manifest.xml như Publishing Tools.</summary>
internal sealed class Ps4PlayGo
{
    internal sealed record Chunk(int Id, string Label, ulong Languages, byte Layer);

    internal sealed record Scenario(int Id, int Type, string TypeName, int InitialChunks, string Label, int[] Chunks);

    /// <summary>Mã ngôn ngữ của GP4 → bit trong language_mask (bit cao nhất là ngôn ngữ 0).</summary>
    private static readonly string[] Languages =
    [
        "ja", "en-US", "fr", "es-ES", "de", "it", "nl", "pt-PT", "ru", "ko", "zh-Hant", "zh-Hans", "fi", "sv", "da", "no",
        "pl", "pt-BR", "en-GB", "tr", "es-LA", "ar", "fr-CA", "cs", "hu", "el", "ro", "th", "vi", "id",
    ];

    /// <summary>Ngôn ngữ do game tự đặt: user00–user14, từ bit 48.</summary>
    private const int FirstUserLanguage = 48;
    private const int UserLanguages = 15;

    public required IReadOnlyList<Chunk> Chunks { get; init; }

    public required IReadOnlyList<Scenario> Scenarios { get; init; }

    public int DefaultScenario { get; init; }

    /// <summary>
    /// Phiên bản hệ thống tối thiểu theo các ngôn ngữ game hỗ trợ: 5.00 cho cs, hu, el, ro, th, vi, id; 2.00 cho ar, fr-CA và ngôn ngữ tự đặt.
    /// playgo-chunk.dat dùng định dạng cùng số.
    /// </summary>
    public uint RequiredVersion { get; init; } = 0x01000000;

    public static Ps4PlayGo Parse(XElement? info)
    {
        if (info == null)
        {
            return new Ps4PlayGo
            {
                Chunks = [new Chunk(0, "Chunk #0", ulong.MaxValue, 0)],
                Scenarios = [new Scenario(0, 1, "sp", 1, "Scenario #0", [0])],
            };
        }

        var count = (int)Math.Clamp((long?)info.Attribute("chunk_count") ?? 1, 1, 0xFFFF);
        var chunks = new List<Chunk>();
        var list = info.Element("chunks");

        // Chunk có ngôn ngữ mặc định nhận luôn mọi ngôn ngữ game không hỗ trợ.
        var supported = (string?)list?.Attribute("supported_languages");
        var fallback = Mask((string?)list?.Attribute("default_language"));
        var unsupported = string.IsNullOrWhiteSpace(supported) ? 0 : ~Mask(supported);
        foreach (var chunk in list?.Elements("chunk") ?? [])
        {
            var id = Number(chunk, "id");
            if (id >= count || chunks.Any(c => c.Id == id))
            {
                throw Invalid("id", id);
            }

            var languages = Mask((string?)chunk.Attribute("languages"));
            chunks.Add(new Chunk(id, (string?)chunk.Attribute("label") ?? string.Empty, (languages & fallback) != 0 ? languages | unsupported : languages,
                (byte)((int?)chunk.Attribute("layer_no") ?? 0)));
        }

        // Số chunk khai nhiều hơn danh sách: phần thiếu là chunk rỗng không nhãn.
        chunks.AddRange(Enumerable.Range(0, count).Except(chunks.Select(c => c.Id)).Select(id => new Chunk(id, string.Empty, ulong.MaxValue, 0)).ToArray());
        chunks.Sort((a, b) => a.Id.CompareTo(b.Id));
        var scenarioCount = (int?)info.Attribute("scenario_count") ?? 1;
        if (scenarioCount is < 1 or > 2)
        {
            throw Invalid("scenario_count", scenarioCount);
        }

        var scenarioList = info.Element("scenarios");
        var scenarios = new List<Scenario>();
        foreach (var scenario in scenarioList?.Elements("scenario") ?? [])
        {
            var name = ((string?)scenario.Attribute("type") ?? "sp").Trim();
            var type = name switch
            {
                "sp" => 1,
                "mp" => 2,
                "userdefined1" or "userdefined2" => throw Missing("element <scenarios_info> is missing"),
                _ => throw Invalid("type", name),
            };
            var initial = Number(scenario, "initial_chunk_count");
            if (initial < 1 || initial > count)
            {
                throw Invalid("initial_chunk_count", initial);
            }

            // Kịch bản phải có đủ mọi chunk: chunk thiếu được nối vào cuối.
            var listed = ParseList(scenario.Value).ToList();
            listed.AddRange(Enumerable.Range(0, count).Except(listed).ToArray());
            scenarios.Add(new Scenario(Number(scenario, "id"), type, name, initial, (string?)scenario.Attribute("label") ?? string.Empty, listed.ToArray()));
        }

        scenarios.Sort((a, b) => a.Id.CompareTo(b.Id));
        if (scenarios.Count != scenarioCount)
        {
            throw Missing(scenarios.Count < scenarioCount ? "element <scenario> is missing" : "</scenarios> missing");
        }

        if (scenarios.Any(s => s.Chunks.Any(c => c >= count)))
        {
            throw Missing("invalid <scenario> text");
        }

        var defaultScenario = (int?)scenarioList!.Attribute("default_id") ?? 0;
        if (scenarios.All(s => s.Id != defaultScenario))
        {
            throw Invalid("default_id", defaultScenario);
        }

        return new Ps4PlayGo
        {
            Chunks = chunks,
            Scenarios = scenarios,
            DefaultScenario = defaultScenario,
            RequiredVersion = NeededVersion(supported),
        };
    }

    /// <summary>Chunk của một tệp ("0", "0 2", "1-3"); không ghi thì là chunk 0.</summary>
    public static int[] ParseChunks(string? text, Ps4PlayGo playGo)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [0];
        }

        var chunks = ParseList(text).Distinct().Order().ToArray();
        return chunks.Length > 0 && chunks[^1] < playGo.Chunks.Count ? chunks : throw Invalid("chunks", text);
    }

    private static Ps4RejectedException Missing(string detail) => new($"Format of the project file is not valid. ({detail})");

    private static Ps4RejectedException Invalid(string attribute, object value) =>
        new($"Format of the project file is not valid. (invalid attribute value {attribute}=\"{value}\")");

    /// <summary>Danh sách chunk viết gọn như công cụ của Sony: dãy tăng liền nhau thành "đầu-cuối".</summary>
    private static string Compact(int[] chunks)
    {
        var parts = new List<string>();
        for (int i = 0, end; i < chunks.Length; i = end + 1)
        {
            end = i;
            while (end + 1 < chunks.Length && chunks[end + 1] == chunks[end] + 1)
            {
                end++;
            }

            parts.Add(end == i ? chunks[i].ToString(CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{chunks[i]}-{chunks[end]}"));
        }

        return string.Join(' ', parts);
    }

    private static int Number(XElement element, string name) =>
        int.TryParse((string?)element.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw Ps4NativeProject.Invalid(name);

    private static IEnumerable<int> ParseList(string text)
    {
        foreach (var part in text.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || !int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from) ||
                !int.TryParse(ends[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var to) || to < from || to > 0xFFFF)
            {
                throw Ps4NativeProject.Invalid(part);
            }

            for (var i = from; i <= to; i++)
            {
                yield return i;
            }
        }
    }

    private static uint NeededVersion(string? supported)
    {
        static ulong Range(int first, int count) => ((1UL << count) - 1) << (64 - first - count);
        var mask = string.IsNullOrWhiteSpace(supported) ? 0 : Mask(supported);
        return (mask & Range(23, 7)) != 0 ? 0x05000000u : (mask & (Range(21, 2) | Range(FirstUserLanguage, UserLanguages))) != 0 ? 0x02000000u : 0x01000000u;
    }

    private static ulong Mask(string? languages)
    {
        if (string.IsNullOrWhiteSpace(languages))
        {
            return ulong.MaxValue;
        }

        ulong mask = 0;
        foreach (var language in languages.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var index = Array.IndexOf(Languages, language);
            if (index < 0 && language.Length == 6 && language.StartsWith("user", StringComparison.Ordinal) && int.TryParse(language.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var user) &&
                user < UserLanguages)
            {
                index = FirstUserLanguage + user;
            }

            if (index < 0)
            {
                throw Invalid("languages", languages);
            }

            mask |= 1UL << (63 - index);
        }

        return mask;
    }

    /// <summary>playgo-chunk.dat. <paramref name="sdkVersion"/> = 0 khi SDK thấp hơn 3.00 (định dạng cũ không ghi phiên bản).</summary>
    public byte[] BuildChunkDat(string contentId, IReadOnlyList<Ps4PlayGoExtent> extents, uint sdkVersion, bool patchGo)
    {
        var chunkExtents = Chunks.Select(c => Enumerable.Range(0, extents.Count).Where(i => extents[i].Chunks.Contains(c.Id)).ToArray()).ToArray();
        var chunkLabels = Labels(Chunks.Select(c => c.Label), out var chunkLabelAt);
        var scenarioLabels = Labels(Scenarios.Select(s => s.Label), out var scenarioLabelAt);
        var position = 0x100;
        (int At, int Size) Section(int size)
        {
            var at = position;
            position = (position + size + 15) & ~15;
            return (at, size);
        }

        var chunkAttributes = Section(32 * Chunks.Count);
        var chunkList = Section(2 * chunkExtents.Sum(e => e.Length));
        var chunkText = Section(chunkLabels.Length);
        var packageExtents = Section(16 * extents.Count);
        var imageExtents = Section(16 * extents.Count);
        var scenarioAttributes = Section(32 * Scenarios.Count);
        var scenarioList = Section(2 * Scenarios.Sum(s => s.Chunks.Length));
        var scenarioText = Section(scenarioLabels.Length);
        var data = new byte[position];
        void U16(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), (ushort)value);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);
        void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(at), value);
        "plgo"u8.CopyTo(data);
        var format = Math.Max(RequiredVersion, sdkVersion != 0 ? Ps4SystemParameters.PlayGoSdkVersion : 0);
        U16(4, format >= 0x02000000 ? (int)(format >> 12) : 0);
        U16(8, 1);
        U16(10, Chunks.Count);
        U16(12, extents.Count);
        U16(14, Scenarios.Count);
        U32(16, (uint)data.Length);
        U16(20, DefaultScenario);
        U16(22, patchGo ? 5 : 1);
        U32(24, sdkVersion);
        data.AsSpan(0x20, 32).Fill(0xFF);
        Encoding.ASCII.GetBytes(contentId).CopyTo(data, 0x40);
        var pointer = 0xC0;
        foreach (var section in new[] { chunkAttributes, chunkList, chunkText, packageExtents, scenarioAttributes, scenarioList, scenarioText, imageExtents })
        {
            U32(pointer, (uint)section.At);
            U32(pointer + 4, (uint)section.Size);
            pointer += 8;
        }

        var listed = 0;
        for (var i = 0; i < Chunks.Count; i++)
        {
            var at = chunkAttributes.At + 32 * i;
            data[at] = 0x80;
            data[at + 1] = Chunks[i].Layer;
            data[at + 2] = 3;
            U16(at + 14, chunkExtents[i].Length);
            U64(at + 16, Chunks[i].Languages);
            U32(at + 24, (uint)(2 * listed));
            U32(at + 28, (uint)chunkLabelAt[i]);
            foreach (var extent in chunkExtents[i])
            {
                U16(chunkList.At + 2 * listed++, extent);
            }
        }

        chunkLabels.CopyTo(data, chunkText.At);
        for (var i = 0; i < extents.Count; i++)
        {
            U64(packageExtents.At + 16 * i, (ulong)extents[i].PackageStart << 16);
            U64(packageExtents.At + 16 * i + 8, (ulong)extents[i].PackageCount << 16);
            U64(imageExtents.At + 16 * i, (ulong)extents[i].ImageStart << 16);
            U64(imageExtents.At + 16 * i + 8, (ulong)extents[i].ImageCount << 16);
        }

        listed = 0;
        for (var i = 0; i < Scenarios.Count; i++)
        {
            var at = scenarioAttributes.At + 32 * i;
            data[at] = (byte)Scenarios[i].Type;
            U16(at + 20, Scenarios[i].InitialChunks);
            U16(at + 22, Scenarios[i].Chunks.Length);
            U32(at + 24, (uint)(2 * listed));
            U32(at + 28, (uint)scenarioLabelAt[i]);
            foreach (var chunk in Scenarios[i].Chunks)
            {
                U16(scenarioList.At + 2 * listed++, chunk);
            }
        }

        scenarioLabels.CopyTo(data, scenarioText.At);
        return data;
    }

    private static byte[] Labels(IEnumerable<string> labels, out int[] offsets)
    {
        var text = new MemoryStream();
        var at = new List<int>();
        foreach (var label in labels)
        {
            at.Add((int)text.Length);
            text.Write(Encoding.UTF8.GetBytes(label));
            text.WriteByte(0);
        }

        offsets = at.ToArray();
        return text.ToArray();
    }

    public byte[] BuildManifest()
    {
        static string Escape(string text) => new XAttribute("a", text).ToString()[3..^1];
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\r\n<psproject fmt=\"playgo-manifest\" version=\"0990\">\r\n  <volume>\r\n");
        xml.Append(CultureInfo.InvariantCulture, $"    <chunk_info chunk_count=\"{Chunks.Count}\" scenario_count=\"{Scenarios.Count}\">\r\n");
        xml.Append(CultureInfo.InvariantCulture, $"      <scenarios default_id=\"{DefaultScenario}\">\r\n");
        foreach (var scenario in Scenarios)
        {
            xml.Append(CultureInfo.InvariantCulture,
                $"        <scenario id=\"{scenario.Id}\" type=\"{scenario.TypeName}\" initial_chunk_count=\"{scenario.InitialChunks}\" label=\"{Escape(scenario.Label)}\">{Compact(scenario.Chunks)}</scenario>\r\n");
        }

        xml.Append("      </scenarios>\r\n    </chunk_info>\r\n  </volume>\r\n</psproject>\r\n");
        return [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(xml.ToString())];
    }
}
