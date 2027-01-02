//! Dựng ảnh PFS không ký, inode 32 bit, khối 64 KB, như MkPFS; và bọc một ảnh khác vào container PFSC.
#![allow(dead_code, clippy::unwrap_used, clippy::cast_possible_truncation, reason = "mã kiểm thử")]

use std::{collections::BTreeMap, io::Write as _};

pub const BLOCK: usize = 65536;

pub enum Body {
    Plain(Vec<u8>),
    /// Nội dung PFSC và cỡ gốc.
    Packed(Vec<u8>, usize),
}

struct Inode {
    dir: bool,
    body: Vec<u8>,
    size: usize,
    packed: bool,
}

/// `ppr`: inode ghi thẳng vị trí byte, dữ liệu đứng trước, superblock ở cuối tệp.
pub fn image(files: Vec<(&str, Body)>, ppr: bool) -> Vec<u8> {
    let mut nodes = vec![Inode { dir: true, body: Vec::new(), size: 0, packed: false }, Inode { dir: true, body: Vec::new(), size: 0, packed: false }];
    let mut dirs = BTreeMap::from([(String::new(), 1u32)]);
    let mut children: BTreeMap<u32, Vec<(u32, u32, String)>> = BTreeMap::from([(0, vec![(1, 3, "uroot".to_owned())])]);
    for (path, body) in files {
        let parts: Vec<_> = path.split('/').collect();
        let mut parent = 1;
        for depth in 1..parts.len() {
            let here = parts[..depth].join("/");
            parent = *dirs.entry(here).or_insert_with(|| {
                nodes.push(Inode { dir: true, body: Vec::new(), size: 0, packed: false });
                let n = nodes.len() as u32 - 1;
                children.entry(parent).or_default().push((n, 3, parts[depth - 1].to_owned()));
                n
            });
        }
        let (body, size, packed) = match body {
            Body::Plain(b) => (b.clone(), b.len(), false),
            Body::Packed(b, size) => (b, size, true),
        };
        nodes.push(Inode { dir: false, body, size, packed });
        children.entry(parent).or_default().push((nodes.len() as u32 - 1, 2, (*parts.last().unwrap()).to_owned()));
    }
    for (dir, list) in children {
        let mut body = Vec::new();
        for (inode, kind, name) in [(dir, 4, ".".to_owned()), (dir, 5, "..".to_owned())].into_iter().chain(list) {
            let len = (17 + name.len()).next_multiple_of(8);
            let mut e = vec![0; len];
            for (at, v) in [(0, inode), (4, kind), (8, name.len() as u32), (12, len as u32)] {
                e[at..at + 4].copy_from_slice(&v.to_le_bytes());
            }
            e[16..16 + name.len()].copy_from_slice(name.as_bytes());
            body.extend(e);
        }
        body.resize(body.len().next_multiple_of(BLOCK), 0);
        nodes[dir as usize].size = body.len();
        nodes[dir as usize].body = body;
    }
    let mut data = Vec::new();
    // Bố cục thường: khối 0 là superblock, khối 1 là bảng inode, rồi tới dữ liệu.
    let base = if ppr { 1 } else { 2 };
    let mut table = vec![0u8; BLOCK];
    for (i, n) in nodes.iter().enumerate() {
        let r = &mut table[i * 168..][..168];
        let blocks = n.body.len().div_ceil(BLOCK).max(1);
        let at = base + data.len() / BLOCK;
        r[..2].copy_from_slice(&(if n.dir { 0x416Du16 } else { 0x816D }).to_le_bytes());
        r[4] = 0x10 | u8::from(n.packed);
        r[8..16].copy_from_slice(&(n.body.len() as u64).to_le_bytes());
        r[16..24].copy_from_slice(&(n.size as u64).to_le_bytes());
        if ppr {
            r[96..104].copy_from_slice(&((at * BLOCK) as u64).to_le_bytes());
        } else {
            r[96..100].copy_from_slice(&(blocks as u32).to_le_bytes());
            r[100..104].copy_from_slice(&(at as u32).to_le_bytes());
            r[104..148].fill(0xFF);
        }
        data.extend_from_slice(&n.body);
        data.resize((at - base + blocks) * BLOCK, 0);
    }
    let mut head = vec![0u8; BLOCK];
    let table_at = if ppr { 1 + data.len() / BLOCK } else { 1 };
    head[0] = 2;
    for (at, v) in [(8, 20_130_315u64), (0x20, BLOCK as u64), (0x30, nodes.len() as u64), (0x40, 1), (0xD8, table_at as u64)] {
        head[at..at + 8].copy_from_slice(&v.to_le_bytes());
    }
    head[0x1C] = if ppr { 0x18 } else { 8 };
    if ppr { [vec![0; BLOCK], data, table, head].concat() } else { [head, table, data].concat() }
}

/// Nén kiểu PFSC: khối 64 KB, khối không nhỏ đi thì để nguyên.
pub fn pack(raw: &[u8]) -> Body {
    let mut map = Vec::new();
    let mut out = vec![0u8; 0x400 + (raw.len().div_ceil(BLOCK) + 1) * 8];
    out.resize(out.len().next_multiple_of(BLOCK), 0);
    let start = out.len() as u64;
    for block in raw.chunks(BLOCK) {
        map.push(out.len() as u64);
        let mut full = block.to_vec();
        full.resize(BLOCK, 0);
        let mut z = flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
        z.write_all(&full).unwrap();
        let z = z.finish().unwrap();
        out.extend(if z.len() < BLOCK { z } else { full });
    }
    map.push(out.len() as u64);
    out[..4].copy_from_slice(b"PFSC");
    out[8] = 6;
    for (at, v) in [(16, BLOCK as u64), (24, 0x400), (32, start), (40, raw.len() as u64)] {
        out[at..at + 8].copy_from_slice(&v.to_le_bytes());
    }
    out[12..16].copy_from_slice(&(BLOCK as u32).to_le_bytes());
    for (i, at) in map.iter().enumerate() {
        out[0x400 + i * 8..][..8].copy_from_slice(&at.to_le_bytes());
    }
    Body::Packed(out, raw.len())
}
