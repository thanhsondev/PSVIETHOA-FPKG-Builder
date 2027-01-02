//! Nén zlib giống từng byte với công cụ của Sony cho PFS của PS4: mức 6, cửa sổ 4 KiB (windowBits 12), memLevel 8, mỗi khối tối đa 64 KiB.
//! Cửa sổ 4 KiB và cách chia khối Huffman phải đúng như zlib thì gói mới khớp, nên thuật toán được viết lại ở đây.
//!
//! Chép từ lõi PS4 của nhóm PSVIETHOA (C#, GPL-3.0), vốn chuyển từ deflate.c / trees.c của zlib 1.2.x, đã sửa: chỉ còn mức 6, đầu vào nằm trọn
//! trong bộ nhớ, không có cửa sổ trượt. zlib © 1995-2022 Jean-loup Gailly và Mark Adler, giấy phép zlib: phần mềm cung cấp nguyên trạng, không bảo
//! đảm; được dùng, sửa và phân phối lại tự do miễn là không nhận sai nguồn gốc, ghi rõ bản đã sửa (tệp này là bản đã sửa) và giữ thông báo này.
#![allow(clippy::needless_range_loop, reason = "bảng mã đánh số như trong zlib, dùng chỉ số dễ đối chiếu hơn")]
#![expect(clippy::cast_possible_truncation, reason = "mọi vị trí, độ dài và tần suất đều nhỏ hơn 64 KiB như trong zlib")]

use std::sync::LazyLock;

pub(super) const MAX_INPUT: usize = 0x10000;

const WINDOW: usize = 1 << 12;
const WINDOW_MASK: usize = WINDOW - 1;
const HASH_SIZE: usize = 1 << 15;
const HASH_MASK: usize = HASH_SIZE - 1;
const MIN_MATCH: usize = 3;
const MAX_MATCH: usize = 258;
const MIN_LOOKAHEAD: usize = MAX_MATCH + MIN_MATCH + 1;
const MAX_DISTANCE: usize = WINDOW - MIN_LOOKAHEAD;
const SYMBOLS: usize = 1 << 14;
const GOOD_LENGTH: usize = 8;
const MAX_LAZY: usize = 16;
const NICE_LENGTH: usize = 128;
const MAX_CHAIN: usize = 128;
/// Vùng đệm sau dữ liệu để so 8 byte một lần mà không đọc quá mảng.
const BUFFER: usize = MAX_INPUT + MAX_MATCH + 16;

const LITERALS: usize = 256;
const END_BLOCK: usize = 256;
const LENGTH_CODES: usize = 29;
const LITERAL_CODES: usize = LITERALS + 1 + LENGTH_CODES;
const DISTANCE_CODES: usize = 30;
const BIT_LENGTH_CODES: usize = 19;
const HEAP: usize = 2 * LITERAL_CODES + 1;

const LENGTH_EXTRA: [u8; LENGTH_CODES] = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
const DISTANCE_EXTRA: [u8; DISTANCE_CODES] = [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
const BIT_LENGTH_EXTRA: [u8; BIT_LENGTH_CODES] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 7];
const BIT_LENGTH_ORDER: [usize; BIT_LENGTH_CODES] = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

/// Một nút cây Huffman: `a` là tần suất rồi mã, `b` là nút cha rồi độ dài (như union của zlib).
#[derive(Clone, Copy, Default)]
struct Node {
    a: u16,
    b: u16,
}

/// Bảng tĩnh của zlib (`tr_static_init`).
struct Tables {
    length_code: [u8; 256],
    length_base: [u16; LENGTH_CODES],
    distance_code: [u8; 512],
    distance_base: [u16; DISTANCE_CODES],
    literal: [Node; LITERAL_CODES + 2],
    distance: [Node; DISTANCE_CODES],
}

