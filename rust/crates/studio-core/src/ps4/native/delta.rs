//! `origin-deltainfo.dat` của bản update đóng ở chế độ đầy đủ: khối 64 KiB nào của PFS mới đã có sẵn (cùng nội dung) trong gói base và ở byte nào. So
//! bằng băm của từng khối nén trong các tệp cho nén; tệp chạy và bảng discmap không được tính, như chương trình của Sony.
#![expect(clippy::cast_possible_truncation, reason = "số khối đã chặn dưới 2^31")]

use std::{
    collections::HashMap,
    sync::{Mutex, PoisonError},
};

use super::{
    inner::{BLOCK, BLOCK64, INODE},
    writer::{Written, block_hash},
};
use crate::{
    Result,
    bytes::{put_u32, put_u64, u32_at, u64_at},
    job::{JobCtx, Meter},
    package::{ReadAt as _, bad, crypto::Hash},
    pipeline::for_each,
    ps4::pkg::Origin,
};

const HEADER: usize = 0x400;
const REFERABLE: u64 = 1 << 63;
const CONTINUES: u64 = 1 << 62;
/// Số cách ghép thử cho một khối có nhiều bản giống nhau trong base (ví dụ khối toàn số 0).
const MAX_CANDIDATES: usize = 32;
const LOOK_AHEAD: usize = 32;
/// Chưa ghép được với khối nào.
const NONE: usize = usize::MAX;
/// Số khối đọc mỗi lần.
const RUN: usize = 64;

pub(super) fn file_size(outer_blocks: u64) -> u64 {
    (HEADER as u64 + 8 * outer_blocks).next_multiple_of(16)
}

/// Chỗ chương trình của Sony vẫn chừa cho bảng này khi bỏ mã băm, dù sau đó không ghi: cả bảng lẫn dòng của nó trong hai bảng của mọi mục. Chỉ thấy ở
/// gói mà phần thân sát mốc 512 KiB (đo từng byte trên orbis-pub-cmd 3.87).
pub(super) fn reserved(outer_blocks: u64) -> u64 {
    file_size(outer_blocks) + 2 * 32
}

/// Bảng đối chiếu và số khối dùng lại được. `app_version` là APP_VER của bản update, ví dụ `01.05`.
pub(super) fn build(origin: &Origin, image: &Written, app_version: &str, digests: [&Hash; 2], seed: &[u8; 16], threads: usize, ctx: JobCtx) -> Result<(Vec<u8>, u32)> {
    let hashes = &image.block_hashes;
    let matches = match_blocks(hashes, &hash_origin(origin, image, threads, ctx)?);
    let mut data = vec![0u8; file_size(image.outer_blocks) as usize];
    let (mut count, mut comparable, mut previous, mut piece) = (0u32, 0u64, 0, 0);
    for block in image.layout.data_block()..image.outer_blocks {
        let start = (block - image.layout.data_block()) * BLOCK64;
        let found = locate(image, &matches, origin, start, &mut piece, &mut comparable);
        if let Some(value) = found {
            count += 1;
            let continues = if previous != 0 && previous + BLOCK64 == value { CONTINUES } else { 0 };
            put_u64(&mut data, HEADER + 8 * block as usize, value | REFERABLE | continues);
        }
        previous = found.unwrap_or(0);
    }
    let update = u32::from_str_radix(&app_version.replace('.', ""), 16).unwrap_or(0) & 0xFFFF;
    for (at, value) in [(0, 0x544C_447F), (4, 0x0001_0001), (8, 0x0D), (0x10, 0x0100_0000 | update), (0x14, BLOCK as u32), (0x58, 1), (0x5C, 0x2019_0729)] {
        put_u32(&mut data, at, value);
    }
    let size = data.len() as u64;
    for (at, value) in [
        (0x18, image.outer_blocks),
        (0x20, HEADER as u64),
        (0x28, 8 * image.outer_blocks),
        (0x30, HEADER as u64),
        (0x48, origin.pfs_start()),
        (0x50, size),
        (0x60, u64::from(count)),
        (0x70, origin.pfs_size() / BLOCK64),
        (0x78, comparable),
    ] {
        put_u64(&mut data, at, value);
    }
    let [own, base] = digests;
    for (at, part) in [(0x80, &own[..]), (0xA0, base), (0xC0, base), (0xE0, seed), (0xF0, &origin.seed)] {
        data[at..at + part.len()].copy_from_slice(part);
    }
    Ok((data, count))
}

/// Vị trí trong PFS base của 64 KiB bắt đầu tại `start`, `None` nếu không đủ khối liền nhau.
///
/// `comparable` tăng một khi cả 64 KiB này nằm trong các tệp cho nén, dù có tìm thấy trong base hay không.
fn locate(image: &Written, matches: &[usize], origin: &Origin, start: u64, piece: &mut usize, comparable: &mut u64) -> Option<u64> {
    let (offsets, end) = (&image.offsets, start + BLOCK64);
    if end > *offsets.last()? || start < offsets[0] {
        return None;
    }
    while offsets[*piece + 1] <= start {
        *piece += 1;
    }
    let first = matches[*piece];
    let mut found = first != NONE;
    for i in (*piece..).take_while(|i| offsets[*i] < end) {
        if image.block_hashes[i] == 0 {
            return None;
        }
        found = found && matches[i] == first + (i - *piece);
    }
    *comparable += 1;
    found.then(|| origin.start + origin.blocks()[first] + (start - offsets[*piece]))
}

