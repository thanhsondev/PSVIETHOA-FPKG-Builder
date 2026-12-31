using System.Buffers.Binary;
using System.Text;

namespace PsViethoa.FpkgBuilder.App.Controls.Ios;

/// <summary>
/// Tính một phông tĩnh từ phông biến thiên TrueType (fvar, avar, gvar, glyf), hoàn toàn trong bộ nhớ. Skia 2.88 chỉ lấy được độ đậm mặc định của phông biến thiên, nên muốn đúng độ đậm và đúng cỡ quang học thì phải tính sẵn các nét rồi đưa cho nó một
/// phông thường. Chỉ làm những gì phông hệ thống của macOS cần; gặp thứ không biết thì ném lỗi, nơi gọi quay về Inter.
/// </summary>
internal sealed class FontInstancer
{
    private readonly byte[] _file;
    private readonly Dictionary<string, (int Offset, int Length)> _tables = [];
    private readonly (string Tag, double Min, double Default, double Max)[] _axes;
    private readonly (double From, double To)[][] _maps;
    private readonly int _glyphs;
    private readonly int[] _loca;
    private readonly int _longMetrics;
    private readonly double[][] _sharedTuples;
    private readonly int[] _variations;

    /// <summary>Nét gốc của mọi chữ: đọc một lần, dùng chung cho mọi độ đậm.</summary>
    private readonly Glyph[] _shapes;

    /// <summary>Điểm đầu tiên của từng chữ trong các mảng phẳng của <see cref="Cut"/>.</summary>
    private readonly int[] _first;

    private readonly System.Collections.Concurrent.ConcurrentBag<Scratch> _scratches = [];

    public FontInstancer(byte[] file)
    {
        _file = file;
        if (U32(0) is not (0x00010000 or 0x74727565))
        {
            throw new InvalidDataException("not a TrueType font");
        }

        for (var i = 0; i < U16(4); i++)
        {
            var record = 12 + (16 * i);
            _tables[Encoding.ASCII.GetString(file, record, 4)] = ((int)U32(record + 8), (int)U32(record + 12));
        }

        _glyphs = U16(At("maxp") + 4);
        UnitsPerEm = U16(At("head") + 18);
        _longMetrics = U16(At("hhea") + 34);
        var wide = I16(At("head") + 50) == 1;
        var loca = At("loca");
        _loca = new int[_glyphs + 1];
        for (var i = 0; i <= _glyphs; i++)
        {
            _loca[i] = At("glyf") + (wide ? (int)U32(loca + (4 * i)) : U16(loca + (2 * i)) * 2);
        }

        var fvar = At("fvar");
        _axes = new (string, double, double, double)[U16(fvar + 8)];
        for (var i = 0; i < _axes.Length; i++)
        {
            var axis = fvar + U16(fvar + 4) + (i * U16(fvar + 10));
            _axes[i] = (Encoding.ASCII.GetString(file, axis, 4), I32(axis + 4) / 65536d, I32(axis + 8) / 65536d, I32(axis + 12) / 65536d);
        }

        _maps = new (double, double)[_axes.Length][];
        if (_tables.TryGetValue("avar", out var avar))
        {
            var at = avar.Offset + 8;
            for (var i = 0; i < _axes.Length; i++)
            {
                _maps[i] = new (double, double)[U16(at)];
                at += 2;
                for (var k = 0; k < _maps[i].Length; k++, at += 4)
                {
                    _maps[i][k] = (F2(at), F2(at + 2));
                }
            }
        }

        var gvar = At("gvar");
        if (U16(gvar + 4) != _axes.Length || U16(gvar + 12) != _glyphs)
        {
            throw new InvalidDataException("gvar does not match");
        }

        _sharedTuples = new double[U16(gvar + 6)][];
        var shared = gvar + (int)U32(gvar + 8);
        for (var i = 0; i < _sharedTuples.Length; i++)
        {
            _sharedTuples[i] = Tuple(shared + (i * 2 * _axes.Length));
        }

        var longOffsets = (U16(gvar + 14) & 1) != 0;
        var data = gvar + (int)U32(gvar + 16);
        _variations = new int[_glyphs + 1];
        for (var i = 0; i <= _glyphs; i++)
        {
            _variations[i] = data + (longOffsets ? (int)U32(gvar + 20 + (4 * i)) : U16(gvar + 20 + (2 * i)) * 2);
        }

        _shapes = new Glyph[_glyphs];
        Parallel.For(0, _glyphs, i => _shapes[i] = Read(i));
        _first = new int[_glyphs + 1];
        for (var i = 0; i < _glyphs; i++)
        {
            _first[i + 1] = _first[i] + _shapes[i].X.Length;
        }
    }

