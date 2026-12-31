using System.Runtime.CompilerServices;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>Chặng của một lượt cài gói nằm trên PS5, do helper tự theo dõi.</summary>
public enum ConsoleInstallState
{
    /// <summary>Đã giao gói, đợi trình cài của Sony nhận.</summary>
    HandingOver,

    /// <summary>Trình cài đang đọc gói từ ổ.</summary>
    Copying,

    /// <summary>Đã đọc đủ, máy đang hoàn tất.</summary>
    Finishing,

    Done,
    Failed,
}

/// <summary>Một lượt cài đang chạy hoặc vừa xong trên PS5. Vẫn tiếp tục khi máy tính tắt hay ứng dụng đóng.</summary>
/// <param name="Path">Đường dẫn gói trên PS5.</param>
/// <param name="Bytes">Số byte khác nhau trình cài đã đọc.</param>
/// <param name="Idle">Trình cài im lặng bao lâu rồi (tạm dừng trên máy, chế độ nghỉ).</param>
public sealed record ConsoleInstall(string Id, string Path, string Name, string ContentId, ConsoleInstallState State, long Bytes, long Total, TimeSpan Idle)
{
    /// <summary>Đã thấy gói nằm trong danh sách đã cài của máy.</summary>
    public bool Verified { get; init; }

    /// <summary>Tệp gói đã được xoá sau khi cài, theo yêu cầu.</summary>
    public bool PackageDeleted { get; init; }

    /// <summary>Lý do hỏng, đã dịch; null khi không hỏng.</summary>
    public string? Error { get; init; }

    public bool IsRunning => State is not (ConsoleInstallState.Done or ConsoleInstallState.Failed);

    internal HelperException? Failure { get; init; }
}

/// <summary>Gói .pkg / .fpkg đã nằm sẵn trên PS5 hoặc trên ổ USB cắm vào máy.</summary>
public static partial class ConsolePackages
{
    /// <summary>
    /// Tìm trên mọi ổ của máy và đọc từng gói ngay khi thấy, để danh sách hiện dần. Bỏ qua thứ Sony tự giữ (/user/app, /user/patch, /user/bgft…) và tệp không
    /// phải gói cài được. Dừng giữa chừng thì việc tìm trên máy cũng dừng.
    /// </summary>
    public static IAsyncEnumerable<InstallPackage> FindAsync(ConsoleLink link, CancellationToken ct = default) => FindAsync(link, null, ct);

    /// <summary>Như trên, và báo tệp mang tên gói nhưng không đọc được (bị cụt, sai loại) kèm lý do đã dịch.</summary>
    public static async IAsyncEnumerable<InstallPackage> FindAsync(ConsoleLink link, IProgress<BackupProblem>? skipped, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await link.EnsureAsync(ct: ct).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var entry in new ConsoleFiles(link).SearchAsync(null, "*pkg", ct).ConfigureAwait(false))
        {
            if (entry.Kind != EntryKind.File || !IsPackageName(entry.Name) || IsKeptBySony(entry.Path) || !seen.Add(entry.Path))
            {
                continue;
            }

            InstallPackage? package = null;
            try
            {
                package = await PkgProbe.ReadConsoleAsync(link, entry.Path, entry.Size, entry.ModifiedUtc, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or HelperException)
            {
                skipped?.Report(new BackupProblem(entry.Path, ex.Message));
            }

            if (package != null)
            {
                yield return package;
            }
        }
    }

    /// <summary>Các lượt cài gói trên máy: đang chạy và vừa kết thúc, mới nhất trước. Dùng khi mở lại ứng dụng để hiện lượt cài còn đang chạy.</summary>
    public static async Task<IReadOnlyList<ConsoleInstall>> InstallsAsync(ConsoleLink link, CancellationToken ct = default)
    {
        var reply = await link.Client.SendAsync(TimeSpan.FromSeconds(20), ct, "LOCAL_STATUS").ConfigureAwait(false);
        return reply.Rows.Select(Parse).ToList();
    }

    /// <summary>Dừng một lượt cài đang chạy trên máy. Không có gì xảy ra khi nó đã xong.</summary>
    public static async Task CancelInstallAsync(ConsoleLink link, ConsoleInstall install, CancellationToken ct = default)
    {
        try
        {
            await link.Client.SendAsync(TimeSpan.FromSeconds(20), ct, "LOCAL_CANCEL", install.Id).ConfigureAwait(false);
        }
        catch (HelperException ex) when (ex.Code == "no_install")
        {
        }
    }

    internal static ConsoleInstall Parse(HelperReply r)
    {
        HelperException? failure = null;
        if (r.Text("error") is { Length: > 0 } error)
        {
            failure = new HelperException(error, r.Text("detail"), r.Has("code") ? (uint)r.Hex("code") : null);
        }

        return new ConsoleInstall(
            r.Text("id"), r.Text("path"), r.Text("name"), r.Text("content_id"),
            r.Text("state") switch
            {
                "copying" => ConsoleInstallState.Copying,
                "finishing" => ConsoleInstallState.Finishing,
                "done" => ConsoleInstallState.Done,
                "failed" => ConsoleInstallState.Failed,
                _ => ConsoleInstallState.HandingOver,
            },
            r.Number("bytes"), r.Number("total"), TimeSpan.FromMilliseconds(r.Number("idle_ms")))
        {
            Verified = r.Number("verified") != 0,
            PackageDeleted = r.Number("deleted") != 0,
            Error = failure?.Message,
            Failure = failure,
        };
    }

    // Tệp "._x.pkg" là của macOS; ".ffpkg" là ảnh đĩa, không phải gói cài.
    private static bool IsPackageName(string name) => !name.StartsWith('.')
        && (name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".fpkg", StringComparison.OrdinalIgnoreCase));

    /// <summary>Nơi hệ thống giữ gói đã cài và gói đang tải, trên bộ nhớ trong và trên ổ mở rộng.</summary>
    internal static bool IsKeptBySony(string path)
    {
        var rest = path;
        if (rest.StartsWith("/mnt/ext", StringComparison.OrdinalIgnoreCase))
        {
            var slash = rest.IndexOf('/', 8);
            rest = slash < 0 ? string.Empty : rest[slash..];
        }

        string[] kept = ["/user/app/", "/user/patch/", "/user/addcont/", "/user/bgft/", "/user/download/", "/user/appmeta/", "/user/temp/", "/system"];
        return kept.Any(k => rest.StartsWith(k, StringComparison.OrdinalIgnoreCase));
    }
}