static TABLES: LazyLock<Tables> = LazyLock::new(|| {
    let mut t = Tables {
        length_code: [0; 256],
        length_base: [0; LENGTH_CODES],
        distance_code: [0; 512],
        distance_base: [0; DISTANCE_CODES],
        literal: [Node::default(); LITERAL_CODES + 2],
        distance: [Node::default(); DISTANCE_CODES],
    };
    let mut length = 0usize;
    for code in 0..LENGTH_CODES - 1 {
        t.length_base[code] = length as u16;
        for _ in 0..1usize << LENGTH_EXTRA[code] {
            t.length_code[length] = code as u8;
            length += 1;
        }
    }
    // Độ dài 258 có mã riêng, không kèm bit nào.
    t.length_code[255] = LENGTH_CODES as u8 - 1;
    t.length_base[LENGTH_CODES - 1] = 255;
    let mut distance = 0usize;
    for code in 0..16 {
        t.distance_base[code] = distance as u16;
        for _ in 0..1usize << DISTANCE_EXTRA[code] {
            t.distance_code[distance] = code as u8;
            distance += 1;
        }
    }
    distance >>= 7;
    for code in 16..DISTANCE_CODES {
        t.distance_base[code] = (distance << 7) as u16;
        for _ in 0..1usize << (DISTANCE_EXTRA[code] - 7) {
            t.distance_code[256 + distance] = code as u8;
            distance += 1;
        }
    }
    let mut counts = [0u16; 16];
    for (n, node) in t.literal.iter_mut().enumerate() {
        node.b = match n {
            ..=143 => 8,
            144..=255 => 9,
            256..=279 => 7,
            _ => 8,
        };
        counts[usize::from(node.b)] += 1;
    }
    generate_codes(&mut t.literal, &counts);
    for (n, node) in t.distance.iter_mut().enumerate() {
        *node = Node { a: reverse(n as u32, 5), b: 5 };
    }
    t
});

fn reverse(code: u32, length: u32) -> u16 {
    (code.reverse_bits() >> (32 - length)) as u16
}

fn generate_codes(tree: &mut [Node], counts: &[u16; 16]) {
    let mut next = [0u16; 16];
    let mut code = 0u32;
    for bits in 1..16 {
        code = (code + u32::from(counts[bits - 1])) << 1;
        next[bits] = code as u16;
    }
    for node in tree {
        if node.b != 0 {
            let at = &mut next[usize::from(node.b)];
            node.a = reverse(u32::from(*at), u32::from(node.b));
            *at = at.wrapping_add(1);
        }
    }
}

fn code_of(t: &Tables, distance: usize) -> usize {
    usize::from(if distance < 256 { t.distance_code[distance] } else { t.distance_code[(256 + (distance >> 7)) & 511] })
}

/// Luồng bit đầu ra.
#[derive(Default)]
struct Bits {
    out: Vec<u8>,
    bits: u64,
    count: u32,
}

impl Bits {
    #[inline(always)]
    fn send(&mut self, value: u32, count: u32) {
        self.bits |= u64::from(value) << self.count;
        self.count += count;
        if self.count >= 32 {
            self.out.extend_from_slice(&(self.bits as u32).to_le_bytes());
            self.bits >>= 32;
            self.count -= 32;
        }
    }

    #[inline(always)]
    fn node(&mut self, node: Node) {
        self.send(u32::from(node.a), u32::from(node.b));
    }

    fn wind_up(&mut self) {
        let bytes = self.count.div_ceil(8) as usize;
        self.out.extend_from_slice(&self.bits.to_le_bytes()[..bytes]);
        (self.bits, self.count) = (0, 0);
    }
}

/// Chỗ dựng cây Huffman.
struct Builder {
    heap: [u16; HEAP],
    depth: [u8; HEAP],
    counts: [u16; 16],
    length: usize,
    max: usize,
    optimal: i64,
    fixed: i64,
}