    public int UnitsPerEm { get; }

    /// <summary>
    /// Khoảng cách chữ mà CoreText tự thêm ở cỡ <paramref name="size"/> (bảng trak, mức thường), tính bằng đơn vị của phông. Không có bảng thì 0.
    /// </summary>
    public double Tracking(double size)
    {
        if (!_tables.TryGetValue("trak", out var table))
        {
            return 0;
        }

        var data = table.Offset + U16(table.Offset + 6);
        var (tracks, sizes, list) = (U16(data), U16(data + 2), table.Offset + (int)U32(data + 4));
        for (var i = 0; i < tracks; i++)
        {
            var entry = data + 8 + (8 * i);
            if (I32(entry) != 0)
            {
                continue;
            }

            var values = table.Offset + U16(entry + 6);
            for (var k = 1; k < sizes; k++)
            {
                var (low, high) = (I32(list + (4 * (k - 1))) / 65536d, I32(list + (4 * k)) / 65536d);
                if (size <= high || k == sizes - 1)
                {
                    var part = Math.Clamp((size - low) / (high - low), 0, 1);
                    return I16(values + (2 * (k - 1))) + ((I16(values + (2 * k)) - I16(values + (2 * (k - 1)))) * part);
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// Phông tĩnh. Nét lấy ở độ đậm <paramref name="ink"/>, bề rộng chữ lấy ở độ đậm <paramref name="weight"/>: Skia tô chữ dày hơn trình duyệt nên nét phải thanh hơn, mà chữ vẫn phải chiếm đúng chỗ như ở độ đậm danh nghĩa.
    /// <paramref name="tracking"/> được cộng vào bề rộng của mọi chữ có bề rộng.
    /// </summary>
    public byte[] Create(string family, int weight, double ink, double optical, double tracking)
    {
        var drawn = Place(("wght", ink), ("opsz", optical));
        var nominal = Place(("wght", weight), ("opsz", optical));
        var cut = new Cut(_glyphs, _first[_glyphs]);
        Parallel.For(0, _glyphs, () => _scratches.TryTake(out var free) ? free : new Scratch(), (i, _, scratch) =>
        {
            var x = cut.X.AsSpan(_first[i].._first[i + 1]);
            var y = cut.Y.AsSpan(_first[i].._first[i + 1]);
            var advance = Vary(i, drawn, scratch, x, y);
            if (ink != weight)
            {
                var wide = Vary(i, nominal, scratch, default, default);
                cut.Shift[i] = (int)Math.Round((wide - advance) / 2d);
                advance = wide;
            }

            cut.Advance[i] = advance;
            return scratch;
        }, _scratches.Add);

        for (var g = 0; g < _glyphs; g++)
        {
            // Chữ được đặt giữa bề rộng mới. Thành phần của nét ghép đã tự dời phần của nó, nên chỉ dời phần còn thiếu.
            var shape = _shapes[g];
            for (var i = 0; i < shape.X.Length - 4; i++)
            {
                cut.X[_first[g] + i] += shape.Composite == null ? cut.Shift[g] : cut.Shift[g] - cut.Shift[shape.Parts[i].Glyph];
            }
        }

        for (var i = 0; i < _glyphs; i++)
        {
            Measure(cut, i, 0);
        }

        return Write(cut, family, weight, (int)Math.Round(tracking));
    }

    /// <summary>Một phông đang tính. Số của mọi chữ nằm liền nhau trong vài mảng lớn chứ không phải hàng vạn mảng nhỏ: lúc mở ứng dụng, đó là khác biệt giữa vài lần và vài chục lần dọn rác.</summary>
    private sealed class Cut(int glyphs, int points)
    {
        public readonly int[] X = new int[points];
        public readonly int[] Y = new int[points];
        public readonly int[] Advance = new int[glyphs];
        public readonly int[] Shift = new int[glyphs];
        public readonly (int Left, int Bottom, int Right, int Top)?[] Box = new (int, int, int, int)?[glyphs];
        public readonly bool[] Measured = new bool[glyphs];
    }

    /// <summary>Toạ độ đã chuẩn hoá (-1..1) của các trục; trục không nhắc tới thì giữ mặc định.</summary>
    private double[] Place(params (string Tag, double Value)[] at)
    {
        var place = new double[_axes.Length];
        for (var i = 0; i < _axes.Length; i++)
        {
            var axis = _axes[i];
            var value = Math.Clamp(Array.Find(at, a => a.Tag == axis.Tag) is { Tag: not null } found ? found.Value : axis.Default, axis.Min, axis.Max);
            var part = value < axis.Default ? (value - axis.Default) / (axis.Default - axis.Min) : value > axis.Default ? (value - axis.Default) / (axis.Max - axis.Default) : 0;
            place[i] = Map(_maps[i], part);
        }

        return place;
    }

    // ───────── Đọc nét ─────────

    private sealed class Glyph
    {
        /// <summary>Toạ độ các điểm (nét thường) hoặc độ dời của các thành phần (nét ghép), rồi bốn điểm ảo giữ bề rộng.</summary>
        public double[] X = [];
        public double[] Y = [];
        public byte[] Flags = [];
        public int[] Ends = [];
        public byte[]? Composite;
        public (int Glyph, int Offset, bool Words, double Scale)[] Parts = [];

        public bool IsEmpty => Composite == null && Ends.Length == 0;
    }

    private Glyph Read(int index)
    {
        var glyph = new Glyph();
        var hmtx = At("hmtx");
        var metric = Math.Min(index, _longMetrics - 1);
        var advance = U16(hmtx + (4 * metric));
        var bearing = index < _longMetrics ? I16(hmtx + (4 * index) + 2) : I16(hmtx + (4 * _longMetrics) + (2 * (index - _longMetrics)));
        var at = _loca[index];
        var left = 0;
        if (_loca[index + 1] > at)
        {
            var contours = I16(at);
            left = I16(at + 2);
            at += 10;
            if (contours >= 0)
            {
                ReadSimple(glyph, contours, at);
            }
            else
            {
                ReadComposite(glyph, at, _loca[index + 1]);
            }
        }

        var points = glyph.X.Length;
        Array.Resize(ref glyph.X, points + 4);
        Array.Resize(ref glyph.Y, points + 4);
        glyph.X[points] = left - bearing;
        glyph.X[points + 1] = left - bearing + advance;
        return glyph;
    }

    private void ReadSimple(Glyph glyph, int contours, int at)
    {
        glyph.Ends = new int[contours];
        for (var i = 0; i < contours; i++, at += 2)
        {
            glyph.Ends[i] = U16(at);
        }

        var points = contours == 0 ? 0 : glyph.Ends[^1] + 1;
        at += 2 + U16(at);
        glyph.Flags = new byte[points];
        var raw = new byte[points];
        for (var i = 0; i < points;)
        {
            var flag = _file[at++];
            var repeat = (flag & 8) != 0 ? _file[at++] : 0;
            for (var k = 0; k <= repeat && i < points; k++, i++)
            {
                raw[i] = flag;
                glyph.Flags[i] = (byte)(flag & 0x41);
            }
        }

        glyph.X = Coordinates(raw, 2, 16, ref at);
        glyph.Y = Coordinates(raw, 4, 32, ref at);
    }

    private double[] Coordinates(byte[] flags, int isShort, int same, ref int at)
    {
        var values = new double[flags.Length];
        var value = 0;
        for (var i = 0; i < flags.Length; i++)
        {
            if ((flags[i] & isShort) != 0)
            {
                value += (flags[i] & same) != 0 ? _file[at] : -_file[at];
                at++;
            }
            else if ((flags[i] & same) == 0)
            {
                value += I16(at);
                at += 2;
            }

            values[i] = value;
        }

        return values;
    }

    private void ReadComposite(Glyph glyph, int start, int end)
    {
        var parts = new List<(int, int, bool, double)>();
        var (x, y) = (new List<double>(), new List<double>());
        var at = start;
        int flags;
        do
        {
            flags = U16(at);
            if ((flags & 2) == 0)
            {
                throw new InvalidDataException("composite glyph placed by points");
            }

            var words = (flags & 1) != 0;
            var scaled = (flags & 8) != 0;
            parts.Add((U16(at + 2), at + 4 - start, words, scaled ? F2(at + (words ? 8 : 6)) : (flags & 0xC0) != 0 ? double.NaN : 1));
            x.Add(words ? I16(at + 4) : (sbyte)_file[at + 4]);
            y.Add(words ? I16(at + 6) : (sbyte)_file[at + 5]);
            at += words ? 8 : 6;
            at += scaled ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0;
        }
        while ((flags & 0x20) != 0);

        glyph.Composite = _file[start..Math.Min(at, end)];
        (glyph.Parts, glyph.X, glyph.Y) = ([.. parts], [.. x], [.. y]);
    }

    // ───────── Áp biến thiên ─────────

    private sealed class Scratch
    {
        public double[] X = new double[2048];
        public double[] Y = new double[2048];
        public bool[] Touched = new bool[2048];
        public double[] SumX = new double[2048];
        public double[] SumY = new double[2048];

        /// <summary>Các điểm được nhắc tới: của riêng một bộ số và của chung cả chữ.</summary>
        public int[] Own = new int[2048];
        public int[] Common = new int[2048];
        public double[] Peak = new double[8];
        public double[] From = new double[8];
        public double[] To = new double[8];
    }

    /// <summary>
    /// Tính một chữ ở toạ độ <paramref name="place"/>, ghi các điểm đã làm tròn vào <paramref name="x"/>, <paramref name="y"/> và trả về bề rộng.
    /// Hai mảng đó để trống thì chỉ tính bề rộng (nằm ở các điểm ảo cuối), khỏi phải nội suy cả nét.
    /// </summary>
    private int Vary(int index, double[] place, Scratch s, Span<int> x, Span<int> y)
    {
        var glyph = _shapes[index];
        var points = glyph.X.Length;
        if (points > s.X.Length)
        {
            (s.X, s.Y, s.Touched, s.SumX, s.SumY) = (new double[points * 2], new double[points * 2], new bool[points * 2], new double[points * 2], new double[points * 2]);
        }

        Array.Clear(s.SumX, 0, points);
        Array.Clear(s.SumY, 0, points);
        var start = _variations[index];
        if (_variations[index + 1] > start)
        {
            var count = U16(start);
            var header = start + 4;
            var data = start + U16(start + 2);
            var common = -1;
            if ((count & 0x8000) != 0)
            {
                common = Points(ref data, ref s.Common);
            }

            for (var i = 0; i < (count & 0x0FFF); i++)
            {
                var size = U16(header);
                var tuple = U16(header + 2);
                header += 4;
                ReadOnlySpan<double> peak = (tuple & 0x8000) != 0 ? Tuple(Step(ref header), s.Peak) : _sharedTuples[tuple & 0x0FFF];
                ReadOnlySpan<double> from = default, to = default;
                if ((tuple & 0x4000) != 0)
                {
                    from = Tuple(Step(ref header), s.From);
                    to = Tuple(Step(ref header), s.To);
                }

                var scalar = Scalar(place, peak, from, to);
                if (scalar != 0)
                {
                    var at = data;
                    var own = (tuple & 0x2000) != 0;
                    var chosen = own ? Points(ref at, ref s.Own) : common;
                    Add(glyph, chosen <= 0 ? default : (own ? s.Own : s.Common).AsSpan(0, chosen), scalar, ref at, points, s, !x.IsEmpty);
                }

                data += size;
            }
        }

        static int Round(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
        for (var i = 0; i < x.Length; i++)
        {
            x[i] = Round(glyph.X[i] + s.SumX[i]);
            y[i] = Round(glyph.Y[i] + s.SumY[i]);
        }

        return Math.Max(0, Round(glyph.X[points - 3] + s.SumX[points - 3]) - Round(glyph.X[points - 4] + s.SumX[points - 4]));
    }

    /// <summary>Các toạ độ của một bộ số nằm trong tệp, chép vào mảng dùng lại.</summary>
    private ReadOnlySpan<double> Tuple(int at, double[] into)
    {
        for (var i = 0; i < _axes.Length; i++)
        {
            into[i] = F2(at + (2 * i));
        }

        return into.AsSpan(0, _axes.Length);
    }

    private int Step(ref int header)
    {
        var at = header;
        header += 2 * _axes.Length;
        return at;
    }

    private static double Scalar(double[] place, ReadOnlySpan<double> peak, ReadOnlySpan<double> from, ReadOnlySpan<double> to)
    {
        var scalar = 1d;
        for (var i = 0; i < place.Length; i++)
        {
            var p = peak[i];
            if (p == 0)
            {
                continue;
            }

            var v = place[i];
            var low = from.IsEmpty ? Math.Min(p, 0) : from[i];
            var high = to.IsEmpty ? Math.Max(p, 0) : to[i];
            if (v == p)
            {
                continue;
            }

            if (v <= low || v >= high)
            {
                return 0;
            }

            scalar *= v < p ? (v - low) / (p - low) : (high - v) / (high - p);
        }

        return scalar;
    }

    /// <param name="chosen">Các điểm có số riêng; trống = mọi điểm.</param>
    /// <param name="fills">Nội suy các điểm không được nhắc tới; chỉ cần bề rộng thì khỏi, vì điểm ảo không nằm trên vòng nào.</param>
    private void Add(Glyph glyph, ReadOnlySpan<int> chosen, double scalar, ref int at, int points, Scratch s, bool fills)
    {
        if (chosen.IsEmpty)
        {
            Deltas(ref at, points, s.X, default);
            Deltas(ref at, points, s.Y, default);
        }
        else
        {
            Array.Clear(s.Touched, 0, points);
            Array.Clear(s.X, 0, points);
            Array.Clear(s.Y, 0, points);
            foreach (var point in chosen)
            {
                if (point < points)
                {
                    s.Touched[point] = true;
                }
            }

            Deltas(ref at, chosen.Length, s.X, chosen);
            Deltas(ref at, chosen.Length, s.Y, chosen);
            var begin = 0;
            foreach (var end in fills ? glyph.Ends : [])
            {
                Fill(glyph.X, s.X, s.Touched, begin, end);
                Fill(glyph.Y, s.Y, s.Touched, begin, end);
                begin = end + 1;
            }
        }

        for (var i = 0; i < points; i++)
        {
            s.SumX[i] += s.X[i] * scalar;
            s.SumY[i] += s.Y[i] * scalar;
        }
    }

    /// <summary>Điểm không được nhắc tới thì đi theo hai điểm được nhắc tới gần nhất trên cùng một vòng.</summary>
    private static void Fill(double[] original, double[] delta, bool[] touched, int begin, int end)
    {
        var first = -1;
        for (var i = begin; i <= end && first < 0; i++)
        {
            if (touched[i])
            {
                first = i;
            }
        }

        if (first < 0)
        {
            return;
        }

        var before = first;
        do
        {
            var after = before;
            do
            {
                after = after == end ? begin : after + 1;
            }
            while (!touched[after]);

            for (var i = before == end ? begin : before + 1; i != after; i = i == end ? begin : i + 1)
            {
                delta[i] = Between(original[i], original[before], original[after], delta[before], delta[after]);
            }

            before = after;
        }
        while (before != first);
    }

    private static double Between(double at, double a, double b, double deltaA, double deltaB)
    {
        if (a == b)
        {
            return deltaA == deltaB ? deltaA : 0;
        }

        if (a > b)
        {
            (a, b, deltaA, deltaB) = (b, a, deltaB, deltaA);
        }

        return at <= a ? deltaA : at >= b ? deltaB : deltaA + ((at - a) / (b - a) * (deltaB - deltaA));
    }

    /// <summary>Đọc danh sách điểm vào <paramref name="points"/> (nới ra khi thiếu chỗ), trả về số điểm; 0 = mọi điểm.</summary>
    private int Points(ref int at, ref int[] points)
    {
        int count = _file[at++];
        if (count == 0)
        {
            return 0;
        }

        if ((count & 0x80) != 0)
        {
            count = ((count & 0x7F) << 8) | _file[at++];
        }

        if (count > points.Length)
        {
            points = new int[count * 2];
        }

        var value = 0;
        for (var i = 0; i < count;)
        {
            var run = _file[at++];
            for (var k = 0; k <= (run & 0x7F) && i < count; k++, i++)
            {
                if ((run & 0x80) != 0)
                {
                    value += U16(at);
                    at += 2;
                }
                else
                {
                    value += _file[at++];
                }

                points[i] = value;
            }
        }

        return count;
    }

    private void Deltas(ref int at, int count, double[] into, ReadOnlySpan<int> points)
    {
        for (var i = 0; i < count;)
        {
            var run = _file[at++];
            for (var k = 0; k <= (run & 0x3F) && i < count; k++, i++)
            {
                double value = 0;
                if ((run & 0x80) == 0)
                {
                    if ((run & 0x40) != 0)
                    {
                        value = I16(at);
                        at += 2;
                    }
                    else
                    {
                        value = (sbyte)_file[at++];
                    }
                }

                var point = points.IsEmpty ? i : points[i];
                if (point < into.Length)
                {
                    into[point] = value;
                }
            }
        }
    }

    /// <summary>Khung của nét; nét ghép thì tính từ các thành phần.</summary>
    private (int Left, int Bottom, int Right, int Top)? Measure(Cut cut, int index, int depth)
    {
        if (cut.Measured[index] || depth > 8)
        {
            return cut.Box[index];
        }

        var (glyph, first) = (_shapes[index], _first[index]);
        var (left, bottom, right, top) = (double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
        void Take(double x, double y) => (left, bottom, right, top) = (Math.Min(left, x), Math.Min(bottom, y), Math.Max(right, x), Math.Max(top, y));
        for (var i = 0; i < glyph.Flags.Length; i++)
        {
            Take(cut.X[first + i], cut.Y[first + i]);
        }

        for (var i = 0; i < glyph.Parts.Length; i++)
        {
            var part = glyph.Parts[i];
            if (Measure(cut, part.Glyph, depth + 1) is { } box)
            {
                // Thành phần bị xoay hay kéo lệch: lấy khung rộng nhất có thể, chỉ dùng để cắt nên rộng hơn không sao.
                var scale = double.IsNaN(part.Scale) ? 1.5 : part.Scale;
                Take(cut.X[first + i] + (box.Left * scale), cut.Y[first + i] + (box.Bottom * scale));
                Take(cut.X[first + i] + (box.Right * scale), cut.Y[first + i] + (box.Top * scale));
            }
        }

        cut.Measured[index] = true;
        return cut.Box[index] = left > right ? null : ((int)Math.Floor(left), (int)Math.Floor(bottom), (int)Math.Ceiling(right), (int)Math.Ceiling(top));
    }

    // ───────── Ghi phông tĩnh ─────────

    private byte[] Write(Cut cut, string family, int weight, int tracking)
    {
        using var glyf = new MemoryStream(_tables["glyf"].Length * 2);
        var loca = new byte[4 * (_glyphs + 1)];
        var hmtx = new byte[4 * _glyphs];
        var widest = 0;
        for (var i = 0; i < _glyphs; i++)
        {
            var points = _first[i].._first[i + 1];
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4 * i), (uint)glyf.Position);
            WriteGlyph(glyf, _shapes[i], cut.Box[i], cut.X.AsSpan(points), cut.Y.AsSpan(points));
            var advance = cut.Advance[i] > 0 ? Math.Max(1, cut.Advance[i] + tracking) : 0;
            widest = Math.Max(widest, advance);
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(4 * i), (ushort)advance);
            BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan((4 * i) + 2), (short)((cut.Box[i]?.Left ?? 0) - cut.X[_first[i + 1] - 4]));
        }

        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4 * _glyphs), (uint)glyf.Position);
        var tables = new SortedDictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal) { ["glyf"] = glyf.GetBuffer().AsMemory(0, (int)glyf.Length), ["loca"] = loca, ["hmtx"] = hmtx, ["name"] = Names(family, weight) };
        // Các bảng không đổi thì lấy thẳng từ tệp gốc, không chép; ba bảng nhỏ phải sửa vài số thì mới chép ra.
        foreach (var tag in new[] { "cmap", "GDEF", "GPOS", "GSUB", "post", "maxp" })
        {
            if (_tables.TryGetValue(tag, out var table))
            {
                tables[tag] = _file.AsMemory(table.Offset, table.Length);
            }
        }

