//! Dựng một ổ UFS2 nhỏ, trống, như `newfs`.
#![allow(dead_code, clippy::unwrap_used, reason = "mã kiểm thử")]

pub const BLOCK: usize = 4096;
pub const INODES: usize = 256;
pub const BACKUP_AT: usize = 16;
pub const CG_AT: usize = 17;
pub const TABLE_AT: usize = 18;
pub const DATA_AT: usize = TABLE_AT + INODES * 256 / BLOCK;

fn put32(b: &mut [u8], at: usize, v: usize) {
    b[at..at + 4].copy_from_slice(&u32::try_from(v).unwrap().to_le_bytes());
}

fn put64(b: &mut [u8], at: usize, v: usize) {
    b[at..at + 8].copy_from_slice(&(v as u64).to_le_bytes());
}

/// Ổ trống như `newfs` tạo ra: khối 4 KB, `groups` nhóm, mỗi nhóm `per_group` khối. Chỉ có thư mục gốc.
pub fn format(groups: usize, per_group: usize) -> Vec<u8> {
    let (total, contig) = (groups * per_group, 16);
    let mut disk = vec![0; total * BLOCK];
    let summary_at = DATA_AT;
    let root_at = DATA_AT + 1;
    let (mut free_all, mut inodes_all) = (0, 0);
    for g in 0..groups {
        let first = if g == 0 { root_at + 1 } else { DATA_AT };
        // Từ nhóm thứ hai, chỗ trước bản sao superblock cũng là chỗ trống.
        let head = if g == 0 { 0 } else { BACKUP_AT };
        let free = per_group - first + head;
        let inodes = INODES - if g == 0 { 3 } else { 0 };
        let mut cg = vec![0; BLOCK];
        put32(&mut cg, 0x04, 0x0009_0255);
        put32(&mut cg, 0x0c, g);
        put32(&mut cg, 0x14, per_group);
        for (i, v) in [usize::from(g == 0), free, inodes, 0].into_iter().enumerate() {
            put32(&mut cg, 0x18 + i * 4, v);
            put32(&mut disk[summary_at * BLOCK..], g * 16 + i * 4, v);
        }
        let used = 0xa8 + (contig + 1) * 4;
        let blocks = used + INODES / 8;
        let clusters = blocks + per_group.div_ceil(8);
        for (at, v) in [(0x5c, used), (0x60, blocks), (0x68, 0xa8), (0x6c, clusters), (0x70, per_group), (0x74, INODES), (0x78, 32)] {
            put32(&mut cg, at, v);
        }
        if g == 0 {
            cg[used] = 0b111;
        }
        for b in (0..head).chain(first..per_group) {
            cg[blocks + b / 8] |= 1 << (b % 8);
            cg[clusters + b / 8] |= 1 << (b % 8);
        }
        put32(&mut cg, 0xa8 + contig * 4, if g == 0 { 1 } else { 2 });
        disk[(g * per_group + CG_AT) * BLOCK..][..BLOCK].copy_from_slice(&cg);
        free_all += free;
        inodes_all += inodes;
    }
    let root = &mut disk[TABLE_AT * BLOCK + 2 * 256..][..256];
    root[..2].copy_from_slice(&0o40777u16.to_le_bytes());
    root[2] = 2;
    put64(root, 16, 512);
    put64(root, 24, BLOCK / 512);
    put64(root, 112, root_at);
    let dir = &mut disk[root_at * BLOCK..];
    dir[..10].copy_from_slice(&[2, 0, 0, 0, 12, 0, 4, 1, b'.', 0]);
    dir[12..23].copy_from_slice(&[2, 0, 0, 0, 0xf4, 1, 4, 2, b'.', b'.', 0]);
    let sb = &mut disk[65536..];
    for (at, v) in [
        (0x08, BACKUP_AT),
        (0x0c, CG_AT),
        (0x10, TABLE_AT),
        (0x14, DATA_AT),
        (0x2c, groups),
        (0x30, BLOCK),
        (0x34, BLOCK),
        (0x38, 1),
        (0x3c, 8),
        (0x68, 4096),
        (0x9c, BLOCK),
        (0xa0, BLOCK),
        (0xb8, INODES),
        (0xbc, per_group),
        (0x520, 2),
        (0x524, contig),
        (0x55c, 0x1954_0119),
    ] {
        put32(sb, at, v);
    }
    for (at, v) in [(0x3f0, 1), (0x3f8, free_all), (0x400, inodes_all), (0x438, total), (0x440, total - DATA_AT * groups), (0x448, summary_at)] {
        put64(sb, at, v);
    }
    sb[0xd4..][..34].copy_from_slice(b"/mnt/sandbox/download/PPSA12345\0\0\0");
    disk
}
