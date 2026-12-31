using System.Buffers.Binary;
using System.Text;
using LibProsperoPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Ps4;
using PsViethoa.FpkgBuilder.Core.Services;
using PsViethoa.FpkgBuilder.Core.Services.Delta;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public enum PackageRole
{
    Base,
    Patch,
    Addon,
}

/// <summary>Một gói sẵn sàng để cài: đọc từ header (PS5 FIH / LIH hoặc CNT của PS4), kèm tên, phiên bản và ảnh bìa khi đọc được.</summary>
/// <param name="Title">Tên game; rỗng khi gói không cho đọc (dùng tên tệp để hiển thị).</param>
/// <param name="Icon">icon0.png, null khi không đọc được.</param>
public sealed record InstallPackage(
    string Path,
    long Size,
    DateTime ModifiedUtc,
    string ContentId,
    SavePlatform Platform,
    PackageRole Role,
    string Title,
    string Version,
    byte[]? Icon)
{
    /// <summary>Liên kết gốc do người dùng cung cấp, null nếu là tệp trên máy. Path chỉ chứa tên hiển thị khi cài từ liên kết.</summary>
    public string? Link { get; init; }

    /// <summary>Đường dẫn tệp kho lưu trữ gốc nếu gói đến từ một kho lưu trữ, null nếu không.</summary>
    public string? ArchivePath { get; init; }

    /// <summary>Đường dẫn mục gói bên trong kho lưu trữ, null nếu không.</summary>
    public string? ArchiveEntry { get; init; }

    public bool IsFromArchive => ArchivePath is not null;

    /// <summary>Bản cập nhật PS5: phiên bản phải đang có trên máy thì bản này mới cài được; null khi gói không nói.</summary>
    public string? InstallsOver { get; init; }

    internal PkgLinkIdentity? Identity { get; init; }

    internal ArchivePackageSource? ArchiveSource { get; init; }

    /// <summary>
    /// Đường dẫn đầy đủ trên PS5 khi gói đã nằm sẵn trên máy hoặc ổ USB cắm vào máy; null khi gói ở máy tính hoặc từ liên kết. Khi có giá trị thì
    /// <see cref="Path"/> chỉ là tên tệp để hiển thị.
    /// </summary>
    public string? ConsolePath { get; init; }

    /// <summary>PPSA12345 / CUSA12345.</summary>
    public string TitleId => ContentId.Length >= 16 ? ContentId.Substring(7, 9) : string.Empty;

    /// <summary>16 ký tự cuối của Content ID: tên thư mục DLC trên máy.</summary>
    public string Label => ContentId.Length == 36 ? ContentId[20..] : string.Empty;

    public string DisplayName => Title.Length > 0 ? Title : System.IO.Path.GetFileNameWithoutExtension(Path);
}

/// <summary>Đọc nhanh một tệp .pkg / .fpkg để cài. Chỉ đọc, không bao giờ đổi tệp.</summary>
public static partial class PkgProbe
{
    /// <summary>
    /// Ném <see cref="InvalidDataException"/> (đã dịch) khi tệp không phải gói PS5 / PS4, bị cụt, hoặc là gói chỉ có metadata. Không đọc được tên / ảnh thì vẫn
    /// trả về với các trường đó trống.
    /// </summary>
    public static InstallPackage Read(string path, CancellationToken ct = default)
    {
        try
        {
            return ReadPackage(path, ct);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException(Loc.T("Install.Truncated"), ex);
        }
    }

    private static InstallPackage ReadPackage(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(path);
        using var input = file.OpenRead();
        var size = input.Length;
        var modified = file.LastWriteTimeUtc;
        Span<byte> header = stackalloc byte[4096];
        if (size < header.Length)
        {
            throw Truncated();
        }

        input.ReadExactly(header);
        var update = DeltaUpdateView.IsUpdate(header);
        var offset = CntOffset(header, size);
        if (offset != 0)
        {
            input.Position = offset;
            input.ReadExactly(header);
        }

        var package = ReadHeader(file.FullName, size, modified, header, offset, out var count, out var table);
        if (update && count is > 0 and <= 8192)
        {
            // Bản cập nhật PS5 mang đủ CNT của bản mới: đọc thẳng vài mục cần dùng.
            package = ReadMetadataFromSlice(package, input, () => File.OpenRead(path), offset, count, table, ct);
        }
        else if (count <= 100_000)
        {
            package = ReadMetadata(package, input, ct);
        }

        ct.ThrowIfCancellationRequested();
        return package;
    }

