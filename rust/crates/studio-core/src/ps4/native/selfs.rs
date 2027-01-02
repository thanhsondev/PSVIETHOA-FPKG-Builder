//! Tệp chạy của PS4: nhận ELF / SELF, đọc phiên bản SDK (khối phiên bản cuối tệp) và gói ELF trần thành SELF giả như chương trình của Sony làm khi
//! đóng gói. Không có chữ ký thật nào ở đây: phần chữ ký của SELF giả toàn byte 0.
#![expect(clippy::cast_possible_truncation, reason = "ELF nằm trọn trong bộ nhớ, số segment dưới 65536")]

use sha2::{Digest as _, Sha256};

use crate::bytes::{be32_at, put_u16, put_u32, put_u64, u16_at, u32_at, u64_at};

const SELF_MAGIC: u32 = 0x1D3D_154F;
const ELF_MAGIC: u32 = 0x464C_457F;
const LOAD: u32 = 1;
const DYNAMIC_DATA: u32 = 0x6100_0000;
const RELRO: u32 = 0x6100_0010;
const COMMENT: u32 = 0x6FFF_FF00;
const VERSION: u32 = 0x6FFF_FF01;
const BLOCK: usize = 0x4000;
const LIBRARY: u16 = 0xFE18;
const PROGRAM_ROW: usize = 0x38;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Kind {
    Other,
    Elf,
    SelfFile,
}

#[derive(Clone, Copy)]
struct Segment {
    kind: u32,
    offset: usize,
    size: usize,
    index: usize,
}

/// Loại tệp theo 4 byte đầu.
pub(super) fn identify(head: &[u8]) -> Kind {
    match head.first_chunk().map(|b| u32::from_le_bytes(*b)) {
        Some(SELF_MAGIC) => Kind::SelfFile,
        Some(ELF_MAGIC) => Kind::Elf,
        _ => Kind::Other,
    }
}

fn segments(elf: &[u8]) -> Option<Vec<Segment>> {
    let head = elf.get(..0x40)?;
    let (table, size, count) = (usize::try_from(u64_at(head, 32)).ok()?, usize::from(u16_at(head, 54)), usize::from(u16_at(head, 56)));
    let row = |index: usize| {
        let row = elf.get(table.checked_add(index * size)?..)?.get(..40)?;
        Some(Segment { kind: u32_at(row, 0), offset: usize::try_from(u64_at(row, 8)).ok()?, size: usize::try_from(u64_at(row, 32)).ok()?, index })
    };
    (0..count).map(row).collect()
}

/// Phiên bản SDK cao nhất ghi trong tệp (0xMMmmrrrr), 0 nếu tệp không mang phiên bản.
pub(super) fn sdk_version(data: &[u8]) -> u32 {
    let find = || {
        let kind = identify(data);
        if kind == Kind::Other || data.len() < 0x40 {
            return None;
        }
        let elf = if kind == Kind::SelfFile { data.get(0x20 + 0x20 * usize::from(u16_at(data, 0x18))..)? } else { data };
        let version = segments(elf)?.into_iter().find(|s| s.kind == VERSION)?;
        // SELF: khối phiên bản nằm ngay sau phần có kích thước ghi trong header; ELF: theo vị trí của segment.
        let start = if kind == Kind::SelfFile { usize::try_from(u64_at(data, 0x10)).ok()? } else { version.offset };
        let mut blob = data.get(start..)?;
        blob = &blob[..version.size.min(blob.len())];
        let mut highest = 0;
        while let Some(length) = blob.first().map(|l| usize::from(*l)).filter(|l| *l >= 5 && blob.len() > *l) {
            highest = highest.max(be32_at(blob, length - 3));
            blob = &blob[1 + length..];
        }
        Some(highest)
    };
    find().unwrap_or(0)
}

