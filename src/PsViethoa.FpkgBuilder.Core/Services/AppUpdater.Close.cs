using System.ComponentModel;
using System.Diagnostics;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Đóng những gì còn giữ tệp của bản đang cài, để người dùng không phải tự đi tìm cửa sổ nào còn mở.</summary>
public static partial class AppUpdater
{
    /// <summary>
    /// Tiến trình này còn cửa sổ trên màn hình không. Chỉ Windows trả lời được; null = không biết, khi đó không đóng hộ ai cả.
    /// </summary>
    public static bool? HasWindow(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        process.Refresh();
        return process.MainWindowHandle != 0;
    }

    /// <summary>
    /// Một lượt xem những tiến trình khác đang dùng các tệp này, và làm điều cần làm với từng cái:
    /// <list type="bullet">
    /// <item>cửa sổ khác của ứng dụng: xin nó đóng, đúng một lần. Rảnh thì nó đóng ngay, đang có việc thì chính nó hỏi người dùng;</item>
    /// <item>ứng dụng không còn cửa sổ nào: nó đã đóng mà kẹt lúc thoát, không còn giữ việc gì của người dùng, nên kết thúc luôn;</item>
    /// <item>fpkg-cli: không đụng tới, nó đang làm theo lệnh của ai đó.</item>
    /// </list>
    /// </summary>
    /// <param name="asked">Những cửa sổ đã được xin đóng ở các lượt trước.</param>
    private static OthersLeft CloseOthers(IReadOnlyList<string> programs, string app, UpdaterOptions options, HashSet<int> asked)
    {
        var (left, actions) = (OthersLeft.None, new List<Action>());
        foreach (var (process, path) in Running(programs, Environment.ProcessId))
        {
            var id = process.Id;
            bool? window = null;
            if (string.Equals(path, app, PathComparison))
            {
                try
                {
                    window = options.HasWindow(process);
                    if (window == false && DateTime.Now - process.StartTime > options.StuckAfter)
                    {
                        actions.Add(() => Act(id, process => process.Kill()));
                    }
                    else if (window == true && !asked.Contains(id))
                    {
                        actions.Add(() => Act(id, options.AskToClose));
                        actions.Add(() => asked.Add(id));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Vừa thoát đúng lúc này: lượt sau xem lại.
                    window = true;
                }
            }

            left = window != null && left != OthersLeft.Stays ? OthersLeft.Closing : OthersLeft.Stays;
        }

        // Có cái không đóng hộ được thì đằng nào cũng chưa cài: đừng đóng của người dùng những cửa sổ còn lại.
        if (left == OthersLeft.Closing)
        {
            actions.ForEach(act => act());
        }

        return left;
    }

    private static void Act(int processId, Action<Process> action)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            action(process);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Đã tự thoát.
        }
    }

    private enum OthersLeft
    {
        None,

        /// <summary>Còn, nhưng đang đóng hoặc đã được xin đóng: đáng chờ.</summary>
        Closing,

        /// <summary>Có cái không đóng hộ được (fpkg-cli, hay hệ này không cho biết cửa sổ): chờ cũng vô ích.</summary>
        Stays,
    }

    /// <summary>Đóng các cửa sổ khác trước khi giao việc cài. False = còn cái không tự đóng: đang có việc, hoặc là fpkg-cli.</summary>
    private static async Task<bool> CloseOthersAsync(UpdateLayout layout, UpdaterOptions options, CancellationToken cancellationToken)
    {
        var asked = new HashSet<int>();
        var deadline = Environment.TickCount64 + (long)options.CloseTimeout.TotalMilliseconds;
        while (true)
        {
            switch (CloseOthers(layout.Programs, layout.ExecutablePath, options, asked))
            {
                case OthersLeft.None:
                    return true;
                case OthersLeft.Stays:
                    return false;
            }

            if (Environment.TickCount64 > deadline)
            {
                return false;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }
}
