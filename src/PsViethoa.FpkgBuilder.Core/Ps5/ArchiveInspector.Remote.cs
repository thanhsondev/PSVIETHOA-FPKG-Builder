using System.Globalization;
using System.Text;
using PsViethoa.FpkgBuilder.Core.Localization;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Archives.Tar;
using SharpCompress.Archives.Zip;
using SharpCompress.Readers;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public static partial class ArchiveInspector
{
    /// <summary>
    /// Đọc tiêu đề một kho lưu trữ đang nằm sẵn trên PS5 qua đọc theo dải (GET có offset) và giữ mục lục trong bộ nhớ, không tải cả kho về máy tính.
    /// </summary>
    public static async Task<ArchiveSummary> InspectRemoteAsync(
        ConsoleFiles files,
        string remoteArchivePath,
        string? password = null,
        Encoding? fallbackEncoding = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteArchivePath);
        ct.ThrowIfCancellationRequested();

        var volumes = await ResolveRemoteVolumesAsync(files, remoteArchivePath, ct).ConfigureAwait(false);
        if (volumes.Format == ArchiveFormat.Unknown)
        {
            throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", RemoteLeafName(remoteArchivePath)));
        }

        if (volumes.MissingParts.Count > 0)
        {
            var missingMsg = Loc.F("Archive.Error.MissingPart", string.Join(", ", volumes.MissingParts));
            long knownSize = 0;
            foreach (var vol in volumes.VolumePaths)
            {
                var st = await files.StatAsync(vol, ct).ConfigureAwait(false);
                if (st is { Kind: EntryKind.File })
                {
                    knownSize += Math.Max(0, st.Size);
                }
            }

            return new ArchiveSummary(
                volumes.PrimaryPath,
                volumes.Format,
                volumes.VolumePaths,
                knownSize,
                UnpackedSize: null,
                EntryCount: null,
                NeedsPassword: false,
                IsEncrypted: false,
                IsSolid: false,
                SingleTopFolder: null,
                LooksLikeGameDump: false,
                Packages: [],
                MissingPartMessage: missingMsg);
        }

        var streams = await OpenRemoteVolumeStreamsAsync(files, volumes, ct).ConfigureAwait(false);
        try
        {
            var totalSize = streams.Sum(s => s.Length);
            return await Task.Run(() =>
            {
                if (IsSingleFileCompressedFormat(volumes.Format))
                {
                    return InspectRemoteSingleCompressed(volumes, streams, totalSize, ct);
                }

                if (IsCompressedTarFormat(volumes.Format))
                {
                    return InspectRemoteCompressedTar(volumes, streams, totalSize, fallbackEncoding, ct);
                }

                return InspectRemoteContainer(volumes, streams, totalSize, password, fallbackEncoding, ct);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in streams)
            {
                s.Dispose();
            }
        }
    }

    /// <summary>Phân giải định dạng và toàn bộ các tệp thành phần trên PS5 (.part1.rar, .r00, .zip.001, .7z.001, .z01…).</summary>
    internal static async Task<ArchiveVolumeSet> ResolveRemoteVolumesAsync(ConsoleFiles files, string remoteArchivePath, CancellationToken ct)
    {
        var norm = ConsoleFilesProtocol.NormalizeRemotePath(remoteArchivePath);
        var dir = ConsoleFilesProtocol.RemoteParent(norm);
        var name = RemoteLeafName(norm);

        // Chỉ cần liệt kê thư mục cha khi tên tệp thuộc mẫu chia phần hoặc là .rar / .zip (có thể đi kèm .r00 / .z01).
        var mayBeMulti = SplitNumberVolumeRegex().IsMatch(name)
            || RarPartRegex().IsMatch(name)
            || RarOldVolumeRegex().IsMatch(name)
            || ZipSpanVolumeRegex().IsMatch(name)
            || name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        if (!mayBeMulti)
        {
            return new ArchiveVolumeSet(norm, [norm], DetectFormatFromName(name), IsSplitStream: false, []);
        }

        IReadOnlyList<ConsoleEntry> siblings;
        try
        {
            siblings = await files.ListAsync(dir, ct).ConfigureAwait(false);
        }
        catch (HelperException)
        {
            return new ArchiveVolumeSet(norm, [norm], DetectFormatFromName(name), IsSplitStream: false, []);
        }

        var fileNames = siblings.Where(e => e.Kind == EntryKind.File).Select(e => e.Name).ToList();

        var splitMatch = SplitNumberVolumeRegex().Match(name);
        if (splitMatch.Success)
        {
            var baseName = splitMatch.Groups["base"].Value;
            var innerFmt = DetectFormatFromName(baseName);
            if (innerFmt != ArchiveFormat.Unknown)
            {
                return ResolveRemoteSplitNumber(dir, baseName, innerFmt, norm, fileNames);
            }
        }

        var rarPartMatch = RarPartRegex().Match(name);
        if (rarPartMatch.Success)
        {
            return ResolveRemoteRarParts(dir, rarPartMatch.Groups["base"].Value, norm, fileNames);
        }

        var rarOldMatch = RarOldVolumeRegex().Match(name);
        if (rarOldMatch.Success)
        {
            return ResolveRemoteRarOld(dir, rarOldMatch.Groups["base"].Value, norm, fileNames);
        }

        if (name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
        {
            var oldSet = ResolveRemoteRarOld(dir, name[..^4], norm, fileNames);
            if (oldSet.VolumePaths.Count > 1 || oldSet.MissingParts.Count > 0)
            {
                return oldSet;
            }

            return new ArchiveVolumeSet(norm, [norm], ArchiveFormat.Rar, IsSplitStream: false, []);
        }

        var zipSpanMatch = ZipSpanVolumeRegex().Match(name);
        if (zipSpanMatch.Success)
        {
            return ResolveRemoteZipSpan(dir, zipSpanMatch.Groups["base"].Value, norm, fileNames);
        }

        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var spanned = ResolveRemoteZipSpan(dir, name[..^4], norm, fileNames);
            if (spanned.VolumePaths.Count > 1 || spanned.MissingParts.Count > 0)
            {
                return spanned;
            }

            return new ArchiveVolumeSet(norm, [norm], ArchiveFormat.Zip, IsSplitStream: false, []);
        }

        return new ArchiveVolumeSet(norm, [norm], DetectFormatFromName(name), IsSplitStream: false, []);
    }

    internal static async Task<List<RemoteConsoleFileStream>> OpenRemoteVolumeStreamsAsync(ConsoleFiles files, ArchiveVolumeSet volumes, CancellationToken ct)
    {
        var opened = new List<RemoteConsoleFileStream>(volumes.VolumePaths.Count);
        try
        {
            foreach (var vol in volumes.VolumePaths)
            {
                ct.ThrowIfCancellationRequested();
                opened.Add(await RemoteConsoleFileStream.OpenAsync(files, vol, ct).ConfigureAwait(false));
            }

            return opened;
        }
        catch
        {
            foreach (var s in opened)
            {
                s.Dispose();
            }

            throw;
        }
    }

    internal static (IArchive Archive, Stream? WrapperStream) OpenRemoteContainerArchive(
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        string? password,
        Encoding? fallbackEncoding)
    {
        var opts = CreateReaderOptions(password, fallbackEncoding, leaveStreamOpen: true);

        if (volumes.IsSplitStream && streams.Count > 1)
        {
            var concat = new ConcatenatedReadStream(streams);
            try
            {
                return (OpenArchiveFromStream(concat, volumes.Format, opts), concat);
            }
            catch
            {
                concat.Dispose();
                throw;
            }
        }

        if (streams.Count > 1)
        {
            Stream[] arr = [.. streams];
            var archive = volumes.Format switch
            {
                ArchiveFormat.Rar => (IArchive)RarArchive.OpenArchive(arr, opts),
                ArchiveFormat.Zip => ZipArchive.OpenArchive(arr, opts),
                _ => ArchiveFactory.OpenArchive(arr, opts),
            };
            return (archive, null);
        }

        return (OpenArchiveFromStream(streams[0], volumes.Format, opts), null);
    }

    internal static (IReader Reader, Stream? WrapperStream) OpenRemoteCompressedTarReader(
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        ReaderOptions opts)
    {
        Stream baseStream;
        Stream? wrapper = null;
        if (volumes.IsSplitStream && streams.Count > 1)
        {
            wrapper = new ConcatenatedReadStream(streams);
            baseStream = wrapper;
        }
        else
        {
            baseStream = streams[0];
        }

        try
        {
            baseStream.Position = 0;
            var reader = SharpCompress.Readers.Tar.TarReader.OpenReader(baseStream, opts);
            return (reader, wrapper);
        }
        catch
        {
            wrapper?.Dispose();
            throw;
        }
    }

    internal static (Stream Decompressed, Stream? WrapperStream) OpenRemoteSingleCompressedStream(
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams)
    {
        Stream baseStream;
        Stream? wrapper = null;
        if (volumes.IsSplitStream && streams.Count > 1)
        {
            wrapper = new ConcatenatedReadStream(streams);
            baseStream = wrapper;
        }
        else
        {
            baseStream = streams[0];
        }

        try
        {
            baseStream.Position = 0;
            Stream decoded = volumes.Format switch
            {
                ArchiveFormat.GZip or ArchiveFormat.TarGZip => new System.IO.Compression.GZipStream(baseStream, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true),
                ArchiveFormat.BZip2 or ArchiveFormat.TarBZip2 => SharpCompress.Compressors.BZip2.BZip2Stream.Create(baseStream, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true),
                ArchiveFormat.Xz or ArchiveFormat.TarXz => new SharpCompress.Compressors.Xz.XZStream(baseStream),
                ArchiveFormat.Zstd or ArchiveFormat.TarZstd => new SharpCompress.Compressors.ZStandard.DecompressionStream(baseStream),
                _ => throw new ArchiveCorruptException(Loc.F("Archive.Error.NotArchive", RemoteLeafName(volumes.PrimaryPath))),
            };
            return (decoded, wrapper);
        }
        catch
        {
            wrapper?.Dispose();
            throw;
        }
    }

    internal static string RemoteLeafName(string remotePath)
    {
        var trimmed = remotePath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }

    private static ArchiveSummary InspectRemoteSingleCompressed(
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        long totalSize,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var innerName = StripSingleCompressionExtension(RemoteLeafName(volumes.PrimaryPath));
        var sanitized = SanitizeEntryPath(innerName) ?? innerName;

        try
        {
            var (decoded, wrapper) = OpenRemoteSingleCompressedStream(volumes, streams);
            using (wrapper)
            using (decoded)
            {
                Span<byte> probe = stackalloc byte[16];
                _ = decoded.Read(probe);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
        }

        var packages = new List<ArchivePackageEntry>();
        if (IsPackageFileName(sanitized))
        {
            packages.Add(new ArchivePackageEntry(sanitized, Path.GetFileName(sanitized), -1, IsStored: false, IsEncrypted: false, ProbedPackage: null));
        }

        return new ArchiveSummary(
            volumes.PrimaryPath,
            volumes.Format,
            volumes.VolumePaths,
            totalSize,
            UnpackedSize: null,
            EntryCount: 1,
            NeedsPassword: false,
            IsEncrypted: false,
            IsSolid: false,
            SingleTopFolder: null,
            LooksLikeGameDump: false,
            Packages: packages,
            MissingPartMessage: null);
    }

    private static ArchiveSummary InspectRemoteCompressedTar(
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        long totalSize,
        Encoding? fallbackEncoding,
        CancellationToken ct)
    {
        var opts = CreateReaderOptions(null, fallbackEncoding, leaveStreamOpen: true);
        long unpacked = 0;
        long entryCount = 0;
        // Tên mục trong kho phân biệt hoa thường, kể cả khi đích chạy trên đĩa không phân biệt.
        var topItems = new HashSet<string>(StringComparer.Ordinal);
        var topHasLooseFile = false;
        var looksLikeGame = false;
        var packages = new List<ArchivePackageEntry>();
        var fullScan = totalSize <= QuickCompressedTarLimitBytes;

        try
        {
            var (reader, wrapper) = OpenRemoteCompressedTarReader(volumes, streams, opts);
            using (wrapper)
            using (reader)
            {
                while (reader.MoveToNextEntry())
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = reader.Entry;
                    if (IsLinkEntry(entry))
                    {
                        continue;
                    }

                    var rel = SanitizeEntryPath(entry.Key ?? string.Empty);
                    if (rel is null)
                    {
                        continue;
                    }

                    TrackTopLevel(rel, entry.IsDirectory, topItems, ref topHasLooseFile);
                    if (!entry.IsDirectory)
                    {
                        entryCount++;
                        unpacked += Math.Max(0, entry.Size);
                        if (LooksLikeGameParamPath(rel))
                        {
                            looksLikeGame = true;
                        }

                        if (IsPackageFileName(rel))
                        {
                            packages.Add(new ArchivePackageEntry(rel, Path.GetFileName(rel), entry.Size, IsStored: false, IsEncrypted: false, ProbedPackage: null));
                        }
                    }

                    if (!fullScan && entryCount >= 512)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: false);
        }

        string? singleTop = !topHasLooseFile && topItems.Count == 1 ? topItems.First() : null;
        return new ArchiveSummary(
            volumes.PrimaryPath,
            volumes.Format,
            volumes.VolumePaths,
            totalSize,
            fullScan ? unpacked : null,
            fullScan ? entryCount : null,
            NeedsPassword: false,
            IsEncrypted: false,
            IsSolid: true,
            SingleTopFolder: singleTop,
            LooksLikeGameDump: looksLikeGame,
            Packages: packages,
            MissingPartMessage: null);
    }

    private static ArchiveSummary InspectRemoteContainer(
        ArchiveVolumeSet volumes,
        IReadOnlyList<RemoteConsoleFileStream> streams,
        long totalSize,
        string? password,
        Encoding? fallbackEncoding,
        CancellationToken ct)
    {
        IArchive archive;
        Stream? wrapper;
        try
        {
            (archive, wrapper) = OpenRemoteContainerArchive(volumes, streams, password, fallbackEncoding);
        }
        catch (Exception ex) when (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            if (password is null)
            {
                return new ArchiveSummary(
                    volumes.PrimaryPath,
                    volumes.Format,
                    volumes.VolumePaths,
                    totalSize,
                    UnpackedSize: null,
                    EntryCount: null,
                    NeedsPassword: true,
                    IsEncrypted: true,
                    IsSolid: false,
                    SingleTopFolder: null,
                    LooksLikeGameDump: false,
                    Packages: [],
                    MissingPartMessage: null);
            }

            throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordWrong"), passwordWasProvided: true, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TranslateArchiveException(ex, volumes.PrimaryPath, isEncrypted: false, passwordProvided: password is not null);
        }

        using (wrapper)
        using (archive)
        {
            List<IArchiveEntry> entries;
            try
            {
                entries = archive.Entries.ToList();
            }
            catch (Exception ex) when (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException)
            {
                if (password is null)
                {
                    return new ArchiveSummary(
                        volumes.PrimaryPath,
                        volumes.Format,
                        volumes.VolumePaths,
                        totalSize,
                        UnpackedSize: null,
                        EntryCount: null,
                        NeedsPassword: true,
                        IsEncrypted: true,
                        IsSolid: archive.IsSolid,
                        SingleTopFolder: null,
                        LooksLikeGameDump: false,
                        Packages: [],
                        MissingPartMessage: null);
                }

                throw new ArchivePasswordException(Loc.T("Archive.Error.PasswordWrong"), passwordWasProvided: true, ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw TranslateArchiveException(ex, volumes.PrimaryPath, archive.IsEncrypted, password is not null);
            }

            long unpacked = 0;
            long entryCount = 0;
            // Tên mục trong kho phân biệt hoa thường, kể cả khi đích chạy trên đĩa không phân biệt.
            var topItems = new HashSet<string>(StringComparer.Ordinal);
            var topHasLooseFile = false;
            var looksLikeGame = false;
            var anyEncrypted = archive.IsEncrypted;
            IArchiveEntry? firstEncryptedFile = null;
            var packages = new List<ArchivePackageEntry>();

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsEncrypted)
                {
                    anyEncrypted = true;
                    if (!entry.IsDirectory && firstEncryptedFile is null)
                    {
                        firstEncryptedFile = entry;
                    }
                }

                if (IsLinkEntry(entry))
                {
                    continue;
                }

                var rel = SanitizeEntryPath(entry.Key ?? string.Empty);
                if (rel is null)
                {
                    continue;
                }

                TrackTopLevel(rel, entry.IsDirectory, topItems, ref topHasLooseFile);
                if (entry.IsDirectory)
                {
                    continue;
                }

                entryCount++;
                unpacked += Math.Max(0, entry.Size);
                if (LooksLikeGameParamPath(rel))
                {
                    looksLikeGame = true;
                }

                if (IsPackageFileName(rel))
                {
                    packages.Add(new ArchivePackageEntry(rel, Path.GetFileName(rel), entry.Size, IsStored: false, entry.IsEncrypted, ProbedPackage: null));
                }
            }

            if (anyEncrypted && password is not null && firstEncryptedFile is not null)
            {
                VerifyPasswordOnEntry(archive, firstEncryptedFile, volumes.PrimaryPath);
            }

            var needsPassword = anyEncrypted && password is null;
            string? singleTop = !topHasLooseFile && topItems.Count == 1 ? topItems.First() : null;
            return new ArchiveSummary(
                volumes.PrimaryPath,
                volumes.Format,
                volumes.VolumePaths,
                totalSize,
                unpacked,
                entryCount,
                needsPassword,
                anyEncrypted,
                archive.IsSolid,
                singleTop,
                looksLikeGame,
                packages,
                MissingPartMessage: null);
        }
    }

    private static ArchiveVolumeSet ResolveRemoteSplitNumber(string dir, string baseName, ArchiveFormat innerFmt, string fallbackPath, List<string> fileNames)
    {
        var found = new SortedDictionary<int, string>();
        foreach (var fname in fileNames)
        {
            var m = SplitNumberVolumeRegex().Match(fname);
            if (m.Success && m.Groups["base"].Value.Equals(baseName, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
            {
                found[n] = ConsoleFilesProtocol.CombineRemote(dir, fname);
            }
        }

        var missing = new List<string>();
        if (found.Count > 0)
        {
            var max = found.Keys.Max();
            for (var i = 1; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!found.ContainsKey(i))
                {
                    missing.Add($"{baseName}.{i:D3}");
                }
            }
        }

        var ordered = found.Count > 0 ? found.Values.ToList() : [fallbackPath];
        return new ArchiveVolumeSet(ordered[0], ordered, innerFmt, IsSplitStream: true, missing);
    }

    private static ArchiveVolumeSet ResolveRemoteRarParts(string dir, string stem, string fallbackPath, List<string> fileNames)
    {
        var found = new SortedDictionary<int, (string Path, int Width)>();
        foreach (var fname in fileNames)
        {
            var m = RarPartRegex().Match(fname);
            if (m.Success && m.Groups["base"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
            {
                found[n] = (ConsoleFilesProtocol.CombineRemote(dir, fname), m.Groups["num"].Value.Length);
            }
        }

        var missing = new List<string>();
        if (found.Count > 0)
        {
            var width = found.Values.Max(v => v.Width);
            var max = found.Keys.Max();
            for (var i = 1; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!found.ContainsKey(i))
                {
                    missing.Add($"{stem}.part{i.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')}.rar");
                }
            }
        }

        var ordered = found.Count > 0 ? found.Values.Select(v => v.Path).ToList() : [fallbackPath];
        return new ArchiveVolumeSet(ordered[0], ordered, ArchiveFormat.Rar, IsSplitStream: false, missing);
    }

    private static ArchiveVolumeSet ResolveRemoteRarOld(string dir, string stem, string fallbackPath, List<string> fileNames)
    {
        string? primary = null;
        var extras = new SortedDictionary<int, string>();
        foreach (var fname in fileNames)
        {
            if (fname.Equals(stem + ".rar", StringComparison.OrdinalIgnoreCase))
            {
                primary = ConsoleFilesProtocol.CombineRemote(dir, fname);
                continue;
            }

            var m = RarOldVolumeRegex().Match(fname);
            if (m.Success && m.Groups["base"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                var letter = char.ToLowerInvariant(m.Groups["letter"].Value[0]);
                var order = (letter == 'r' ? 0 : 100) + n;
                extras[order] = ConsoleFilesProtocol.CombineRemote(dir, fname);
            }
        }

        var missing = new List<string>();
        if (primary is null && extras.Count > 0)
        {
            missing.Add(stem + ".rar");
        }

        if (extras.Count > 0)
        {
            var max = extras.Keys.Max();
            for (var i = 0; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!extras.ContainsKey(i))
                {
                    var letter = i < 100 ? 'r' : 's';
                    missing.Add($"{stem}.{letter}{(i % 100):D2}");
                }
            }
        }

        var ordered = new List<string>();
        if (primary is not null)
        {
            ordered.Add(primary);
        }

        ordered.AddRange(extras.Values);
        if (ordered.Count == 0)
        {
            ordered.Add(fallbackPath);
        }

        return new ArchiveVolumeSet(ordered[0], ordered, ArchiveFormat.Rar, IsSplitStream: false, missing);
    }

    private static ArchiveVolumeSet ResolveRemoteZipSpan(string dir, string stem, string fallbackPath, List<string> fileNames)
    {
        string? finalZip = null;
        var parts = new SortedDictionary<int, string>();
        foreach (var fname in fileNames)
        {
            if (fname.Equals(stem + ".zip", StringComparison.OrdinalIgnoreCase))
            {
                finalZip = ConsoleFilesProtocol.CombineRemote(dir, fname);
                continue;
            }

            var m = ZipSpanVolumeRegex().Match(fname);
            if (m.Success && m.Groups["base"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(m.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
            {
                parts[n] = ConsoleFilesProtocol.CombineRemote(dir, fname);
            }
        }

        var missing = new List<string>();
        if (parts.Count > 0)
        {
            var max = parts.Keys.Max();
            for (var i = 1; i <= max && missing.Count < MissingPartLimit; i++)
            {
                if (!parts.ContainsKey(i))
                {
                    missing.Add($"{stem}.z{i:D2}");
                }
            }

            if (finalZip is null)
            {
                missing.Add(stem + ".zip");
            }
        }

        var ordered = new List<string>(parts.Values);
        if (finalZip is not null)
        {
            ordered.Add(finalZip);
        }

        if (ordered.Count == 0)
        {
            ordered.Add(fallbackPath);
        }

        return new ArchiveVolumeSet(finalZip ?? ordered[0], ordered, ArchiveFormat.Zip, IsSplitStream: false, missing);
    }
}
