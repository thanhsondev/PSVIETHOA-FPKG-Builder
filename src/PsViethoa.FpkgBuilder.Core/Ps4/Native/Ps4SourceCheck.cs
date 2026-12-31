using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Nguồn không đóng gói được. Mỗi dòng giữ nguyên lời của Publishing Tools (tiếng Anh): nhật ký vẫn đọc như trước, và người dùng tìm được lỗi đó
/// trong các hướng dẫn PS4 có sẵn.
/// </summary>
internal sealed class Ps4RejectedException(params string[] messages) : Exception(string.Join(Environment.NewLine, messages))
{
    public IReadOnlyList<string> Messages { get; } = messages;
}

/// <summary>Những gì orbis-pub-cmd từ chối khi đóng gói (đo từng trường hợp với bản 3.87). Chỗ nó cho qua thì ở đây cũng cho qua.</summary>
internal static partial class Ps4SourceCheck
{
    private const int MaxFolderDepth = 7;
    private const int MaxNameLength = 255;

    [GeneratedRegex(@"^[0-9]{2}\.[0-9]{2}$")]
    private static partial Regex VersionPattern();

    private static Ps4RejectedException Project(string detail) => new($"Format of the project file is not valid. ({detail})");

    private static Ps4RejectedException Param(string detail) => new($"Format of the param file is not valid. (sce_sys/param.sfo, {detail})");

