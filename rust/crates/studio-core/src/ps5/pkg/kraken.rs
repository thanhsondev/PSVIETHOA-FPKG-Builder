//! Giải khối Kraken kiểu PS5: không có header, thông số nằm trong bảng NAPS. Bộ giải phần cứng của PS5 chỉ nhận mảng
//! để nguyên và mảng Huffman, nên các kiểu mã hoá khác của Kraken trên PC không cần có ở đây.
//!
//! Dữ liệu gói là thứ không tin được: mọi chỗ sai trả về `None`, không đọc hay ghi ngoài vùng đệm.

/// Mỗi khối chia làm hai nửa nén riêng nhưng chung lịch sử.
pub(super) const HALF: usize = 0x2_0000;
const CODE_BITS: u32 = 11;
/// Chỗ bắt đầu của các mã dài n bit trong danh sách ký hiệu.
const CODE_START: [usize; 12] = [0, 0, 2, 6, 14, 30, 62, 126, 254, 510, 766, 1022];

/// Dòng bit đọc từ bit cao, đi tới hoặc đi lùi. Đọc quá đầu mút thì được số 0.
#[derive(Clone, Copy)]
struct Bits<'a> {
    data: &'a [u8],
    at: usize,
    back: bool,
}

impl<'a> Bits<'a> {
    fn forward(data: &'a [u8]) -> Self {
        Self { data, at: 0, back: false }
    }

    fn backward(data: &'a [u8]) -> Self {
        Self { data, at: 0, back: true }
    }

    fn peek(&self) -> u32 {
        let byte = self.at / 8;
        let word = if self.back {
            let end = self.data.len().saturating_sub(byte);
            match end.checked_sub(8).and_then(|start| self.data[start..end].as_array::<8>()) {
                Some(b) => u64::from_le_bytes(*b),
                None => {
                    let mut b = [0u8; 8];
                    b[8 - end..].copy_from_slice(&self.data[..end]);
                    u64::from_le_bytes(b)
                }
            }
        } else {
            let rest = self.data.get(byte..).unwrap_or_default();
            match rest.first_chunk::<8>() {
                Some(b) => u64::from_be_bytes(*b),
                None => {
                    let mut b = [0u8; 8];
                    b[..rest.len()].copy_from_slice(rest);
                    u64::from_be_bytes(b)
                }
            }
        };
        ((word << (self.at % 8)) >> 32) as u32
    }

    /// `n` từ 0 đến 32.
    fn take(&mut self, n: u32) -> u32 {
        let v = if n == 0 { 0 } else { self.peek() >> (32 - n) };
        self.at += n as usize;
        v
    }

    fn bytes(&self) -> usize {
        self.at.div_ceil(8)
    }

    /// Số bit 0 đứng trước bit 1 kế tiếp; nuốt luôn cả bit 1.
    fn zeros(&mut self) -> Option<u32> {
        let mut n = 0;
        while self.at < self.data.len() * 8 {
            let z = self.peek().leading_zeros();
            if z < 32 {
                self.at += z as usize + 1;
                return Some(n + z);
            }
            self.at += 32;
            n += 32;
        }
        None
    }

    fn distance(&mut self, code: u8) -> i32 {
        let code = u32::from(code);
        let n = if code < 0xF0 { (code >> 4) + 4 } else { code - 0xF0 + 4 };
        let high = 1 << n | self.take(n);
        let d = if code < 0xF0 { (high << 4) + (code & 15) - 248 } else { 8_322_816 + (high << 12) + self.take(12) };
        d.cast_signed()
    }

    fn length(&mut self) -> Option<u32> {
        let z = self.peek().leading_zeros();
        if z > 12 {
            return None;
        }
        self.at += z as usize;
        Some(self.take(z + 7) - 64)
    }
}

#[derive(Default)]
pub(super) struct Kraken {
    literals: Vec<u8>,
    commands: Vec<u8>,
    distance_codes: Vec<u8>,
    distance_low: Vec<u8>,
    length_codes: Vec<u8>,
    distances: Vec<i32>,
    lengths: Vec<u32>,
    excess: Vec<u32>,
}

