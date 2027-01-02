//! Ảnh PFS không mã hoá: `.ffpfsc` (một tệp ảnh nén PFSC nằm trong PFS) và `.ffpfs` (thẳng các tệp của game).
//! Cây thư mục do [`Pfs`] của phần gói đọc; ở đây thêm phần nén PFSC mà gói thường không dùng.

use std::{
    collections::VecDeque,
    path::Path,
    sync::{Arc, Mutex, PoisonError},
};

use super::{
    Data, Item, What, has_ext,
    source::{Extents, Slice, Source, read_vec, try_read},
};
use crate::{
    Error, Result,
    bytes::{u16_at, u32_at, u64_at},
    job::CancelToken,
    package::{
        ReadAt,
        pfs::{MAGIC, Node, Pfs},
        pfsc::{self, Head},
    },
};

const VERSION: u64 = 2;
const PROBE_STEP: u64 = 64 << 10;
/// 64 GB bảng quản lý ở cuối tệp: hơn mọi ảnh thật.
const MAX_PROBES: u64 = 1_000_000;
const MODE_PPR: u16 = 0x10;
const MODE_SIGNED: u16 = 1;
const FLAG_COMPRESSED: u32 = 1;
const INODE: u64 = 168;

/// Superblock ở byte nào: đầu tệp, hoặc (chỉ khi `scan`) sau vùng dữ liệu, dò ngược từ cuối.
pub(super) fn locate(source: &dyn Source, scan: bool, cancel: &CancelToken) -> Result<Option<u64>> {
    let is_here = |at: u64| -> Result<bool> { Ok(try_read::<16>(source, at)?.is_some_and(|h| u64_at(&h, 0) == VERSION && u64_at(&h, 8) == MAGIC)) };
    if source.len() < 2 * PROBE_STEP {
        return Ok(None);
    }
    if is_here(0)? {
        return Ok(Some(0));
    }
    if scan {
        for block in (1..source.len() / PROBE_STEP).rev().take(usize::try_from(MAX_PROBES).unwrap_or(usize::MAX)) {
            cancel.check()?;
            if is_here(block * PROBE_STEP)? {
                return Ok(Some(block * PROBE_STEP));
            }
        }
    }
    Ok(None)
}

/// Phần đầu superblock cần để tự đọc inode.
struct Super {
    block: u64,
    table: u64,
    count: u64,
    mode: u16,
}

/// Nguồn đưa cho [`Pfs`].
struct Shared(Arc<dyn Source>);

impl ReadAt for Shared {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        self.0.read_at(at, out)
    }
}

pub(super) struct Image {
    source: Arc<dyn Source>,
    pfs: Pfs<Shared>,
    head: Super,
    nodes: Vec<Node>,
}

impl Image {
    pub(super) fn open(source: Arc<dyn Source>, superblock: u64) -> Result<Self> {
        let raw = try_read::<0x100>(&*source, superblock)?.ok_or_else(|| Error::corrupt("superblock PFS bị cụt"))?;
        let block = u64::from(u32_at(&raw, 0x20));
        let table = if u64_at(&raw, 0) == VERSION { u64_at(&raw, 0xD8) } else { superblock / block.max(1) + 1 };
        let head = Super { block, table: table.saturating_mul(block), count: u64_at(&raw, 0x30), mode: u16_at(&raw, 0x1C) };
        // Mọi bảng đều nằm trong tệp: số inode lớn hơn cả tệp là ảnh hỏng, chặn trước khi cấp phát.
        if head.count.saturating_mul(INODE) > source.len() {
            return Err(Error::corrupt("số inode vô lý"));
        }
        let mut pfs = Pfs::open(Shared(source.clone()), superblock)?;
        let nodes = pfs.tree()?;
        Ok(Self { source, pfs, head, nodes })
    }

    pub(super) fn items(&self) -> Vec<Item<usize>> {
        let what = |i: usize, n: &Node| if n.dir { What::Dir } else { What::File(i) };
        self.nodes.iter().enumerate().map(|(i, n)| Item { path: n.path.clone(), size: n.size, modified: None, what: what(i, n) }).collect()
    }

    /// Tệp ảnh nằm trong container: tệp `.exfat` đầu tiên, hoặc tệp duy nhất. `None`: ảnh này chứa thẳng tệp của game.
    pub(super) fn wrapped(&self) -> Option<usize> {
        let mut files = self.nodes.iter().enumerate().filter(|(_, n)| !n.dir);
        let exfat = files.clone().find(|(_, n)| has_ext(Path::new(&n.path), "exfat"));
        exfat.or_else(|| files.next().filter(|_| files.next().is_none())).map(|(i, _)| i)
    }

    pub(super) fn is_empty(&self) -> bool {
        self.nodes.iter().all(|n| n.dir)
    }

    pub(super) fn name(&self, index: usize) -> &str {
        &self.nodes[index].path
    }

