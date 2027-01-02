//! Đọc cây thư mục của PFS. Lớp ngoài của cả PS4 và PS5 dùng inode có chữ ký, khối rời. Lớp trong là tệp liền mạch:
//! PS5 dùng inode PPR, PS4 dùng inode 32 bit không chữ ký.

use super::{ReadAt, bad};
use crate::{
    Result,
    bytes::{u16_at, u32_at, u64_at},
};

pub(crate) const MAGIC: u64 = 20_130_315;
const MODE_PPR: u16 = 0x10;
const MODE_SIGNED: u16 = 1;
const MODE_64BIT: u16 = 2;
/// Ở lớp ngoài cờ này chỉ báo `pfs_image.dat` có bảng NAPS đi kèm.
const FLAG_COMPRESSED: u32 = 1;
const DIRENT_FILE: u32 = 2;
const DIRENT_DIR: u32 = 3;
/// Inode 0 là gốc; game nằm trong thư mục con `uroot`.
const ROOT: u32 = 0;
const MAX_DEPTH: usize = 64;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Node {
    pub path: String,
    pub dir: bool,
    pub size: u64,
    /// Cỡ gốc của tệp mà lớp trong PS5 nén kiểu PFSC; khi đó `size` là cỡ đã nén.
    pub unpacked: Option<u64>,
    pub inode: u32,
}

#[derive(Debug, Clone, Copy)]
struct Inode {
    flags: u32,
    size: u64,
    unpacked: u64,
    blocks: u32,
    /// Vị trí byte của dữ liệu (khối đầu tiên với inode có chữ ký).
    start: u64,
    /// Vị trí của inode trong nguồn, để đọc tiếp bảng khối.
    at: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Kind {
    Signed,
    /// Lớp trong PS5.
    Ppr,
    /// Lớp trong PS4.
    Plain,
}

pub(crate) struct Pfs<R> {
    pub source: R,
    block: u64,
    kind: Kind,
    inodes: Vec<Inode>,
}

impl<R: ReadAt> Pfs<R> {
    pub(crate) fn open(mut source: R, superblock: u64) -> Result<Self> {
        let mut head = [0u8; 0x400];
        source.read_at(superblock, &mut head)?;
        let (mode, block, count, table_blocks, table) = (u16_at(&head, 0x1C), u64::from(u32_at(&head, 0x20)), u64_at(&head, 0x30), u64_at(&head, 0x40), u64_at(&head, 0xD8));
        // PS4 (bản 1) để bảng inode ngay sau superblock, không ghi vị trí.
        let table = match u64_at(&head, 0) {
            1 => superblock / block.max(1) + 1,
            2 => table,
            _ => return Err(bad("superblock PFS sai")),
        };
        if u64_at(&head, 8) != MAGIC || !(0x1000..=0x10_0000).contains(&block) {
            return Err(bad("superblock PFS sai"));
        }
        let (kind, size) = match (mode & MODE_PPR != 0, mode & MODE_SIGNED != 0, mode & MODE_64BIT != 0) {
            (true, ..) => (Kind::Ppr, 168),
            (false, true, false) => (Kind::Signed, 712),
            (false, false, false) => (Kind::Plain, 168),
            _ => return Err(bad(format!("kiểu inode PFS lạ ({mode:#x})"))),
        };
        let per_block = block / size;
        if count == 0 || count > table_blocks.saturating_mul(per_block) || count > 50_000_000 {
            return Err(bad("số inode vô lý"));
        }
        let mut inodes = Vec::with_capacity(usize::try_from(count).unwrap_or(0));
        let mut buf = vec![0u8; usize::try_from(block).unwrap_or(0)];
        for b in 0..count.div_ceil(per_block) {
            let base = (table + b).checked_mul(block).ok_or_else(|| bad("bảng inode nằm ngoài ảnh"))?;
            source.read_at(base, &mut buf)?;
            let left = usize::try_from((count - b * per_block).min(per_block)).unwrap_or(0);
            for (i, raw) in buf.chunks_exact(usize::try_from(size).unwrap_or(1)).take(left).enumerate() {
                inodes.push(Inode {
                    flags: u32_at(raw, 4),
                    size: u64_at(raw, 8),
                    unpacked: u64_at(raw, 16),
                    blocks: if kind == Kind::Ppr { 0 } else { u32_at(raw, 96) },
                    start: match kind {
                        Kind::Ppr => u64_at(raw, 96),
                        Kind::Signed => u64::from(u32_at(raw, 132)).saturating_mul(block),
                        Kind::Plain => u64::from(u32_at(raw, 100)).saturating_mul(block),
                    },
                    at: base + i as u64 * size,
                });
            }
        }
        Ok(Self { source, block, kind, inodes })
    }

    fn inode(&self, i: u32) -> Result<Inode> {
        self.inodes.get(i as usize).copied().ok_or_else(|| bad(format!("inode {i} không tồn tại")))
    }