/// Cách nén của một nửa khối.
#[derive(Debug, Clone, Copy)]
pub(super) struct Mode {
    /// Có phép chép lại dữ liệu cũ; không thì cả nửa là một mảng Huffman.
    pub lz: bool,
    /// Chữ đơn lưu dạng hiệu với byte ở khoảng cách gần nhất.
    pub delta: bool,
}

impl Kraken {
    /// `first`: độ dài nén của nửa đầu, chỉ dùng khi `out` dài hơn một nửa.
    pub(super) fn decode(&mut self, src: &[u8], first: usize, modes: [Mode; 2], out: &mut [u8]) -> Option<()> {
        let split = if out.len() > HALF { first } else { src.len() };
        let (one, two) = src.split_at_checked(split)?;
        let mid = out.len().min(HALF);
        self.half(one, modes[0], out, 0, mid)?;
        if out.len() > mid { self.half(two, modes[1], out, mid, out.len()) } else { Some(()) }
    }

    fn half(&mut self, src: &[u8], mode: Mode, out: &mut [u8], start: usize, end: usize) -> Option<()> {
        let size = end - start;
        if src.len() == size {
            out[start..end].copy_from_slice(src);
        } else if mode.lz {
            self.tables(src, out, start, size)?;
            let from = if start == 0 { 8 } else { start };
            if mode.delta { self.replay::<true>(out, from, end)? } else { self.replay::<false>(out, from, end)? }
        } else {
            let used = array(src, size, &mut self.literals)?;
            if used != src.len() || self.literals.len() != size {
                return None;
            }
            out[start..end].copy_from_slice(&self.literals);
        }
        Some(())
    }

    fn tables(&mut self, src: &[u8], out: &mut [u8], start: usize, size: usize) -> Option<()> {
        let mut src = src;
        if start == 0 {
            // Tám byte đầu của khối để nguyên: khoảng cách ngắn nhất là 8.
            let (seed, rest) = src.split_at_checked(8)?;
            out.get_mut(..8)?.copy_from_slice(seed);
            src = rest;
        }
        // Độ dài lớn có thể nằm riêng ở cuối thay vì chung dòng bit với khoảng cách.
        let mut tail: Option<&[u8]> = None;
        let flag = *src.first()?;
        if flag & 0x80 != 0 {
            if flag & 0x40 != 0 {
                return None;
            }
            src = &src[1..];
            let mut n = usize::from(flag & 0x3F);
            if n > 31 {
                n += usize::from(*src.first()?) * 32;
                src = &src[1..];
            }
            let (body, extra) = src.split_at_checked(src.len().checked_sub(n)?)?;
            (src, tail) = (body, Some(extra));
        }
        let mut next = |limit: usize, to: &mut Vec<u8>| -> Option<()> {
            src = &src[array(src, limit, to)?..];
            Some(())
        };
        next(size, &mut self.literals)?;
        next(size, &mut self.commands)?;
        let scale = match *src.first()? {
            flag if flag & 0x80 != 0 => {
                src = &src[1..];
                i32::from(flag) - 127
            }
            _ => 0,
        };
        let mut next = |limit: usize, to: &mut Vec<u8>| -> Option<()> {
            src = &src[array(src, limit, to)?..];
            Some(())
        };
        next(self.commands.len(), &mut self.distance_codes)?;
        if scale > 1 {
            next(self.distance_codes.len(), &mut self.distance_low)?;
            if self.distance_low.len() != self.distance_codes.len() {
                return None;
            }
        }
        next(size / 4, &mut self.length_codes)?;
        self.numbers(src, tail, scale)
    }