impl Builder {
    fn build<const N: usize>(&mut self, tree: &mut [Node; N], fixed: Option<&[Node]>, extra: &[u8], base: usize, elements: usize, limit: usize) -> usize {
        let mut top: isize = -1;
        (self.length, self.max) = (0, HEAP);
        for (n, node) in tree[..elements].iter_mut().enumerate() {
            if node.a != 0 {
                self.length += 1;
                self.heap[self.length] = n as u16;
                top = n as isize;
                self.depth[n] = 0;
            } else {
                node.b = 0;
            }
        }
        while self.length < 2 {
            let forced = if top < 2 {
                top += 1;
                top.unsigned_abs()
            } else {
                0
            };
            self.length += 1;
            self.heap[self.length] = forced as u16;
            tree[forced].a = 1;
            self.depth[forced] = 0;
            self.optimal -= 1;
            if let Some(fixed) = fixed {
                self.fixed -= i64::from(fixed[forced].b);
            }
        }
        for n in (1..=self.length / 2).rev() {
            self.sift_down(tree, n);
        }
        let mut node = elements;
        loop {
            let n = usize::from(self.heap[1]);
            self.heap[1] = self.heap[self.length];
            self.length -= 1;
            self.sift_down(tree, 1);
            let m = usize::from(self.heap[1]);
            self.max -= 2;
            self.heap[self.max + 1] = n as u16;
            self.heap[self.max] = m as u16;
            tree[node].a = tree[n].a.wrapping_add(tree[m].a);
            self.depth[node] = self.depth[n].max(self.depth[m]) + 1;
            tree[n].b = node as u16;
            tree[m].b = node as u16;
            self.heap[1] = node as u16;
            node += 1;
            self.sift_down(tree, 1);
            if self.length < 2 {
                break;
            }
        }
        self.max -= 1;
        self.heap[self.max] = self.heap[1];
        let top = top.unsigned_abs();
        self.lengths(tree, top, fixed, extra, base, limit);
        generate_codes(&mut tree[..=top], &self.counts);
        top
    }

    fn smaller(&self, tree: &[Node], n: u16, m: u16) -> bool {
        let (n, m) = (usize::from(n), usize::from(m));
        tree[n].a < tree[m].a || (tree[n].a == tree[m].a && self.depth[n] <= self.depth[m])
    }

    fn sift_down(&mut self, tree: &[Node], mut k: usize) {
        let value = self.heap[k];
        let mut j = k << 1;
        while j <= self.length {
            if j < self.length && self.smaller(tree, self.heap[j + 1], self.heap[j]) {
                j += 1;
            }
            if self.smaller(tree, value, self.heap[j]) {
                break;
            }
            self.heap[k] = self.heap[j];
            k = j;
            j <<= 1;
        }
        self.heap[k] = value;
    }

    fn lengths(&mut self, tree: &mut [Node], top: usize, fixed: Option<&[Node]>, extra: &[u8], base: usize, limit: usize) {
        self.counts = [0; 16];
        tree[usize::from(self.heap[self.max])].b = 0;
        let mut overflow = 0i32;
        for h in self.max + 1..HEAP {
            let n = usize::from(self.heap[h]);
            let mut bits = usize::from(tree[usize::from(tree[n].b)].b) + 1;
            if bits > limit {
                bits = limit;
                overflow += 1;
            }
            tree[n].b = bits as u16;
            if n > top {
                continue;
            }
            self.counts[bits] += 1;
            let more = if n >= base { usize::from(extra[n - base]) } else { 0 };
            let frequency = i64::from(tree[n].a);
            self.optimal += frequency * (bits + more) as i64;
            if let Some(fixed) = fixed {
                self.fixed += frequency * (usize::from(fixed[n].b) + more) as i64;
            }
        }
        if overflow == 0 {
            return;
        }
        while overflow > 0 {
            let mut bits = limit - 1;
            while self.counts[bits] == 0 {
                bits -= 1;
            }
            self.counts[bits] -= 1;
            self.counts[bits + 1] += 2;
            self.counts[limit] -= 1;
            overflow -= 2;
        }
        let mut h = HEAP;
        for bits in (1..=limit).rev() {
            let mut left = self.counts[bits];
            while left != 0 {
                h -= 1;
                let m = usize::from(self.heap[h]);
                if m > top {
                    continue;
                }
                if usize::from(tree[m].b) != bits {
                    self.optimal += (bits as i64 - i64::from(tree[m].b)) * i64::from(tree[m].a);
                    tree[m].b = bits as u16;
                }
                left -= 1;
            }
        }
    }
}