/// ELF → SELF giả: mỗi segment nạp vào bộ nhớ thành hai mục (bảng băm trống rồi dữ liệu), sau đó là header mở rộng, khối phiên bản ở cuối.
///
/// `None` khi không phải ELF của PS4 (ELF của PS2, Linux… khiến chương trình của Sony dừng).
pub(super) fn make_fake_self(elf: &[u8]) -> Option<Vec<u8>> {
    let all = segments(elf)?;
    let kind = u16_at(elf, 16);
    let ours = elf[4] == 2 && elf[5] == 1 && u16_at(elf, 18) == 62 && matches!(kind, 0xFE00 | 0xFE10 | LIBRARY) && usize::from(u16_at(elf, 54)) == PROGRAM_ROW;
    let inside = |s: &Segment| s.offset.checked_add(s.size).is_some_and(|end| end <= elf.len());
    if !ours || !all.iter().all(inside) || !all.iter().any(|s| s.kind == LOAD) {
        return None;
    }
    let kept: Vec<_> = all.iter().filter(|s| matches!(s.kind, LOAD | RELRO | DYNAMIC_DATA) || (s.kind == COMMENT && s.size > 0)).collect();
    let entries = kept.len() * 2;
    let elf_at = 0x20 + 0x20 * entries;
    let extended_at = (elf_at + 0x40 + PROGRAM_ROW * all.len()).next_multiple_of(16);
    let header_size = extended_at + 0x40 + 0x30;
    let metadata_size = entries * 0x50 + 0x50 + 0x100;
    let mut position = header_size + metadata_size;
    let mut out = vec![0u8; 0x20];
    let mut layout = Vec::new();
    for s in &kept {
        let (hash_at, hash_size) = (position, s.size.div_ceil(BLOCK) * 0x20);
        let data_at = (position + hash_size).next_multiple_of(16);
        layout.push((s, hash_at, hash_size, data_at));
        position = (data_at + s.size).next_multiple_of(16);
    }
    let version = all.iter().find(|s| s.kind == VERSION).map_or(&[][..], |s| &elf[s.offset..s.offset + s.size]);
    out.resize(position + version.len(), 0);
    put_u32(&mut out, 0, SELF_MAGIC);
    out[4..12].copy_from_slice(&[0x00, 0x01, 0x01, 0x12, 0x01, 0x01, 0x00, 0x00]);
    put_u16(&mut out, 0x0C, header_size as u16);
    put_u16(&mut out, 0x0E, metadata_size as u16);
    put_u64(&mut out, 0x10, position as u64);
    put_u16(&mut out, 0x18, entries as u16);
    put_u16(&mut out, 0x1A, 0x22);
    for (i, (s, hash_at, hash_size, data_at)) in layout.into_iter().enumerate() {
        let hashes = (0x10004 | ((2 * i as u64 + 1) << 20), hash_at, hash_size);
        let data = (0x2804 | ((s.index as u64) << 20), data_at, s.size);
        for (k, (flags, offset, size)) in [hashes, data].into_iter().enumerate() {
            let row = 0x20 + 0x20 * (2 * i + k);
            for (n, value) in [flags, offset as u64, size as u64, size as u64].into_iter().enumerate() {
                put_u64(&mut out, row + 8 * n, value);
            }
        }
        out[data_at..data_at + s.size].copy_from_slice(&elf[s.offset..s.offset + s.size]);
    }
    let table = usize::try_from(u64_at(elf, 32)).ok()?;
    let programs = elf.get(table..table + PROGRAM_ROW * all.len())?;
    out[elf_at..elf_at + 0x40].copy_from_slice(&elf[..0x40]);
    out[elf_at + 0x40..][..programs.len()].copy_from_slice(programs);
    out[extended_at] = if kind == LIBRARY { 2 } else { 1 };
    out[extended_at + 7] = 0x31;
    out[extended_at + 8] = 1;
    out[extended_at + 0x20..extended_at + 0x40].copy_from_slice(&Sha256::digest(elf));
    out[extended_at + 0x40] = 3;
    out[header_size + entries * 0x50 + 0x32] = 1;
    out[position..].copy_from_slice(version);
    Some(out)
}
