using System.Buffers.Binary;
using System.Numerics;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Mã hoá một khối 4×4 điểm thành DXT1 (chế độ bốn màu) như Publishing Tools: thuật toán "cluster fit" của libsquish với trọng số màu theo mắt người.
/// Các phép làm tròn theo bản 32-bit của công cụ đó (biến float, trung gian double, nghịch đảo xấp xỉ của SSE) để ảnh ra giống từng byte; đo trên
/// ảnh thật chỉ lệch vài khối trong hàng trăm nghìn, cùng chất lượng.
/// <para>
/// Chuyển từ libsquish © 2006 Simon Brown, giấy phép MIT: được dùng, sửa, phân phối tự do với điều kiện giữ thông báo bản quyền này; phần mềm cung
/// cấp nguyên trạng, không bảo đảm. Tệp này là bản đã sửa (chỉ còn DXT1 bốn màu, viết lại bằng C#).
/// </para>
/// </summary>
internal static class Ps4Dxt1
{
    private const float Third = 1f / 3f;
    private const float TwoThirds = 2f / 3f;
    private const float Epsilon = 1.192092896e-07f;

    // Trọng số độ sáng Rec. 709.
    private const float WeightR = 0.2126f;
    private const float WeightG = 0.7152f;
    private const float WeightB = 0.0722f;

    private readonly record struct Endpoints(byte Start, byte End, byte Error);

    private static readonly Endpoints[,] Single5 = SingleColourTable(5);
    private static readonly Endpoints[,] Single6 = SingleColourTable(6);

    /// <summary>Lệnh rcpps: nghịch đảo của điểm giữa ô 2⁻¹¹, làm tròn 12 bit.</summary>
    private static readonly float[] ReciprocalTable = Enumerable.Range(0, 2048).Select(i => (float)(Math.Round(8192 / (1 + (i + 0.5) / 2048)) / 8192)).ToArray();

    /// <param name="rgb">16 điểm, 3 byte mỗi điểm, theo hàng.</param>
    public static void EncodeBlock(ReadOnlySpan<byte> rgb, Span<byte> output)
    {
        Span<Vector3> points = stackalloc Vector3[16];
        Span<float> weights = stackalloc float[16];
        Span<int> map = stackalloc int[16];
        var count = 0;
        for (var i = 0; i < 16; i++)
        {
            var colour = rgb.Slice(3 * i, 3);
            var same = 0;
            while (same < i && !colour.SequenceEqual(rgb.Slice(3 * same, 3)))
            {
                same++;
            }

            if (same < i)
            {
                map[i] = map[same];
                weights[map[i]] += 1;
                continue;
            }

            points[count] = new Vector3(colour[0] / 255f, colour[1] / 255f, colour[2] / 255f);
            weights[count] = 1;
            map[i] = count++;
        }

        if (count == 1)
        {
            EncodeSingle(rgb[0], rgb[1], rgb[2], output);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            weights[i] = MathF.Sqrt(weights[i]);
        }

        EncodeClusters(points[..count], weights[..count], map, output);
    }

    // ── Khối một màu ────────────────────────────────────────────────────────────────────────────────────────────────

    private static int Expand(int value, int bits) => bits == 5 ? value << 3 | value >> 2 : value << 2 | value >> 4;

    /// <summary>Cặp đầu mút tốt nhất cho từng giá trị 8 bit: cột 0 dùng thẳng đầu mút, cột 1 dùng màu ở một phần ba.</summary>
    private static Endpoints[,] SingleColourTable(int bits)
    {
        var levels = 1 << bits;
        var direct = new Dictionary<int, (int Start, int End)>();
        var between = new Dictionary<int, (int Start, int End)>();
        for (var start = 0; start < levels; start++)
        {
            direct.TryAdd(Expand(start, bits), (start, 0));
            for (var end = 0; end < levels; end++)
            {
                between.TryAdd((2 * Expand(start, bits) + Expand(end, bits)) / 3, (start, end));
            }
        }

        var table = new Endpoints[256, 2];
        for (var value = 0; value < 256; value++)
        {
            for (var error = 0; ; error++)
            {
                if (direct.TryGetValue(value - error, out var found) || direct.TryGetValue(value + error, out found))
                {
                    table[value, 0] = new Endpoints((byte)found.Start, (byte)found.End, (byte)error);
                    break;
                }
            }

            for (var error = 0; ; error++)
            {
                if (between.TryGetValue(value + error, out var found) || between.TryGetValue(value - error, out found))
                {
                    table[value, 1] = new Endpoints((byte)found.Start, (byte)found.End, (byte)error);
                    break;
                }
            }
        }

        return table;
    }

