using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps5;

/// <summary>
/// Đường ống từ một liên kết web tới PS5. PS5 xin từng đoạn 16–20 MiB theo thứ tự; ở đây nhiều kết nối cùng kéo những đoạn dài đi trước nó một quãng, dữ liệu nằm trong một tệp đệm
/// xoay vòng (<see cref="PkgSpool"/>) tới khi PS5 lấy.
/// Đo trên kho tệp thật (2026-12-31): mỗi yêu cầu mất hai giây khởi động rồi chạy đúng 13,6 MB/s, nên một đường 115 MB/s chỉ cần 8–10 kết nối; mở nhiều hơn thì chúng chia nhau
/// đường truyền và đoạn PS5 đang đợi cũng chậm theo. Máy chủ còn đếm yêu cầu, xin nhiều đoạn ngắn thì bị chặn. Vì vậy: giữ vừa đủ số kết nối đang chảy (<see cref="Tune"/>), xin đoạn
/// kế tiếp trước khi đoạn cũ xong đúng một lần khởi động, và mỗi đoạn dài hết mức mà vẫn về kịp lúc PS5 đọc tới (<see cref="Stretch"/>).
/// </summary>
internal sealed class PkgLinkCache : IDisposable
{
    private const int BlockSize = PkgSpool.SlotSize;
    private const int EdgeSize = 64 << 10;

    /// <summary>Yêu cầu dài nhất và ngắn nhất, tính bằng khối.</summary>
    private const int LongestRun = 192, ShortestRun = 16;

    /// <summary>Người dùng đặt số luồng (<see cref="PkgLinkHttp.Connections"/>): yêu cầu dài tới chừng này khối, để cả gói chỉ cần vài chục yêu cầu.</summary>
    private const int PlainRun = 512;

    /// <summary>Số kết nối đang chảy lúc chưa biết gì về máy chủ, và nhiều nhất.</summary>
    private const int FirstTarget = 8, MostTarget = PkgLinkHttp.MostConnections;

    /// <summary>Đoán tốc độ một kết nối khi chưa đo được.</summary>
    private const double GuessedRate = 12e6;

    /// <summary>PS5 lấy nhanh nhất chừng này (cổng mạng 1 Gb/s).</summary>
    private const double FastestPull = 125e6;

    /// <summary>Đoạn nào cũng nên xong trước lúc PS5 cần chừng này giây. Sớm hơn nữa chỉ tốn ổ đĩa và giành đường truyền với chính luồng gửi sang PS5.</summary>
    private const double Margin = 10;

    /// <summary>PS5 đợi một khối quá chừng này thì xem lại kết nối đang tải nó.</summary>
    private static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(600);

    private readonly Lock _gate = new();
    private readonly Dictionary<long, Block> _blocks = [];
    private readonly HashSet<Block> _idle = [];
    private readonly Queue<Block> _spent = [];
    private readonly List<Reader> _readers = [];
    private readonly HashSet<Run> _runs = [];
    private readonly PkgLinkHttp _http;
    private readonly PkgSpool _spool;

    /// <summary>Những gì đã học về từng máy chủ, để gói sau của nó chạy đúng ngay từ đầu.</summary>
    private static readonly ConcurrentDictionary<string, (double Rate, double Startup, int Target)> Known = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _ownsHttp;
    private readonly long _size, _headEnd, _tailStart;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private TaskCompletionSource? _available;
    private string? _failure;
    private Exception? _cause;
    private bool _disposed;
    private long _lastRead = Environment.TickCount64;

    /// <summary>
    /// PS5 đọc bằng vài kết nối song song, mỗi kết nối xin một đoạn nối tiếp. Đây là chỗ hết của đoạn xa nhất đã xin, tức là chỗ đoạn kế tiếp sẽ bắt đầu, và số đoạn dài đã xin
    /// liền nhau. Từ đoạn thứ hai mới đọc đón ra ngoài các đoạn đang xin: lúc đầu máy chỉ xem đầu và cuối gói.
    /// </summary>
    private long _frontier;
    private int _streak;

    // Những gì học được về máy chủ, đường truyền và PS5 (byte mỗi giây; 0 = chưa biết).
    /// <summary>Tốc độ một kết nối thường đạt lúc này, mức cao nhất khi không ai tranh đường, và tổng của mọi kết nối.</summary>
    private double _rate, _bestRate, _total;

    /// <summary>PS5 lấy nhanh chừng nào khi không phải đợi.</summary>
    private double _pull;

    /// <summary>Một yêu cầu mới mất chừng này giây mới có byte đầu, và chừng này giây trước khi chạy hết tốc độ.</summary>
    private double _firstByte = 1, _startup = 2;

    /// <summary>Số kết nối đang chảy cần giữ.</summary>
    private int _target = FirstTarget;

    private long _tunedAt, _grownAt, _fullUntil, _starvedAt = long.MinValue / 2;
    private long _pullSince = Environment.TickCount64, _pullBytes;
    private bool _pullWaited;
    private long _waited;

    private sealed class Reader(long position, long end)
    {
        internal long Position = position;
        internal readonly long End = end;
    }

