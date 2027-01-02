//! NAPS: bảng cho biết từng đoạn của ảnh trong nằm ở đâu trong `pfs_image.dat` và nén ra sao.
//!
//! Mỗi đoạn tối đa 256 KiB, nén Kraken riêng, không vắt qua hai tệp.

use super::kraken::{HALF, Kraken, Mode};
use crate::package::bad;
use crate::{
    Result,
    bytes::{u32_at, u64_at},
};

const UNIT: u64 = 1 << 18;
const FILE_CONTINUES: u8 = 0x40;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Span {
    /// Vị trí và độ dài trong `pfs_image.dat`.
    pub packed: u64,
    pub packed_len: u32,
    /// Vị trí và độ dài trong ảnh trong.
    pub plain: u64,
    pub plain_len: u32,
    /// Số sector AES-XTS của khối 64 KiB chứa byte nén đầu tiên; chỉ dùng khi lớp ngoài mã hoá.
    pub sector: u32,
    /// Độ dài nén của 128 KiB đầu.
    first: u32,
    even: u8,
    odd: u8,
    kde: u8,
    shuffle: u8,
}

#[derive(Debug, Default)]
pub(super) struct Layout {
    pub spans: Vec<Span>,
    /// Vị trí bắt đầu của từng tệp trong ảnh trong.
    pub files: Vec<u64>,
    pub size: u64,
    shuffles: Vec<[u8; 8]>,
}

/// Một dòng của bảng khối nén.
#[derive(Clone, Copy)]
struct Info(u128);

impl Info {
    fn bits(self, at: u32, len: u32) -> u32 {
        u32::try_from((self.0 >> at) & ((1 << len) - 1)).unwrap_or(0)
    }
    /// Dòng đầu mỗi loạt: vị trí tuyệt đối thay vì một khối nén.
    fn is_run(self) -> bool {
        self.bits(18, 1) != 0
    }
    fn is_end(self) -> bool {
        !self.is_run() && self.bits(19, 1) != 0
    }
    fn packed_mod(self) -> u32 {
        self.bits(0, 18)
    }
    fn plain_mod(self) -> u32 {
        self.bits(20, 18)
    }
}

/// Hiệu của hai vị trí chỉ còn 18 bit cuối.
fn delta(next: u32, last: u32) -> u32 {
    if next > last { next - last } else { next + (1 << 18) - last }
}