    /// Khoảng cách và độ dài: mã 8 bit cộng phần lẻ lấy lần lượt từ hai dòng bit, một đi tới, một đi lùi.
    fn numbers(&mut self, src: &[u8], tail: Option<&[u8]>, scale: i32) -> Option<()> {
        let mut streams = [Bits::forward(src), Bits::backward(src)];
        let excess = if tail.is_some() {
            self.length_codes.iter().filter(|c| **c == 255).count()
        } else {
            let back = &mut streams[1];
            let z = back.peek().leading_zeros();
            if z > 18 {
                return None;
            }
            back.at += z as usize;
            back.take(z + 1) as usize - 1
        };
        if excess > HALF / 256 {
            return None;
        }
        self.distances.clear();
        for (i, &code) in self.distance_codes.iter().enumerate() {
            let bits = &mut streams[i & 1];
            self.distances.push(if scale == 0 {
                -bits.distance(code)
            } else {
                let n = u32::from(code >> 3);
                if n > 26 {
                    return None;
                }
                8 - ((8 + u32::from(code & 7)) << n | bits.take(n)).cast_signed()
            });
        }
        if scale > 1 {
            for (d, low) in self.distances.iter_mut().zip(&self.distance_low) {
                *d = d.wrapping_mul(scale).wrapping_sub(i32::from(*low));
            }
        }
        let mut other = tail.map(|t| [Bits::forward(t), Bits::backward(t)]);
        let long = other.as_mut().unwrap_or(&mut streams);
        self.excess.clear();
        for i in 0..excess {
            self.excess.push(long[i & 1].length()?);
        }
        if tail.is_none() && streams[0].bytes() + streams[1].bytes() != src.len() {
            return None;
        }
        let mut excess = self.excess.iter();
        self.lengths.clear();
        for &code in &self.length_codes {
            self.lengths.push(3 + u32::from(code) + if code == 255 { *excess.next()? } else { 0 });
        }
        excess.next().is_none().then_some(())
    }

    /// Dựng lại dữ liệu từ các lệnh "chép n chữ đơn rồi chép lại m byte cũ".
    fn replay<const DELTA: bool>(&self, out: &mut [u8], mut at: usize, end: usize) -> Option<()> {
        let mut literals = &self.literals[..];
        let mut lengths = self.lengths.iter();
        let mut distances = self.distances.iter();
        let mut recent = [-8i32; 3];
        for &command in &self.commands {
            let mut n = usize::from(command & 3);
            if n == 3 {
                n = *lengths.next()? as usize;
            }
            let (now, later) = literals.split_at_checked(n)?;
            if n > end.checked_sub(at)? {
                return None;
            }
            if DELTA {
                add_history(out, at, now, recent[0])?;
            } else if let (true, Some(from), Some(to)) = (n <= 16, literals.first_chunk::<16>(), out[at..].first_chunk_mut::<16>()) {
                *to = *from;
            } else {
                out[at..at + n].copy_from_slice(now);
            }
            literals = later;
            at += n;

            let index = usize::from(command >> 6);
            let distance = if index == 3 { *distances.next()? } else { recent[index] };
            recent.copy_within(0..index.min(2), 1);
            recent[0] = distance;

            let n = match command >> 2 & 15 {
                15 => 14 + *lengths.next()? as usize,
                n => usize::from(n) + 2,
            };
            if n > end - at {
                return None;
            }
            copy_match(out, at, n, distance)?;
            at += n;
        }
        if literals.len() != end.checked_sub(at)? || lengths.next().is_some() || distances.next().is_some() {
            return None;
        }
        if DELTA {
            add_history(out, at, literals, recent[0])?;
        } else {
            out[at..end].copy_from_slice(literals);
        }
        Some(())
    }
}

/// Vị trí nguồn của một phép chép ngược; `distance` âm.
fn source(at: usize, distance: i32) -> Option<usize> {
    at.checked_sub(usize::try_from(distance.checked_neg()?).ok().filter(|d| *d > 0)?)
}

fn copy_match(out: &mut [u8], at: usize, n: usize, distance: i32) -> Option<()> {
    let from = source(at, distance)?;
    if at - from >= 8 && at + n + 8 <= out.len() {
        // Được ghi lố tối đa 7 byte: phần đó sẽ bị ghi đè ngay sau.
        for i in (0..n).step_by(8) {
            let word = *out[from + i..].first_chunk::<8>()?;
            *out[at + i..].first_chunk_mut::<8>()? = word;
        }
    } else {
        for i in 0..n {
            out[at + i] = out[from + i];
        }
    }
    Some(())
}

fn add_history(out: &mut [u8], at: usize, literals: &[u8], distance: i32) -> Option<()> {
    let from = source(at, distance)?;
    let step = at - from;
    // Từng đoạn không chồng lên nguồn của chính nó, để trình dịch gộp thành phép tính vectơ.
    for (i, part) in literals.chunks(step).enumerate() {
        let (old, new) = out.split_at_mut(at + i * step);
        for ((to, lit), old) in new.iter_mut().zip(part).zip(&old[from + i * step..]) {
            *to = lit.wrapping_add(*old);
        }
    }
    Some(())
}

