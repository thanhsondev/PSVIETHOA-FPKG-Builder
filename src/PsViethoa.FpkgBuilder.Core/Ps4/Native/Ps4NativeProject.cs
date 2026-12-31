using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

internal enum Ps4VolumeKind
{
    Application,
    Patch,
    AddContent,
    AddContentNoData,
}

/// <summary>Một tệp của GP4: đường dẫn trong gói, tệp nguồn, các chunk PlayGo và có cho nén hay không.</summary>
internal sealed record Ps4NativeFile(string Target, string Source, int[] Chunks, bool Compress);

/// <summary>GP4 đã đọc cho engine tự viết: đúng những gì <see cref="Ps4ProjectBuilder"/> ghi và GP4 cũ của người dùng có thể mang theo.</summary>
internal sealed class Ps4NativeProject
{
    public required Ps4VolumeKind Kind { get; init; }

    public required string ContentId { get; init; }

    public required string Passcode { get; init; }

    /// <summary>Thời điểm ghi trong gói (giờ máy, như Publishing Tools).</summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>Ngày tạo ghi trong PUBTOOLINFO: thuộc tính c_date của GP4 (có giờ thì ghi cả giờ UTC), không có thì là hôm nay.</summary>
    public required string Created { get; init; }

    public string StorageType { get; init; } = string.Empty;

    /// <summary>APP_TYPE của param.sfo theo thuộc tính app_type, null thì giữ giá trị của nguồn.</summary>
    public uint? ApplicationType { get; init; }

    public string EntitlementKey { get; init; } = string.Empty;

    /// <summary>Gói base mà bản update dựa vào.</summary>
    public string ApplicationPath { get; init; } = string.Empty;

    public required Ps4PlayGo PlayGo { get; init; }

    public required IReadOnlyList<Ps4NativeFile> Files { get; init; }

    /// <summary>Mọi thư mục khai trong <c>rootdir</c>, kể cả thư mục rỗng.</summary>
    public required IReadOnlyList<string> Directories { get; init; }

    public static Ps4NativeProject Load(string path)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw Invalid(ex.Message);
        }

        var volume = document.Root?.Element("volume") ?? throw Invalid("volume");
        var package = volume.Element("package") ?? throw Invalid("package");
        var type = ((string?)volume.Element("volume_type") ?? string.Empty).Trim();
        var kind = type switch
        {
            "pkg_ps4_app" => Ps4VolumeKind.Application,
            "pkg_ps4_patch" => Ps4VolumeKind.Patch,
            "pkg_ps4_ac_data" => Ps4VolumeKind.AddContent,
            "pkg_ps4_ac_nodata" => Ps4VolumeKind.AddContentNoData,
            _ => throw Invalid("volume_type=" + type),
        };
        string Value(string name) => ((string?)package.Attribute(name) ?? string.Empty).Trim();
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var playGo = Ps4PlayGo.Parse(volume.Element("chunk_info"));
        var files = new List<Ps4NativeFile>();
        foreach (var file in document.Root!.Element("files")?.Elements("file") ?? [])
        {
            var target = ((string?)file.Attribute("targ_path") ?? throw Invalid("targ_path")).Replace('\\', '/');
            var source = (string?)file.Attribute("orig_path") ?? throw Invalid("orig_path");
            files.Add(new Ps4NativeFile(target, Path.GetFullPath(source, folder), Ps4PlayGo.ParseChunks((string?)file.Attribute("chunks"), playGo),
                string.Equals((string?)file.Attribute("pfs_compression"), "enable", StringComparison.OrdinalIgnoreCase)));
        }

        var directories = new List<string>();
        void Walk(XElement parent, string prefix)
        {
            foreach (var directory in parent.Elements("dir"))
            {
                var name = prefix + ((string?)directory.Attribute("targ_name") ?? throw Invalid("targ_name"));
                directories.Add(name);
                Walk(directory, name + "/");
            }
        }

        if (document.Root.Element("rootdir") is { } root)
        {
            Walk(root, string.Empty);
        }

        var stamp = ((string?)volume.Element("volume_ts") ?? string.Empty).Trim();
        if (!DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var timestamp))
        {
            timestamp = DateTime.Now;
        }

        return new Ps4NativeProject
        {
            Kind = kind,
            ContentId = Value("content_id"),
            Passcode = Value("passcode"),
            Timestamp = timestamp,
            Created = CreationDate(Value("c_date")),
            StorageType = Value("storage_type"),
            ApplicationType = Value("app_type") switch { "full" => 1, "upgradable" => 2, "demo" => 3, "freemium" => 4, _ => null },
            EntitlementKey = Value("entitlement_key"),
            ApplicationPath = Value("app_path") is { Length: > 0 } app ? Path.GetFullPath(app, folder) : string.Empty,
            PlayGo = playGo,
            Files = files,
            Directories = directories,
        };
    }

    private static string CreationDate(string value)
    {
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return "c_date=" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        if (value == "actual_datetime" || DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out day))
        {
            var utc = (value == "actual_datetime" ? DateTime.Now : day).ToUniversalTime();
            return "c_date=" + utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ",c_time=" + utc.ToString("HHmmss", CultureInfo.InvariantCulture);
        }

        return "c_date=" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    }

    internal static InvalidDataException Invalid(string detail) => new(Loc.F("Ps4.Native.BadProject", detail));
}