    private sealed class Block(long start, int length)
    {
        internal readonly long Start = start;
        internal readonly int Length = length;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Ô trong tệp đệm; hai đầu gói thì nằm riêng trong RAM.</summary>
        internal int Slot = -1;
        internal byte[]? Edge;
        internal Run? Run;
        internal int Readers;

        /// <summary>PS5 đã lấy khối này ít nhất một lần.</summary>
        internal bool IsSpent;
    }

    /// <summary>Các khối liền nhau mà một kết nối đang tải. <see cref="Count"/> giảm khi phần cuối được giao cho kết nối khác.</summary>
    private sealed class Run(List<Block> blocks)
    {
        internal readonly List<Block> Blocks = blocks;
        internal int Count = blocks.Count;
        internal int Filled;

        /// <summary>PS5 còn lấy bao nhiêu byte nữa mới tới khối đang tải. Hàng đợi kết nối đọc số này mà không khoá bảng khối.</summary>
        internal long Need;

        private long _launched = Environment.TickCount64, _heard;
        private long _received, _markAt, _markBytes;
        private double _rate;

        internal int Left => Count - Filled;

        /// <summary>Bỏ kết nối này và nối lại từ đúng byte đang dở. null khi chưa gửi yêu cầu.</summary>
        internal Action? Drop;

        internal double Age => (Environment.TickCount64 - _launched) / 1000.0;

        /// <summary>Đã bao nhiêu giây không có byte nào về.</summary>
        internal double Silence => (Environment.TickCount64 - Math.Max(_launched, _heard)) / 1000.0;

        /// <summary>Byte mỗi giây lúc này; 0 khi kết nối còn đang khởi động nên chưa biết. Khởi động lâu gấp mấy lần bình thường, hoặc đang chảy mà im bặt, thì tính theo đúng những gì nó mang về.</summary>
        internal double Rate(double startup)
        {
            if (_markAt == 0)
            {
                return Age > 2 * startup + 1 ? Math.Max(1e4, _received / Age) : 0;
            }

            var open = Environment.TickCount64 - _markAt;
            return open <= 2000 ? _rate : Math.Max(1e4, Math.Min(_rate > 0 ? _rate : double.MaxValue, (_received - _markBytes) * 1000.0 / open));
        }

        /// <summary>Còn bao nhiêu giây nữa đoạn này xong. Kết nối còn đang khởi động thì đoán theo các kết nối khác.</summary>
        internal double SecondsLeft(double startup, double typical)
        {
            var bytes = (double)Left * BlockSize - _received % BlockSize;
            var rate = Rate(startup);
            return rate > 0 ? bytes / rate : Math.Max(0.2, startup - Age) + bytes / typical;
        }

        /// <summary>Vừa gửi (lại) yêu cầu: đo từ đầu.</summary>
        internal void Sent(Action? drop)
        {
            Drop = drop;
            _launched = Environment.TickCount64;
            (_received, _markAt, _markBytes, _rate) = (_received % BlockSize, 0, 0, 0);
            _markBytes = _received;
        }

        /// <summary>
        /// Vừa nhận thêm dữ liệu. Mỗi yêu cầu báo một lần sau bao nhiêu giây thì có byte đầu, và một lần khi MiB đầu đã về: nó luôn chậm (máy chủ còn đang lấy tệp), không nói gì
        /// về tốc độ.
        /// </summary>
        internal (double? FirstByte, double? Startup) Note(int bytes)
        {
            var now = Environment.TickCount64;
            var first = _heard <= _launched ? (now - _launched) / 1000.0 : (double?)null;
            _heard = now;
            _received += bytes;
            if (_markAt == 0)
            {
                if (_received - _markBytes >= BlockSize)
                {
                    (_markAt, _markBytes) = (now, _received);
                    return (first, (now - _launched) / 1000.0);
                }
            }
            else if (now - _markAt >= (_rate == 0 ? 500 : 1000))
            {
                var rate = (_received - _markBytes) * 1000.0 / (now - _markAt);
                _rate = _rate == 0 ? rate : (_rate + rate) / 2;
                (_markBytes, _markAt) = (_received, now);
            }

            return (first, null);
        }
    }

    internal PkgLinkCache(InstallPackage package) : this(new PkgLinkHttp(package.Link!, package), package.Size, ownsHttp: true)
    {
    }

    /// <summary>Tệp bất kỳ ở một liên kết đã dò xong. Người gọi giữ <paramref name="http"/>.</summary>
    internal PkgLinkCache(PkgLinkHttp http, long size) : this(http, size, ownsHttp: false)
    {
    }

    private PkgLinkCache(PkgLinkHttp http, long size, bool ownsHttp)
    {
        _http = http;
        _ownsHttp = ownsHttp;
        _token = _stop.Token;
        _size = size;
        _headEnd = Math.Min(EdgeSize, _size);
        _tailStart = Math.Max(_headEnd, _size - EdgeSize);
        _spool = PkgSpool.Open(size);
        if (Known.TryGetValue(http.Host, out var known))
        {
            (_rate, _bestRate, _startup, _target) = (known.Rate, known.Rate, known.Startup, known.Target);
        }

        if (http.Connections > 0)
        {
            _target = http.Connections;
        }
    }