/// Một lượt lặp độ dài mã: (độ dài, số lần, có phải lần đầu gặp).
fn runs(tree: &[Node], top: usize, mut each: impl FnMut(usize, u32, bool)) {
    let limits = |current: Option<u16>, next: u16| match next {
        0 => (138, 3),
        n if current == Some(n) => (6, 3),
        _ => (7, 4),
    };
    let (mut previous, mut next, mut count) = (None, tree[0].b, 0u32);
    let (mut most, mut least) = limits(None, next);
    for n in 0..=top {
        let current = next;
        next = tree[n + 1].b;
        count += 1;
        if count < most && current == next {
            continue;
        }
        if count < least {
            (0..count).for_each(|_| each(usize::from(current), 0, false));
        } else if current != 0 {
            if previous != Some(current) {
                each(usize::from(current), 0, false);
                each(16, count - 1, true);
            } else {
                each(16, count, true);
            }
        } else {
            each(if count <= 10 { 17 } else { 18 }, count, true);
        }
        count = 0;
        previous = Some(current);
        (most, least) = limits(Some(current), next);
    }
}

/// Bộ nén dùng lại được, mỗi luồng một cái.
pub(super) struct Deflate {
    window: Box<[u8; BUFFER]>,
    head: Box<[u16; HASH_SIZE]>,
    prev: Box<[u16; WINDOW]>,
    distances: Box<[u16; SYMBOLS]>,
    values: Box<[u8; SYMBOLS]>,
    symbols: usize,
    literal: [Node; HEAP],
    distance: [Node; 2 * DISTANCE_CODES + 1],
    bit_length: [Node; 2 * BIT_LENGTH_CODES + 1],
    builder: Builder,
    bits: Bits,
}

impl Deflate {
    pub(super) fn new() -> Self {
        Self {
            window: Box::new([0; BUFFER]),
            head: Box::new([0; HASH_SIZE]),
            prev: Box::new([0; WINDOW]),
            distances: Box::new([0; SYMBOLS]),
            values: Box::new([0; SYMBOLS]),
            symbols: 0,
            literal: [Node::default(); HEAP],
            distance: [Node::default(); 2 * DISTANCE_CODES + 1],
            bit_length: [Node::default(); 2 * BIT_LENGTH_CODES + 1],
            builder: Builder { heap: [0; HEAP], depth: [0; HEAP], counts: [0; 16], length: 0, max: 0, optimal: 0, fixed: 0 },
            bits: Bits { out: Vec::with_capacity(2 * MAX_INPUT), bits: 0, count: 0 },
        }
    }

    /// Nén `input` (≤ 64 KiB). `None` khi kết quả lớn hơn `limit`: khối được để nguyên, không nén cho xong.
    pub(super) fn compress(&mut self, input: &[u8], limit: usize) -> Option<&[u8]> {
        assert!(input.len() <= MAX_INPUT, "khối nén PFS tối đa 64 KiB");
        self.window[..input.len()].copy_from_slice(input);
        self.window[input.len()..(input.len() + MAX_MATCH + 16)].fill(0);
        self.head.fill(0);
        self.bits.out.clear();
        (self.bits.bits, self.bits.count) = (0, 0);
        self.bits.out.extend_from_slice(&[0x48, 0x89]);
        self.init_block();
        if !self.deflate(input.len(), limit) {
            return None;
        }
        self.bits.out.extend_from_slice(&adler32(input).to_be_bytes());
        (self.bits.out.len() <= limit).then_some(&self.bits.out)
    }

    /// `deflate_slow` của zlib.
    fn deflate(&mut self, total: usize, limit: usize) -> bool {
        let t = &*TABLES;
        let (mut start, mut block, mut length, mut found) = (0usize, 0usize, MIN_MATCH - 1, 0usize);
        let mut available = false;
        // Chỉ để biết zlib còn giữ đầu khối trong cửa sổ trượt hay không (quyết định khối "stored").
        let (mut base, mut end) = (0usize, total.min(2 * WINDOW));
        loop {
            if end - start < MIN_LOOKAHEAD {
                if start - base >= WINDOW + MAX_DISTANCE {
                    base += WINDOW;
                }
                end = total.min(base + 2 * WINDOW);
            }
            let lookahead = total - start;
            if lookahead == 0 {
                break;
            }
            let hash_head = if lookahead >= MIN_MATCH { self.insert(start) } else { 0 };
            let (previous, previous_match) = (length, found);
            length = MIN_MATCH - 1;
            if hash_head != 0 && previous < MAX_LAZY && start - hash_head <= MAX_DISTANCE {
                length = self.longest_match(start, hash_head, previous, lookahead, &mut found);
            }
            let full = if previous >= MIN_MATCH && length <= previous {
                let full = self.tally(t, start - 1 - previous_match, (previous - MIN_MATCH) as u8);
                for _ in 0..previous - 2 {
                    start += 1;
                    if start + MIN_MATCH <= total {
                        self.insert(start);
                    }
                }
                available = false;
                length = MIN_MATCH - 1;
                start += 1;
                full.then_some(start)
            } else if available {
                let full = self.tally(t, 0, self.window[start - 1]);
                start += 1;
                full.then_some(start - 1)
            } else {
                available = true;
                start += 1;
                None
            };
            if let Some(stop) = full {
                self.flush(t, block, stop - block, block >= base, false);
                block = stop;
                if self.bits.out.len() > limit {
                    return false;
                }
            }
        }
        if available {
            self.tally(t, 0, self.window[start - 1]);
        }
        self.flush(t, block, start - block, block >= base, true);
        true
    }

