using System.Buffers.Binary;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Ps5;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

/// <summary>Chỉ các trường cần để đọc CNT, param.json, icon0.png và một ít dữ liệu có thể so sánh từng byte.</summary>
internal sealed class TestPackage : IDisposable
{
    public const string Id = "UP9000-PPSA12345_00-ABCDEFGHIJKLMNOP";
    public const string Ps4Id = "UP9000-CUSA12345_00-ABCDEFGHIJKLMNOP";
    public const string Title = "Vườn thử nghiệm";
    public const string Version = "01.010.002";
    public const int Offset = 0x10000;
    public static readonly byte[] Icon = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lZkAAAAASUVORK5CYII=");

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("psvh-pkg-");

    /// <param name="installsOver">Phiên bản mà bản update PS5 này cài đè lên (targetContentVersion); null khi không phải bản update kiểu đó.</param>
    public TestPackage(string magic = "FIH", uint type = 0x20, uint flags = 0, int size = 1 << 20, string? id = null, string version = Version, string? installsOver = null)
    {
        Path = System.IO.Path.Combine(_root.FullName, "Bản thử.pkg");
        using var file = File.Create(Path);
        file.SetLength(size);
        var start = magic == "CNT" ? 0 : Offset;
        var data = new byte[start + 0x5000];
        Encoding.ASCII.GetBytes("\u007f" + magic, data);
        if (start != 0)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(magic == "FIH" ? 0x58 : 0x30), (ulong)start);
        }

        var cnt = data.AsSpan(start);
        "\u007fCNT"u8.CopyTo(cnt);
        Encoding.ASCII.GetBytes(id ?? (type < 0x20 ? Ps4Id : Id), cnt[0x40..]);
        BinaryPrimitives.WriteUInt32BigEndian(cnt[0x74..], type);
        BinaryPrimitives.WriteUInt32BigEndian(cnt[0x78..], flags);
        if (magic == "FIH")
        {
            BinaryPrimitives.WriteUInt32BigEndian(cnt[0x10..], 3);
            BinaryPrimitives.WriteUInt16BigEndian(cnt[0x16..], 3);
            BinaryPrimitives.WriteUInt32BigEndian(cnt[0x18..], 0x1000);
            var param = Encoding.UTF8.GetBytes("{\"contentVersion\":\"" + version + "\"," + (installsOver == null ? "" : "\"targetContentVersion\":\"" + installsOver + "\",") + "\"localizedParameters\":{\"en-US\":{\"titleName\":\"" + Title + "\"}}}");
            Entry(cnt, 0, 0x2000, 1, param);
            Entry(cnt, 1, 0x1200, 12, Icon);
            Entry(cnt, 2, 0x200, 0, "\0param.json\0icon0.png\0"u8);
        }

        file.Write(data);
        var payload = new byte[Math.Min(size - data.Length, 4 << 20)];
        new Random(17).NextBytes(payload);
        file.Write(payload);
    }

    private static void Entry(Span<byte> cnt, int index, uint id, uint name, ReadOnlySpan<byte> data)
    {
        var table = cnt[(0x1000 + index * 32)..];
        var offset = 0x2000 + index * 0x1000;
        BinaryPrimitives.WriteUInt32BigEndian(table, id);
        BinaryPrimitives.WriteUInt32BigEndian(table[4..], name);
        BinaryPrimitives.WriteUInt32BigEndian(table[16..], (uint)offset);
        BinaryPrimitives.WriteUInt32BigEndian(table[20..], (uint)data.Length);
        data.CopyTo(cnt[offset..]);
    }

    public string Path { get; }

    public InstallPackage Read() => PkgProbe.Read(Path);

    public void Dispose() => _root.Delete(true);
}