    internal static void ForgetHosts() => Known.Clear();

    internal string? Failure => Volatile.Read(ref _failure);

    /// <summary>Một dòng cho nhật ký: không có địa chỉ link.</summary>
    internal string Report => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"Link: {_http.Report}, {_target} wanted, one connection {_bestRate / 1e6:F1} MB/s after {_startup:F1} s, PS5 takes {_pull / 1e6:F0} MB/s, waited {Interlocked.Read(ref _waited) / 1000.0:F0} s, buffer {_spool.Slots} MB {(_spool.IsOnDisk ? "on disk" : "in memory")}");

    internal bool Paused
    {
        get
        {
            var quiet = Environment.TickCount64 - Volatile.Read(ref _lastRead);
            return _runs.Count > 0 && quiet >= (_http.Retrying || _http.HeldFor > TimeSpan.Zero ? 1500 : 20000);
        }
    }

    /// <summary>Máy chủ của liên kết đang chặn và không còn dữ liệu nào về: còn chừng này nữa mới hỏi lại. 0 khi không.</summary>
    internal TimeSpan HeldFor => Paused ? _http.HeldFor : TimeSpan.Zero;

    // Hai đầu gói là hai khối riêng, giữ suốt phiên: PS5 đọc đi đọc lại chúng.
    private bool IsEdge(long start) => start == 0 || start == _tailStart;

    private long StartOf(long offset) => offset < _headEnd ? 0 : offset >= _tailStart ? _tailStart
        : Math.Max(_headEnd, offset / BlockSize * BlockSize);

    private int LengthAt(long start) => (int)(start == 0 ? _headEnd : start == _tailStart ? _size - start : Math.Min(BlockSize - start % BlockSize, _tailStart - start));

    // ── Chỗ trong tệp đệm. Mọi hàm trong phần này chạy trong _gate. ──

    /// <summary>
    /// PS5 còn lấy bao nhiêu byte nữa rồi mới tới chỗ này, coi như các kết nối của nó nhanh bằng nhau; null khi không ai cần chỗ này nữa.
    /// </summary>
    private long? Before(long start)
    {
        long left = 0, nearest = long.MaxValue;
        foreach (var reader in _readers)
        {
            left += reader.End - reader.Position;
            if (start + BlockSize > reader.Position && start < reader.End)
            {
                nearest = Math.Min(nearest, _readers.Count * Math.Max(0, start - reader.Position));
            }
        }

        return nearest != long.MaxValue ? nearest : start >= StartOf(_frontier) ? left + start - _frontier : null;
    }

    /// <param name="must">PS5 đang chờ đúng khối này: được đẩy cả khối đọc đón xa nhất.</param>
    private int Take(bool must)
    {
        var slot = _spool.Take();
        if (slot >= 0)
        {
            return slot;
        }

        Block? old = null;
        while (old == null && _spent.TryDequeue(out var candidate))
        {
            // Khối PS5 đã lấy, lâu nhất trước. Có thể nó vừa được xin lại.
            old = _idle.Contains(candidate) ? candidate : null;
        }

        if (old == null && must)
        {
            var distance = -1L;
            foreach (var block in _idle)
            {
                var ahead = Before(block.Start) ?? long.MaxValue;
                if (ahead > distance)
                {
                    (old, distance) = (block, ahead);
                }
            }
        }

        if (old == null)
        {
            return -1;
        }

        _idle.Remove(old);
        _blocks.Remove(old.Start);
        return old.Slot;
    }

    private void ReleaseIfIdle(Block block)
    {
        if (_disposed || block.Edge != null || block.Readers > 0 || !block.Ready.Task.IsCompleted)
        {
            return;
        }

        if (_idle.Add(block) && block.IsSpent)
        {
            _spent.Enqueue(block);
        }

        _available?.TrySetResult();
        _available = null;
    }

    // ── Lên lịch tải. Cũng chạy trong _gate. ──

    /// <summary>Một kết nối mới sẽ chạy nhanh chừng nào.</summary>
    private double Rate => _rate > 0 ? _rate : GuessedRate;

    /// <summary>
    /// PS5 sẽ đi qua phần đã tải nhanh chừng nào. Là tốc độ có thể đạt, không phải tốc độ đang đạt: đang chậm vì đợi dữ liệu mà lấy chính tốc độ chậm đó làm mốc thì sẽ không thấy
    /// đoạn nào trễ nữa.
    /// </summary>
    private double Speed => _pull > 0 ? _pull : FastestPull;

    /// <summary>Quãng đọc đón xa nhất, tính bằng khối. Chừa chỗ cho các đoạn PS5 đang đọc dở.</summary>
    private int Window => Math.Max(8, _spool.Slots - Math.Min(64, _spool.Slots / 8));

    /// <summary>
    /// Giữ vừa đủ số kết nối đang chảy. Từng kết nối còn chạy nhanh như lúc ít kết nối mà PS5 vẫn phải đợi thì mở thêm; từng kết nối chậm hẳn đi thì đường truyền đã đầy, bớt xuống
    /// vừa đủ lấp đầy nó.
    /// </summary>
    private void Tune()
    {
        var wanted = _http.Connections;
        if (wanted > 0)
        {
            _target = wanted;
        }

        var now = Environment.TickCount64;
        if (now - _tunedAt < 1000)
        {
            return;
        }

        var rates = _runs.Select(run => run.Rate(_startup)).Where(rate => rate > 0).Order().ToList();
        if (rates.Count == 0)
        {
            return;
        }

        _tunedAt = now;
        var total = rates.Sum();
        _total = total > _total ? total : _total + (total - _total) * 0.2;
        // Trung vị: vài kết nối chậm bất thường không có nghĩa là đường truyền đã đầy.
        _rate = rates[rates.Count / 2];
        // Mức cao nhất: nhích dần lên vì có lúc máy chủ xả nhanh một hai giây, và quên dần để theo kịp khi mạng đổi.
        if (_bestRate == 0 || rates.Count >= 2)
        {
            _bestRate = _bestRate == 0 ? _rate : _rate > _bestRate ? _bestRate + (_rate - _bestRate) * 0.3 : _bestRate * 0.995;
        }

        if (wanted > 0)
        {
            return;
        }

        if (rates.Count > 2 && _rate < 0.75 * _bestRate)
        {
            // Không xuống dưới mức ban đầu: mạng chỉ chậm một nhịp (Wi-Fi) mà bớt quá tay thì lúc nó nhanh lại không theo kịp.
            _target = Math.Clamp((int)Math.Ceiling(total / _bestRate * 1.15), Math.Min(FirstTarget, _target), _target);
            _fullUntil = now + 20000;
        }
        else if (_rate > 0.92 * _bestRate && rates.Count >= _target * 0.9 && now - _starvedAt < 2000 && now >= _fullUntil && now - _grownAt >= (_startup + 1.5) * 1000)
        {
            // Còn xa mới đủ cho PS5 thì tăng gấp đôi, gần đủ thì nhích từng chút.
            _target = Math.Min(MostTarget, _target + (total < 0.5 * Math.Min(Speed, 110e6) ? _target : Math.Max(1, _target / 4)));
            _grownAt = now;
        }
    }

    /// <summary>PS5 vừa lấy thêm chừng này byte. Chỉ những giây nó không phải đợi mới nói lên nó lấy được nhanh chừng nào.</summary>
    private void NotePull(long bytes)
    {
        _pullBytes += bytes;
        var elapsed = Environment.TickCount64 - _pullSince;
        if (elapsed < 1000)
        {
            return;
        }

        var speed = _pullBytes * 1000.0 / elapsed;
        if (!_pullWaited || speed > _pull && _pull > 0)
        {
            _pull = Math.Clamp(speed > _pull ? speed : _pull + (speed - _pull) * 0.2, 5e6, 4 * FastestPull);
        }

        (_pullSince, _pullBytes, _pullWaited) = (Environment.TickCount64, 0, false);
    }

    /// <summary>Phải kéo xong đoạn dài chừng này khối trong bao nhiêu giây, và PS5 đi hết nó trong bao nhiêu giây.</summary>
    private double Fetching(double blocks) => _startup + blocks * BlockSize / Rate;

    private double Passing(double blocks) => blocks * BlockSize / Math.Min(Speed, Rate * _target);

    /// <summary>
    /// Yêu cầu bắt đầu ở đây nên dài bao nhiêu khối: dài hết mức mà vẫn về kịp lúc PS5 đọc tới cuối đoạn. Đoạn đầu ngắn, càng về sau càng dài.
    /// Gần hết tệp thì chia đều phần còn lại cho các kết nối rảnh, để không phải đợi kết nối cuối cùng.
    /// </summary>
    /// <param name="arrival">Bao nhiêu giây nữa PS5 mới tới đây.</param>
    private int Stretch(long start, double arrival)
    {
        if (_target == 1)
        {
            // Chỉ có một kết nối thì không phải chia cho ai: càng dài càng ít yêu cầu. Chừa nửa tệp đệm cho đoạn kế tiếp.
            // Khối đầu có thể là một mẩu lẻ: tính dư ra để mẩu cuối không thành một yêu cầu riêng.
            return (int)Math.Clamp((_tailStart - start) / BlockSize + 2, 1, Math.Min(PlainRun, Math.Max(8, Window / 2)));
        }

        var distance = (Before(start) ?? 0) / BlockSize;
        // Các kết nối cùng tốc độ và nối đuôi nhau: đoạn nào cũng bằng cả quãng trước nó chia cho số kết nối.
        var length = ShortestRun + (double)distance / _target;
        var gain = BlockSize / Rate - Passing(1);
        if (_rate > 0)
        {
            length = gain <= 0 ? LongestRun : Math.Max(length, (arrival - _startup) / gain);
        }

        // Dài thêm nữa thì bớt yêu cầu nhưng phải tích sẵn nhiều dữ liệu hơn, mạng chậm thì PS5 phải đợi rất lâu mới tích đủ. Chừng này là hai yêu cầu mỗi ba giây.
        var longest = _http.Connections > 0 ? (_total > 0 ? Math.Clamp(5 * _total / BlockSize, 4 * ShortestRun, PlainRun) : LongestRun / 3)
            : _total > 0 ? Math.Clamp(1.5 * _total / BlockSize, 2 * ShortestRun, LongestRun) : LongestRun / 3;
        length = Math.Clamp(length * (_http.IsShort ? 2 : 1), ShortestRun, longest);
        // Tệp đệm nhỏ (dùng RAM): các kết nối phải chia nhau nó.
        length = Math.Min(length, Math.Max(8, Window / Math.Max(4, _target)));
        var left = (_tailStart - start + BlockSize - 1) / BlockSize;
        var free = Math.Max(1, _target - _runs.Count);
        return left <= length * free ? (int)Math.Clamp((left + free - 1) / free, 8, length) : (int)length;
    }

    /// <summary>Bắt đầu một yêu cầu từ khối này, kéo dài qua các khối còn thiếu ngay sau nó. null khi không đủ ô trống.</summary>
    /// <param name="must">PS5 đang chờ đúng khối này: bao nhiêu ô cũng nhận.</param>
    private Block? StartRun(long start, int length, bool must, bool reserved)
    {
        var blocks = new List<Block>();
        if (IsEdge(start))
        {
            blocks.Add(new Block(start, LengthAt(start)) { Edge = new byte[LengthAt(start)] });
        }
        else
        {
            for (var at = start; blocks.Count < length && at < _tailStart && !_blocks.ContainsKey(at); at += LengthAt(at))
            {
                var slot = Take(must: must && blocks.Count == 0);
                if (slot < 0)
                {
                    if (must)
                    {
                        break;
                    }

                    // Mỗi yêu cầu đều đắt: đợi đủ chỗ cho cả đoạn chứ không xin từng khúc.
                    blocks.ForEach(block => _spool.Return(block.Slot));
                    return null;
                }

                blocks.Add(new Block(at, LengthAt(at)) { Slot = slot });
            }
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        foreach (var block in blocks)
        {
            _blocks[block.Start] = block;
        }

        return Launch(new Run(blocks), reserved);
    }

    private Block Launch(Run run, bool reserved)
    {
        foreach (var block in run.Blocks)
        {
            block.Run = run;
        }

        _runs.Add(run);
        run.Need = Before(run.Blocks[0].Start) ?? long.MaxValue;
        _ = Task.Run(() => LoadAsync(run, reserved));
        return run.Blocks[0];
    }

    /// <summary>Giữ đủ số kết nối đang chảy: trước hết là đỡ đoạn chắc chắn trễ, rồi mới tới những khối PS5 sẽ cần sớm nhất.</summary>
    private void Ahead()
    {
        Tune();
        foreach (var run in _runs)
        {
            Volatile.Write(ref run.Need, run.Left > 0 ? Before(run.Blocks[run.Filled].Start) ?? long.MaxValue : 0);
        }

        while (!_disposed && _failure == null)
        {
            var (worst, flowing) = Foresee();
            if (worst != null && Relieve(worst))
            {
                continue;
            }

            if (NextGap() is not (var start and >= 0, var distance, var room))
            {
                return;
            }

            var isNear = distance < PkgLinkHttp.Near;
            var arrival = ArrivalAt(start);
            var length = Stretch(start, arrival);
            // Còn sớm thì đợi; ở cuối quãng đọc đón thì đợi đủ chỗ cho một đoạn dài, đừng xin từng khúc mỗi khi quãng đó vừa nhích thêm.
            if (flowing >= (isNear && _http.Connections == 0 ? _target + 2 : _target) || (_target == 1 ? arrival : arrival + Passing(length) - Fetching(length)) > Margin
                || room < length && start + (long)room * BlockSize < _tailStart && !isNear || !_http.TryReserve(distance))
            {
                return;
            }

            if (StartRun(start, length, must: false, reserved: true) == null)
            {
                _http.Unreserve();
                return;
            }
        }
    }

    /// <summary>Khối còn thiếu mà PS5 sẽ cần sớm nhất: ở đâu (-1 khi không có), còn bao nhiêu byte nữa thì tới, và từ đó còn được đọc đón bao nhiêu khối.</summary>
    private (long Start, long Distance, int Room) NextGap()
    {
        long best = -1, nearest = long.MaxValue, limit = 0;
        void Look(long from, long end)
        {
            var far = Math.Min(_tailStart, Math.Min(end, from + (long)Window * BlockSize));
            for (var at = StartOf(from); at < far; at += LengthAt(at))
            {
                if (!_blocks.ContainsKey(at))
                {
                    if ((Before(at) ?? long.MaxValue) is var distance && distance < nearest)
                    {
                        (best, nearest, limit) = (at, distance, far);
                    }

                    break;
                }
            }
        }

        foreach (var reader in _readers)
        {
            Look(reader.Position, reader.End);
        }

        if (_streak >= 2 && _readers.Count > 0)
        {
            Look(_frontier, _tailStart);
        }

        return (best, nearest, best < 0 ? 0 : (int)((limit - best + BlockSize - 1) / BlockSize));
    }

    private IEnumerable<Run> InOrder() => _runs.Where(run => run.Left > 0).OrderBy(run => run.Blocks[run.Filled].Start);

    private long Position => _readers.Count == 0 ? _frontier : _readers.Min(reader => reader.Position);

    /// <summary>Bao nhiêu giây nữa PS5 mới đọc tới chỗ này: đi qua các đoạn đang tải nằm trước nó theo đúng thứ tự, đoạn nào chưa xong thì phải đứng đợi.</summary>
    private double ArrivalAt(long start)
    {
        var (speed, position, at) = (Speed, Position, 0.0);
        foreach (var run in InOrder())
        {
            var (front, last) = (run.Blocks[run.Filled].Start, run.Blocks[run.Count - 1]);
            if (front >= start)
            {
                break;
            }

            if (last.Start + last.Length is var end && end > position)
            {
                at = Math.Max(at + (end - position) / speed, run.SecondsLeft(_startup, Rate));
                position = end;
            }
        }

        return at + Math.Max(0, start - position) / speed;
    }

    /// <summary>Số kết nối còn chảy sau một lần khởi động nữa; kết nối ì chỉ được tính bằng phần nó làm được.</summary>
    private double Flowing()
    {
        var flowing = 0.0;
        foreach (var run in _runs)
        {
            if (run.Left > 0 && run.SecondsLeft(_startup, Rate) > _startup)
            {
                flowing += run.Rate(_startup) is > 0 and var rate ? Math.Min(1, rate / Rate) : 1;
            }
        }

        return flowing;
    }

    /// <summary>
    /// Đoạn nào làm PS5 phải đứng đợi lâu nhất. Trễ vì đoạn trước nó trễ thì không tính là lỗi của nó, nên chỉ đoạn thật sự chặn đường mới bị chia; null khi không đáng chia.
    /// Kèm theo số kết nối đang chảy.
    /// </summary>
    private (Run? Worst, double Flowing) Foresee()
    {
        var (speed, position, typical) = (Speed, Position, Rate);
        Run? worst = null;
        var (most, at) = (3.0, 0.0);
        var flowing = Flowing();
        foreach (var run in InOrder())
        {
            var left = run.SecondsLeft(_startup, typical);
            var last = run.Blocks[run.Count - 1];
            var end = last.Start + last.Length;
            if (end <= position)
            {
                continue;
            }

            var pass = at + (end - position) / speed;
            if (left - pass > most && CanRelieve(run, left, flowing))
            {
                (worst, most) = (run, left - pass);
            }

            (at, position) = (Math.Max(pass, left), end);
        }

        return (worst, flowing);
    }

    /// <summary>Kết nối câm: lâu hơn hẳn bình thường mà không có byte nào. Nối lại nhanh hơn là đợi nó.</summary>
    private bool IsSilent(Run run) => run is { Drop: not null } && run.Silence > (_http.Connections == 0 ? Math.Max(1.5, 2.5 * _firstByte) : _target == 1 ? Math.Max(10, 6 * _firstByte) : Math.Max(4, 4 * _firstByte));

    /// <summary>Kết nối câm hoặc ì thì đỡ ngay. Kết nối chạy bình thường mà vẫn trễ thì chỉ chia khi còn dư hạn mức và chưa đủ kết nối: đường truyền đã đầy thì chia cũng không nhanh hơn.</summary>
    private bool CanRelieve(Run run, double left, double flowing)
    {
        if (IsSilent(run))
        {
            return true;
        }

        var rate = run.Rate(_startup);
        if (_http.Connections > 0)
        {
            // Người dùng chọn số luồng để kho tệp khỏi chặn: chỉ chia khi một kết nối chậm hẳn so với các kết nối khác và để yên thì PS5 phải đợi lâu.
            return _target > 1 && rate > 0 && run.Left >= 2 && _http.Parallelism > 1 && rate < 0.35 * Rate && left - Shared(run) >= 5;
        }

        return rate > 0 && run.Left >= 2 && _http.Parallelism > 1 && left - Shared(run) >= 1.2 && (rate < 0.5 * Rate || flowing < _target + 2 && !_http.IsShort);
    }

    /// <summary>Chia phần còn lại của đoạn này cho một kết nối nữa (phải khởi động từ đầu) thì sau chừng này giây cả hai cùng xong.</summary>
    private double Shared(Run run)
    {
        var (rate, other) = (run.Rate(_startup), Rate);
        return (_startup + run.Left * (double)BlockSize / other) / (1 + rate / other);
    }

    /// <summary>Đỡ một đoạn đang trễ: kết nối câm thì nối lại, còn không thì để nó làm nốt phần kịp làm và giao phần sau cho kết nối khác. false khi chưa được phép gửi thêm yêu cầu.</summary>
    private bool Relieve(Run run)
    {
        // Đỡ càng sớm càng rẻ: còn xa thì một kết nối mới là đủ, để tới lúc PS5 đứng đợi thì phải mấy kết nối.
        if (!_http.TryReserve(0))
        {
            return false;
        }

        var arrival = ArrivalAt(run.Blocks[run.Filled].Start);

        var keep = run.Rate(_startup) * Math.Min(Shared(run), Math.Max(arrival, _startup + 1)) / BlockSize;
        if (IsSilent(run))
        {
            var drop = run.Drop!;
            run.Sent(null);
            drop();
            // Lần nối lại cũng có thể rơi vào một kết nối hỏng: sắp cần tới thì đừng để cả đoạn dài trông vào nó.
            keep = ShortestRun / 2;
            if (arrival > 5 || run.Left <= ShortestRun)
            {
                _http.Unreserve();
                return true;
            }
        }

        // PS5 sắp tới nơi thì kết nối này chỉ giữ phần nó kịp mang về trong lúc các kết nối mới khởi động.
        var from = run.Filled + (int)Math.Clamp(Math.Round(keep), 1, run.Left - 1);
        var rest = run.Blocks.GetRange(from, run.Count - from);
        run.Count = from;
        for (var reserved = true; rest.Count > 0; reserved = _http.TryReserve(0))
        {
            var length = Math.Min(rest.Count, Stretch(rest[0].Start, ArrivalAt(rest[0].Start)));
            Launch(new Run(rest.GetRange(0, length)), reserved);
            rest.RemoveRange(0, length);
        }

        return true;
    }

    private async Task LoadAsync(Run run, bool reserved)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            await _http.ReadAsync(run.Blocks[0].Start, run.Blocks.ConvertAll(block => block.Length), (index, _) => ValueTask.FromResult(buffer.AsMemory(0, run.Blocks[index].Length)), async index =>
            {
                var block = run.Blocks[index];
                var data = buffer.AsMemory(0, block.Length);
                if (block.Edge != null)
                {
                    data.CopyTo(block.Edge);
                }
                else
                {
                    await _spool.WriteAsync(block.Slot, data, _token).ConfigureAwait(false);
                }

                Volatile.Write(ref _lastRead, Environment.TickCount64);
                lock (_gate)
                {
                    run.Filled = index + 1;
                    block.Ready.TrySetResult();
                    ReleaseIfIdle(block);
                    return run.Filled < run.Count;
                }
            }, () => Volatile.Read(ref run.Need), _token, count =>
            {
                lock (_gate)
                {
                    var (firstByte, startup) = run.Note(count);
                    if (firstByte is { } first)
                    {
                        _firstByte = Math.Clamp(_firstByte + (first - _firstByte) * 0.2, 0.05, 4);
                    }

                    if (startup is { } warm)
                    {
                        _startup = Math.Clamp(_startup + (warm - _startup) * 0.2, 0.1, 5);
                    }
                }

                return true;
            }, reserved, drop =>
            {
                lock (_gate)
                {
                    run.Sent(drop);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_token.IsCancellationRequested)
            {
                PkgInstaller.Diary?.Invoke("Link failed: " + Describe(ex));
                // Lỗi vĩnh viễn của nguồn (ví dụ đổi ETag) hoặc của ổ đệm: dừng mọi lượt đọc, kể cả các kết nối đang đợi khối khác.
                Interlocked.CompareExchange(ref _cause, ex, null);
                Interlocked.CompareExchange(ref _failure, ex is InvalidDataException ? ex.Message : Loc.T("Install.LinkNetwork"), null);
                _stop.Cancel();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            lock (_gate)
            {
                _runs.Remove(run);
                for (; run.Filled < run.Count; run.Filled++)
                {
                    run.Blocks[run.Filled].Ready.TrySetResult();
                }

                Ahead();
            }
        }
    }

    /// <summary>Lỗi gì, cho nhật ký. Chỉ tên và mã: thông báo của hệ thống có thể chứa địa chỉ máy chủ.</summary>
    private static string Describe(Exception ex) => ex.GetType().Name
        + (ex is SocketException socket ? $" {socket.SocketErrorCode}" : ex is HttpRequestException http ? $" {http.HttpRequestError}" : string.Empty)
        + (ex.InnerException == null ? string.Empty : " < " + Describe(ex.InnerException));

    // ── Gửi cho PS5 ──

    private async ValueTask<Block> AcquireAsync(Reader reader, NetworkStream? output, CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                _token.ThrowIfCancellationRequested();
                var start = StartOf(reader.Position);
                var block = _blocks.GetValueOrDefault(start);
                if (block == null)
                {
                    var reserved = _http.TryReserve(0);
                    block = StartRun(start, Stretch(start, 0), must: true, reserved);
                    if (block == null && reserved)
                    {
                        _http.Unreserve();
                    }
                }

                if (block != null)
                {
                    block.Readers++;
                    _idle.Remove(block);
                    if (!block.Ready.Task.IsCompleted)
                    {
                        (_pullWaited, _starvedAt) = (true, Environment.TickCount64);
                    }

                    Ahead();
                    return block;
                }

                wait = (_available ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            await WaitAsync(wait, null, output, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask WaitAsync(Task ready, Block? block, NetworkStream? output, CancellationToken ct)
    {
        while (!ready.IsCompleted)
        {
            var since = Environment.TickCount64;
            try
            {
                await ready.WaitAsync(Slow, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Khi PS5 đã đóng đầu bên kia để thử lại, nhường luồng HTTP cho kết nối mới.
                if (output != null && output.Socket.Poll(0, SelectMode.SelectRead) && output.Socket.Available == 0)
                {
                    throw new EndOfStreamException();
                }

                lock (_gate)
                {
                    if (block is { Run: { } run } && !block.Ready.Task.IsCompleted && CanRelieve(run, run.SecondsLeft(_startup, Rate), Flowing()))
                    {
                        Relieve(run);
                    }

                    Ahead();
                }
            }
            finally
            {
                Interlocked.Add(ref _waited, Environment.TickCount64 - since);
            }
        }
    }

    private ValueTask CopyOutAsync(Block block, int skip, Memory<byte> into, CancellationToken ct)
    {
        if (block.Edge == null)
        {
            return _spool.ReadAsync(block.Slot, skip, into, ct);
        }

        block.Edge.AsMemory(skip, into.Length).CopyTo(into);
        return ValueTask.CompletedTask;
    }

    private void Enter(Reader reader, bool sequential)
    {
        lock (_gate)
        {
            if (sequential)
            {
                (_streak, _frontier) = (2, reader.End);
            }
            else if (reader.End - reader.Position >= 4 * BlockSize)
            {
                // PS5 xin lại một đoạn bị đứt thì vẫn là đang đọc liền; nhảy hẳn sang chỗ khác thì bắt đầu lại từ đó.
                var follows = reader.Position <= _frontier + EdgeSize && reader.Position >= _frontier - (long)_spool.Slots * BlockSize;
                _streak = follows ? _streak + 1 : 1;
                _frontier = follows ? Math.Max(_frontier, reader.End) : reader.End;
            }

            _readers.Add(reader);
        }
    }

    private void Leave(Reader reader)
    {
        lock (_gate)
        {
            _readers.Remove(reader);
        }
    }

    private void Release(Block block, Reader reader, long position)
    {
        lock (_gate)
        {
            NotePull(position - reader.Position);
            block.IsSpent |= position >= block.Start + block.Length;
            block.Readers--;
            reader.Position = position;
            ReleaseIfIdle(block);
        }
    }

    internal async Task CopyAsync(PkgHttp.Slice slice, NetworkStream output, CancellationTokenSource timeout, Action<long, long> cover)
    {
        var reader = new Reader(slice.Start, slice.End);
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        Enter(reader, sequential: false);
        try
        {
            while (reader.Position < slice.End)
            {
                // Chỉ giới hạn thời gian ghi ra máy. Mất Internet có thể kéo dài hơn nhiều so với giới hạn đó.
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                var block = await AcquireAsync(reader, output, timeout.Token).ConfigureAwait(false);
                var offset = reader.Position;
                try
                {
                    await WaitAsync(block.Ready.Task, block, output, timeout.Token).ConfigureAwait(false);
                    _token.ThrowIfCancellationRequested();
                    var skip = (int)(offset - block.Start);
                    var data = buffer.AsMemory(0, (int)Math.Min(block.Length - skip, slice.End - offset));
                    await CopyOutAsync(block, skip, data, timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    await output.WriteAsync(data, timeout.Token).ConfigureAwait(false);
                    cover(offset, offset + data.Length);
                    offset += data.Length;
                }
                finally
                {
                    Release(block, reader, offset);
                }
            }
        }
        finally
        {
            Leave(reader);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Đọc liền một mạch từ <paramref name="start"/> tới hết tệp, cho nơi nhận tuần tự (lưu link vào một thư mục của PS5). Mỗi khối chỉ còn đúng tới khi xin khối kế tiếp.
    /// </summary>
    internal async IAsyncEnumerable<ReadOnlyMemory<byte>> StreamAsync(long start, [EnumeratorCancellation] CancellationToken ct)
    {
        var reader = new Reader(start, _size);
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        Enter(reader, sequential: true);
        try
        {
            while (reader.Position < _size)
            {
                Block? block = null;
                Memory<byte> data;
                try
                {
                    block = await AcquireAsync(reader, null, ct).ConfigureAwait(false);
                    await WaitAsync(block.Ready.Task, block, null, ct).ConfigureAwait(false);
                    _token.ThrowIfCancellationRequested();
                    var skip = (int)(reader.Position - block.Start);
                    data = buffer.AsMemory(0, block.Length - skip);
                    await CopyOutAsync(block, skip, data, ct).ConfigureAwait(false);
                    Release(block, reader, block.Start + block.Length);
                }
                catch (Exception ex) when (block != null || ex is OperationCanceledException)
                {
                    if (block != null)
                    {
                        Release(block, reader, reader.Position);
                    }

                    ct.ThrowIfCancellationRequested();
                    throw _cause as InvalidDataException ?? (Exception)new IOException(Failure ?? Loc.T("Install.LinkNetwork"), _cause ?? ex);
                }

                yield return data;
            }
        }
        finally
        {
            Leave(reader);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_bestRate > 0 && _http.Connections == 0)
            {
                Known[_http.Host] = (_bestRate, _startup, _target);
            }
        }

        _stop.Cancel();
        _spool.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
