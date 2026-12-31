using System.Net.Sockets;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Một tệp cheat trong bộ sưu tập công khai trên GitHub.</summary>
/// <param name="GameName">Tên game theo bộ sưu tập; mã game khi không có tên.</param>
/// <param name="Version">Phiên bản game mà tệp dành cho; rỗng khi tên tệp không ghi.</param>
/// <param name="Collection">"etaHEN/PS5_Cheats", "GoldHEN/GoldHEN_Cheat_Repository" hoặc "TeeKay87/HEN-Cheats-Collection".</param>
public sealed record OnlineCheatFile(string FileName, string GameName, string TitleId, string Version, CheatFormat Format, string Collection)
{
    /// <summary>So với phiên bản đang cài đã đưa vào lượt tìm; null khi không biết một trong hai.</summary>
    public bool? FitsInstalled { get; init; }
}

/// <param name="Files">Tệp hợp phiên bản đang cài trước, rồi phiên bản mới trước.</param>
/// <param name="Unreachable">Bộ sưu tập không đọc được lần này (và chưa có bản lưu nào).</param>
/// <param name="ListedUtc">Danh sách cũ nhất đang dùng được tải lúc nào.</param>
public sealed record OnlineCheatSearch(IReadOnlyList<OnlineCheatFile> Files, IReadOnlyList<string> Unreachable, DateTime? ListedUtc);

/// <summary>Một game trong thư viện chung của ba bộ sưu tập.</summary>
/// <param name="Files">Tệp hợp bản đang cài trước, rồi phiên bản mới trước.</param>
/// <param name="InstalledVersion">Phiên bản đang có trên PS5; rỗng khi chưa cài.</param>
public sealed record CheatLibraryGame(string TitleId, string Name, IReadOnlyList<OnlineCheatFile> Files, string InstalledVersion, bool IsInstalled)
{
    /// <summary>Tệp hợp bản đang cài, null khi không có.</summary>
    public OnlineCheatFile? BestFit => Files is [{ FitsInstalled: true } first, ..] ? first : null;

    /// <summary>Mọi tên và mã của game, viết thường và bỏ dấu.</summary>
    internal string SearchText { get; init; } = string.Empty;

    /// <summary>Có đủ các chữ đang gõ (<see cref="ConsoleCheats.WordsOf"/>) không.</summary>
    public bool Matches(IReadOnlyList<string> words) => words.All(word => SearchText.Contains(word, StringComparison.Ordinal));
}

/// <summary>Bên trong một tệp cheat, đọc trước khi lấy về.</summary>
/// <param name="Names">Tên từng cheat theo thứ tự trong tệp.</param>
/// <param name="Author">Người làm; rỗng khi tệp không ghi.</param>
public sealed record CheatPeek(IReadOnlyList<string> Names, string Author);

/// <param name="FileCount">Số tệp khác nhau trong mọi bộ đọc được.</param>
public sealed record CheatLibrary(IReadOnlyList<CheatLibraryGame> Games, int FileCount, IReadOnlyList<string> Unreachable, DateTime? ListedUtc);

public sealed partial class ConsoleCheats
{
    private sealed record Collection(string Repository, string Branch, string Folder, bool HasIndex);

    private sealed record Listed(string FileName, string GameName, CheatFormat Format);

    private static readonly Collection[] Collections =
    [
        new("etaHEN/PS5_Cheats", "main", string.Empty, true),
        new("GoldHEN/GoldHEN_Cheat_Repository", "main", string.Empty, true),
        // Không có tệp mục lục: đọc cây thư mục qua API (GitHub cho 60 lượt mỗi giờ).
        new("TeeKay87/HEN-Cheats-Collection", "master", "cheats/", false),
    ];

    private static readonly string[] Folders = ["json", "shn", "mc4"];

    /// <summary>Danh sách còn mới trong một ngày; người dùng bấm làm mới thì tải lại ngay.</summary>
    private static readonly TimeSpan ListAge = TimeSpan.FromDays(1);

    private const int MaxListSize = 24 * 1024 * 1024;

    private readonly SemaphoreSlim _listGate = new(1, 1);
    private readonly HttpClient _web = CreateWeb(http);