/// Giải một mảng byte vào `to`, trả về số byte nguồn đã dùng.
fn array(src: &[u8], limit: usize, to: &mut Vec<u8>) -> Option<usize> {
    to.clear();
    let byte = |i: usize| src.get(i).map(|b| usize::from(*b));
    let (b0, b1) = (byte(0)?, byte(1)?);
    let kind = b0 >> 4 & 7;
    let short = b0 & 0x80 != 0;
    if kind == 0 {
        let (head, size) = if short { (2, (b0 << 8 | b1) & 0xFFF) } else { (3, b0 << 16 | b1 << 8 | byte(2)?) };
        if size > limit {
            return None;
        }
        to.extend_from_slice(src.get(head..head + size)?);
        return Some(head + size);
    }
    let (head, packed, size) = if short {
        let v = b0 << 16 | b1 << 8 | byte(2)?;
        (3, v & 0x3FF, (v & 0x3FF) + (v >> 10 & 0x3FF) + 1)
    } else {
        let v = b1 << 24 | byte(2)? << 16 | byte(3)? << 8 | byte(4)?;
        let (packed, size) = (v & 0x3_FFFF, ((v >> 18 | b0 << 14) & 0x3_FFFF) + 1);
        if packed >= size {
            return None;
        }
        (5, packed, size)
    };
    let body = src.get(head..head + packed)?;
    if size > limit || (kind != 2 && kind != 4) {
        return None;
    }
    to.resize(size, 0);
    huffman(body, to, kind == 4)?;
    Some(head + packed)
}

/// `split`: hai nửa đầu ra nằm ở hai phần riêng của nguồn.
fn huffman(src: &[u8], out: &mut [u8], split: bool) -> Option<()> {
    let mut bits = Bits::forward(src);
    let mut codes = Codes { next: CODE_START, symbols: [0; 1280], count: 0 };
    match (bits.take(1), if bits.at == 1 { bits.peek() >> 31 } else { 0 }) {
        (0, _) => codes.read_old(&mut bits)?,
        (_, 0) => {
            bits.at += 1;
            codes.read_new(&mut bits)?;
        }
        _ => return None,
    }
    if codes.count == 1 {
        out.fill(codes.symbols[0]);
        return Some(());
    }
    let table = codes.table()?;
    let body = src.get(bits.bytes()..)?;
    let u16_of = |b: &[u8]| Some(usize::from(u16::from_le_bytes(*b.first_chunk()?)));
    if !split {
        return three_streams(body.get(2..)?, u16_of(body)?, out, &table);
    }
    let (one, two) = out.split_at_mut(out.len().div_ceil(2));
    let size = u16_of(body)? | usize::from(*body.get(2)?) << 16;
    let (left, right) = body.get(3..)?.split_at_checked(size)?;
    three_streams(left.get(2..)?, u16_of(left)?, one, &table)?;
    three_streams(right.get(2..)?, u16_of(right)?, two, &table)
}

/// Bảng tra 11 bit: độ dài mã ở byte cao, ký hiệu ở byte thấp.
type Table = [u16; 1 << CODE_BITS];

/// Ba dòng bit đan nhau: một từ đầu tới `mid`, một từ cuối đi lùi, một từ `mid` đi tới. Bit thấp trước.
fn three_streams(src: &[u8], mid: usize, out: &mut [u8], table: &Table) -> Option<()> {
    const PER_LOAD: usize = 5; // 5 × 11 bit vừa trong 57 bit chắc chắn có sau khi bỏ phần lẻ của byte
    let (a, b) = src.split_at_checked(mid)?;
    let mut at = [0usize; 3];
    let ahead = |s: &[u8], bit: usize| -> u64 {
        let rest = s.get(bit / 8..).unwrap_or_default();
        let word = rest.first_chunk::<8>().map_or_else(
            || {
                let mut b = [0u8; 8];
                b[..rest.len()].copy_from_slice(rest);
                u64::from_le_bytes(b)
            },
            |b| u64::from_le_bytes(*b),
        );
        word >> (bit % 8)
    };
    let behind = |s: &[u8], bit: usize| -> u64 {
        let end = s.len().saturating_sub(bit / 8);
        let word = s[..end].last_chunk::<8>().map_or_else(
            || {
                let mut b = [0u8; 8];
                b[8 - end..].copy_from_slice(&s[..end]);
                u64::from_be_bytes(b)
            },
            |b| u64::from_be_bytes(*b),
        );
        word >> (bit % 8)
    };
    for block in out.chunks_mut(PER_LOAD * 3) {
        let mut words = [ahead(a, at[0]), behind(b, at[1]), ahead(b, at[2])];
        for group in block.chunks_mut(3) {
            for ((to, word), at) in group.iter_mut().zip(&mut words).zip(&mut at) {
                let code = table[(*word & ((1 << CODE_BITS) - 1)) as usize];
                let [len, symbol] = code.to_be_bytes();
                *to = symbol;
                *word >>= len;
                *at += usize::from(len);
            }
        }
    }
    let [one, two, three] = at.map(|bit| bit.div_ceil(8));
    (one == a.len() && two + three == b.len()).then_some(())
}