    /// Cỡ thật và chỗ nằm của một tệp. Bảng inode ghi cỡ đã nén ở ô chính, cỡ gốc ở ô kế bên.
    pub(super) fn data(&mut self, index: usize) -> Result<(u64, Data)> {
        let node = &self.nodes[index];
        let signed = self.head.mode & (MODE_PPR | MODE_SIGNED) == MODE_SIGNED;
        if signed {
            let runs = self.pfs.extents(node)?;
            let extents = Extents::new(runs.into_iter().map(|(at, len)| (Some(at), len)), node.size, node.size, self.source.len())?;
            return Ok((node.size, Data::Plain(extents)));
        }
        let per_block = (self.head.block / INODE).max(1);
        let number = u64::from(node.inode);
        let at = self.head.table + number / per_block * self.head.block + number % per_block * INODE;
        let raw = try_read::<168>(&*self.source, at)?.ok_or_else(|| Error::corrupt("bảng inode bị cụt"))?;
        let ppr = self.head.mode & MODE_PPR != 0;
        // Công cụ ghi -1 cho các khối nối tiếp nhau; số khác thì tệp bị chia mảnh, đọc liền mạch sẽ ra dữ liệu sai.
        let (first, second) = (u32_at(&raw, 100), u32_at(&raw, 104));
        if !ppr && u32_at(&raw, 96) > 1 && second != u32::MAX && second != 0 && second != first.wrapping_add(1) {
            return Err(Error::corrupt(format!("{} nằm rời nhiều mảnh, chưa hỗ trợ", node.path)));
        }
        let extents = Extents::new([(Some(self.pfs.start(node)?), node.size)], node.size, node.size, self.source.len())?;
        if u32_at(&raw, 4) & FLAG_COMPRESSED == 0 {
            return Ok((node.size, Data::Plain(extents)));
        }
        let size = u64_at(&raw, 16);
        let packed = Packed::open(Slice { source: self.source.clone(), extents }).map_err(|e| Error::corrupt(format!("{}: {e}", node.path)))?;
        if packed.len() != size {
            return Err(Error::corrupt(format!("{}: PFSC dài {} byte nhưng inode ghi {size}", node.path, packed.len())));
        }
        Ok((size, Data::Packed(Arc::new(packed))))
    }
}

/// Khối đã giải gần nhất. Đọc tuần tự chỉ cần một; duyệt thư mục và nhiều luồng cùng đọc thì cần vài khối.
const CACHED: usize = 32;

/// Tệp nén PFSC: chia khối bằng nhau, mỗi khối nén zlib riêng hoặc để nguyên.
pub(super) struct Packed {
    inner: Slice,
    head: Head,
    /// Vị trí từng khối, thêm một mốc cuối.
    map: Box<[u64]>,
    cache: Mutex<VecDeque<(usize, Arc<[u8]>)>>,
}

impl Packed {
    fn open(inner: Slice) -> Result<Self> {
        let raw = try_read::<{ pfsc::HEAD }>(&inner, 0)?.ok_or_else(|| Error::corrupt("tệp PFSC bị cụt"))?;
        let head = Head::parse(&raw)?;
        let map = head.map(&read_vec(&inner, head.table, head.marks() * 8)?, inner.len())?;
        Ok(Self { inner, head, map, cache: Mutex::default() })
    }

    pub(super) fn block(&self) -> u64 {
        self.head.block
    }

    pub(super) fn first(&self) -> u64 {
        self.inner.extents.first()
    }

    /// Giải khối `i` vào `out`, dài đúng một khối.
    fn unpack(&self, i: usize, out: &mut [u8]) -> Result<()> {
        let size = self.map[i + 1] - self.map[i];
        if size == self.head.block {
            return self.inner.read_at(self.map[i], out);
        }
        let raw = read_vec(&self.inner, self.map[i], size)?;
        self.head.inflate(&raw, out)
    }

    fn cached(&self, i: usize) -> Result<Arc<[u8]>> {
        let lock = || self.cache.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some((_, block)) = lock().iter().find(|(n, _)| *n == i) {
            return Ok(block.clone());
        }
        // Giải ngoài khoá: hai luồng cùng cần một khối thì giải hai lần, còn hơn bắt mọi luồng chờ nhau.
        let mut block = vec![0; usize::try_from(self.head.block).unwrap_or(0)];
        self.unpack(i, &mut block)?;
        let block: Arc<[u8]> = block.into();
        let mut cache = lock();
        if cache.len() >= CACHED {
            cache.pop_front();
        }
        cache.push_back((i, block.clone()));
        Ok(block)
    }
}

impl Source for Packed {
    fn len(&self) -> u64 {
        self.head.len
    }

    fn read_at(&self, mut at: u64, mut out: &mut [u8]) -> Result<()> {
        if at.checked_add(out.len() as u64).is_none_or(|end| end > self.head.len) {
            return Err(Error::corrupt("ảnh bên trong container bị cụt"));
        }
        let size = usize::try_from(self.head.block).unwrap_or(usize::MAX);
        while !out.is_empty() {
            let (i, skip) = (usize::try_from(at / self.head.block).unwrap_or(usize::MAX), usize::try_from(at % self.head.block).unwrap_or(0));
            let n = (size - skip).min(out.len());
            let (part, rest) = out.split_at_mut(n);
            if n == size {
                self.unpack(i, part)?
            } else {
                part.copy_from_slice(&self.cached(i)?[skip..skip + n])
            }
            out = rest;
            at += n as u64;
        }
        Ok(())
    }
}