        byte[] Own(string tag) => _file[At(tag)..(At(tag) + _tables[tag].Length)];
        var (head, hhea, os2) = (Own("head"), Own("hhea"), Own("OS/2"));
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(44), (ushort)(weight >= 700 ? 1 : 0));
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(10), (ushort)widest);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), (ushort)_glyphs);
        BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(4), (ushort)weight);
        (tables["head"], tables["hhea"], tables["OS/2"]) = (head, hhea, os2);
        return Pack(tables);
    }

    private static void WriteGlyph(MemoryStream stream, Glyph glyph, (int Left, int Bottom, int Right, int Top)? frame, ReadOnlySpan<int> x, ReadOnlySpan<int> y)
    {
        if (glyph.IsEmpty || frame is not { } box)
        {
            return;
        }

        Put(stream, glyph.Composite != null ? -1 : glyph.Ends.Length);
        Put(stream, box.Left);
        Put(stream, box.Bottom);
        Put(stream, box.Right);
        Put(stream, box.Top);
        if (glyph.Composite is { } composite)
        {
            WriteComposite(stream, glyph, composite, x, y);
        }
        else
        {
            foreach (var end in glyph.Ends)
            {
                Put(stream, end);
            }

            // Không có mã chỉnh nét. Toạ độ ghi bằng hai byte cho gọn chương trình; phông chỉ sống trong bộ nhớ.
            Put(stream, 0);
            stream.Write(glyph.Flags);
            WriteCoordinates(stream, x[..glyph.Flags.Length]);
            WriteCoordinates(stream, y[..glyph.Flags.Length]);
        }

        while (stream.Position % 4 != 0)
        {
            stream.WriteByte(0);
        }
    }

    private static void WriteCoordinates(MemoryStream stream, ReadOnlySpan<int> values)
    {
        var before = 0;
        foreach (var value in values)
        {
            Put(stream, value - before);
            before = value;
        }
    }

    /// <summary>Chép nguyên bảng ghép, chỉ thay độ dời; độ dời một byte không đủ chỗ thì đổi thành hai byte.</summary>
    private static void WriteComposite(MemoryStream stream, Glyph glyph, byte[] source, ReadOnlySpan<int> x, ReadOnlySpan<int> y)
    {
        for (var i = 0; i < glyph.Parts.Length; i++)
        {
            var part = glyph.Parts[i];
            var end = i + 1 < glyph.Parts.Length ? glyph.Parts[i + 1].Offset - 4 : source.Length;
            var flags = BinaryPrimitives.ReadUInt16BigEndian(source.AsSpan(part.Offset - 4)) | 1;

            // Bỏ cờ "có mã chỉnh nét".
            Put(stream, flags & ~0x100);
            Put(stream, part.Glyph);
            Put(stream, x[i]);
            Put(stream, y[i]);
            stream.Write(source, part.Offset + (part.Words ? 4 : 2), end - part.Offset - (part.Words ? 4 : 2));
        }
    }

    private static byte[] Names(string family, int weight)
    {
        var records = new (int Id, string Text)[] { (1, family + " " + weight), (2, "Regular"), (3, family + weight), (4, family + " " + weight), (5, "Version 1.0"), (6, family + "-" + weight), (16, family), (17, weight.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        using var stream = new MemoryStream();
        using var text = new MemoryStream();
        Put(stream, 0);
        Put(stream, records.Length);
        Put(stream, 6 + (12 * records.Length));
        foreach (var (id, value) in records)
        {
            var bytes = Encoding.BigEndianUnicode.GetBytes(value);
            foreach (var number in new[] { 3, 1, 0x409, id, bytes.Length, (int)text.Position })
            {
                Put(stream, number);
            }

            text.Write(bytes);
        }

        text.WriteTo(stream);
        return stream.ToArray();
    }

    private static byte[] Pack(SortedDictionary<string, ReadOnlyMemory<byte>> tables)
    {
        var search = 1;
        var level = 0;
        while (search * 2 <= tables.Count)
        {
            search *= 2;
            level++;
        }

        // Biết trước cỡ thì viết thẳng vào mảng cuối cùng: mỗi phông nặng vài MB, không để nó được chép qua chép lại.
        var at = 12 + (16 * tables.Count);
        var font = new byte[at + tables.Values.Sum(data => (data.Length + 3) & ~3)];
        using var stream = new MemoryStream(font);
        Put32(stream, 0x00010000);
        Put(stream, tables.Count);
        Put(stream, search * 16);
        Put(stream, level);
        Put(stream, (tables.Count - search) * 16);
        var head = 0;
        foreach (var (tag, data) in tables)
        {
            stream.Write(Encoding.ASCII.GetBytes(tag));
            Put32(stream, Sum(data.Span));
            Put32(stream, (uint)at);
            Put32(stream, (uint)data.Length);
            data.Span.CopyTo(font.AsSpan(at));
            if (tag == "head")
            {
                head = at;
            }

            at += (data.Length + 3) & ~3;
        }

        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(head + 8), 0xB1B0AFBA - Sum(font));
        return font;
    }

    private static uint Sum(ReadOnlySpan<byte> data)
    {
        var sum = 0u;
        var i = 0;
        for (; i + 4 <= data.Length; i += 4)
        {
            sum += BinaryPrimitives.ReadUInt32BigEndian(data[i..]);
        }

        for (var shift = 24; i < data.Length; i++, shift -= 8)
        {
            sum += (uint)data[i] << shift;
        }

        return sum;
    }

    // ───────── Số ─────────

    private static double Map((double From, double To)[]? map, double value)
    {
        if (map is not { Length: > 1 })
        {
            return value;
        }

        for (var i = 1; i < map.Length; i++)
        {
            if (value <= map[i].From)
            {
                var (a, b) = (map[i - 1], map[i]);
                return b.From == a.From ? b.To : a.To + ((value - a.From) / (b.From - a.From) * (b.To - a.To));
            }
        }

        return value;
    }

    private double[] Tuple(int at)
    {
        var values = new double[_axes.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = F2(at + (2 * i));
        }

        return values;
    }

    private int At(string tag) => _tables.TryGetValue(tag, out var table) ? table.Offset : throw new InvalidDataException("no table " + tag);

    private ushort U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(_file.AsSpan(at));

    private short I16(int at) => BinaryPrimitives.ReadInt16BigEndian(_file.AsSpan(at));

    private uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(_file.AsSpan(at));

    private int I32(int at) => BinaryPrimitives.ReadInt32BigEndian(_file.AsSpan(at));

    private double F2(int at) => I16(at) / 16384d;

    private static void Put(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void Put32(Stream stream, uint value)
    {
        Put(stream, (int)(value >> 16));
        Put(stream, (int)(value & 0xFFFF));
    }
}
