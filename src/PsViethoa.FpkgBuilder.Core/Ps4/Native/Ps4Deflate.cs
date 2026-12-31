using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// Nén zlib đúng như công cụ của Sony làm cho PFS: mức 6, cửa sổ 4 KiB (windowBits 12), memLevel 8. Kết quả giống zlib từng byte. .NET không cho
/// đặt cửa sổ (luôn 32 KiB), nên thuật toán được viết lại ở đây cho từng khối tối đa 64 KiB. Mỗi luồng cần một đối tượng riêng.
/// <para>
/// Chuyển từ deflate.c / trees.c của zlib 1.2.x, đã sửa: chỉ còn mức 6, đầu vào nằm trọn trong bộ nhớ, không có cửa sổ trượt (vị trí tuyệt đối).
/// zlib © 1995-2022 Jean-loup Gailly và Mark Adler, giấy phép zlib: phần mềm cung cấp nguyên trạng, không bảo đảm; được dùng, sửa và phân phối lại
/// tự do miễn là không nhận sai nguồn gốc, ghi rõ bản đã sửa (tệp này là bản đã sửa) và giữ nguyên thông báo này.
/// </para>
/// </summary>
internal sealed unsafe class Ps4Deflate : IDisposable
{
    public const int MaxInput = 0x10000;

    private const int WindowSize = 1 << 12;
    private const int WindowMask = WindowSize - 1;
    private const int HashSize = 1 << 15;
    private const int HashMask = HashSize - 1;
    private const int MinMatch = 3;
    private const int MaxMatch = 258;
    private const int MinLookahead = MaxMatch + MinMatch + 1;
    private const int MaxDistance = WindowSize - MinLookahead;
    private const int SymbolLimit = (1 << 14) - 1;
    private const int GoodLength = 8;
    private const int MaxLazy = 16;
    private const int NiceLength = 128;
    private const int MaxChain = 128;

    private const int Literals = 256;
    private const int EndBlock = 256;
    private const int LengthCodes = 29;
    private const int LiteralCodes = Literals + 1 + LengthCodes;
    private const int DistanceCodes = 30;
    private const int BitLengthCodes = 19;
    private const int HeapSize = 2 * LiteralCodes + 1;

    private static readonly byte[] LengthExtra = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static readonly byte[] DistanceExtra = [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
    private static readonly byte[] BitLengthExtra = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 7];
    private static readonly byte[] BitLengthOrder = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    // Bảng tĩnh của zlib (tr_static_init).
    private static readonly byte[] LengthCode = new byte[256];
    private static readonly int[] LengthBase = new int[LengthCodes];
    private static readonly byte[] DistanceCode = new byte[512];
    private static readonly int[] DistanceBase = new int[DistanceCodes];
    private static readonly Node[] StaticLiteral = new Node[LiteralCodes + 2];
    private static readonly Node[] StaticDistance = new Node[DistanceCodes];

    private readonly byte* _window;
    private readonly ushort* _head;
    private readonly ushort* _prev;
    private readonly ushort* _symbolDistance;
    private readonly byte* _symbolLength;
    private readonly Node[] _literal = new Node[HeapSize];
    private readonly Node[] _distance = new Node[2 * DistanceCodes + 1];
    private readonly Node[] _bitLength = new Node[2 * BitLengthCodes + 1];
    private readonly int[] _heap = new int[HeapSize];
    private readonly byte[] _depth = new byte[HeapSize];
    private readonly ushort[] _lengthCount = new ushort[16];

    private int _heapLength;
    private int _heapMax;
    private long _optimalBits;
    private long _staticBits;
    private int _symbols;
    private byte* _output;
    private int _written;
    private ulong _bits;
    private int _bitCount;

    /// <summary>Một nút cây Huffman: <see cref="A"/> là tần suất rồi mã, <see cref="B"/> là nút cha rồi độ dài (như union của zlib).</summary>
    private struct Node
    {
        public ushort A;
        public ushort B;
    }