impl Layout {
    pub(super) fn parse(blob: &[u8]) -> Result<Self> {
        if blob.len() < 16 {
            return Err(bad("bảng NAPS quá ngắn"));
        }
        let (a, b) = (u64_at(blob, 0), u64_at(blob, 8));
        let field = |v: u64, at: u32, len: u32| usize::try_from((v >> at) & ((1 << len) - 1)).unwrap_or(0);
        if a >> 55 != 0 || b >> 48 != 0 {
            return Err(bad("header NAPS lạ"));
        }
        let (files, shuffles, units) = (field(a, 0, 24) + 1, field(a, 28, 4), field(a, 32, 23) + 1);
        let (blocks, infos) = (field(b, 0, 24), field(b, 24, 24) + 2);
        let shuffle_at = 16 + blocks * 8;
        let file_at = shuffle_at + shuffles * 8;
        let index_at = file_at + files * 6;
        let info_at = (index_at + units.div_ceil(8) * 10).next_multiple_of(8);
        let table = blob.get(info_at..info_at + infos * 9).ok_or_else(|| bad("bảng NAPS bị cụt"))?;
        let info = |i: usize| -> Result<Info> {
            let raw = table.get(i * 9..i * 9 + 9).ok_or_else(|| bad("bảng NAPS trỏ ra ngoài"))?;
            Ok(Info(u128::from(u64_at(raw, 0)) | u128::from(raw[8]) << 64))
        };
        // Dòng khối nén đầu tiên của mỗi 256 KiB.
        let unit = |i: usize| -> usize {
            let at = index_at + i / 8 * 10;
            let delta = if i.is_multiple_of(8) { 0 } else { usize::from(blob[at + 2 + i % 8]) };
            (u32_at(&[blob[at], blob[at + 1], blob[at + 2], 0], 0) as usize) + delta
        };
        let bounds: Vec<(u64, u8)> = blob[file_at..index_at].as_chunks::<6>().0.iter().map(|e| (u64::from(u32_at(e, 0)) | u64::from(e[4]) << 32, e[5])).collect();
        let mut layout = Self {
            spans: Vec::with_capacity(infos),
            files: bounds.iter().map(|b| b.0).collect(),
            size: bounds.last().map_or(0, |b| b.0),
            shuffles: blob[shuffle_at..file_at].as_chunks::<8>().0.to_vec(),
        };
        for pair in bounds.windows(2) {
            let ((start, kind), (end, _)) = (pair[0], pair[1]);
            if end < start {
                return Err(bad("bảng NAPS đi lùi"));
            }
            if kind & FILE_CONTINUES == 0 && end > start {
                let index = usize::try_from(start / UNIT).unwrap_or(usize::MAX);
                if index >= units {
                    return Err(bad("bảng NAPS trỏ ra ngoài"));
                }
                let last = if index + 1 < units { unit(index + 1) } else { infos };
                let wanted = u32::try_from(start % UNIT).unwrap_or(0);
                let first = (unit(index)..last.min(infos)).find(|i| info(*i).is_ok_and(|e| !e.is_run() && !e.is_end() && e.plain_mod() == wanted));
                layout.file(start, end, first.ok_or_else(|| bad("bảng NAPS thiếu khối đầu của một tệp"))?, info)?;
            }
        }
        Ok(layout)
    }

    fn file(&mut self, mut at: u64, end: u64, mut i: usize, info: impl Fn(usize) -> Result<Info>) -> Result<()> {
        while at < end {
            let now = info(i)?;
            if now.is_run() {
                i += 1;
                continue;
            }
            let next = info(i + 1)?;
            let boundary = if next.is_run() { info(i + 2)? } else { next };
            if now.is_end() || boundary.is_run() {
                return Err(bad("bảng NAPS kết thúc sớm"));
            }
            let packed_len = delta(next.packed_mod(), now.packed_mod());
            let plain_len = delta(boundary.plain_mod(), now.plain_mod());
            if at + u64::from(plain_len) > end {
                return Err(bad("khối NAPS vắt qua hai tệp"));
            }
            let run = if i > 0 { Some(info(i - 1)?).filter(|r| r.is_run()) } else { None };
            let (packed, sector) = match (run, self.spans.last()) {
                (Some(run), _) => (u64::from(run.bits(50, 22)) << 18 | u64::from(now.packed_mod()), run.bits(20, 28)),
                (None, Some(last)) => {
                    let packed = last.packed + u64::from(last.packed_len);
                    let crossed = u32::try_from((packed >> 16) - (last.packed >> 16)).unwrap_or(0);
                    (packed, last.sector.wrapping_add(crossed))
                }
                (None, None) => return Err(bad("khối NAPS đầu tiên không có vị trí")),
            };
            let byte = |at, len| u8::try_from(now.bits(at, len)).unwrap_or(0);
            self.spans.push(Span {
                packed,
                packed_len,
                plain: at,
                plain_len,
                sector,
                first: now.bits(38, 17) + 1,
                even: byte(55, 3),
                odd: byte(58, 3),
                kde: byte(61, 6),
                shuffle: byte(68, 4),
            });
            at += u64::from(plain_len);
            i += 1;
        }
        Ok(())
    }

    /// Các đoạn giao với `[at, at + len)`. Giữa hai đoạn có thể có lỗ: phần đó toàn số 0.
    pub(super) fn covering(&self, at: u64, len: u64) -> std::ops::Range<usize> {
        let first = self.spans.partition_point(|s| s.plain + u64::from(s.plain_len) <= at);
        let last = self.spans.partition_point(|s| s.plain < at + len);
        first..last.max(first)
    }
}

