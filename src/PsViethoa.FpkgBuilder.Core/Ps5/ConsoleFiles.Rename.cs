using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

public sealed partial class ConsoleFiles
{
    /// <summary>
    /// Thực thi kế hoạch đổi tên hàng loạt trong <paramref name="folder"/>, xử lý cả các trường hợp đổi tên nối đuôi (A→B, B→C)
    /// và hoán đổi tên cho nhau (A↔B hoặc vòng nhiều mục) thông qua tên tạm và tự hoàn tác vòng nếu gặp lỗi giữa chừng.
    /// </summary>
    public async Task<FileJobResult> ApplyRenamePlanAsync(
        string folder,
        RenamePlan plan,
        IProgress<FileJobProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var normFolder = ConsoleFilesProtocol.NormalizeRemotePath(folder);

        var problems = new List<BackupProblem>();
        var moves = new List<RenameMove>();
        long skipped = 0;

        foreach (var step in plan.Steps)
        {
            if (step.Problem == RenameProblem.Unchanged)
            {
                skipped++;
                continue;
            }

            if (step.Problem != RenameProblem.None)
            {
                var path = ConsoleFilesProtocol.CombineRemote(normFolder, step.OldName);
                problems.Add(new BackupProblem(path, step.ProblemMessage ?? Loc.T("Files.Error.InvalidName")));
                continue;
            }

            moves.Add(new RenameMove(step.OldName, step.NewName));
        }

        var reporter = new FileProgressReporter(FileJobKind.Move, progress, startScanning: false);
        reporter.SetScanning(false, moves.Count, 0, force: true);

        if (moves.Count == 0)
        {
            reporter.Complete();
            return new FileJobResult(0, 0, skipped, problems);
        }

        // Lập bản đồ cạnh theo tên không phân biệt hoa thường để an toàn trên cả exFAT lẫn hệ tệp phân biệt hoa thường.
        var byOld = new Dictionary<string, RenameMove>(StringComparer.OrdinalIgnoreCase);
        var incoming = new Dictionary<string, RenameMove>(StringComparer.OrdinalIgnoreCase);
        foreach (var move in moves)
        {
            byOld[move.OldName] = move;
            if (!string.Equals(move.OldName, move.NewName, StringComparison.OrdinalIgnoreCase))
            {
                incoming[move.NewName] = move;
            }
        }

        var visited = new HashSet<RenameMove>();
        long done = 0;

        // 1. Xử lý các mục độc lập (kể cả đổi hoa/thường chính mình) và các chuỗi nối đuôi (A→B→C):
        //    tìm điểm cuối chuỗi (đích không nằm trong byOld) rồi đi ngược từ cuối về đầu.
        foreach (var move in moves)
        {
            if (visited.Contains(move))
            {
                continue;
            }

            var isSelfCase = string.Equals(move.OldName, move.NewName, StringComparison.OrdinalIgnoreCase);
            if (!isSelfCase && byOld.ContainsKey(move.NewName))
            {
                continue;
            }

            var chain = new List<RenameMove>();
            var cur = move;
            while (cur is not null && visited.Add(cur))
            {
                chain.Add(cur);
                if (isSelfCase)
                {
                    break;
                }

                cur = incoming.GetValueOrDefault(cur.OldName);
            }

            // chain[0] là bước cuối cùng trong chuỗi (đích trống), chain[^1] là bước đầu tiên → chạy theo đúng thứ tự chain[0..].
            foreach (var item in chain)
            {
                ct.ThrowIfCancellationRequested();
                var fromPath = ConsoleFilesProtocol.CombineRemote(normFolder, item.OldName);
                try
                {
                    await RenameAsync(fromPath, item.NewName, ct).ConfigureAwait(false);
                    done++;
                    reporter.AddDelta(item.NewName, 0, deltaFiles: 1);
                }
                catch (Exception ex) when (ex is HelperException or IOException or ArgumentException && !ct.IsCancellationRequested)
                {
                    problems.Add(new BackupProblem(fromPath, ex.Message));
                    // Phần còn lại của chuỗi phụ thuộc vào chỗ vừa lỗi nên dừng chuỗi này.
                    break;
                }
            }
        }

        // 2. Các mục chưa thăm chính là các vòng hoán đổi (A↔B hoặc A→B→C→A): dùng tên tạm để phá vòng và hoàn tác nếu lỗi.
        foreach (var start in moves)
        {
            if (visited.Contains(start))
            {
                continue;
            }

            var cycle = new List<RenameMove>();
            var cur = start;
            while (cur is not null && visited.Add(cur))
            {
                cycle.Add(cur);
                cur = byOld.GetValueOrDefault(cur.NewName);
            }

            if (cycle.Count == 0)
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            var tempName = $".psvh-ren-{Guid.NewGuid():N}"[..20];
            var first = cycle[0];
            var firstPath = ConsoleFilesProtocol.CombineRemote(normFolder, first.OldName);
            var tempPath = ConsoleFilesProtocol.CombineRemote(normFolder, tempName);

            var executed = new List<(string From, string To)>(cycle.Count + 1);
            try
            {
                // Bước 1: đưa phần tử đầu tiên ra tên tạm để giải phóng vị trí của nó.
                await RenameAsync(firstPath, tempName, ct).ConfigureAwait(false);
                executed.Add((firstPath, tempPath));

                // Bước 2: chạy ngược các phần tử còn lại trong vòng (cycle[k-1] .. cycle[1]).
                for (var i = cycle.Count - 1; i >= 1; i--)
                {
                    ct.ThrowIfCancellationRequested();
                    var m = cycle[i];
                    var from = ConsoleFilesProtocol.CombineRemote(normFolder, m.OldName);
                    var to = ConsoleFilesProtocol.CombineRemote(normFolder, m.NewName);
                    await RenameAsync(from, m.NewName, ct).ConfigureAwait(false);
                    executed.Add((from, to));
                }

                // Bước 3: chuyển tên tạm vào đích của phần tử đầu tiên.
                ct.ThrowIfCancellationRequested();
                await RenameAsync(tempPath, first.NewName, ct).ConfigureAwait(false);
                executed.Add((tempPath, ConsoleFilesProtocol.CombineRemote(normFolder, first.NewName)));

                done += cycle.Count;
                reporter.AddDelta(first.NewName, 0, deltaFiles: cycle.Count);
            }
            catch (Exception ex) when (ex is HelperException or IOException or ArgumentException or OperationCanceledException)
            {
                // Hoàn tác toàn bộ các bước đã chạy trong vòng để không bao giờ để lại tệp .psvh-ren-* dở dang.
                for (var i = executed.Count - 1; i >= 0; i--)
                {
                    var (origFrom, movedTo) = executed[i];
                    var origName = ArchiveInspector.RemoteLeafName(origFrom);
                    try
                    {
                        using var rollbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await RenameAsync(movedTo, origName, rollbackCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                if (ex is OperationCanceledException)
                {
                    throw;
                }

                problems.Add(new BackupProblem(firstPath, ex.Message));
            }
        }

        reporter.Complete();
        return new FileJobResult(done, 0, skipped, problems);
    }

    private sealed record RenameMove(string OldName, string NewName);
}
