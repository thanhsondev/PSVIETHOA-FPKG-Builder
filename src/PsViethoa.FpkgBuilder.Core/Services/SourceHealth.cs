using System.Buffers.Binary;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.ExFat;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>
/// Tìm tệp hỏng trong nguồn trước khi đóng gói. Chỉ đọc vài KB đầu và cuối của những tệp quyết định game có chạy không, nên tốn vài mili giây dù game nặng bao nhiêu.
/// </summary>
public static class SourceHealth
{
    private static readonly string[] Pictures = ["sce_sys/icon0.png", "sce_sys/pic0.png", "sce_sys/pic1.png", "sce_sys/pic2.png"];

    private static ReadOnlySpan<byte> Elf => [0x7F, (byte)'E', (byte)'L', (byte)'F'];

    private static ReadOnlySpan<byte> Ps5Self => [0x54, 0x14, 0xF5, 0xEE];

    private static ReadOnlySpan<byte> Ps4Self => [0x4F, 0x15, 0x3D, 0x1D];

    private static ReadOnlySpan<byte> Jpeg => [0xFF, 0xD8, 0xFF];

    private static ReadOnlySpan<byte> Png => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Tệp hỏng trong thư mục game, mỗi câu một tệp. Gói vẫn tạo được nên chỉ nhắc.</summary>
    public static IReadOnlyList<string> Damaged(string appFolder) => Damaged(name =>
    {
        var path = Path.Combine(appFolder, name.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? File.OpenRead(path) : null;
    });

    /// <param name="open">Mở một tệp theo đường dẫn tương đối, null khi không có.</param>
    public static IReadOnlyList<string> Damaged(Func<string, Stream?> open)
    {
        var found = new List<string>();
        Look("eboot.bin", Program);
        foreach (var picture in Pictures)
        {
            Look(picture, Picture);
        }

        return found;

        void Look(string name, Func<string, Stream, string?> check)
        {
            try
            {
                using var stream = open(name);
                if (stream != null && (stream.Length == 0 ? Loc.F("Source.Damaged.Empty", name) : check(name, stream)) is { } problem)
                {
                    found.Add(problem);
                }
            }
            catch (EndOfStreamException)
            {
                found.Add(Loc.F("Source.Damaged.Short", name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Không đọc được thì lúc đóng gói sẽ báo đúng tệp đó.
            }
        }
    }

    /// <summary>
    /// Nguồn hỏng tới mức gói nào làm ra cũng hỏng: dừng ngay từ đầu thay vì sau cả giờ nén. Thư mục đã qua <see cref="BuildPreparer.Validate"/>; ở đây là ảnh đĩa.
    /// </summary>
    internal static void RequireWhole(SourceInfo source)
    {
        if (!source.IsExFat)
        {
            return;
        }

        using var image = ExFatImage.Open(source.Path);
        if (image.IsPfsContainer)
        {
            return;
        }

        if (image.FindCut(SourceLocator.ResolveAppRoot(image, source)) is { } cut)
        {
            throw new BuildValidationException([new ValidationError(BuildPreparer.FieldSource, image.CutText(cut))]);
        }
    }

    /// <summary>param.json không phải JSON thì không engine nào tạo được gói. Trả về câu lỗi, null là đọc được.</summary>
    internal static string? ParamProblem(string paramPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(paramPath), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return document.RootElement.ValueKind == JsonValueKind.Object ? null : Loc.F("Sdk.ParamInvalid", paramPath, "JSON object expected");
        }
        catch (JsonException ex)
        {
            return Loc.F("Sdk.ParamInvalid", paramPath, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Lỗi đọc đĩa có câu báo riêng của nó.
            return null;
        }
    }

    private static string? Program(string name, Stream stream)
    {
        Span<byte> head = stackalloc byte[64];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var isElf = head.StartsWith(Elf);
        if (!isElf && !head.StartsWith(Ps5Self) && !head.StartsWith(Ps4Self))
        {
            return Loc.F("Source.Damaged.NotProgram", name);
        }

        if (read < head.Length)
        {
            return Loc.F("Source.Damaged.Short", name);
        }

        // SELF: bảng đoạn ngay sau 32 byte đầu, mỗi dòng 32 byte (thuộc tính, vị trí, cỡ, cỡ trong bộ nhớ). ELF: bảng program header, mỗi dòng 56 byte.
        var (table, count, row, at, length) = isElf
            ? (BinaryPrimitives.ReadInt64LittleEndian(head[0x20..]), BinaryPrimitives.ReadUInt16LittleEndian(head[0x38..]), 56, 8, 32)
            : (32L, BinaryPrimitives.ReadUInt16LittleEndian(head[0x18..]), 32, 8, 16);
        var need = 0L;
        var isEncrypted = false;
        Span<byte> line = stackalloc byte[56];
        stream.Position = table;
        for (var i = 0; i < count; i++)
        {
            stream.ReadExactly(line[..row]);
            var end = unchecked(BinaryPrimitives.ReadInt64LittleEndian(line[at..]) + BinaryPrimitives.ReadInt64LittleEndian(line[length..]));
            need = Math.Max(need, end);
            // Tệp chép thẳng từ máy bán lẻ còn mã hoá mọi đoạn (đo: 12/12; mọi bản dump chạy được: 0/12). Gói vẫn cài được, nhưng PS5 không bao giờ mở được game.
            isEncrypted |= !isElf && (line[0] & 2) != 0;
        }

        return need > stream.Length ? Loc.F("Source.Damaged.Cut", name, Formatters.Size(stream.Length), Formatters.Size(need)) : isEncrypted ? Loc.F("Source.Damaged.Encrypted", name) : null;
    }

    /// <summary>Tệp ảnh rỗng, bị cụt hoặc không phải ảnh. Không mở được thì không nói gì: lỗi đọc có câu báo riêng.</summary>
    internal static bool IsBrokenPicture(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return stream.Length == 0 || Picture(string.Empty, stream) != null;
        }
        catch (EndOfStreamException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? Picture(string name, Stream stream)
    {
        Span<byte> head = stackalloc byte[8];
        stream.ReadExactly(head);
        if (!head.SequenceEqual(Png))
        {
            // Ảnh JPEG đổi đuôi thành .png vẫn là ảnh lành: lúc tạo gói nó được ghi lại thành PNG.
            return head.StartsWith(Jpeg) ? null : Loc.F("Source.Damaged.Picture", name);
        }

        // Đi qua từng đoạn (độ dài, tên, dữ liệu, CRC) tới IEND; công cụ nào ghi thêm gì phía sau cũng không sao.
        for (var at = 8L; ;)
        {
            stream.Position = at;
            stream.ReadExactly(head);
            if (head[4..].SequenceEqual("IEND"u8))
            {
                return null;
            }

            at += 12L + BinaryPrimitives.ReadUInt32BigEndian(head);
            if (at > stream.Length)
            {
                return Loc.F("Source.Damaged.Short", name);
            }
        }
    }
}