struct Codes {
    next: [usize; 12],
    symbols: [u8; 1280],
    count: usize,
}

impl Codes {
    fn add(&mut self, len: usize, symbol: usize) -> Option<()> {
        let slot = self.next.get_mut(len).filter(|_| len > 0)?;
        // Mỗi độ dài có chỗ riêng cho 256 ký hiệu, trừ các mã ngắn: nhiều hơn 2^n mã n bit là sai.
        if len < 11 && *slot >= CODE_START[len + 1] {
            return None;
        }
        *self.symbols.get_mut(*slot)? = u8::try_from(symbol).ok()?;
        *slot += 1;
        Some(())
    }

    fn read_old(&mut self, bits: &mut Bits) -> Option<()> {
        /// Số dạng Elias gamma rút gọn, bắt đầu từ 1.
        fn run(bits: &mut Bits) -> Option<usize> {
            let z = bits.peek().leading_zeros();
            if z > 7 { None } else { Some(bits.take(2 * (z + 1)) as usize - 1) }
        }
        if bits.take(1) == 0 {
            let count = bits.take(8) as usize;
            if count == 1 {
                self.symbols[0] = u8::try_from(bits.take(8)).ok()?;
            } else {
                let width = bits.take(3);
                if count == 0 || width > 4 {
                    return None;
                }
                for _ in 0..count {
                    let symbol = bits.take(8) as usize;
                    self.add(bits.take(width) as usize + 1, symbol)?;
                }
            }
            self.count = count;
            return Some(());
        }
        let mut symbol = 0;
        let mut average = 32i32;
        let forced = bits.take(2);
        let limit = 20 >> forced;
        let mut skip = bits.take(1) == 0;
        loop {
            if skip {
                symbol += run(bits)?;
                if symbol >= 256 {
                    break;
                }
            }
            skip = true;
            let count = run(bits)?;
            if symbol + count > 256 {
                return None;
            }
            self.count += count;
            for _ in 0..count {
                let z = bits.peek().leading_zeros();
                if z > limit {
                    return None;
                }
                let v = bits.take(z + forced + 1).cast_signed() + ((z.cast_signed() - 1) << forced);
                let len = (-(v & 1) ^ (v >> 1)) + ((average + 2) >> 2);
                average = len + ((3 * average + 2) >> 2);
                self.add(usize::try_from(len).ok()?, symbol)?;
                symbol += 1;
            }
            if symbol == 256 {
                break;
            }
        }
        (symbol == 256 && self.count >= 2).then_some(())
    }

