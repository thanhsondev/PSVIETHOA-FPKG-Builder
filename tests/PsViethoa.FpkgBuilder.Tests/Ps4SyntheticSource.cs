using System.Buffers.Binary;
using System.Text;
using LibOrbisPkg.SFO;
using PsViethoa.FpkgBuilder.Core.Ps4;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>
/// Nguồn PS4 tổng hợp từ hạt giống cố định, cùng từng byte trên mọi hệ điều hành: không có dữ liệu game, PNG ghi không nén vì bộ nén của .NET cho
/// kết quả khác nhau giữa các máy. Dùng cho bản tham chiếu vàng và các phép thử engine PS4.
/// </summary>
internal sealed class Ps4SyntheticSource
{
    public const string ContentId = "UP0000-CUSA00001_00-PSVIETHOATEST000";

    /// <summary>2026-01-02 12:00:00 UTC: cùng một ngày ở mọi múi giờ thường gặp.</summary>
    public const long UnixTime = 1767355200;

    private readonly List<(string Target, string Source, string Attributes)> _files = [];
    private readonly List<string> _directories = [];
    private int _next;

    public Ps4SyntheticSource(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
    }

    public string Folder { get; }

    public string VolumeType { get; set; } = "pkg_ps4_app";

    public string PackageAttributes { get; set; } = "storage_type=\"digital50\" app_type=\"full\"";

    public string Chunks { get; set; } = SingleChunk;

    public const string SingleChunk = "<chunk_info chunk_count=\"1\" scenario_count=\"1\"><chunks><chunk id=\"0\" label=\"Chunk #0\"/></chunks><scenarios default_id=\"0\"><scenario id=\"0\" type=\"sp\" initial_chunk_count=\"1\" label=\"Scenario #0\">0</scenario></scenarios></chunk_info>";

    public Ps4SyntheticSource Add(string target, byte[] data, string attributes = "pfs_compression=\"enable\"")
    {
        var path = Path.Combine(Folder, "files", (_next++).ToString("d5", System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllBytes(path, data);
        _files.Add((target, path, attributes));
        return this;
    }

    /// <summary>Thay một tệp đã thêm, hoặc thêm nếu chưa có.</summary>
    public Ps4SyntheticSource Replace(string target, byte[] data)
    {
        _files.RemoveAll(f => f.Target == target);
        return Add(target, data);
    }

    /// <summary>Tệp thưa toàn số 0 (không tốn đĩa trên APFS, ext4, NTFS thưa).</summary>
    public Ps4SyntheticSource AddSparse(string target, long length)
    {
        var path = Path.Combine(Folder, "files", (_next++).ToString("d5", System.Globalization.CultureInfo.InvariantCulture));
        File.WriteAllBytes(path, []);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil", ["sparse", "setflag", path]) { CreateNoWindow = true, UseShellExecute = false });
                process?.WaitForExit();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Không có fsutil: tệp chiếm đĩa thật, phép thử vẫn đúng.
            }
        }

        using (var file = new FileStream(path, FileMode.Open))
        {
            file.SetLength(length);
        }

        _files.Add((target, path, "pfs_compression=\"enable\""));
        return this;
    }

    public Ps4SyntheticSource AddDirectory(string path)
    {
        _directories.Add(path);
        return this;
    }

    /// <summary>Metadata tối thiểu của một game (hoặc update / DLC).</summary>
    public Ps4SyntheticSource AddMetadata(string category, string appVersion = "01.00", string version = "01.00", bool keystone = true)
    {
        Add("sce_sys/icon0.png", Png(512, 512, 4));
        if (category != "ac")
        {
            if (keystone)
            {
                Add("sce_sys/keystone", [.. Convert.FromHexString("6b657973746f6e65020001000000000000000000000000000000000000000000"), .. Noise(64, 7)]);
            }

            var bind = new byte[532];
            new byte[] { 0xD2, 0x94, 0xA0, 0x18, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 2, 0x14, 0, 0, 0, 0, 0, 0, 1, 0x80, 0, 0, 0, 0, 0, 0, 0, 1 }.CopyTo(bind, 0);
            Add("sce_sys/npbind.dat", bind);
            var title = new byte[160];
            "NPTD"u8.CopyTo(title);
            title[7] = 0x80;
            "CUSA00001_00"u8.CopyTo(title.AsSpan(0x10));
            Noise(128, 40).CopyTo(title, 0x20);
            Add("sce_sys/nptitle.dat", title);
        }

        return Add("sce_sys/param.sfo", Sfo(category, appVersion, version));
    }