    #[inline(always)]
    fn insert(&mut self, position: usize) -> usize {
        let w = &self.window[position..position + 3];
        let hash = ((usize::from(w[0]) << 10) ^ (usize::from(w[1]) << 5) ^ usize::from(w[2])) & HASH_MASK;
        let previous = self.head[hash];
        self.prev[position & WINDOW_MASK] = previous;
        self.head[hash] = position as u16;
        usize::from(previous)
    }

    #[inline(always)]
    fn longest_match(&self, start: usize, mut candidate: usize, previous: usize, lookahead: usize, found: &mut usize) -> usize {
        let window = &self.window[..];
        let pair = |at: usize| -> u16 { window.get(at..at + 2).map_or(0, |b| u16::from_le_bytes([b[0], b[1]])) };
        let scan = &window[start..start + MAX_MATCH + 8];
        let mut best = previous;
        let mut chain = if previous >= GOOD_LENGTH { MAX_CHAIN >> 2 } else { MAX_CHAIN };
        let nice = NICE_LENGTH.min(lookahead);
        let limit = start.saturating_sub(MAX_DISTANCE);
        let mut tail = pair(start + best - 1);
        let first = pair(start);
        loop {
            if pair(candidate + best - 1) == tail && pair(candidate) == first {
                let other = &window[candidate..candidate + MAX_MATCH + 8];
                let mut length = 2;
                while length < MAX_MATCH {
                    let eight = |from: &[u8]| from[length..].first_chunk::<8>().map_or(0, |b| u64::from_le_bytes(*b));
                    let difference = eight(scan) ^ eight(other);
                    if difference != 0 {
                        length += (difference.trailing_zeros() >> 3) as usize;
                        break;
                    }
                    length += 8;
                }
                length = length.min(MAX_MATCH);
                if length > best {
                    *found = candidate;
                    best = length;
                    if length >= nice {
                        break;
                    }
                    tail = pair(start + best - 1);
                }
            }
            candidate = usize::from(self.prev[candidate & WINDOW_MASK]);
            chain -= 1;
            if candidate <= limit || chain == 0 {
                break;
            }
        }
        best.min(lookahead)
    }

    /// Ghi một ký tự (`distance` = 0) hoặc một lần khớp; `true` khi khối đã đầy.
    #[inline(always)]
    fn tally(&mut self, t: &Tables, distance: usize, value: u8) -> bool {
        self.distances[self.symbols & (SYMBOLS - 1)] = distance as u16;
        self.values[self.symbols & (SYMBOLS - 1)] = value;
        self.symbols += 1;
        if distance == 0 {
            self.literal[usize::from(value)].a += 1;
        } else {
            self.literal[usize::from(t.length_code[usize::from(value)]) + LITERALS + 1].a += 1;
            self.distance[code_of(t, distance - 1)].a += 1;
        }
        self.symbols == SYMBOLS - 1
    }

    fn init_block(&mut self) {
        self.literal[..LITERAL_CODES].iter_mut().for_each(|n| n.a = 0);
        self.distance[..DISTANCE_CODES].iter_mut().for_each(|n| n.a = 0);
        self.bit_length[..BIT_LENGTH_CODES].iter_mut().for_each(|n| n.a = 0);
        self.literal[END_BLOCK].a = 1;
        (self.builder.optimal, self.builder.fixed) = (0, 0);
        self.symbols = 0;
    }