    /// Mọi thư mục và tệp dưới `uroot`, thư mục đứng trước thứ nằm trong nó.
    pub(crate) fn tree(&mut self) -> Result<Vec<Node>> {
        let top = self.dir(ROOT)?;
        let root = top.iter().find(|e| e.1 == DIRENT_DIR && e.2 == "uroot").map_or(ROOT, |e| e.0);
        let mut out = Vec::new();
        self.walk(root, "", 0, &mut out)?;
        Ok(out)
    }

    fn walk(&mut self, dir: u32, prefix: &str, depth: usize, out: &mut Vec<Node>) -> Result<()> {
        if depth > MAX_DEPTH || out.len() > self.inodes.len() {
            return Err(bad("cây thư mục bị vòng"));
        }
        // "." và ".." có kiểu riêng (4, 5).
        for (inode, kind, name) in self.dir(dir)?.into_iter().filter(|e| matches!(e.1, DIRENT_FILE | DIRENT_DIR)) {
            if name.is_empty() || name == "." || name == ".." || name.contains(['/', '\\', ':']) {
                return Err(bad(format!("tên tệp nguy hiểm: {name:?}")));
            }
            let path = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
            let node = self.inode(inode)?;
            match kind {
                DIRENT_DIR => {
                    out.push(Node { path: path.clone(), dir: true, size: 0, unpacked: None, inode });
                    self.walk(inode, &path, depth + 1, out)?;
                }
                _ => {
                    let packed = self.kind == Kind::Ppr && node.flags & FLAG_COMPRESSED != 0;
                    out.push(Node { path, dir: false, size: node.size, unpacked: packed.then_some(node.unpacked), inode });
                }
            }
        }
        Ok(())
    }

    fn dir(&mut self, inode: u32) -> Result<Vec<(u32, u32, String)>> {
        let node = self.inode(inode)?;
        let blocks = if self.kind == Kind::Ppr { node.size.div_ceil(self.block).max(1) } else { u64::from(node.blocks) };
        if blocks == 0 || blocks > 100_000 {
            return Err(bad(format!("thư mục (inode {inode}) có cỡ vô lý")));
        }
        let mut buf = vec![0u8; usize::try_from(self.block).unwrap_or(0)];
        let mut out = Vec::new();
        for b in 0..blocks {
            self.source.read_at(node.start.checked_add(b * self.block).ok_or_else(|| bad("thư mục nằm ngoài ảnh"))?, &mut buf)?;
            let mut rest = &buf[..];
            while rest.len() >= 16 {
                let (name_len, size) = (u32_at(rest, 8) as usize, u32_at(rest, 12) as usize);
                if size == 0 {
                    break;
                }
                let name = rest.get(16..16 + name_len).filter(|_| size >= 16 + name_len && size <= rest.len()).ok_or_else(|| bad("mục thư mục bị cụt"))?;
                let name = &name[..name.iter().position(|b| *b == 0).unwrap_or(name_len)];
                out.push((u32_at(rest, 0), u32_at(rest, 4), String::from_utf8_lossy(name).into_owned()));
                rest = &rest[size..];
            }
        }
        Ok(out)
    }

    /// Vị trí dữ liệu của một tệp lớp trong: luôn liền mạch.
    pub(crate) fn start(&self, node: &Node) -> Result<u64> {
        Ok(self.inode(node.inode)?.start)
    }

    /// Các đoạn liền nhau (vị trí, độ dài) chứa một tệp của lớp ngoài.
    pub(crate) fn extents(&mut self, node: &Node) -> Result<Vec<(u64, u64)>> {
        const DIRECT: usize = 12;
        let inode = self.inode(node.inode)?;
        let count = inode.blocks as usize;
        let mut raw = [0u8; 712];
        self.source.read_at(inode.at, &mut raw)?;
        let mut blocks: Vec<u32> = (0..count.min(DIRECT)).map(|i| u32_at(&raw, 132 + i * 36)).collect();
        for level in 0..5 {
            if blocks.len() < count {
                self.indirect(u32_at(&raw, 564 + level * 36), level, count, &mut blocks)?;
            }
        }
        if blocks.len() != count || (count as u64) * self.block < node.size {
            return Err(bad(format!("{} thiếu bảng khối", node.path)));
        }
        let mut out: Vec<(u64, u64)> = Vec::new();
        for b in blocks {
            let at = u64::from(b) * self.block;
            match out.last_mut() {
                Some((start, len)) if *start + *len == at => *len += self.block,
                _ => out.push((at, self.block)),
            }
        }
        Ok(out)
    }

    fn indirect(&mut self, map: u32, level: usize, count: usize, blocks: &mut Vec<u32>) -> Result<()> {
        let mut buf = vec![0u8; usize::try_from(self.block).unwrap_or(0)];
        self.source.read_at(u64::from(map) * self.block, &mut buf)?;
        for entry in buf.as_chunks::<36>().0 {
            if blocks.len() >= count {
                break;
            }
            let block = u32_at(entry, 32);
            if level == 0 { blocks.push(block) } else { self.indirect(block, level - 1, count, blocks)? }
        }
        Ok(())
    }
}