    public string WriteProject(string name, string? basePackage = null)
    {
        static string Escape(string text) => new System.Xml.Linq.XAttribute("a", text).ToString()[3..^1];
        var stamp = DateTimeOffset.FromUnixTimeSeconds(UnixTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<psproject fmt=\"gp4\" version=\"0990\"><volume>");
        xml.Append($"<volume_type>{VolumeType}</volume_type><volume_ts>{stamp}</volume_ts><package content_id=\"{ContentId}\" passcode=\"{Ps4Defaults.Passcode}\" c_date=\"2026-01-02\" {PackageAttributes}");
        xml.Append(basePackage == null ? "/>" : $" app_path=\"{Escape(basePackage)}\"/>");
        xml.Append(VolumeType.StartsWith("pkg_ps4_ac", StringComparison.Ordinal) ? string.Empty : Chunks).Append("</volume><files img_no=\"0\">");
        var root = new System.Xml.Linq.XElement("rootdir");
        var known = new Dictionary<string, System.Xml.Linq.XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, source, attributes) in _files.OrderBy(f => f.Target, StringComparer.OrdinalIgnoreCase))
        {
            var parts = target.Split('/');
            Ps4ProjectBuilder.AddDirectories(root, known, parts);
            xml.Append($"<file targ_path=\"{Escape(target)}\" orig_path=\"{Escape(source)}\" {attributes}/>");
        }

        foreach (var directory in _directories)
        {
            Ps4ProjectBuilder.AddDirectories(root, known, [.. directory.Split('/'), string.Empty]);
        }

        xml.Append("</files>").Append(root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)).Append("</psproject>");
        var path = Path.Combine(Folder, name + ".gp4");
        File.WriteAllText(path, xml.ToString(), new UTF8Encoding(false));
        return path;
    }

    // ── Dữ liệu ─────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Byte ngẫu nhiên lặp lại được (xorshift, không phụ thuộc phiên bản .NET).</summary>
    public static byte[] Noise(int length, uint seed)
    {
        var data = new byte[length];
        var state = seed * 2654435761 + 1;
        for (var i = 0; i < length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = (byte)(state >> 11);
        }

        return data;
    }

    /// <summary>Chữ thường nén được khoảng 2,5 lần.</summary>
    public static byte[] Text(int length, uint seed)
    {
        var noise = Noise(length + 4096, seed);
        var words = Enumerable.Range(0, 256).Select(i => Enumerable.Range(0, 2 + noise[i] % 8).Select(k => (byte)('a' + noise[256 + i * 8 + k] % 26)).Append((byte)' ').ToArray()).ToArray();
        var output = new byte[length];
        for (int at = 0, next = 3000; at < length; next++)
        {
            var word = words[noise[next]];
            var take = Math.Min(word.Length, length - at);
            word.AsSpan(0, take).CopyTo(output.AsSpan(at));
            at += take;
        }

        return output;
    }

    public static byte[] Sfo(string category, string appVersion, string version, string contentId = ContentId)
    {
        var values = new List<Value>
        {
            new Utf8Value("CATEGORY", category, 4), new Utf8Value("CONTENT_ID", contentId, 48), new IntegerValue("ATTRIBUTE", 0), new Utf8Value("FORMAT", "obs", 4),
            new Utf8Value("TITLE", "PSVIETHOA Test", 128), new Utf8Value("TITLE_ID", contentId.Substring(7, 9), 12), new Utf8Value("VERSION", version, 8),
        };
        if (category != "ac")
        {
            values.AddRange([new IntegerValue("APP_TYPE", 1), new Utf8Value("APP_VER", appVersion, 8), new IntegerValue("DOWNLOAD_DATA_SIZE", 0), new IntegerValue("PARENTAL_LEVEL", 1), new IntegerValue("SYSTEM_VER", 0)]);
        }

        return new ParamSfo { Values = values.OrderBy(v => v.Name, StringComparer.Ordinal).ToList() }.Serialize();
    }

    /// <summary>PNG RGB 8 bit với dữ liệu để nguyên (khối deflate "stored").</summary>
    public static byte[] Png(int width, int height, uint seed, byte colourType = 2, byte depth = 8)
    {
        var channels = colourType == 6 ? 4 : 3;
        var raw = new byte[height * (1 + width * channels)];
        for (var y = 0; y < height; y++)
        {
            var row = y * (1 + width * channels) + 1;
            for (var x = 0; x < width; x++)
            {
                raw[row + x * channels] = (byte)(x * (seed + 1) / 3 + (y >> 2));
                raw[row + x * channels + 1] = (byte)(((x >> 3) ^ (y >> 3)) * 9 + seed);
                raw[row + x * channels + 2] = (byte)(y * (seed + 2) / 5 + (((x * y) >> 7) & 31));
            }
        }

        var packed = new MemoryStream();
        packed.Write([0x78, 0x01]);
        for (var at = 0; at < raw.Length; at += 65535)
        {
            var length = Math.Min(65535, raw.Length - at);
            packed.Write([(byte)(at + length == raw.Length ? 1 : 0), (byte)length, (byte)(length >> 8), (byte)~length, (byte)(~length >> 8)]);
            packed.Write(raw, at, length);
        }

        uint a = 1, b = 0;
        foreach (var value in raw)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        var number = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, b << 16 | a);
        packed.Write(number);
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] body)
        {
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. body];
            BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
            png.Write(number);
            png.Write(typed);
            var crc = 0xFFFFFFFFu;
            foreach (var value in typed)
            {
                crc ^= value;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }

            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            png.Write(number);
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = depth;
        header[9] = colourType;
        Chunk("IHDR", header);
        Chunk("IDAT", packed.ToArray());
        Chunk("IEND", []);
        return png.ToArray();
    }

    /// <summary>ELF PS4 chưa ký: mã là byte ngẫu nhiên, có process / module param và khối phiên bản SDK.</summary>
    public static byte[] Elf(uint seed, uint sdk = 0x05050001, bool library = false)
    {
        const int Text = 0x20000, Data = 0x6000, Dynamic = 0x1000, Comment = 0x40;
        var version = new MemoryStream();
        foreach (var name in library ? new[] { "libtest" } : ["crt1", "libkernel_stub_weak"])
        {
            version.WriteByte((byte)(name.Length + 5));
            version.Write(Encoding.ASCII.GetBytes(name + ":"));
            version.Write([(byte)(sdk >> 24), (byte)(sdk >> 16), (byte)(sdk >> 8), (byte)sdk]);
        }

        const int TextAt = 0x4000, DataAt = TextAt + Text, DynamicAt = DataAt + Data, CommentAt = DynamicAt + Dynamic, VersionAt = CommentAt + Comment;
        var elf = new byte[VersionAt + version.Length];
        ulong address = library ? 0u : 0x400000u;
        void U16(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(at), (ushort)value);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(at), value);
        void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(at), value);
        new byte[] { 0x7F, 0x45, 0x4C, 0x46, 2, 1, 1, 9 }.CopyTo(elf, 0);
        U16(16, library ? 0xFE18 : 0xFE00);
        U16(18, 62);
        U32(20, 1);
        U64(24, address + 0x10);
        U64(32, 0x40);
        U16(52, 0x40);
        U16(54, 0x38);
        var segments = new (uint Type, uint Flags, int At, ulong Address, long Size, long Memory, ulong Align)[]
        {
            (1, 5, TextAt, address, Text, Text, 0x4000), (1, 6, DataAt, address + Text, Data, Data + 0x100, 0x4000),
            (library ? 0x61000002u : 0x61000001u, 4, DataAt, address + Text, 0x28, 0x28, 8), (0x61000000, 4, DynamicAt, 0, Dynamic, 0, 0x10),
            (0x6FFFFF00, 0, CommentAt, 0, Comment, 0, 0x10), (0x6FFFFF01, 0, VersionAt, 0, version.Length, 0, 0x10),
        };
        U16(56, segments.Length);
        for (var i = 0; i < segments.Length; i++)
        {
            var row = 0x40 + 0x38 * i;
            U32(row, segments[i].Type);
            U32(row + 4, segments[i].Flags);
            U64(row + 8, (ulong)segments[i].At);
            U64(row + 16, segments[i].Address);
            U64(row + 24, segments[i].Address);
            U64(row + 32, (ulong)segments[i].Size);
            U64(row + 40, (ulong)segments[i].Memory);
            U64(row + 48, segments[i].Align);
        }

        Noise(Text, seed).CopyTo(elf, TextAt);
        Noise(Data / 2, seed + 1).CopyTo(elf, DataAt);
        U64(DataAt, 0x28);
        U32(DataAt + 8, library ? 0x3C13F4BFu : 0x4942524Fu);
        U32(DataAt + 12, 1);
        U64(DataAt + 16, sdk);
        Noise(Dynamic, seed + 2).CopyTo(elf, DynamicAt);
        "PATH"u8.CopyTo(elf.AsSpan(CommentAt));
        version.ToArray().CopyTo(elf, VersionAt);
        return elf;
    }
}