    /// <summary>Đọc nhanh một gói lưu không nén bên trong kho lưu trữ trực tiếp qua luồng slice (không ghi gì ra đĩa).</summary>
    internal static InstallPackage ReadFromSlice(
        string displayPath,
        ArchiveSliceStream input,
        DateTime modifiedUtc,
        ArchivePackageSource source,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var size = input.Length;
            Span<byte> header = stackalloc byte[4096];
            if (size < header.Length)
            {
                throw Truncated();
            }

            input.Position = 0;
            input.ReadExactly(header);
            var offset = CntOffset(header, size);
            if (offset != 0)
            {
                input.Position = offset;
                input.ReadExactly(header);
            }

            var package = ReadHeader(displayPath, size, modifiedUtc, header, offset, out var count, out var table) with
            {
                ArchivePath = source.ArchivePath,
                ArchiveEntry = source.EntryPath,
                ArchiveSource = source,
            };

            if (count > 0 && count <= 8192)
            {
                package = ReadMetadataFromSlice(package, input, () => input.Clone(), offset, count, table, ct);
            }

            ct.ThrowIfCancellationRequested();
            return package;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException(Loc.T("Install.Truncated"), ex);
        }
    }

    private static InstallPackage ReadMetadataFromSlice(
        InstallPackage package,
        Stream input,
        Func<Stream> reopen,
        long offset,
        uint count,
        uint table,
        CancellationToken ct)
    {
        string? title = null, version = null, installedOver = null;
        byte[]? icon = null;

        try
        {
            var entries = new byte[count * 32];
            input.Position = offset + table;
            input.ReadExactly(entries);

            byte[]? ReadCntEntry(uint id, int limit)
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
                    input.Position = offset + start;
                    input.ReadExactly(data);
                    return data;
                }

                return null;
            }

            var ps4 = package.Platform == SavePlatform.Ps4;
            var param = ReadCntEntry(ps4 ? 0x1000u : 0x2000u, 1 << 20);
            icon = ReadCntEntry(0x1200, 2 << 20);
            if (param != null)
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
                    installedOver = json.TargetContentVersion;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        if (package.Platform == SavePlatform.Ps5 && (string.IsNullOrEmpty(title) || icon == null))
        {
            try
            {
                using var reader = PackageReader.Open(reopen, package.Path, 1, ct);
                byte[]? ReadPfsEntry(string path, int limit)
                {
                    var entry = reader.Entries.FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                    return entry is { IsDirectory: false, Size: > 0 } && entry.Size <= limit ? reader.ReadAllBytes(entry) : null;
                }

                icon ??= ReadPfsEntry("sce_sys/icon0.png", 16 << 20);
                if (string.IsNullOrEmpty(title) && ReadPfsEntry("sce_sys/param.json", 8 << 20) is { } json)
                {
                    var param = PackageInspector.ParseParamJson(json);
                    title = param.Title;
                    version ??= param.ContentVersion ?? param.MasterVersion;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        return package with { Title = title?.Trim() ?? "", Version = version?.Trim() ?? "", Icon = icon, InstallsOver = installedOver?.Trim() };
    }

    private static long CntOffset(ReadOnlySpan<byte> header, long size)
    {
        var fih = header[..4].SequenceEqual("\u007fFIH"u8);
        var lih = header[..4].SequenceEqual("\u007fLIH"u8);
        if (fih || lih)
        {
            if (fih)
            {
                CheckExtent(BinaryPrimitives.ReadUInt64LittleEndian(header[ProsperoPkgLayout.FihPfsImageOffsetField..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(header[ProsperoPkgLayout.FihPfsImageSizeField..]), size);
            }

            var offset = BinaryPrimitives.ReadUInt64LittleEndian(header[(fih ? 0x58 : 0x30)..]);
            CheckExtent(offset, (ulong)header.Length, size);
            if (offset == 0)
            {
                throw Truncated();
            }

            return (long)offset;
        }

        return 0;
    }

    private static InstallPackage ReadHeader(string path, long size, DateTime modified, ReadOnlySpan<byte> header,
        long offset, out uint count, out uint table)
    {
        if (!header[..4].SequenceEqual("\u007fCNT"u8))
        {
            throw NotAPackage();
        }

        var type = BinaryPrimitives.ReadUInt32BigEndian(header[0x74..]);
        var flags = BinaryPrimitives.ReadUInt32BigEndian(header[0x78..]);
        var platform = type switch
        {
            0x1A or 0x1B or 0x1C or 0x1E => SavePlatform.Ps4,
            0x20 or 0x21 or 0x26 => SavePlatform.Ps5,
            _ => throw new InvalidDataException(Loc.F("Install.UnknownType", type)),
        };
        if (platform == SavePlatform.Ps5 && offset == 0)
        {
            throw new InvalidDataException(Loc.T("Install.MetadataOnly"));
        }

        if (platform == SavePlatform.Ps4)
        {
            CheckExtent(BinaryPrimitives.ReadUInt64BigEndian(header[0x20..]), BinaryPrimitives.ReadUInt64BigEndian(header[0x28..]), size);
            CheckExtent(BinaryPrimitives.ReadUInt64BigEndian(header[0x410..]), BinaryPrimitives.ReadUInt64BigEndian(header[0x418..]), size);
            CheckExtent(0, BinaryPrimitives.ReadUInt64BigEndian(header[0x430..]), size);
        }

        var contentId = Encoding.ASCII.GetString(header.Slice(0x40, 36));
        if (!ValidContentId(contentId))
        {
            throw new InvalidDataException(Loc.T("Install.InvalidContentId"));
        }

        var role = type is 0x1B or 0x1C or 0x21 ? PackageRole.Addon
            : type == 0x1E || (flags & 0x40100000) != 0 ? PackageRole.Patch : PackageRole.Base;
        count = BinaryPrimitives.ReadUInt32BigEndian(header[0x10..]);
        table = BinaryPrimitives.ReadUInt32BigEndian(header[0x18..]);
        CheckExtent(table, count * 32UL, size - offset);
        return new InstallPackage(path, size, modified, contentId, platform, role, "", "", null);
    }

    // Một số gói dùng chỉ số khác 00 hoặc nhãn có dấu gạch. Không để ký tự điều khiển hay dấu phân cách đường dẫn lọt vào URL.
    internal static bool ValidContentId(string id) =>
        id.Length == 36 && id[6] == '-' && id[16] == '_' && id[19] == '-' && ContentIdHelper.IsValidTitleId(id.Substring(7, 9))
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static InvalidDataException Truncated() => new(Loc.T("Install.Truncated"));

    private static InvalidDataException NotAPackage() => new(Loc.T("Install.InvalidPackage")) { Data = { [nameof(NotAPackage)] = true } };

    /// <summary>Lỗi này có nghĩa là tệp không phải gói PS4 / PS5 nào cả; gói bị cụt hay hỏng thì có câu báo riêng và không tính.</summary>
    public static bool IsNotAPackage(Exception error) => error.Data.Contains(nameof(NotAPackage));

    private static void CheckExtent(ulong start, ulong length, long available)
    {
        if (start > (ulong)available || length > (ulong)available - start)
        {
            throw Truncated();
        }
    }

    private static InstallPackage ReadMetadata(InstallPackage package, FileStream input, CancellationToken ct)
    {
        string? title = null, version = null, installsOver = null;
        byte[]? icon = null;
        if (package.Platform == SavePlatform.Ps4)
        {
            try
            {
                var sfo = Ps4PackageReader.Read(input).ParamSfo?.ParamSfo;
                title = sfo?["TITLE"]?.ToString();
                version = (package.Role == PackageRole.Addon ? sfo?["VERSION"] : sfo?["APP_VER"])?.ToString();
                icon = Ps4PackageReader.ReadIcon(package.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Gói bán lẻ có thể không cho đọc metadata.
            }
        }
        else
        {
            PackageParams? param = null;
            try
            {
                var info = PackageInspector.Inspect(package.Path, new string('0', 32), ct);
                param = info.Params;
                icon = info.IconBytes;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Thư viện chưa nhận mọi kiểu CNT.
            }

            if (param == null || icon == null)
            {
                try
                {
                    // Bản Open nhận hàm mở stream chỉ đọc PLAINTEXT_NOAUTH, không bao giờ giải mã cả ảnh Native ra đĩa.
                    using var reader = PackageReader.Open(() => File.OpenRead(package.Path), package.Path, 1, ct);
                    byte[]? Entry(string path, int limit)
                    {
                        var entry = reader.Entries.FirstOrDefault(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                        return entry is { IsDirectory: false, Size: > 0 } && entry.Size <= limit ? reader.ReadAllBytes(entry) : null;
                    }

                    icon ??= Entry("sce_sys/icon0.png", 16 << 20);
                    if (param == null && Entry("sce_sys/param.json", 8 << 20) is { } json)
                    {
                        param = PackageInspector.ParseParamJson(json);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Không mở được ảnh trong vẫn cài theo header.
                }
            }

            title = param?.Title;
            version = param?.ContentVersion ?? param?.MasterVersion;
            installsOver = param?.TargetContentVersion;
        }

        return package with { Title = title?.Trim() ?? "", Version = version?.Trim() ?? "", Icon = icon, InstallsOver = installsOver?.Trim() };
    }

    /// <summary>
    /// Thứ tự cài: các gói cùng game đi liền nhau theo base → update → DLC, game nào được thêm trước thì cài trước. Trong cùng loại giữ thứ tự người dùng thêm,
    /// riêng update thì phiên bản thấp trước.
    /// </summary>
    public static IReadOnlyList<InstallPackage> Order(IEnumerable<InstallPackage> packages) =>
        packages.GroupBy(p => p.TitleId)
            .SelectMany(group => group.OrderBy(p => p.Role).ThenBy(p => p.Role == PackageRole.Patch ? ParseVersion(p.Version) : null))
            .ToList();

    internal static Version? ParseVersion(string version) => Version.TryParse(version, out var v)
        ? new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision))
        : null;
}
