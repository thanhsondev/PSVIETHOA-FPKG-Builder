using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Services;

namespace PsViethoa.FpkgBuilder.Core.Browser;

/// <summary>Chỉ kho này lưu khoá ghép đôi. Không lưu thông tin của bất kỳ tệp tải nào.</summary>
internal sealed class BrowserPairings
{
    private sealed record Pair(PairedBrowser Browser, string Origin, byte[] Secret)
    {
        public override string ToString() => Browser.Name;
    }

    private readonly string _path;
    private List<Pair> _pairs;
    private readonly Queue<string> _recent = new();

    internal BrowserPairings(string directory)
    {
        _path = Path.Combine(directory, "browser-pairings.json");
        _pairs = JsonFileStore.Load<List<Pair>>(_path)
            .Where(p => p?.Browser?.Id is { Length: 32 } && p.Secret is { Length: 32 } && p.Origin != null)
            .ToList();
    }

    internal PairedBrowser[] Browsers => _pairs.Select(p => p.Browser).ToArray();

    internal string? Add(string origin, string name, byte[] secret, string version = "")
    {
        var id = Guid.NewGuid().ToString("N");
        var entry = new Pair(new(id, name, DateTimeOffset.UtcNow, version), origin, secret);
        return Save(entry, null) ? id : null;
    }

    internal void UpdateVersion(string id, string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        var index = _pairs.FindIndex(p => p.Browser.Id == id);
        if (index < 0 || _pairs[index].Browser.Version == version) return;
        _pairs[index] = _pairs[index] with { Browser = _pairs[index].Browser with { Version = version, LastContact = DateTimeOffset.UtcNow } };
        _ = Save();
    }

    internal bool Revoke(string id) => Save(null, id);

    // Giữ thời điểm liên lạc mới nhất nhưng luôn lấy danh sách đã ghép từ phiên ghi gần nhất.
    private List<Pair> ReadCurrent()
    {
        List<Pair> current;
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            current = JsonSerializer.Deserialize<List<Pair>>(file) ?? [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        current.RemoveAll(p => p?.Browser?.Id is not { Length: 32 } || p.Secret is not { Length: 32 } || p.Origin == null);
        for (var i = 0; i < current.Count; i++)
        {
            var entry = current[i];
            var local = _pairs.Find(p => p.Browser.Id == entry.Browser.Id);
            if (local != null && local.Browser.LastContact > entry.Browser.LastContact)
            {
                current[i] = entry with { Browser = entry.Browser with { LastContact = local.Browser.LastContact } };
            }
        }
        return current;
    }

    internal bool Refresh()
    {
        try
        {
            _pairs = ReadCurrent();
            return true;
        }
        catch (Exception) { }
        return false;
    }

    // Ký cả cổng và nội dung. Tiện ích kiểm tra chữ ký phản hồi trước khi gửi URL, kể cả khi tiến trình khác chiếm cổng đầu.
    internal (string Id, string Proof)? Authenticate(BrowserHttp.Request request)
    {
        if (!request.Authorization.StartsWith("PSVIETHOA ", StringComparison.Ordinal)
            || request.Authorization[10..].Split('.') is not [var id, var nonce, var tag]
            || nonce.Length != 32 || !nonce.All(char.IsAsciiHexDigit) || tag.Length != 64
            || !tag.All(char.IsAsciiHexDigit) || _recent.Contains(nonce))
        {
            return null;
        }

        if (!Refresh())
        {
            return null;
        }
        var index = _pairs.FindIndex(p => p.Browser.Id == id && p.Origin == request.Origin);
        if (index < 0)
        {
            return null;
        }
        var pair = _pairs[index];
        var message = $"{request.Port}\n{request.Path}\n{nonce}\n{request.Body}";
        byte[] Sign(string value) => HMACSHA256.HashData(pair.Secret, Encoding.UTF8.GetBytes(value));
        if (!CryptographicOperations.FixedTimeEquals(Sign(message), Convert.FromHexString(tag)))
        {
            return null;
        }
        _recent.Enqueue(nonce);
        if (_recent.Count > 256)
        {
            _recent.Dequeue();
        }
        _pairs[index] = pair with { Browser = pair.Browser with { LastContact = DateTimeOffset.UtcNow } };
        return (id, Convert.ToHexStringLower(Sign("ok\n" + message)));
    }

    internal bool Save() => Save(null, null);

    private bool Save(Pair? add, string? remove)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // Chỉ một tiến trình được đọc, sửa rồi thay tệp. Không chờ khoá trên luồng giao diện.
            var scope = Encoding.UTF8.GetBytes(Path.GetFullPath(_path).ToUpperInvariant());
            using var writer = new Mutex(false, "psviethoa-pairs-" + Convert.ToHexString(SHA256.HashData(scope))[..24], out var first);
            if (!first)
            {
                return false;
            }

            var current = ReadCurrent();
            if (remove != null && current.RemoveAll(p => p.Browser.Id == remove) == 0)
            {
                return false;
            }
            if (add != null)
            {
                if (current.Count >= 32)
                {
                    return false;
                }
                current.Add(add);
            }

            using (var file = OpenPrivate(temp))
            {
                JsonSerializer.Serialize(file, current);
            }
            File.Move(temp, _path, overwrite: true);
            _pairs = current;
            return true;
        }
        catch (Exception)
        {
            try { File.Delete(temp); } catch (Exception) { }
            return false;
        }
    }

    private static FileStream OpenPrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }

        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096,
            FileOptions.None, security);
    }
}