    private static void EncodeSingle(int red, int green, int blue, Span<byte> output)
    {
        int Error(int source)
        {
            int r = Single5[red, source].Error, g = Single6[green, source].Error, b = Single5[blue, source].Error;
            return r * r + g * g + b * b;
        }

        var best = Error(1) < Error(0) ? 1 : 0;
        Span<int> indices = stackalloc int[16];
        indices.Fill(2 * best);
        Write(Single5[red, best].Start << 11 | Single6[green, best].Start << 5 | Single5[blue, best].Start,
            Single5[red, best].End << 11 | Single6[green, best].End << 5 | Single5[blue, best].End, indices, output);
    }

    // ── Khối nhiều màu ──────────────────────────────────────────────────────────────────────────────────────────────

    private static void EncodeClusters(ReadOnlySpan<Vector3> points, ReadOnlySpan<float> weights, ReadOnlySpan<int> map, Span<byte> output)
    {
        var count = points.Length;
        var axis = PrincipalAxis(points, weights);

        // Xếp các màu theo trục chính (sắp xếp ổn định) rồi thử mọi cách chia dãy thành bốn cụm.
        Span<float> projections = stackalloc float[16];
        Span<int> order = stackalloc int[16];
        for (var i = 0; i < count; i++)
        {
            projections[i] = (float)((double)points[i].X * axis.X + (double)points[i].Y * axis.Y + (double)points[i].Z * axis.Z);
            order[i] = i;
            for (var j = i; j > 0 && projections[j] < projections[j - 1]; j--)
            {
                (projections[j], projections[j - 1]) = (projections[j - 1], projections[j]);
                (order[j], order[j - 1]) = (order[j - 1], order[j]);
            }
        }

        Span<Vector4> weighted = stackalloc Vector4[16];
        var total = Vector4.Zero;
        for (var i = 0; i < count; i++)
        {
            var source = order[i];
            weighted[i] = new Vector4(points[source], 1) * weights[source];
            total += weighted[i];
        }

        var bestError = float.MaxValue;
        Vector4 bestStart = default, bestEnd = default;
        int bestI = 0, bestJ = 0, bestK = 0;
        var oneThird = new Vector4(Third, Third, Third, 1f / 9f);
        var twoThirds = new Vector4(TwoThirds, TwoThirds, TwoThirds, 4f / 9f);
        var grid = new Vector4(31, 63, 31, 0);
        var gridReciprocal = new Vector4(1f / 31f, 1f / 63f, 1f / 31f, 0);
        var half = new Vector4(0.5f);
        var part0 = Vector4.Zero;
        for (var i = 0; i < count; i++)
        {
            var part1 = Vector4.Zero;
            for (var j = i; ; j++)
            {
                var part2 = j == 0 ? weighted[0] : Vector4.Zero;
                for (var k = j == 0 ? 1 : j; ; k++)
                {
                    var part3 = total - part2 - part1 - part0;
                    var alphaX = part2 * oneThird + (part1 * twoThirds + part0);
                    var betaX = part1 * oneThird + (part2 * twoThirds + part3);
                    float alpha2 = alphaX.W, beta2 = betaX.W, alphaBeta = 2f / 9f * (part1.W + part2.W);
                    var factor = Reciprocal(alpha2 * beta2 - alphaBeta * alphaBeta);
                    var start = (alphaX * beta2 - betaX * alphaBeta) * factor;
                    var end = (betaX * alpha2 - alphaX * alphaBeta) * factor;
                    start = Snap(start, grid, gridReciprocal, half);
                    end = Snap(end, grid, gridReciprocal, half);
                    var error1 = start * start * alpha2 + end * end * beta2;
                    var error2 = start * end * alphaBeta - start * alphaX;
                    var error3 = error2 - end * betaX;
                    var errors = 2f * error3 + error1;
                    var error = errors.X * WeightR + errors.Y * WeightG + errors.Z * WeightB;
                    if (error < bestError)
                    {
                        (bestError, bestStart, bestEnd, bestI, bestJ, bestK) = (error, start, end, i, j, k);
                    }

                    if (k == count)
                    {
                        break;
                    }

                    part2 += weighted[k];
                }

                if (j == count)
                {
                    break;
                }

                part1 += weighted[j];
            }

            part0 += weighted[i];
        }

        Span<int> clusters = stackalloc int[16];
        for (var m = 0; m < count; m++)
        {
            clusters[order[m]] = m < bestI ? 0 : m < bestJ ? 2 : m < bestK ? 3 : 1;
        }

        Span<int> indices = stackalloc int[16];
        for (var i = 0; i < 16; i++)
        {
            indices[i] = clusters[map[i]];
        }

        Write(To565(bestStart), To565(bestEnd), indices, output);
    }