    static Ps4Deflate()
    {
        var length = 0;
        for (var code = 0; code < LengthCodes - 1; code++)
        {
            LengthBase[code] = length;
            for (var n = 0; n < 1 << LengthExtra[code]; n++)
            {
                LengthCode[length++] = (byte)code;
            }
        }

        LengthCode[255] = LengthCodes - 1;
        var distance = 0;
        for (var code = 0; code < 16; code++)
        {
            DistanceBase[code] = distance;
            for (var n = 0; n < 1 << DistanceExtra[code]; n++)
            {
                DistanceCode[distance++] = (byte)code;
            }
        }

        distance >>= 7;
        for (var code = 16; code < DistanceCodes; code++)
        {
            DistanceBase[code] = distance << 7;
            for (var n = 0; n < 1 << (DistanceExtra[code] - 7); n++)
            {
                DistanceCode[256 + distance++] = (byte)code;
            }
        }

        var counts = new ushort[16];
        for (var n = 0; n < StaticLiteral.Length; n++)
        {
            var bits = n <= 143 ? 8 : n <= 255 ? 9 : n <= 279 ? 7 : 8;
            StaticLiteral[n].B = (ushort)bits;
            counts[bits]++;
        }

        GenerateCodes(StaticLiteral, StaticLiteral.Length - 1, counts);
        for (var n = 0; n < DistanceCodes; n++)
        {
            StaticDistance[n].B = 5;
            StaticDistance[n].A = (ushort)Reverse((uint)n, 5);
        }
    }

    public Ps4Deflate()
    {
        _window = (byte*)NativeMemory.AllocZeroed(MaxInput + MaxMatch + 16);
        _head = (ushort*)NativeMemory.Alloc(HashSize * sizeof(ushort));
        _prev = (ushort*)NativeMemory.AllocZeroed(WindowSize * sizeof(ushort));
        _symbolDistance = (ushort*)NativeMemory.Alloc((SymbolLimit + 1) * sizeof(ushort));
        _symbolLength = (byte*)NativeMemory.Alloc(SymbolLimit + 1);
    }

    ~Ps4Deflate() => Free();

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private bool _freed;

    private void Free()
    {
        if (_freed)
        {
            return;
        }

        _freed = true;
        NativeMemory.Free(_window);
        NativeMemory.Free(_head);
        NativeMemory.Free(_prev);
        NativeMemory.Free(_symbolDistance);
        NativeMemory.Free(_symbolLength);
    }

