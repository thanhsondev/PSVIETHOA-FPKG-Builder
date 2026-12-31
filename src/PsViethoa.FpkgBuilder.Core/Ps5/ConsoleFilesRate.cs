using System.Diagnostics;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Tính tốc độ trượt mượt, thời gian còn lại (ETA) và tiết lưu báo cáo tiến độ tối đa ~10 lần/giây cho <see cref="ConsoleFiles"/>.
/// Cửa sổ trượt 8 giây, chỉ ước lượng thời gian còn lại sau khi có ít nhất 3 giây dữ liệu và tự đặt lại cửa sổ sau khoảng ngắt mạng.
/// </summary>
internal sealed class FileProgressReporter
{
    private const double WindowSeconds = 8.0;
    private const double EtaAfterSeconds = 3.0;
    private const double StallSeconds = 15.0;
    private const double OverdueFactor = 1.5;
    private const double MinShownBytesPerSec = 1024.0;
    private const double MinReportIntervalSeconds = 0.1; // tối đa ~10 lần/giây

    private readonly FileJobKind _kind;
    private readonly IProgress<FileJobProgress>? _progress;
    private readonly object _gate = new();
    private readonly List<(double At, long Bytes)> _samples = [];
    private readonly long _startTicks = Stopwatch.GetTimestamp();

    private double _windowStart = double.NaN;
    private double _lastMoveAt = double.NaN;
    private double _usualStepSeconds;
    private double _lastReportAt = double.NegativeInfinity;
    private bool _moved;

    private string _current = string.Empty;
    private long _bytes;
    private long _totalBytes;
    private long _files;
    private long _totalFiles;
    private bool _scanning;

    public FileProgressReporter(FileJobKind kind, IProgress<FileJobProgress>? progress, bool startScanning = false)
    {
        _kind = kind;
        _progress = progress;
        _scanning = startScanning;
    }

    /// <summary>Cập nhật số liệu tuyệt đối (dùng khi hỏi tiến độ tác vụ chạy trên PS5).</summary>
    public void UpdateAbsolute(string current, long bytes, long totalBytes, long files, long totalFiles, bool scanning, bool force = false)
    {
        FileJobProgress? snapshot;
        lock (_gate)
        {
            var stateChanged = _scanning != scanning;
            if (!string.IsNullOrEmpty(current))
            {
                _current = current;
            }

            _bytes = Math.Max(0, bytes);
            _totalBytes = Math.Max(0, totalBytes);
            _files = Math.Max(0, files);
            _totalFiles = Math.Max(0, totalFiles);
            _scanning = scanning;

            snapshot = BuildSnapshotLocked(force || stateChanged);
        }

        if (snapshot is not null)
        {
            _progress?.Report(snapshot);
        }
    }

    /// <summary>Cập nhật trạng thái quét (Upload/Download trên máy tính).</summary>
    public void SetScanning(bool scanning, long totalFiles, long totalBytes, string current = "", bool force = true)
    {
        FileJobProgress? snapshot;
        lock (_gate)
        {
            _scanning = scanning;
            _totalFiles = Math.Max(0, totalFiles);
            _totalBytes = Math.Max(0, totalBytes);
            if (!string.IsNullOrEmpty(current))
            {
                _current = current;
            }

            snapshot = BuildSnapshotLocked(force);
        }

        if (snapshot is not null)
        {
            _progress?.Report(snapshot);
        }
    }

    /// <summary>Cộng dồn tiến độ byte/tệp từ nhiều kết nối truyền song song.</summary>
    public void AddDelta(string? current, long deltaBytes, long deltaFiles = 0, bool force = false)
    {
        FileJobProgress? snapshot;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(current))
            {
                _current = current;
            }

            // Số âm: một tệp phải tải lại từ đầu nên phần đã tính của nó được trừ đi.
            _bytes = Math.Max(0, _bytes + deltaBytes);

            if (deltaFiles > 0)
            {
                _files += deltaFiles;
            }