    private static Vector4 Snap(Vector4 colour, Vector4 grid, Vector4 gridReciprocal, Vector4 half)
    {
        // Không số (mẫu số 0) phải đi xuyên qua để lần chia cụm đó bị loại ở phép so sánh sai số.
        static float Clamp(float value) => value < 0 ? 0 : value > 1 ? 1 : value;
        colour = new Vector4(Clamp(colour.X), Clamp(colour.Y), Clamp(colour.Z), 0);
        return Vector4.Truncate(grid * colour + half) * gridReciprocal;
    }

    /// <summary>rcpps rồi một bước Newton.</summary>
    private static float Reciprocal(float value)
    {
        if (value == 0 || !float.IsNormal(value))
        {
            return float.NaN;
        }

        var bits = BitConverter.SingleToInt32Bits(value);
        var exponent = (bits >> 23 & 0xFF) - 127;
        var estimate = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(ReciprocalTable[bits >> 12 & 0x7FF]) - (exponent << 23));
        estimate = value < 0 ? -estimate : estimate;
        var difference = 1f - estimate * value;
        return difference * estimate + estimate;
    }

    /// <summary>Vectơ riêng ứng với trị riêng lớn nhất của ma trận hiệp phương sai có trọng số.</summary>
    private static Vector3 PrincipalAxis(ReadOnlySpan<Vector3> points, ReadOnlySpan<float> weights)
    {
        float total = 0;
        var centroid = Vector3.Zero;
        for (var i = 0; i < points.Length; i++)
        {
            total += weights[i];
            centroid += weights[i] * points[i];
        }

        centroid *= 1f / total;
        float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var a = points[i] - centroid;
            var b = weights[i] * a;
            xx = (float)(xx + (double)a.X * b.X);
            xy = (float)(xy + (double)a.X * b.Y);
            xz = (float)(xz + (double)a.X * b.Z);
            yy = (float)(yy + (double)a.Y * b.Y);
            yz = (float)(yz + (double)a.Y * b.Z);
            zz = (float)(zz + (double)a.Z * b.Z);
        }

        return LargestEigenvector(xx, xy, xz, yy, yz, zz);
    }

    private static Vector3 LargestEigenvector(double xx, double xy, double xz, double yy, double yz, double zz)
    {
        const double ThirdF = Third;
        var c0 = (float)(xx * yy * zz + 2 * xy * xz * yz - xx * yz * yz - yy * xz * xz - zz * xy * xy);
        var c1 = (float)(xx * yy + xx * zz + yy * zz - xy * xy - xz * xz - yz * yz);
        var c2 = (float)(xx + yy + zz);
        var a = (float)(c1 - ThirdF * c2 * c2);
        var b = (float)((double)(-2f / 27f) * c2 * c2 * c2 + ThirdF * c1 * c2 - c0);
        var q = (float)(0.25 * b * b + (double)(1f / 27f) * a * a * a);
        if (q > Epsilon)
        {
            return Vector3.One; // chỉ một nghiệm: bội của ma trận đơn vị
        }

        if (q < -Epsilon)
        {
            var theta = (float)Math.Atan2((float)Math.Sqrt(-q), (float)(-0.5 * b));
            var rho = (float)Math.Sqrt((float)(0.25 * b * b - q));
            var root = (float)Math.Pow(rho, Third);
            var cosine = (float)Math.Cos((float)(theta / 3.0));
            var sine = (float)Math.Sin((float)(theta / 3.0));
            double sqrt3 = (float)Math.Sqrt(3);
            var largest = (float)(ThirdF * c2 + 2.0 * root * cosine);
            var second = (float)(ThirdF * c2 - root * (cosine + sqrt3 * sine));
            var third = (float)(ThirdF * c2 - root * (cosine - sqrt3 * sine));
            largest = MathF.Abs(second) > MathF.Abs(largest) ? second : largest;
            largest = MathF.Abs(third) > MathF.Abs(largest) ? third : largest;
            return Eigenvector(xx, xy, xz, yy, yz, zz, largest);
        }

        var half = (float)(b < 0 ? -Math.Pow((float)(-0.5 * b), Third) : Math.Pow((float)(0.5 * b), Third));
        var repeated = (float)(ThirdF * c2 + half);
        var single = (float)(ThirdF * c2 - 2.0 * half);
        return MathF.Abs(repeated) > MathF.Abs(single) ? RepeatedEigenvector(xx, xy, xz, yy, yz, zz, repeated) : Eigenvector(xx, xy, xz, yy, yz, zz, single);
    }

    private static int LargestIndex(ReadOnlySpan<float> values)
    {
        var index = 0;
        for (var i = 1; i < values.Length; i++)
        {
            if (MathF.Abs(values[i]) > MathF.Abs(values[index]))
            {
                index = i;
            }
        }

        return index;
    }

    private static Vector3 Eigenvector(double xx, double xy, double xz, double yy, double yz, double zz, double value)
    {
        double m0 = (float)(xx - value), m3 = (float)(yy - value), m5 = (float)(zz - value);
        ReadOnlySpan<float> u =
        [
            (float)(m3 * m5 - yz * yz), (float)(xz * yz - xy * m5), (float)(xy * yz - xz * m3), (float)(m0 * m5 - xz * xz), (float)(xy * xz - yz * m0), (float)(m0 * m3 - xy * xy),
        ];
        return LargestIndex(u) switch
        {
            0 => new Vector3(u[0], u[1], u[2]),
            1 or 3 => new Vector3(u[1], u[3], u[4]),
            _ => new Vector3(u[2], u[4], u[5]),
        };
    }

    private static Vector3 RepeatedEigenvector(double xx, double xy, double xz, double yy, double yz, double zz, double value)
    {
        ReadOnlySpan<float> m = [(float)(xx - value), (float)xy, (float)xz, (float)(yy - value), (float)yz, (float)(zz - value)];
        return LargestIndex(m) switch
        {
            0 or 1 => new Vector3(-m[1], m[0], 0),
            2 => new Vector3(m[2], 0, -m[0]),
            3 or 4 => new Vector3(0, -m[4], m[3]),
            _ => new Vector3(0, -m[5], m[4]),
        };
    }

    private static int To565(Vector4 colour)
    {
        static int Level(float value, int limit) => Math.Clamp((int)(limit * value + 0.5f), 0, limit);
        return Level(colour.X, 31) << 11 | Level(colour.Y, 63) << 5 | Level(colour.Z, 31);
    }

    /// <summary>Chế độ bốn màu cần đầu mút thứ nhất lớn hơn: đổi chỗ thì mọi chỉ số đảo bit thấp.</summary>
    private static void Write(int start, int end, ReadOnlySpan<int> indices, Span<byte> output)
    {
        uint packed = 0;
        if (start != end)
        {
            for (var i = 0; i < 16; i++)
            {
                packed |= (uint)(start < end ? indices[i] ^ 1 : indices[i]) << (2 * i);
            }
        }

        BinaryPrimitives.WriteUInt16LittleEndian(output, (ushort)Math.Max(start, end));
        BinaryPrimitives.WriteUInt16LittleEndian(output[2..], (ushort)Math.Min(start, end));
        BinaryPrimitives.WriteUInt32LittleEndian(output[4..], packed);
    }
}
