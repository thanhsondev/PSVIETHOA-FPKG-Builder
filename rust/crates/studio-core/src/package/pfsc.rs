//! Tệp nén PFSC: chia khối bằng nhau, mỗi khối nén zlib riêng hoặc để nguyên. Có ở ảnh `.ffpfsc`, và ở vài gói PS5 không do
//! SDK đóng.

use flate2::{Decompress, FlushDecompress, Status};

use super::ReadAt;
use crate::{
    Error, Result,
    bytes::{u32_at, u64_at},
};

pub(crate) const HEAD: usize = 48;
/// Khối nhỏ nhất mà zlib có thể ra.
const SMALLEST: u64 = 6;

fn bad(why: impl std::fmt::Display) -> Error {
    Error::corrupt(format!("PFSC hỏng ({why})"))
}

#[derive(Debug, Clone, Copy)]
pub(crate) struct Head {
    pub block: u64,
    /// Bảng vị trí khối, và nơi dữ liệu bắt đầu.
    pub table: u64,
    start: u64,
    /// Cỡ gốc của tệp.
    pub len: u64,
}

impl Head {
    pub(crate) fn parse(raw: &[u8; HEAD]) -> Result<Self> {
        if !raw.starts_with(b"PFSC") {
            return Err(bad("thiếu dấu PFSC"));
        }
        match u32_at(raw, 4) {
            0 => {}
            2 => return Err(Error::invalid("tệp nén PFSC bằng Kraken, chưa hỗ trợ: chỉ đọc được bản nén zlib")),
            other => return Err(bad(format!("kiểu lạ {other}"))),
        }
        let head = Self { block: u64::from(u32_at(raw, 12)), table: u64_at(raw, 24), start: u64_at(raw, 32), len: u64_at(raw, 40) };
        if head.block != u64_at(raw, 16) || !(4096..=2 << 20).contains(&head.block) || !head.block.is_power_of_two() {
            return Err(bad("cỡ khối"));
        }
        let fits = head.table >= HEAD as u64 && head.start >= head.table && head.marks().checked_mul(8).is_some_and(|n| n <= head.start - head.table);
        if fits { Ok(head) } else { Err(bad("bảng khối")) }
    }

    /// Số mốc trong bảng: mỗi khối một mốc, thêm một mốc cuối.
    pub(crate) fn marks(&self) -> u64 {
        self.len.div_ceil(self.block) + 1
    }

    /// Đọc các mốc liền nhau trong bảng; `end` là cỡ của cả tệp nén.
    pub(crate) fn map(&self, raw: &[u8], end: u64) -> Result<Box<[u64]>> {
        let map: Box<[u64]> = raw.as_chunks::<8>().0.iter().map(|b| u64::from_le_bytes(*b)).collect();
        let sane = map.first().is_some_and(|m| *m >= self.start)
            && map.last().is_some_and(|m| *m <= end)
            && map.windows(2).all(|w| w[1].checked_sub(w[0]).is_some_and(|n| (SMALLEST..=self.block).contains(&n)));
        if sane { Ok(map) } else { Err(bad("vị trí khối")) }
    }

    /// Giải một khối nén vào `out`, dài đúng một khối.
    pub(crate) fn inflate(&self, raw: &[u8], out: &mut [u8]) -> Result<()> {
        let mut zlib = Decompress::new(true);
        match zlib.decompress(raw, out, FlushDecompress::Finish) {
            Ok(Status::StreamEnd) if zlib.total_out() == self.block => Ok(()),
            _ => Err(bad("khối nén")),
        }
    }
}