/// Bộ giải nén của một luồng.
#[derive(Default)]
pub(super) struct Decoder {
    kraken: Kraken,
    unshuffled: Vec<u8>,
}

impl Decoder {
    /// `packed` và `out` dài đúng như `span` ghi.
    pub(super) fn decode(&mut self, layout: &Layout, span: &Span, packed: &[u8], out: &mut [u8]) -> Result<()> {
        let fail = |why: &str| bad(format!("khối ở {:#x} {why}", span.packed));
        if span.kde != 0 {
            return Err(fail("dùng kiểu dự đoán KDE, chưa hỗ trợ"));
        }
        if span.is_zero() {
            out.fill(0);
        } else if packed.len() == out.len() {
            out.copy_from_slice(packed);
        } else {
            let mode = |bits: u8| Mode { lz: bits & 4 != 0, delta: bits & 2 != 0 };
            self.kraken.decode(packed, span.first as usize, [mode(span.even), mode(span.odd)], out).ok_or_else(|| fail("giải nén không được"))?;
        }
        if span.shuffle != 0 {
            let fields = layout.shuffles.get(usize::from(span.shuffle) - 1).ok_or_else(|| fail("dùng kiểu xáo byte không có trong bảng"))?;
            self.unshuffled.clear();
            self.unshuffled.extend_from_slice(out);
            for (from, to) in self.unshuffled.chunks(0x1_0000).zip(out.chunks_mut(0x1_0000)) {
                unshuffle(fields, from, to).ok_or_else(|| fail("dùng kiểu xáo byte lạ"))?;
            }
        }
        Ok(())
    }
}

impl Span {
    /// Đoạn toàn số 0 được SDK rút còn 8 hoặc 16 byte.
    fn is_zero(&self) -> bool {
        let short = (self.odd == 1 && self.packed_len == 16) || (self.odd == 0 && self.packed_len == 8 && self.plain_len as usize <= HALF);
        short && self.plain_len > self.packed_len && self.first == 8 && self.even == 1 && self.kde == 0 && self.shuffle == 0
    }
}

/// `fields`: độ dài từng trường trong một phần tử; dữ liệu lưu gom theo trường.
fn unshuffle(fields: &[u8; 8], from: &[u8], to: &mut [u8]) -> Option<()> {
    let used = fields.iter().take_while(|f| **f != 0).map(|f| usize::from(*f));
    let stride: usize = used.clone().sum();
    if stride == 0 {
        to.copy_from_slice(from);
        return Some(());
    }
    if stride != 8 && stride != 16 {
        return None;
    }
    let count = from.len() / stride;
    let (mut at, mut column) = (0, 0);
    for field in used {
        for row in 0..count {
            to[row * stride + column..][..field].copy_from_slice(&from[at..at + field]);
            at += field;
        }
        column += field;
    }
    to[at..].copy_from_slice(&from[at..]);
    Some(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unshuffle_restores_interleaved_fields() {
        let mut out = [0u8; 18];
        // Hai phần tử 8 byte, trường 2 + 6, thừa 2 byte.
        unshuffle(&[2, 6, 0, 0, 0, 0, 0, 0], b"abABcdefghCDEFGHyz", &mut out).expect("xáo");
        assert_eq!(&out, b"abcdefghABCDEFGHyz");
        assert!(unshuffle(&[3, 0, 0, 0, 0, 0, 0, 0], &[0; 8], &mut [0; 8]).is_none());
    }

    #[test]
    fn short_or_odd_tables_are_errors() {
        assert!(Layout::parse(&[0; 8]).is_err());
        assert!(Layout::parse(&[0; 40]).is_err());
        assert!(Layout::parse(&[0xFF; 4096]).is_err());
    }
}