    private static HttpClient CreateWeb(HttpMessageHandler? handler)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PSVIETHOA-FPKG-Builder", "3"));
        return client;
    }

    /// <summary>
    /// Tìm trong ba bộ sưu tập công khai theo tên game hoặc mã game ("elden ring", "PPSA01628"). Chỉ lên mạng khi được gọi; danh sách được giữ trên máy tính một ngày.
    /// </summary>
    /// <param name="installedVersion">Phiên bản game đang cài (<see cref="CheatGame.InstalledVersion"/>) để xếp tệp hợp lên đầu và đánh dấu tệp của phiên bản khác.</param>
    /// <param name="refresh">Tải lại danh sách dù bản lưu còn mới.</param>
    public async Task<OnlineCheatSearch> SearchOnlineAsync(string query, string? installedVersion = null, bool refresh = false, CancellationToken ct = default)
    {
        var lists = await ReadListsAsync(refresh, ct).ConfigureAwait(false);
        var words = WordsOf(query);
        var found = new Dictionary<string, OnlineCheatFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, listedAs) in Entries(lists))
        {
            var text = Plain(file.GameName + " " + listedAs + " " + file.TitleId);
            if (words.All(w => text.Contains(w, StringComparison.Ordinal)))
            {
                found.TryAdd(file.FileName, file with { FitsInstalled = SameVersion(file.Version, installedVersion) });
            }
        }

        var ordered = found.Values
            .OrderByDescending(f => f.FitsInstalled == true).ThenBy(f => f.GameName, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.TitleId, StringComparer.Ordinal)
            .ThenByDescending(f => VersionKey(f.Version), StringComparer.Ordinal).ThenBy(f => f.FileName, StringComparer.Ordinal).ToList();
        return new OnlineCheatSearch(ordered, lists.Unreachable, lists.OldestUtc);
    }

    /// <summary>Cả ba bộ sưu tập, gộp theo game: game đang có trên PS5 trước, rồi mọi game theo tên. Tệp trùng tên ở hai bộ chỉ tính một lần.</summary>
    /// <param name="installed">Game đang có trên PS5: tên và phiên bản của chúng được dùng thay cho tên trong bộ sưu tập.</param>
    /// <param name="refresh">Tải lại danh sách dù bản lưu còn mới.</param>
    public async Task<CheatLibrary> LibraryAsync(IReadOnlyList<InstalledTitle> installed, bool refresh = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(installed);
        var lists = await ReadListsAsync(refresh, ct).ConfigureAwait(false);
        var here = installed.GroupBy(title => title.TitleId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var games = Entries(lists).Where(entry => seen.Add(entry.File.FileName)).GroupBy(entry => entry.File.TitleId, StringComparer.Ordinal).Select(group =>
        {
            var title = here.GetValueOrDefault(group.Key);
            var name = title is { Name.Length: > 0 } ? title.Name : group.First().File.GameName;
            var files = group.Select(entry => entry.File with { GameName = name, FitsInstalled = SameVersion(entry.File.Version, title?.Version) })
                .OrderByDescending(file => file.FitsInstalled == true).ThenByDescending(file => VersionKey(file.Version), StringComparer.Ordinal)
                .ThenBy(file => file.Format).ThenBy(file => file.FileName, StringComparer.Ordinal).ToList();
            return new CheatLibraryGame(group.Key, name, files, title?.Version ?? string.Empty, title != null)
            {
                SearchText = Plain(string.Join(' ', group.SelectMany(entry => new[] { entry.File.GameName, entry.ListedAs }).Append(name).Append(group.Key).Distinct(StringComparer.Ordinal))),
            };
        }).OrderByDescending(game => game.IsInstalled).ThenBy(game => game.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(game => game.TitleId, StringComparer.Ordinal).ToList();
        return new CheatLibrary(games, seen.Count, lists.Unreachable, lists.OldestUtc);
    }

    /// <summary>Tách chữ người dùng gõ để so với <see cref="CheatLibraryGame.Matches"/>: "Pokémon: Đen" thành "pokemon", "den".</summary>
    public static IReadOnlyList<string> WordsOf(string query) => Plain(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private sealed record Lists(IReadOnlyList<(Collection From, IReadOnlyList<Listed> Files)> Found, IReadOnlyList<string> Unreachable, DateTime? OldestUtc);

    private async Task<Lists> ReadListsAsync(bool refresh, CancellationToken ct)
    {
        var lists = new List<(Collection From, IReadOnlyList<Listed> Files)>();
        var unreachable = new List<string>();
        DateTime? oldest = null;
        await _listGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = await Task.WhenAll(Collections.Select(c => ListAsync(c, refresh, ct))).ConfigureAwait(false);
            for (var i = 0; i < loaded.Length; i++)
            {
                if (loaded[i] is { } list)
                {
                    lists.Add((Collections[i], list.Files));
                    oldest = oldest is null || list.At < oldest ? list.At : oldest;
                }
                else
                {
                    unreachable.Add(Collections[i].Repository);
                }
            }
        }
        finally
        {
            _listGate.Release();
        }

        return lists.Count > 0 ? new Lists(lists, unreachable, oldest) : throw new CheatException("offline", Loc.T("Cheats.Online.Offline"));
    }

    /// <summary>Mọi tệp có mã game, theo thứ tự các bộ, kèm tên mà chính mục lục ghi.</summary>
    private static IEnumerable<(OnlineCheatFile File, string ListedAs)> Entries(Lists lists)
    {
        // Bộ thứ ba không ghi tên game: mượn tên của cùng mã game ở các bộ kia, rồi tới bảng tên đi kèm ứng dụng.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in lists.Found.SelectMany(l => l.Files).Where(f => f.GameName.Length > 0))
        {
            var id = Parse(file.FileName).TitleId;
            if (id.Length > 0 && !file.GameName.Contains(id, StringComparison.OrdinalIgnoreCase))
            {
                names.TryAdd(id, file.GameName);
            }
        }

        foreach (var (from, files) in lists.Found)
        {
            foreach (var file in files)
            {
                var (id, version) = Parse(file.FileName);
                if (id.Length > 0)
                {
                    yield return (new OnlineCheatFile(file.FileName, names.GetValueOrDefault(id) ?? KnownNames.Value.GetValueOrDefault(id, id), id, version, file.Format, from.Repository), file.GameName);
                }
            }
        }
    }

    /// <summary>Tên của những game chỉ có trong bộ không ghi tên (gần như mọi game PS5).</summary>
    private static readonly Lazy<Dictionary<string, string>> KnownNames = new(() =>
    {
        using var stream = typeof(ConsoleCheats).Assembly.GetManifestResourceStream("PsViethoa.FpkgBuilder.Core.CheatNames.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n').Select(line => line.TrimEnd('\r').Split('\t')).Where(parts => parts.Length == 2).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
    });

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CheatPeek> Peeked = new(StringComparer.Ordinal);

    /// <summary>Đọc tên các cheat trong một tệp của thư viện mà không đưa gì lên PS5. null khi không tải được hoặc tệp đã mã hoá (.mc4).</summary>
    public async Task<CheatPeek?> PeekAsync(OnlineCheatFile file, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Format == CheatFormat.Mc4 || !IsPlainName(file.FileName) || Collections.FirstOrDefault(c => c.Repository == file.Collection) is not { } from)
        {
            return null;
        }

        var key = file.Collection + "/" + file.FileName;
        if (Peeked.TryGetValue(key, out var known))
        {
            return known;
        }

        try
        {
            var content = await GetAsync(UrlOf(from, file), MaxFileSize, ct).ConfigureAwait(false);
            var peek = file.Format == CheatFormat.Json ? PeekJson(content) : PeekShn(content);
            return peek == null ? null : Peeked.GetOrAdd(key, peek);
        }
        catch (Exception ex) when (IsWebFailure(ex, ct) || ex is CheatException or JsonException or System.Xml.XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    private static CheatPeek? PeekJson(byte[] content)
    {
        using var document = JsonDocument.Parse(TextOf(content), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;
        var names = mods.EnumerateArray().Where(mod => mod.ValueKind == JsonValueKind.Object && mod.TryGetProperty("name", out _))
            .Select(mod => Text(mod.GetProperty("name"))).Where(name => name.Length > 0).ToList();
        var author = !root.TryGetProperty("credits", out var credits) ? string.Empty
            : credits.ValueKind == JsonValueKind.Array ? string.Join(", ", credits.EnumerateArray().Select(Text).Where(name => name.Length > 0)) : Text(credits);
        return new CheatPeek(names, author);
    }

    private static CheatPeek PeekShn(byte[] content)
    {
        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
        using var reader = System.Xml.XmlReader.Create(new StringReader(TextOf(content)), settings);
        var names = new List<string>();
        var author = string.Empty;
        while (reader.Read())
        {
            if (reader.NodeType != System.Xml.XmlNodeType.Element)
            {
                continue;
            }

            if (reader.Name.Equals("Trainer", StringComparison.OrdinalIgnoreCase))
            {
                author = (reader.GetAttribute("Moder") ?? string.Empty).Trim();
            }
            else if (reader.Name.Equals("Cheat", StringComparison.OrdinalIgnoreCase) && reader.GetAttribute("Text")?.Trim() is { Length: > 0 } name)
            {
                names.Add(name);
            }
        }

        return new CheatPeek(names, author);
    }

    /// <summary>Bảng mã theo các byte đầu tệp, không theo chữ trong tệp: nhiều tệp SHN tự ghi "utf-16" mà nội dung là UTF-8.</summary>
    private static string TextOf(byte[] content) => content switch
    {
        [0xFF, 0xFE, ..] => Encoding.Unicode.GetString(content, 2, content.Length - 2),
        [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode.GetString(content, 2, content.Length - 2),
        [_, 0, ..] => Encoding.Unicode.GetString(content),
        [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8.GetString(content, 3, content.Length - 3),
        _ => Encoding.UTF8.GetString(content),
    };

    /// <summary>Tệp đáng lấy nhất cho bản đang cài: trong các tệp hợp bản, tệp có nhiều cheat nhất. null khi không có tệp hợp bản.</summary>
    public async Task<OnlineCheatFile?> BestFileAsync(CheatLibraryGame game, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var fitting = game.Files.Where(file => file.FitsInstalled == true && file.Format != CheatFormat.Mc4).Take(8).ToList();
        if (fitting.Count < 2)
        {
            return game.BestFit;
        }

        var peeks = await Task.WhenAll(fitting.Select(file => PeekAsync(file, ct))).ConfigureAwait(false);
        return fitting.Zip(peeks).MaxBy(pair => pair.Second?.Names.Count ?? 0).First;
    }

    private static string UrlOf(Collection from, OnlineCheatFile file) =>
        $"https://raw.githubusercontent.com/{from.Repository}/{from.Branch}/{from.Folder}{Folders[(int)file.Format]}/{Uri.EscapeDataString(file.FileName)}";

    /// <summary>Tải một tệp từ bộ sưu tập rồi đưa lên PS5, qua cùng bước kiểm tra như <see cref="ImportAsync"/>.</summary>
    public async Task<CheatImport> DownloadAsync(OnlineCheatFile file, CancellationToken ct = default)
    {
        var from = Collections.FirstOrDefault(c => c.Repository == file.Collection) ?? throw new ArgumentException(file.Collection, nameof(file));
        if (!IsPlainName(file.FileName))
        {
            throw Refused("bad_name", [file.FileName]);
        }

        byte[] content;
        try
        {
            content = await GetAsync(UrlOf(from, file), MaxFileSize, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWebFailure(ex, ct))
        {
            throw new CheatException("offline", Loc.F("Cheats.Online.DownloadFailed", file.FileName, Describe(ex)), ex);
        }

        return await StoreAsync(file.FileName, content, file.TitleId, ct).ConfigureAwait(false);
    }

    // ── Danh sách và bản lưu ──

    /// <summary>Danh sách của một bộ: bản lưu còn mới, không thì tải; tải hỏng thì dùng bản lưu cũ. null khi không có gì.</summary>
    private async Task<(IReadOnlyList<Listed> Files, DateTime At)?> ListAsync(Collection from, bool refresh, CancellationToken ct)
    {
        var cache = new FileInfo(Path.Combine(cacheFolder, from.Repository.Replace('/', '_') + ".txt"));
        if (!refresh && cache.Exists && DateTime.UtcNow - cache.LastWriteTimeUtc < ListAge && ReadCache(cache) is { } fresh)
        {
            return (fresh, cache.LastWriteTimeUtc);
        }

        try
        {
            var files = from.HasIndex ? await ReadIndexesAsync(from, ct).ConfigureAwait(false) : await ReadTreeAsync(from, ct).ConfigureAwait(false);
            WriteCache(cache.FullName, files);
            return (files, DateTime.UtcNow);
        }
        catch (Exception ex) when (IsWebFailure(ex, ct) || ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return cache.Exists && ReadCache(cache) is { } old ? (old, cache.LastWriteTimeUtc) : null;
        }
    }

    private async Task<List<Listed>> ReadIndexesAsync(Collection from, CancellationToken ct)
    {
        var pages = await Task.WhenAll(Folders.Select(f => GetAsync($"https://raw.githubusercontent.com/{from.Repository}/{from.Branch}/{f}.txt", MaxListSize, ct))).ConfigureAwait(false);
        var files = new List<Listed>();
        for (var i = 0; i < pages.Length; i++)
        {
            foreach (var raw in Encoding.UTF8.GetString(pages[i]).Split('\n'))
            {
                var line = raw.Trim();
                var at = line.IndexOf('=');
                if (at > 0 && line[0] != '#')
                {
                    Add(files, line[..at].Trim(), line[(at + 1)..].Trim(), (CheatFormat)i);
                }
            }
        }

        return files;
    }

    private async Task<List<Listed>> ReadTreeAsync(Collection from, CancellationToken ct)
    {
        using var tree = JsonDocument.Parse(await GetAsync($"https://api.github.com/repos/{from.Repository}/git/trees/{from.Branch}?recursive=1", MaxListSize, ct).ConfigureAwait(false));
        var files = new List<Listed>();
        foreach (var node in tree.RootElement.GetProperty("tree").EnumerateArray())
        {
            var path = node.GetProperty("path").GetString() ?? string.Empty;
            var parts = path.StartsWith(from.Folder, StringComparison.Ordinal) ? path[from.Folder.Length..].Split('/') : [];
            if (parts.Length == 2 && Array.IndexOf(Folders, parts[0]) is >= 0 and var format)
            {
                Add(files, parts[1], string.Empty, (CheatFormat)format);
            }
        }

        return files;
    }

    private static void Add(List<Listed> files, string name, string game, CheatFormat format)
    {
        // Bộ GoldHEN còn liệt kê ".mc4.xml" (bản mô tả, không có dòng cheat nào): phần mở rộng phải đúng loại.
        if (IsPlainName(name) && name.EndsWith("." + Folders[(int)format], StringComparison.OrdinalIgnoreCase))
        {
            files.Add(new Listed(name, WebUtility.HtmlDecode(game), format));
        }
    }

    private static List<Listed>? ReadCache(FileInfo cache)
    {
        try
        {
            var files = new List<Listed>();
            foreach (var line in File.ReadLines(cache.FullName))
            {
                var parts = line.Split('\t');
                if (parts.Length == 3 && Array.IndexOf(Folders, parts[0]) is >= 0 and var format)
                {
                    Add(files, parts[1], parts[2], (CheatFormat)format);
                }
            }

            return files.Count > 0 ? files : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteCache(string path, List<Listed> files)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temp, files.Select(f => string.Join('\t', Folders[(int)f.Format], f.FileName, f.GameName.Replace('\t', ' '))));
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Không lưu được thì lần sau tải lại; kết quả tìm vẫn dùng được.
        }
    }

    // ── Mạng ──

    private async Task<byte[]> GetAsync(string url, int max, CancellationToken ct)
    {
        using var reply = await _web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        await using var body = await reply.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int n;
        while ((n = await body.ReadAsync(chunk, limit.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > max)
            {
                throw new HttpRequestException(Loc.T("Cheats.Online.TooBig"));
            }

            buffer.Write(chunk, 0, n);
        }

        return buffer.ToArray();
    }

    private static bool IsWebFailure(Exception ex, CancellationToken ct) => ex is HttpRequestException or IOException or SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static string Describe(Exception ex) => ex is HttpRequestException { StatusCode: { } code } ? "HTTP " + (int)code : ex is OperationCanceledException ? Loc.T("Cheats.Online.Timeout") : ex.Message;

    // ── Tên tệp và phiên bản ──

    [GeneratedRegex(@"^[A-Za-z0-9._\-]{1,128}$")]
    private static partial Regex PlainName();

    [GeneratedRegex(@"^(?<id>[A-Za-z]{4}[0-9]{5})(?:_(?<version>[0-9]+(?:\.[0-9]+)+))?(?=[_.])")]
    private static partial Regex NameParts();

    private static bool IsPlainName(string name) => PlainName().IsMatch(name) && name[0] != '.' && !name.Contains("..", StringComparison.Ordinal);

    private static (string TitleId, string Version) Parse(string fileName) =>
        NameParts().Match(fileName) is { Success: true } m ? (m.Groups["id"].Value.ToUpperInvariant(), m.Groups["version"].Value) : (string.Empty, string.Empty);

    /// <summary>"01.004.000" và "1.4" là một: so từng số, bỏ các số 0 ở cuối.</summary>
    private static bool? SameVersion(string a, string? b) => a.Length == 0 || string.IsNullOrEmpty(b) ? null : VersionKey(a) == VersionKey(b);

    private static string VersionKey(string version)
    {
        var parts = version.Split('.').Select(p => long.TryParse(p, out var n) ? n : 0).ToList();
        while (parts.Count > 1 && parts[^1] == 0)
        {
            parts.RemoveAt(parts.Count - 1);
        }

        return string.Join('.', parts.Select(n => n.ToString("D8")));
    }

    /// <summary>Chữ thường, bỏ dấu và ký hiệu (®, ™, ':'), để "pokemon" tìm thấy "Pokémon".</summary>
    private static string Plain(string text)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
            {
                plain.Append(c is 'đ' or 'Đ' ? 'd' : char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c) || char.IsPunctuation(c))
            {
                plain.Append(c is '\'' or '’' ? string.Empty : " ");
            }
        }

        return plain.ToString();
    }
}