/// Đọc `out.len()` byte của tệp gốc từ vị trí `at`. Tệp nén nằm liền mạch trong `source`, từ `start`, dài `packed` byte.
pub(crate) fn read(source: &mut impl ReadAt, start: u64, packed: u64, mut at: u64, mut out: &mut [u8]) -> Result<()> {
    if packed < HEAD as u64 || start.checked_add(packed).is_none() {
        return Err(bad("bị cụt"));
    }
    let mut raw = [0; HEAD];
    source.read_at(start, &mut raw)?;
    let head = Head::parse(&raw)?;
    let end = at.checked_add(out.len() as u64).filter(|end| *end <= head.len).ok_or_else(|| bad("ngắn hơn cỡ ghi trong gói"))?;
    if out.is_empty() {
        return Ok(());
    }
    let first = at / head.block;
    let marks = end.div_ceil(head.block) - first + 1;
    if head.table.checked_add((first + marks) * 8).is_none_or(|table_end| table_end > packed) {
        return Err(bad("bảng khối"));
    }
    let size = |v: u64| usize::try_from(v).map_err(|_| bad("quá lớn"));
    let mut table = vec![0; size(marks * 8)?];
    source.read_at(start + head.table + first * 8, &mut table)?;
    let (mut stored, mut plain) = (Vec::new(), vec![0; size(head.block)?]);
    for mark in head.map(&table, packed)?.windows(2) {
        let skip = size(at % head.block)?;
        let (now, later) = out.split_at_mut(out.len().min(plain.len() - skip));
        if mark[1] - mark[0] == head.block {
            source.read_at(start + mark[0] + skip as u64, now)?;
        } else {
            stored.resize(size(mark[1] - mark[0])?, 0);
            source.read_at(start + mark[0], &mut stored)?;
            head.inflate(&stored, &mut plain)?;
            now.copy_from_slice(&plain[skip..skip + now.len()]);
        }
        at += now.len() as u64;
        out = later;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    #![allow(clippy::unwrap_used, clippy::cast_possible_truncation, reason = "mã kiểm thử")]

    use std::io::Write as _;

    use super::*;

    const BLOCK: usize = 4096;

    struct Memory(Vec<u8>);

    impl ReadAt for Memory {
        fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
            let at = usize::try_from(at).unwrap();
            out.copy_from_slice(self.0.get(at..at + out.len()).ok_or_else(|| bad("đọc quá cuối"))?);
            Ok(())
        }
    }

    /// Hai khối nén được, một khối ngẫu nhiên để nguyên, một khối cuối không đầy.
    fn sample() -> (Vec<u8>, Vec<u8>) {
        let mut plain: Vec<u8> = (0..BLOCK * 2).map(|i| (i / 100) as u8).collect();
        let mut seed = 1u32;
        plain.extend((0..BLOCK).map(|_| {
            seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
            (seed >> 24) as u8
        }));
        plain.extend([7; 1000]);
        let (mut out, mut map) = (vec![0u8; 256], Vec::new());
        for block in plain.chunks(BLOCK) {
            map.push(out.len() as u64);
            let mut full = block.to_vec();
            full.resize(BLOCK, 0);
            let mut zlib = flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
            zlib.write_all(&full).unwrap();
            let packed = zlib.finish().unwrap();
            out.extend(if packed.len() < BLOCK { packed } else { full });
        }
        map.push(out.len() as u64);
        out[..4].copy_from_slice(b"PFSC");
        out[12..16].copy_from_slice(&(BLOCK as u32).to_le_bytes());
        for (at, v) in [(16, BLOCK as u64), (24, 48), (32, 256), (40, plain.len() as u64)] {
            out[at..at + 8].copy_from_slice(&v.to_le_bytes());
        }
        for (i, mark) in map.iter().enumerate() {
            out[48 + i * 8..][..8].copy_from_slice(&mark.to_le_bytes());
        }
        (plain, out)
    }

    #[test]
    fn any_range_reads_back() {
        let (plain, packed) = sample();
        let len = packed.len() as u64;
        // Đặt giữa một nguồn lớn hơn, như trong gói.
        let mut source = Memory([vec![0xEE; 77], packed, vec![0xEE; 50]].concat());
        for (at, n) in [(0, plain.len()), (0, 1), (4095, 2), (5000, 6000), (8192, 4096), (9000, 10), (12288, 1000), (plain.len(), 0)] {
            let mut out = vec![0; n];
            read(&mut source, 77, len, at as u64, &mut out).unwrap();
            assert!(out == plain[at..at + n], "đoạn {at}+{n}");
        }
        assert!(read(&mut source, 77, len, plain.len() as u64 - 1, &mut [0; 2]).is_err());
    }

    #[test]
    fn broken_files_are_errors() {
        let (plain, packed) = sample();
        for i in 0..packed.len().min(400) {
            for value in [0, 0xFF] {
                let mut broken = packed.clone();
                broken[i] = value;
                let len = broken.len() as u64;
                let _ = read(&mut Memory(broken), 0, len, 0, &mut vec![0; plain.len()]);
            }
        }
        for cut in [0, 10, 48, 60, 256, packed.len() - 1] {
            assert!(read(&mut Memory(packed[..cut].to_vec()), 0, cut as u64, 0, &mut vec![0; plain.len()]).is_err(), "cắt còn {cut}");
        }
    }
}