    /// <summary>
    /// Nén <paramref name="input"/> (≤ 64 KiB) vào <paramref name="output"/> (cần ≥ <paramref name="limit"/> + 80 KiB). Trả về số byte, hoặc 0
    /// khi kết quả lớn hơn <paramref name="limit"/> (khối được để nguyên, không cần nén cho xong).
    /// </summary>
    public int Compress(ReadOnlySpan<byte> input, Span<byte> output, int limit)
    {
        ObjectDisposedException.ThrowIf(_freed, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(input.Length, MaxInput);
        ArgumentOutOfRangeException.ThrowIfLessThan(output.Length, limit + 0x14000);
        input.CopyTo(new Span<byte>(_window, MaxInput));
        new Span<byte>(_window + input.Length, MaxMatch + 16).Clear();
        new Span<ushort>(_head, HashSize).Clear();
        fixed (byte* target = output)
        {
            _output = target;
            _written = 0;
            _bits = 0;
            _bitCount = 0;
            target[_written++] = 0x48;
            target[_written++] = 0x89;
            InitBlock();
            if (!Deflate(input.Length, limit))
            {
                return 0;
            }

            var adler = Adler32(_window, input.Length);
            target[_written++] = (byte)(adler >> 24);
            target[_written++] = (byte)(adler >> 16);
            target[_written++] = (byte)(adler >> 8);
            target[_written++] = (byte)adler;
            return _written > limit ? 0 : _written;
        }
    }

    private static uint Adler32(byte* data, int length)
    {
        uint a = 1, b = 0;
        while (length > 0)
        {
            var run = Math.Min(length, 5552);
            length -= run;
            for (; run > 0; run--)
            {
                a += *data++;
                b += a;
            }

            a %= 65521;
            b %= 65521;
        }

        return b << 16 | a;
    }

    // ── deflate_slow ────────────────────────────────────────────────────────────────────────────────────────────────

    private bool Deflate(int total, int limit)
    {
        var window = _window;
        var head = _head;
        var prev = _prev;
        int start = 0, blockStart = 0, matchLength = MinMatch - 1, matchStart = 0;
        var available = false;

        // Chỉ để biết zlib còn giữ đầu khối trong cửa sổ trượt hay không (quyết định khối "stored").
        int slideBase = 0, windowEnd = Math.Min(total, 2 * WindowSize);
        while (true)
        {
            if (windowEnd - start < MinLookahead)
            {
                if (start - slideBase >= WindowSize + MaxDistance)
                {
                    slideBase += WindowSize;
                }

                windowEnd = Math.Min(total, slideBase + 2 * WindowSize);
            }

            var lookahead = total - start;
            if (lookahead == 0)
            {
                break;
            }

            var hashHead = 0;
            if (lookahead >= MinMatch)
            {
                hashHead = Insert(window, head, prev, start);
            }

            var previousLength = matchLength;
            var previousMatch = matchStart;
            matchLength = MinMatch - 1;
            if (hashHead != 0 && previousLength < MaxLazy && start - hashHead <= MaxDistance)
            {
                matchLength = LongestMatch(window, prev, start, hashHead, previousLength, lookahead, ref matchStart);
            }

            if (previousLength >= MinMatch && matchLength <= previousLength)
            {
                var maxInsert = total - MinMatch;
                var full = Tally(start - 1 - previousMatch, previousLength - MinMatch);
                for (var n = previousLength - 2; n != 0; n--)
                {
                    if (++start <= maxInsert)
                    {
                        Insert(window, head, prev, start);
                    }
                }

                available = false;
                matchLength = MinMatch - 1;
                start++;
                if (full)
                {
                    FlushBlock(blockStart, start - blockStart, blockStart >= slideBase, false);
                    blockStart = start;
                    if (_written > limit)
                    {
                        return false;
                    }
                }
            }
            else if (available)
            {
                if (Tally(0, window[start - 1]))
                {
                    FlushBlock(blockStart, start - blockStart, blockStart >= slideBase, false);
                    blockStart = start;
                    if (_written > limit)
                    {
                        return false;
                    }
                }

                start++;
            }
            else
            {
                available = true;
                start++;
            }
        }

        if (available)
        {
            Tally(0, window[start - 1]);
        }

        FlushBlock(blockStart, start - blockStart, blockStart >= slideBase, true);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Insert(byte* window, ushort* head, ushort* prev, int position)
    {
        var hash = ((window[position] << 10) ^ (window[position + 1] << 5) ^ window[position + 2]) & HashMask;
        int previous = head[hash];
        prev[position & WindowMask] = (ushort)previous;
        head[hash] = (ushort)position;
        return previous;
    }

    private static int LongestMatch(byte* window, ushort* prev, int start, int candidate, int previousLength, int lookahead, ref int matchStart)
    {
        var scan = window + start;
        var best = previousLength;
        var chain = previousLength >= GoodLength ? MaxChain >> 2 : MaxChain;
        var nice = Math.Min(NiceLength, lookahead);
        var limit = start > MaxDistance ? start - MaxDistance : 0;
        var tail = Unsafe.ReadUnaligned<ushort>(scan + best - 1);
        var first = Unsafe.ReadUnaligned<ushort>(scan);
        do
        {
            var match = window + candidate;
            if (Unsafe.ReadUnaligned<ushort>(match + best - 1) != tail || Unsafe.ReadUnaligned<ushort>(match) != first)
            {
                continue;
            }

            var length = 2;
            while (length < MaxMatch)
            {
                var difference = Unsafe.ReadUnaligned<ulong>(scan + length) ^ Unsafe.ReadUnaligned<ulong>(match + length);
                if (difference != 0)
                {
                    length += System.Numerics.BitOperations.TrailingZeroCount(difference) >> 3;
                    break;
                }

                length += 8;
            }

            length = Math.Min(length, MaxMatch);
            if (length > best)
            {
                matchStart = candidate;
                best = length;
                if (length >= nice)
                {
                    break;
                }

                tail = Unsafe.ReadUnaligned<ushort>(scan + best - 1);
            }
        }
        while ((candidate = prev[candidate & WindowMask]) > limit && --chain != 0);

        return Math.Min(best, lookahead);
    }

    // ── trees.c ─────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Ghi một ký tự (<paramref name="distance"/> = 0) hoặc một lần khớp; true khi khối đã đầy.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Tally(int distance, int value)
    {
        _symbolDistance[_symbols] = (ushort)distance;
        _symbolLength[_symbols++] = (byte)value;
        if (distance == 0)
        {
            _literal[value].A++;
        }
        else
        {
            _literal[LengthCode[value] + Literals + 1].A++;
            _distance[CodeOf(distance - 1)].A++;
        }

        return _symbols == SymbolLimit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CodeOf(int distance) => distance < 256 ? DistanceCode[distance] : DistanceCode[256 + (distance >> 7)];

    private void InitBlock()
    {
        for (var n = 0; n < LiteralCodes; n++)
        {
            _literal[n].A = 0;
        }

        for (var n = 0; n < DistanceCodes; n++)
        {
            _distance[n].A = 0;
        }

        for (var n = 0; n < BitLengthCodes; n++)
        {
            _bitLength[n].A = 0;
        }

        _literal[EndBlock].A = 1;
        _optimalBits = _staticBits = 0;
        _symbols = 0;
    }

    private void FlushBlock(int source, int length, bool inWindow, bool last)
    {
        var literalMax = BuildTree(_literal, StaticLiteral, LengthExtra, Literals + 1, LiteralCodes, 15);
        var distanceMax = BuildTree(_distance, StaticDistance, DistanceExtra, 0, DistanceCodes, 15);
        ScanTree(_literal, literalMax);
        ScanTree(_distance, distanceMax);
        BuildTree(_bitLength, null, BitLengthExtra, 0, BitLengthCodes, 7);
        var lengths = BitLengthCodes - 1;
        while (lengths >= 3 && _bitLength[BitLengthOrder[lengths]].B == 0)
        {
            lengths--;
        }

        _optimalBits += 3 * (lengths + 1) + 5 + 5 + 4;
        var optimal = (_optimalBits + 3 + 7) >> 3;
        var fixedSize = (_staticBits + 3 + 7) >> 3;
        optimal = Math.Min(optimal, fixedSize);
        var end = last ? 1 : 0;
        if (length + 4 <= optimal && inWindow)
        {
            SendBits(end, 3);
            WindUp();
            _output[_written++] = (byte)length;
            _output[_written++] = (byte)(length >> 8);
            _output[_written++] = (byte)~length;
            _output[_written++] = (byte)(~length >> 8);
            Buffer.MemoryCopy(_window + source, _output + _written, length, length);
            _written += length;
        }
        else if (fixedSize == optimal)
        {
            SendBits((1 << 1) + end, 3);
            CompressBlock(StaticLiteral, StaticDistance);
        }
        else
        {
            SendBits((2 << 1) + end, 3);
            SendBits(literalMax + 1 - 257, 5);
            SendBits(distanceMax, 5);
            SendBits(lengths + 1 - 4, 4);
            for (var rank = 0; rank <= lengths; rank++)
            {
                SendBits(_bitLength[BitLengthOrder[rank]].B, 3);
            }

            SendTree(_literal, literalMax);
            SendTree(_distance, distanceMax);
            CompressBlock(_literal, _distance);
        }

        InitBlock();
        if (last)
        {
            WindUp();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SendBits(int value, int count)
    {
        _bits |= (ulong)(uint)value << _bitCount;
        _bitCount += count;
        if (_bitCount >= 32)
        {
            Unsafe.WriteUnaligned(_output + _written, (uint)_bits);
            _written += 4;
            _bits >>= 32;
            _bitCount -= 32;
        }
    }

    private void WindUp()
    {
        while (_bitCount > 0)
        {
            _output[_written++] = (byte)_bits;
            _bits >>= 8;
            _bitCount -= 8;
        }

        _bits = 0;
        _bitCount = 0;
    }

    private void CompressBlock(Node[] literal, Node[] distances)
    {
        for (var i = 0; i < _symbols; i++)
        {
            int distance = _symbolDistance[i];
            int value = _symbolLength[i];
            if (distance == 0)
            {
                SendBits(literal[value].A, literal[value].B);
                continue;
            }

            int code = LengthCode[value];
            SendBits(literal[code + Literals + 1].A, literal[code + Literals + 1].B);
            int extra = LengthExtra[code];
            if (extra != 0)
            {
                SendBits(value - LengthBase[code], extra);
            }

            distance--;
            code = CodeOf(distance);
            SendBits(distances[code].A, distances[code].B);
            extra = DistanceExtra[code];
            if (extra != 0)
            {
                SendBits(distance - DistanceBase[code], extra);
            }
        }

        SendBits(literal[EndBlock].A, literal[EndBlock].B);
    }

    private int BuildTree(Node[] tree, Node[]? fixedTree, byte[] extra, int extraBase, int elements, int maxLength)
    {
        var maxCode = -1;
        _heapLength = 0;
        _heapMax = HeapSize;
        for (var n = 0; n < elements; n++)
        {
            if (tree[n].A != 0)
            {
                _heap[++_heapLength] = maxCode = n;
                _depth[n] = 0;
            }
            else
            {
                tree[n].B = 0;
            }
        }

        while (_heapLength < 2)
        {
            var forced = _heap[++_heapLength] = maxCode < 2 ? ++maxCode : 0;
            tree[forced].A = 1;
            _depth[forced] = 0;
            _optimalBits--;
            if (fixedTree != null)
            {
                _staticBits -= fixedTree[forced].B;
            }
        }

        for (var n = _heapLength / 2; n >= 1; n--)
        {
            SiftDown(tree, n);
        }

        var node = elements;
        do
        {
            var n = _heap[1];
            _heap[1] = _heap[_heapLength--];
            SiftDown(tree, 1);
            var m = _heap[1];
            _heap[--_heapMax] = n;
            _heap[--_heapMax] = m;
            tree[node].A = (ushort)(tree[n].A + tree[m].A);
            _depth[node] = (byte)(Math.Max(_depth[n], _depth[m]) + 1);
            tree[n].B = tree[m].B = (ushort)node;
            _heap[1] = node++;
            SiftDown(tree, 1);
        }
        while (_heapLength >= 2);

        _heap[--_heapMax] = _heap[1];
        GenerateLengths(tree, maxCode, fixedTree, extra, extraBase, maxLength);
        GenerateCodes(tree, maxCode, _lengthCount);
        return maxCode;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Smaller(Node[] tree, int n, int m) => tree[n].A < tree[m].A || (tree[n].A == tree[m].A && _depth[n] <= _depth[m]);

    private void SiftDown(Node[] tree, int k)
    {
        var value = _heap[k];
        var j = k << 1;
        while (j <= _heapLength)
        {
            if (j < _heapLength && Smaller(tree, _heap[j + 1], _heap[j]))
            {
                j++;
            }

            if (Smaller(tree, value, _heap[j]))
            {
                break;
            }

            _heap[k] = _heap[j];
            k = j;
            j <<= 1;
        }

        _heap[k] = value;
    }

    private void GenerateLengths(Node[] tree, int maxCode, Node[]? fixedTree, byte[] extra, int extraBase, int maxLength)
    {
        Array.Clear(_lengthCount);
        tree[_heap[_heapMax]].B = 0;
        int h, overflow = 0;
        for (h = _heapMax + 1; h < HeapSize; h++)
        {
            var n = _heap[h];
            var bits = tree[tree[n].B].B + 1;
            if (bits > maxLength)
            {
                bits = maxLength;
                overflow++;
            }

            tree[n].B = (ushort)bits;
            if (n > maxCode)
            {
                continue;
            }

            _lengthCount[bits]++;
            var extraBits = n >= extraBase ? extra[n - extraBase] : 0;
            long frequency = tree[n].A;
            _optimalBits += frequency * (bits + extraBits);
            if (fixedTree != null)
            {
                _staticBits += frequency * (fixedTree[n].B + extraBits);
            }
        }

        if (overflow == 0)
        {
            return;
        }

        do
        {
            var bits = maxLength - 1;
            while (_lengthCount[bits] == 0)
            {
                bits--;
            }

            _lengthCount[bits]--;
            _lengthCount[bits + 1] += 2;
            _lengthCount[maxLength]--;
            overflow -= 2;
        }
        while (overflow > 0);

        for (var bits = maxLength; bits != 0; bits--)
        {
            int n = _lengthCount[bits];
            while (n != 0)
            {
                var m = _heap[--h];
                if (m > maxCode)
                {
                    continue;
                }

                if (tree[m].B != bits)
                {
                    _optimalBits += ((long)bits - tree[m].B) * tree[m].A;
                    tree[m].B = (ushort)bits;
                }

                n--;
            }
        }
    }

    private static void GenerateCodes(Node[] tree, int maxCode, ushort[] counts)
    {
        Span<ushort> next = stackalloc ushort[16];
        var code = 0;
        for (var bits = 1; bits <= 15; bits++)
        {
            code = (code + counts[bits - 1]) << 1;
            next[bits] = (ushort)code;
        }

        for (var n = 0; n <= maxCode; n++)
        {
            int length = tree[n].B;
            if (length != 0)
            {
                tree[n].A = (ushort)Reverse(next[length]++, length);
            }
        }
    }

    private static uint Reverse(uint code, int length)
    {
        uint result = 0;
        do
        {
            result |= code & 1;
            code >>= 1;
            result <<= 1;
        }
        while (--length > 0);

        return result >> 1;
    }

    private void ScanTree(Node[] tree, int maxCode)
    {
        int previous = -1, next = tree[0].B, count = 0;
        var (maxCount, minCount) = next == 0 ? (138, 3) : (7, 4);
        tree[maxCode + 1].B = 0xFFFF;
        for (var n = 0; n <= maxCode; n++)
        {
            var current = next;
            next = tree[n + 1].B;
            if (++count < maxCount && current == next)
            {
                continue;
            }

            if (count < minCount)
            {
                _bitLength[current].A += (ushort)count;
            }
            else if (current != 0)
            {
                if (current != previous)
                {
                    _bitLength[current].A++;
                }

                _bitLength[16].A++;
            }
            else
            {
                _bitLength[count <= 10 ? 17 : 18].A++;
            }

            count = 0;
            previous = current;
            (maxCount, minCount) = next == 0 ? (138, 3) : current == next ? (6, 3) : (7, 4);
        }
    }

    private void SendTree(Node[] tree, int maxCode)
    {
        int previous = -1, next = tree[0].B, count = 0;
        var (maxCount, minCount) = next == 0 ? (138, 3) : (7, 4);
        for (var n = 0; n <= maxCode; n++)
        {
            var current = next;
            next = tree[n + 1].B;
            if (++count < maxCount && current == next)
            {
                continue;
            }

            if (count < minCount)
            {
                do
                {
                    SendBits(_bitLength[current].A, _bitLength[current].B);
                }
                while (--count != 0);
            }
            else if (current != 0)
            {
                if (current != previous)
                {
                    SendBits(_bitLength[current].A, _bitLength[current].B);
                    count--;
                }

                SendBits(_bitLength[16].A, _bitLength[16].B);
                SendBits(count - 3, 2);
            }
            else if (count <= 10)
            {
                SendBits(_bitLength[17].A, _bitLength[17].B);
                SendBits(count - 3, 3);
            }
            else
            {
                SendBits(_bitLength[18].A, _bitLength[18].B);
                SendBits(count - 11, 7);
            }

            count = 0;
            previous = current;
            (maxCount, minCount) = next == 0 ? (138, 3) : current == next ? (6, 3) : (7, 4);
        }
    }
}