            snapshot = BuildSnapshotLocked(force);
        }

        if (snapshot is not null)
        {
            _progress?.Report(snapshot);
        }
    }

    /// <summary>Phát báo cáo cuối cùng khi hoàn tất.</summary>
    public void Complete(string? current = null)
    {
        FileJobProgress? snapshot;
        lock (_gate)
        {
            _scanning = false;
            if (!string.IsNullOrEmpty(current))
            {
                _current = current;
            }

            if (_totalBytes < _bytes)
            {
                _totalBytes = _bytes;
            }

            if (_totalFiles < _files)
            {
                _totalFiles = _files;
            }

            snapshot = BuildSnapshotLocked(force: true, isComplete: true);
        }

        if (snapshot is not null)
        {
            _progress?.Report(snapshot);
        }
    }

    private FileJobProgress? BuildSnapshotLocked(bool force, bool isComplete = false)
    {
        if (_progress is null)
        {
            return null;
        }

        var now = (double)(Stopwatch.GetTimestamp() - _startTicks) / Stopwatch.Frequency;
        var (speed, remaining) = ComputeRateLocked(now, isComplete);

        if (!force && now - _lastReportAt < MinReportIntervalSeconds)
        {
            return null;
        }

        _lastReportAt = now;
        var totalBytes = Math.Max(_totalBytes, _bytes);
        var totalFiles = Math.Max(_totalFiles, _files);
        return new FileJobProgress(_kind, _current, _bytes, totalBytes, _files, totalFiles, speed, remaining, _scanning);
    }

    private (double BytesPerSecond, TimeSpan? Remaining) ComputeRateLocked(double now, bool isComplete)
    {
        if (_scanning)
        {
            return (0, null);
        }

        if (_samples.Count == 0 || _bytes < _samples[^1].Bytes)
        {
            _samples.Clear();
            _samples.Add((now, _bytes));
            _windowStart = now;
            _lastMoveAt = now;
            _usualStepSeconds = 0;
        }
        else if (_bytes > _samples[^1].Bytes)
        {
            var last = _samples[^1];
            var gap = now - _lastMoveAt;
            // Sau khoảng dừng / mất mạng, không tính thời gian đứng yên vào tốc độ để tránh tụt ảo.
            if (gap >= StallSeconds || (_usualStepSeconds > 0 && gap > WindowSeconds && gap > 3.0 * _usualStepSeconds))
            {
                var step = Math.Min(gap, _usualStepSeconds > 0 ? _usualStepSeconds : 1.0);
                _samples.Clear();
                _samples.Add((now - step, last.Bytes));
                _windowStart = double.NaN;
            }

            _lastMoveAt = now;
            _moved = true;
            if (now > _samples[^1].At)
            {
                _samples.Add((now, _bytes));
            }
            else
            {
                _samples[^1] = (now, _bytes);
            }

            if (_samples.Count > 2)
            {
                _usualStepSeconds = (now - _samples[1].At) / (_samples.Count - 2);
            }

            if (_samples.Count > 2 && _samples[0].At.Equals(_windowStart) && now - _samples[1].At >= EtaAfterSeconds)
            {
                _samples.RemoveAt(0);
            }
        }

        var newest = _samples[^1];
        var steps = _samples.Count - 1;
        var grace = (steps > 1 || !_samples[0].At.Equals(_windowStart))
            ? (OverdueFactor * (newest.At - _samples[0].At)) / Math.Max(1, steps)
            : 0.0;
        var end = Math.Max(newest.At, now - grace);

        while (_samples.Count > 1 && _samples[1].At <= end - WindowSeconds)
        {
            _samples.RemoveAt(0);
        }

        var remainingBytes = _totalBytes > _bytes ? _totalBytes - _bytes : 0;
        var pending = _totalBytes > 0 ? remainingBytes > 0 : _moved;
        var stalled = !isComplete && pending && (now - _lastMoveAt >= StallSeconds);

        var anchor = _samples[0];
        var span = end - anchor.At;
        var rate = span > 0 ? (_bytes - anchor.Bytes) / span : 0.0;
        if (stalled || !double.IsFinite(rate) || rate < MinShownBytesPerSec)
        {
            rate = 0.0;
        }

        TimeSpan? eta = null;
        if (!isComplete && rate > 0 && remainingBytes > 0 && (newest.At - anchor.At >= EtaAfterSeconds))
        {
            var seconds = remainingBytes / rate;
            if (double.IsFinite(seconds) && seconds < TimeSpan.FromDays(30).TotalSeconds)
            {
                eta = TimeSpan.FromSeconds(seconds);
            }
        }

        return (rate, eta);
    }
}