    fn flush(&mut self, t: &Tables, source: usize, length: usize, in_window: bool, last: bool) {
        let literal_top = self.builder.build(&mut self.literal, Some(&t.literal), &LENGTH_EXTRA, LITERALS + 1, LITERAL_CODES, 15);
        let distance_top = self.builder.build(&mut self.distance, Some(&t.distance), &DISTANCE_EXTRA, 0, DISTANCE_CODES, 15);
        self.literal[literal_top + 1].b = 0xFFFF;
        self.distance[distance_top + 1].b = 0xFFFF;
        runs(&self.literal, literal_top, |code, _, _| self.bit_length[code].a += 1);
        runs(&self.distance, distance_top, |code, _, _| self.bit_length[code].a += 1);
        self.builder.build(&mut self.bit_length, None, &BIT_LENGTH_EXTRA, 0, BIT_LENGTH_CODES, 7);
        let mut lengths = BIT_LENGTH_CODES - 1;
        while lengths >= 3 && self.bit_length[BIT_LENGTH_ORDER[lengths]].b == 0 {
            lengths -= 1;
        }
        self.builder.optimal += 3 * (lengths as i64 + 1) + 5 + 5 + 4;
        let fixed = (self.builder.fixed + 3 + 7) >> 3;
        let optimal = ((self.builder.optimal + 3 + 7) >> 3).min(fixed);
        let end = u32::from(last);
        if length as i64 + 4 <= optimal && in_window {
            self.bits.send(end, 3);
            self.bits.wind_up();
            self.bits.out.extend_from_slice(&(length as u16).to_le_bytes());
            self.bits.out.extend_from_slice(&(!(length as u16)).to_le_bytes());
            self.bits.out.extend_from_slice(&self.window[source..source + length]);
        } else if fixed == optimal {
            self.bits.send((1 << 1) + end, 3);
            send_symbols(&mut self.bits, t, &self.distances[..self.symbols], &self.values[..self.symbols], &t.literal, &t.distance);
        } else {
            self.bits.send((2 << 1) + end, 3);
            self.bits.send(literal_top as u32 + 1 - 257, 5);
            self.bits.send(distance_top as u32, 5);
            self.bits.send(lengths as u32 + 1 - 4, 4);
            for &code in &BIT_LENGTH_ORDER[..=lengths] {
                self.bits.send(u32::from(self.bit_length[code].b), 3);
            }
            for (tree, top) in [(&self.literal[..], literal_top), (&self.distance[..], distance_top)] {
                runs(tree, top, |code, count, repeat| {
                    self.bits.node(self.bit_length[code]);
                    match code {
                        16 if repeat => self.bits.send(count - 3, 2),
                        17 if repeat => self.bits.send(count - 3, 3),
                        18 if repeat => self.bits.send(count - 11, 7),
                        _ => {}
                    }
                });
            }
            send_symbols(&mut self.bits, t, &self.distances[..self.symbols], &self.values[..self.symbols], &self.literal, &self.distance);
        }
        self.init_block();
        if last {
            self.bits.wind_up();
        }
    }
}

fn send_symbols(bits: &mut Bits, t: &Tables, distances: &[u16], values: &[u8], literal: &[Node], tree: &[Node]) {
    for (&distance, &value) in distances.iter().zip(values) {
        if distance == 0 {
            bits.node(literal[usize::from(value)]);
            continue;
        }
        let code = usize::from(t.length_code[usize::from(value)]);
        bits.node(literal[code + LITERALS + 1]);
        bits.send(u32::from(value) - u32::from(t.length_base[code]), u32::from(LENGTH_EXTRA[code]));
        let distance = usize::from(distance) - 1;
        let code = code_of(t, distance);
        bits.node(tree[code]);
        bits.send(distance as u32 - u32::from(t.distance_base[code]), u32::from(DISTANCE_EXTRA[code]));
    }
    bits.node(literal[END_BLOCK]);
}

pub(super) fn adler32(data: &[u8]) -> u32 {
    let (mut a, mut b) = (1u32, 0u32);
    for run in data.chunks(5552) {
        for &byte in run {
            a += u32::from(byte);
            b += a;
        }
        a %= 65521;
        b %= 65521;
    }
    (b << 16) | a
}