/// Ghép từng khối nén mới với một khối của base, ưu tiên nối tiếp khối trước rồi tới dãy dài nhất.
fn match_blocks(hashes: &[u128], base: &[u128]) -> Vec<usize> {
    let mut first: HashMap<u128, usize> = HashMap::new();
    let mut next = vec![NONE; base.len()];
    for (i, hash) in base.iter().enumerate().rev().filter(|(_, h)| **h != 0) {
        next[i] = first.insert(*hash, i).unwrap_or(NONE);
    }
    let mut matches = vec![NONE; hashes.len()];
    for (i, hash) in hashes.iter().enumerate().filter(|(_, h)| **h != 0) {
        let after = i.checked_sub(1).map(|p| matches[p]).filter(|m| *m != NONE).map(|m| m + 1);
        if let Some(after) = after.filter(|a| base.get(*a) == Some(hash)) {
            matches[i] = after;
            continue;
        }
        let mut candidate = first.get(hash).copied().unwrap_or(NONE);
        let mut longest = 0;
        for _ in 0..MAX_CANDIDATES {
            if candidate == NONE {
                break;
            }
            let pairs = hashes[i + 1..].iter().zip(&base[candidate + 1..]).take(LOOK_AHEAD - 1);
            let length = 1 + pairs.take_while(|(a, b)| **a != 0 && a == b).count();
            if length > longest {
                longest = length;
                matches[i] = candidate;
            }
            candidate = next[candidate];
        }
    }
    matches
}

/// Băm các khối nén của base có độ dài trùng với một khối nào đó của bản update (các khối khác chắc chắn không giống).
fn hash_origin(origin: &Origin, image: &Written, threads: usize, ctx: JobCtx) -> Result<Vec<u128>> {
    let mut lengths = vec![false; BLOCK + 1];
    for (range, _) in image.offsets.windows(2).zip(&image.block_hashes).filter(|(_, h)| **h != 0) {
        lengths[(range[1] - range[0]) as usize] = true;
    }
    let marks = origin.blocks();
    let size = |i: usize| (marks[i + 1] - marks[i]) as usize;
    let mut wanted = comparable_blocks(origin)?;
    wanted.iter_mut().enumerate().for_each(|(i, w)| *w = *w && lengths.get(size(i)).copied().unwrap_or(false));
    let result = Mutex::new(vec![0u128; wanted.len()]);
    let meter = Meter::new(ctx, wanted.len() as u64 * BLOCK64);
    let starts: Vec<usize> = (0..wanted.len()).step_by(RUN).collect();
    for_each(
        &starts,
        threads,
        ctx.cancel,
        || Ok((origin.packed(), Vec::new())),
        |(source, data), first| {
            let run = *first..wanted.len().min(first + RUN);
            let blocks: Vec<usize> = run.clone().filter(|i| wanted[*i]).collect();
            if let (Some(from), Some(to)) = (blocks.first(), blocks.last()) {
                let base = marks[*from];
                data.resize((marks[to + 1] - base) as usize, 0);
                source.read_at(origin.start + base, data)?;
                let hashes: Vec<_> = blocks.iter().map(|i| (*i, block_hash(&data[(marks[*i] - base) as usize..][..size(*i)]))).collect();
                let mut result = result.lock().unwrap_or_else(PoisonError::into_inner);
                hashes.into_iter().for_each(|(i, hash)| result[i] = hash);
            }
            meter.add(run.len() as u64 * BLOCK64, || "So với gói base".to_owned());
            Ok(())
        },
    )?;
    Ok(result.into_inner().unwrap_or_else(PoisonError::into_inner))
}

/// Khối nào của ảnh base thuộc một tệp cho nén (cờ 0x20 trong inode).
fn comparable_blocks(origin: &Origin) -> Result<Vec<bool>> {
    const PER_BLOCK: u64 = (BLOCK / INODE) as u64;
    let mut source = origin.plain();
    let mut block = vec![0u8; BLOCK];
    source.read_at(0, &mut block)?;
    let inodes = u64_at(&block, 0x30);
    let mut comparable = vec![false; origin.blocks().len() - 1];
    for first in (0..inodes).step_by(PER_BLOCK as usize) {
        source.read_at((1 + first / PER_BLOCK) * BLOCK64, &mut block)?;
        for inode in block.as_chunks::<INODE>().0.iter().take((inodes - first) as usize).filter(|i| u32_at(&i[..], 4) & 0x20 != 0) {
            let (start, count) = (u32_at(inode, 0x64) as usize, u32_at(inode, 0x60) as usize);
            comparable.get_mut(start..start + count).ok_or_else(|| bad("inode của base trỏ ra ngoài ảnh"))?.fill(true);
        }
    }
    Ok(comparable)
}
