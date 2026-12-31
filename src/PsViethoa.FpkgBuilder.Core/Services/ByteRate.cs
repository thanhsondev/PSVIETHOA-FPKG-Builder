namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Tốc độ trung bình của vài giây gần nhất, để con số trên màn hình không nhảy theo từng khối.</summary>
/// <param name="window">Số giây được tính.</param>
public sealed class ByteRate(double window = 8)
{
    private const double Step = 0.25;

    private readonly Queue<(double Seconds, long Bytes)> _samples = new();
    private double _last = double.MinValue;

    /// <summary>Byte mỗi giây; 0 khi chưa đủ số liệu.</summary>
    public double PerSecond { get; private set; }

    /// <param name="seconds">Đồng hồ của việc đang chạy.</param>
    /// <param name="bytes">Tổng số byte đã xong tới lúc này.</param>
    public void Add(double seconds, long bytes)
    {
        if (seconds - _last < Step)
        {
            return;
        }

        _last = seconds;
        _samples.Enqueue((seconds, bytes));
        while (_samples.Count > 2 && seconds - _samples.Peek().Seconds > window)
        {
            _samples.Dequeue();
        }

        var first = _samples.Peek();
        if (seconds - first.Seconds >= 1)
        {
            PerSecond = Math.Max(0, bytes - first.Bytes) / (seconds - first.Seconds);
        }
    }

    /// <summary>Thời gian cho phần còn lại; null khi chưa đo được tốc độ.</summary>
    public TimeSpan? Left(long bytes) => PerSecond > 0 ? TimeSpan.FromSeconds(Math.Min(bytes / PerSecond, TimeSpan.FromDays(7).TotalSeconds)) : null;
}
