using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Browser;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;

[assembly: InternalsVisibleTo("PsViethoa.FpkgBuilder.Tests")]

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public static partial class PkgProbe
{
    /// <summary>Nhận địa chỉ HTTP(S) khi dán văn bản hoặc kéo thả.</summary>
    public static bool IsLink(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
        && address.Host.Length > 0 && !text.Trim().Any(char.IsControl);

    /// <summary>
    /// Các liên kết trong chữ vừa dán hoặc thả vào, mỗi dòng một hay nhiều cái, có thể kèm lời nhắn. Nhiều trình duyệt và trang web chép ra liên kết còn nguyên dấu cách
    /// ("…/Tên game v1.01.pkg?X-Amz-Signature=…"): cắt ở dấu cách là mất nửa tên tệp cùng chữ ký, và máy chủ trả HTTP 400. Trong liên kết trả về dấu cách là %20.
    /// </summary>
    public static IReadOnlyList<string> LinksIn(string text)
    {
        var links = new List<string>();
        foreach (var line in text.Split(['\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var starts = LinkStart().Matches(line).Select(match => match.Index).ToList();
            for (var i = 0; i < starts.Count; i++)
            {
                var piece = line[starts[i]..(i + 1 < starts.Count ? starts[i + 1] : line.Length)];
                if (starts[i] > 0)
                {
                    piece = Unwrap(piece, line[starts[i] - 1]);
                }

                var link = piece[..LinkEnd(piece)].TrimEnd(',', ';', '.');
                // Dấu nháy lẻ ở cuối là của câu chữ xung quanh; một cặp nháy là của tên tệp trong tham số đã ký.
                foreach (var quote in "\"'")
                {
                    if (link.EndsWith(quote) && link.Count(c => c == quote) % 2 == 1)
                    {
                        link = link[..^1];
                    }
                }

                // "Game #1.pkg?…": dấu # nằm trong tên tệp, không phải chỗ bắt đầu của phần neo.
                if (link.IndexOf('#') is >= 0 and var hash && (link.IndexOf('?', hash) > 0 || FileEnd().IsMatch(link[hash..])))
                {
                    link = link.Replace("#", "%23");
                }

                link = link.Replace(" ", "%20");
                if (IsLink(link))
                {
                    links.Add(link);
                }
            }
        }

        return links;
    }

    /// <summary>Liên kết nằm trong ngoặc hay dấu nháy thì hết ở dấu đóng của cặp đó; ngoặc trong tên tệp ("Game (USA).pkg") có cặp riêng của nó.</summary>
    private static string Unwrap(string piece, char open)
    {
        var close = open switch { '<' => '>', '(' => ')', '[' => ']', '"' => '"', '\'' => '\'', _ => '\0' };
        if (close == open)
        {
            return piece.IndexOf(close) is > 0 and var quote ? piece[..quote] : piece;
        }

        var depth = 1;
        for (var i = 0; i < piece.Length && close != '\0'; i++)
        {
            depth += piece[i] == open ? 1 : piece[i] == close ? -1 : 0;
            if (depth == 0)
            {
                return piece[..i];
            }
        }

        return piece;
    }

    /// <summary>
    /// Liên kết hết ở đâu trong đoạn chữ bắt đầu bằng nó. Trong tên tệp thì các từ sau dấu cách còn thuộc về nó cho tới đuôi tệp. Trong phần tham số thì chỉ khi phía sau còn tham số khác,
    /// hoặc khi đang ở giữa tên tệp mà máy chủ được dặn trả về (response-content-disposition): lời nhắn "xem file.zip nhé" không được dính vào chữ ký.
    /// </summary>
    private static int LinkEnd(string piece)
    {
        var end = 0;
        foreach (Match word in LinkWord().Matches(piece))
        {
            var last = word.Index + word.Length;
            if (end == 0)
            {
                end = last;
            }
            else if (!piece[..end].Contains('?') ? LinkPart().IsMatch(word.Value) : NextField().IsMatch(word.Value) || (LinkPart().IsMatch(word.Value) && FileField().IsMatch(piece[..end])))
            {
                end = last;
            }

            // Đã tới tên tệp mà không có tham số nào theo sau: phần còn lại là lời nhắn.
            if (!piece[..end].Contains('?') && FileEnd().IsMatch(piece[..end]))
            {
                break;
            }
        }

        return end;
    }

    /// <summary>"&amp;x-id=": từ này còn mang một tham số nữa.</summary>
    [GeneratedRegex(@"&[\w.\-]+=", RegexOptions.IgnoreCase)]
    private static partial Regex NextField();

    /// <summary>Tham số cuối cùng tới đây là tên tệp trả về.</summary>
    [GeneratedRegex(@"disposition=[^&]*$", RegexOptions.IgnoreCase)]
    private static partial Regex FileField();

    [GeneratedRegex(@"(?<![^\s<""'(\[])https?://", RegexOptions.IgnoreCase)]
    private static partial Regex LinkStart();

    [GeneratedRegex(@"\S+")]
    private static partial Regex LinkWord();

    [GeneratedRegex(@"[?&][\w.\-]+=|%[0-9a-f]{2}|\.(f?pkg|zip|rar|7z|exfat|ffpkg|ffpfsc?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPart();

    [GeneratedRegex(@"\.(f?pkg|zip|rar|7z|exfat|ffpkg|ffpfsc?)[,;.""'>)\]]*$", RegexOptions.IgnoreCase)]
    private static partial Regex FileEnd();

    /// <summary>Chỉ đọc header, bảng CNT và các mục mô tả trực tiếp vào RAM. Không mở ảnh PFS hoặc tạo tệp tạm.</summary>
    public static Task<InstallPackage> ReadLinkAsync(string link, CancellationToken ct = default) =>
        ProbeLinkAsync(link, null, ct);

    public static Task<InstallPackage> ReadLinkAsync(CaughtLink link, CancellationToken ct = default) =>
        ProbeLinkAsync(link.Url, null, ct, link.Validate());

    internal static async Task<InstallPackage> ProbeLinkAsync(string link, HttpMessageHandler? handler, CancellationToken ct, CaughtLink? browserLink = null)
    {
        ct.ThrowIfCancellationRequested();
        using var source = new PkgLinkHttp(link, handler: handler, browserLink: browserLink);
        var header = new byte[4096];
        await source.ReadAsync(0, header, ct).ConfigureAwait(false);
        var identity = source.Identity!;
        var offset = CntOffset(header, identity.Size);
        if (offset != 0)
        {
            await source.ReadAsync(offset, header, ct).ConfigureAwait(false);
        }

        // Link là thuộc tính công khai của record, có thể xuất hiện trong ToString(). Giữ URL đầy đủ bên trong Identity.
        var displayLink = browserLink == null ? link : new Uri(link).GetLeftPart(UriPartial.Path);
        var name = source.FileName.Length > 0 ? source.FileName : browserLink?.FileName ?? "";
        var package = ReadHeader(name, identity.Size, identity.ModifiedUtc ?? DateTime.MinValue,
            header, offset, out var count, out var table) with
        {
            Link = displayLink, Identity = identity with { BrowserLink = browserLink },
        };
        if (string.IsNullOrEmpty(package.Path))
        {
            package = package with { Path = package.ContentId + ".pkg" };
        }

        // Không để bảng bất thường buộc tải cả tệp. Bảng và toạ độ các mục đều tính từ đầu CNT.
        if (count is 0 or > 8192)
        {
            return package;
        }
        var entries = new byte[count * 32];
        await source.ReadAsync(offset + table, entries, ct).ConfigureAwait(false);

        async Task<byte[]?> EntryAsync(uint id, int limit)
        {
            for (var i = 0; i < entries.Length; i += 32)
            {
                var entry = entries.AsSpan(i, 32);
                if (BinaryPrimitives.ReadUInt32BigEndian(entry) != id)
                {
                    continue;
                }
                var start = BinaryPrimitives.ReadUInt32BigEndian(entry[16..]);
                var length = BinaryPrimitives.ReadUInt32BigEndian(entry[20..]);
                if ((entry[8] & 0x80) != 0 || length == 0 || length > limit || (long)start + length > package.Size - offset)
                {
                    break;
                }

                var data = new byte[length];
                await source.ReadAsync(offset + start, data, ct).ConfigureAwait(false);
                return data;
            }
            return null;
        }

        var ps4 = package.Platform == SavePlatform.Ps4;
        var param = await EntryAsync(ps4 ? 0x1000u : 0x2000u, 1 << 20).ConfigureAwait(false);
        var icon = await EntryAsync(0x1200, 2 << 20).ConfigureAwait(false);
        string? title = null, version = null, installsOver = null;
        if (param != null)
        {
            try
            {
                if (ps4)
                {
                    var sfo = Ps4SfoDocument.Parse(param);
                    title = sfo["TITLE"]?.Display;
                    version = sfo[package.Role == PackageRole.Addon ? "VERSION" : "APP_VER"]?.Display;
                }
                else
                {
                    var json = PackageInspector.ParseParamJson(param);
                    title = json.Title;
                    version = json.ContentVersion ?? json.MasterVersion;
                    installsOver = json.TargetContentVersion;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                // Tương tự gói trên đĩa, vẫn cài theo header nếu không đọc được metadata.
            }
        }

        ct.ThrowIfCancellationRequested();
        return package with { Title = title?.Trim() ?? "", Version = version?.Trim() ?? "", Icon = icon, InstallsOver = installsOver?.Trim() };
    }
}