    /// <summary>Đường dẫn trong gói: ký tự, tên trùng (không phân biệt hoa thường), độ dài tên và độ sâu thư mục.</summary>
    public static void Paths(IEnumerable<Ps4NativeFile> files, IEnumerable<string> directories)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!file.Target.All(IsAllowed) || file.Target.Length == 0 || !seen.Add(file.Target))
            {
                throw Project($"invalid attribute value targ_path=\"{file.Target}\"");
            }

            var parts = file.Target.Split('/');
            if (parts.FirstOrDefault(p => p.Length > MaxNameLength) is { } name)
            {
                throw new Ps4RejectedException($"The name length of the file or directory is too long. ({name})");
            }

            if (parts.Length - 1 > MaxFolderDepth)
            {
                throw new Ps4RejectedException($"The directory depth is deeper than maximum. ({string.Join('/', parts.Take(MaxFolderDepth + 1))})");
            }
        }

        foreach (var directory in directories)
        {
            var name = directory[(directory.LastIndexOf('/') + 1)..];
            if (!name.All(IsAllowed) || name.Length == 0)
            {
                throw Project($"invalid attribute value targ_name=\"{name}\"");
            }

            if (directory.Count(c => c == '/') >= MaxFolderDepth)
            {
                throw new Ps4RejectedException($"The directory depth is deeper than maximum. ({directory})");
            }
        }
    }

    private static bool IsAllowed(char value) => value is >= ' ' and <= '~' && !"\"*:;<>?\\|".Contains(value);

    public static void SourcesExist(IEnumerable<Ps4NativeFile> files)
    {
        if (files.FirstOrDefault(f => !File.Exists(f.Source)) is { } missing)
        {
            throw new Ps4RejectedException($"Could not open or read input file. ({missing.Target})");
        }
    }

    /// <summary>icon0, pic0, pic1 (và bản theo ngôn ngữ): PNG 24 bit đúng kích thước.</summary>
    public static void Picture(uint id, string name, ReadOnlySpan<byte> data)
    {
        var (width, height) = id is >= 0x1200 and <= 0x121F ? (512, 512) : (1920, 1080);
        Ps4RejectedException Invalid(string? detail) => new($"Format of the PNG file is not valid. ({name}{(detail == null ? string.Empty : ", " + detail)})");
        if (data.Length < 33 || !data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            throw Invalid(null);
        }

        int actualWidth = BinaryPrimitives.ReadInt32BigEndian(data[16..]), actualHeight = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
        int depth = data[24], type = data[25];
        if (type != 2 || depth != 8)
        {
            throw Invalid("invalid color type/depth(" + type switch
            {
                0 => $"gray {depth}bit",
                2 => $"{3 * depth}bit",
                3 => $"24bit/indexed {1 << depth}color",
                4 => $"gray {2 * depth}bit",
                6 => $"{4 * depth}bit",
                _ => "unknown",
            } + ")");
        }

        if (actualWidth != width || actualHeight != height)
        {
            throw Invalid($"invalid resolution({actualWidth}x{actualHeight})");
        }
    }

    public static void NpTitle(ReadOnlySpan<byte> data, string contentId, string? baseTitle)
    {
        static Ps4RejectedException Invalid(string? detail) => new($"Format of the NP Title file is not valid. (nptitle.dat{(detail == null ? string.Empty : ", " + detail)})");
        if (data.Length < 160)
        {
            throw Invalid(null);
        }

        if (!data[..4].SequenceEqual("NPTD"u8))
        {
            throw Invalid("invalid magic");
        }

        var title = Encoding.ASCII.GetString(data.Slice(0x10, 12));
        if (title != (baseTitle ?? contentId.Substring(7, 12)))
        {
            throw Invalid("NP Title ID mismatch");
        }
    }

    public static void Sound(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8))
        {
            throw new Ps4RejectedException("Format of the sound file is not valid. (snd0.at9, container format is not RIFF)");
        }
    }

    public static void Parameters(Ps4SystemParameters parameters, Ps4NativeProject project)
    {
        if (parameters["CONTENT_ID"] != project.ContentId)
        {
            throw Param("unexpected Content ID");
        }

        if (parameters["TITLE_ID"] != project.ContentId.Substring(7, 9))
        {
            throw Param("unexpected Title ID");
        }

        if (parameters["FORMAT"] != "obs")
        {
            throw Param("unexpected FORMAT");
        }

        if (project.Kind is Ps4VolumeKind.Application or Ps4VolumeKind.Patch)
        {
            var version = parameters["APP_VER"];
            if (!VersionPattern().IsMatch(version) || (project.Kind == Ps4VolumeKind.Application ? version != "01.00" : string.CompareOrdinal(version, "01.00") <= 0))
            {
                throw Param("unexpected Application Version (APP_VER)");
            }
        }

        if (!VersionPattern().IsMatch(parameters["VERSION"]))
        {
            throw new Ps4RejectedException("sce_sys/param.sfo: Param VERSION: Invalid value.");
        }
    }

    /// <summary>
    /// Bản update không được bớt chunk hay đổi số kịch bản so với playgo-chunk.dat của base; thêm chunk thì được, kèm lời nhắc trả về ở đây.
    /// </summary>
    public static string? PlayGoOfPatch(ReadOnlySpan<byte> basePlayGo, Ps4PlayGo playGo)
    {
        if (basePlayGo.Length < 16)
        {
            return null;
        }

        int chunks = BinaryPrimitives.ReadUInt16LittleEndian(basePlayGo[10..]), scenarios = BinaryPrimitives.ReadUInt16LittleEndian(basePlayGo[14..]);
        if (playGo.Chunks.Count < chunks)
        {
            throw new Ps4RejectedException($"Number of Chunks was changed by the patch/remaster. ({chunks} -> {playGo.Chunks.Count}) But it is not acceptable.");
        }

        if (playGo.Scenarios.Count != scenarios)
        {
            throw new Ps4RejectedException($"Number of Scenarios was changed by the patch/remaster. ({scenarios} -> {playGo.Scenarios.Count}) But it is not acceptable.");
        }

        return playGo.Chunks.Count > chunks ? $"Number of Chunks was changed by the patch/remaster. ({chunks} -> {playGo.Chunks.Count}) Confirm that it is intentional change." : null;
    }

    public static Ps4RejectedException Elf(string target) => new($"Could not convert elf file. ({target})");
}