    fn read_new(&mut self, bits: &mut Bits) -> Option<()> {
        let width = bits.take(2);
        let count = bits.take(8) as usize + 1;
        let extra = fluff(bits, count)?;
        let mut values = [0u8; 528];
        for v in &mut values[..count + extra] {
            *v = u8::try_from(bits.zeros()?).ok()?;
        }
        for v in &mut values[..count] {
            *v = u8::try_from(u32::from(*v) << width | bits.take(width)).ok()?;
        }
        let mut sum = 30i32;
        for v in &mut values[..count] {
            let d = i32::from(*v);
            let d = -(d & 1) ^ (d >> 1);
            let len = d + (sum >> 2) + 1;
            *v = u8::try_from(len).ok().filter(|n| (1..=11).contains(n))?;
            sum += d;
        }
        // Các đoạn ký hiệu liên tiếp có mặt: khoảng trống rồi đến độ dài đoạn.
        let (lengths, widths) = values.split_at(count);
        let mut lengths = lengths.iter();
        let mut widths = widths[..extra].iter().map(|w| u32::from(*w));
        let mut symbol = 0usize;
        let gap = |bits: &mut Bits, w: u32| if w < 8 { Some(bits.take(w + 1) as usize + (1 << (w + 1)) - 1) } else { None };
        if extra & 1 != 0 {
            symbol = gap(bits, widths.next()?)?;
        }
        let mut left = count;
        for _ in 0..extra / 2 {
            let w = widths.next()?;
            if w > 8 {
                return None;
            }
            let run = bits.take(w) as usize + (1 << w);
            left = left.checked_sub(run).filter(|n| *n > 0)?;
            for _ in 0..run {
                self.add(usize::from(*lengths.next()?), symbol)?;
                symbol += 1;
            }
            symbol += gap(bits, widths.next()?)?;
        }
        for len in lengths {
            self.add(usize::from(*len), symbol)?;
            symbol += 1;
        }
        self.count = count;
        Some(())
    }

    fn table(&self) -> Option<Table> {
        let mut table = [0u16; 1 << CODE_BITS];
        let mut code = 0usize;
        for len in 1..=11u32 {
            let step = 1 << (CODE_BITS - len);
            for &symbol in &self.symbols[CODE_START[len as usize]..self.next[len as usize]] {
                let entry = u16::from_be_bytes([u8::try_from(len).ok()?, symbol]);
                for i in code..code + step {
                    *table.get_mut(i.reverse_bits() >> (usize::BITS - CODE_BITS))? = entry;
                }
                code += step;
                if code > table.len() {
                    return None;
                }
            }
        }
        (code == table.len()).then_some(table)
    }
}

/// Số đoạn ký hiệu, mã hoá với số bit vừa đủ cho giá trị lớn nhất có thể.
fn fluff(bits: &mut Bits, count: usize) -> Option<usize> {
    if count == 256 {
        return Some(0);
    }
    let max = u32::try_from(2 * (257 - count).min(count)).ok()?;
    let width = (max - 1).ilog2() + 1;
    let v = bits.peek() >> (32 - width);
    let short = (1 << width) - max;
    let (used, v) = if v >> 1 >= short { (width, v - short) } else { (width - 1, v >> 1) };
    bits.at += used as usize;
    Some(v as usize)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bits_read_both_ways_and_pad_with_zero() {
        let data = [0xA5, 0x0F, 0x80];
        let mut f = Bits::forward(&data);
        assert_eq!((f.take(4), f.take(8), f.take(4), f.take(16)), (0xA, 0x50, 0xF, 0x8000));
        let mut b = Bits::backward(&data);
        assert_eq!((b.take(8), b.take(8), b.take(8), b.take(8)), (0x80, 0x0F, 0xA5, 0));
        let mut z = Bits::forward(&data);
        assert_eq!((z.zeros(), z.zeros(), z.zeros()), (Some(0), Some(1), Some(2)));
        assert_eq!(Bits::forward(&[0, 0]).zeros(), None);
    }

    #[test]
    fn matches_may_overlap_themselves() {
        let mut out = *b"abcdefgh________________";
        copy_match(&mut out, 8, 10, -8).expect("chép");
        assert_eq!(&out[..18], b"abcdefghabcdefghab");
        assert!(copy_match(&mut out, 8, 4, -9).is_none());
        assert!(copy_match(&mut out, 8, 4, 0).is_none());
    }

    #[test]
    fn garbage_never_panics() {
        let mut seed = 1u32;
        let mut kraken = Kraken::default();
        let mut out = vec![0u8; 0x2_1000];
        for round in 0..20_000usize {
            let src: Vec<u8> = (0..20 + round % 300)
                .map(|_| {
                    seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                    // Ít bit hơn thì hay lọt qua các kiểm tra đầu.
                    seed.to_le_bytes()[3] & seed.to_le_bytes()[2]
                })
                .collect();
            let mode = Mode { lz: round & 1 == 0, delta: round & 2 == 0 };
            let len = if round % 5 == 0 { out.len() } else { 0x1000 };
            let _ = kraken.decode(&src, 10, [mode; 2], &mut out[..len]);
        }
    }
}
