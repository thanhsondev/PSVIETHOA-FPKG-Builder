namespace PsViethoa.FpkgBuilder.Core.Services.Delta;

/// <summary>
/// Tìm gói gốc của một bản update, cùng các bản update phải cài trước nó, trong những thư mục gần đó. Không đoán theo tên: bản update ghi mã băm của đúng trạng thái
/// nó đứng trên, nên tìm ra là chắc chắn, kể cả khi tệp đã đổi tên.
/// </summary>
public static class UpdateBaseFinder
{
    private const int MostFiles = 3000;
    private const int MostFolders = 400;

    /// <summary>Gói gốc rồi tới các bản update đứng giữa, theo thứ tự cài; null khi thiếu một mắt.</summary>
    /// <param name="folders">Các thư mục để tìm, gần trước xa sau; chỉ xem tệp nằm ngay trong từng thư mục.</param>
    public static IReadOnlyList<string>? Find(string update, IEnumerable<string> folders, CancellationToken cancellationToken)
    {
        var self = Path.GetFullPath(update);
        byte[] state;
        using (var view = DeltaUpdateView.Open(self))
        {
            state = view.TargetDigest;
        }

        var updates = new List<string>();
        var bases = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            if (!seen.Add(folder))
            {
                continue;
            }

            var before = (bases.Count, updates.Count);
            foreach (var file in PackagesIn(folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(file) || string.Equals(file, self, StringComparison.Ordinal) || seen.Count > MostFiles + MostFolders)
                {
                    continue;
                }

                switch (HeadOf(file))
                {
                    case { } head when DeltaUpdateView.IsUpdate(head):
                        updates.Add(file);
                        break;
                    case { } head when head[0] == 0x7F && head.AsSpan(1, 3).SequenceEqual("FIH"u8):
                        bases.TryAdd(Convert.ToHexString(head, 0x30, 32), file);
                        break;
                }
            }

            // Mỗi thư mục có thêm gói thì thử nối ngay: thường gói gốc nằm ngay bên cạnh, khỏi đi tiếp.
            if (before != (bases.Count, updates.Count) && Chain(state, bases, updates, cancellationToken) is { } chain)
            {
                return chain;
            }
        }

        return null;
    }

    /// <summary>
    /// Nơi gói gốc hay nằm: cạnh bản update, trong các thư mục con, ở thư mục cha và các thư mục anh em ("Tên game-pkg" của từng lượt tạo nằm cạnh nhau). Không bao
    /// giờ đi vào thư mục nhà hay sang ổ khác: ở đó là đồ riêng của người dùng, và trên macOS chỉ liệt kê Desktop, Documents hay một ổ khác thôi là đã hiện hộp hỏi quyền.
    /// </summary>
    public static IEnumerable<string> Near(string update)
    {
        var here = Path.GetDirectoryName(Path.GetFullPath(update));
        if (here == null)
        {
            yield break;
        }

        yield return here;
        if (IsCrossroads(here))
        {
            yield break;
        }

        foreach (var folder in FoldersIn(here))
        {
            yield return folder;
        }

        if (Path.GetDirectoryName(here) is not { } parent || IsCrossroads(parent))
        {
            yield break;
        }

        yield return parent;
        foreach (var folder in FoldersIn(parent))
        {
            yield return folder;
        }
    }

    /// <summary>Thư mục nhà, nơi chứa các thư mục nhà, gốc của hệ thống và nơi gắn các ổ: các nhánh bên trong không liên quan gì tới gói đang mở.</summary>
    private static bool IsCrossroads(string folder)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var user = Path.GetFileName(home);
        string?[] places = OperatingSystem.IsWindows()
            ? [home, Path.GetDirectoryName(home)]
            : [home, Path.GetDirectoryName(home), "/", "/Volumes", "/media", "/mnt", "/run/media", "/media/" + user, "/run/media/" + user];
        var name = Path.TrimEndingDirectorySeparator(folder);
        return places.Any(place => place is { Length: > 0 } && string.Equals(Path.TrimEndingDirectorySeparator(place), name, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<string>? Chain(byte[] state, Dictionary<string, string> bases, List<string> updates, CancellationToken cancellationToken)
    {
        var between = new List<string>();
        var left = new List<string>(updates);
        while (true)
        {
            if (bases.TryGetValue(Convert.ToHexString(state), out var found))
            {
                between.Insert(0, found);
                return between;
            }

            var previous = left.FindIndex(file =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ResultOf(file) is { } result && result.AsSpan().SequenceEqual(state);
            });
            if (previous < 0)
            {
                return null;
            }

            between.Insert(0, left[previous]);
            try
            {
                using var view = DeltaUpdateView.Open(left[previous]);
                state = view.TargetDigest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return null;
            }

            left.RemoveAt(previous);
        }
    }

    /// <summary>Mã băm của trạng thái sau khi cài một bản update: nó nằm ở khối đầu, khối đó luôn nằm trong chính bản update.</summary>
    private static byte[]? ResultOf(string update)
    {
        try
        {
            using var alone = DeltaPackageStack.OpenAlone(update);
            return alone.Read(0x30, 32);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static byte[]? HeadOf(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var head = new byte[0x50];
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length ? head : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> PackagesIn(string folder) => List(() => Directory.EnumerateFiles(folder, "*.pkg").Where(file => !Path.GetFileName(file).StartsWith("._", StringComparison.Ordinal)).Take(MostFiles));

    private static IReadOnlyList<string> FoldersIn(string folder) => List(() => Directory.EnumerateDirectories(folder).Where(item => !Path.GetFileName(item).StartsWith('.')).Take(MostFolders));

    private static IReadOnlyList<string> List(Func<IEnumerable<string>> read)
    {
        try
        {
            return read().Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
