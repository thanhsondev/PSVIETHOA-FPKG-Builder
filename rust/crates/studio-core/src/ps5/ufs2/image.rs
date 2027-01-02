//! Đọc ổ: superblock, cylinder group, inode, bản đồ khối, thư mục, rút file.

use std::{
    collections::{HashMap, HashSet, hash_map::Entry},
    fs::{self, File, OpenOptions},
    io::{Read, Seek, SeekFrom, Write as _},
    path::{Path, PathBuf},
    time::{Duration, SystemTime},
};

use sha2::{Digest as _, Sha256};

use super::layout::{CG_MAGIC, DIR_CHUNK, DIRECT, INODE, Inode, MAGIC, ROOT, SUPERBLOCK, cg, sb, u16_at, u32_at, u64_at};
use crate::{
    Error, Result,
    error::{IoContext as _, net},
    fsutil::{create_parent, windows_name},
    job::{JobCtx, Meter},
    text::{cmp_ordinal, fold_case, format_size, hex_lower},
};

const MAX_DEPTH: usize = 128;
const MAX_DIR: u64 = 64 << 20;
const MAX_RUN: u64 = 4 << 20;

/// Kích thước của ổ, đã kiểm để mọi phép tính vị trí về sau không tràn.
#[derive(Debug, Clone, Copy)]
pub struct Geometry {
    pub block: u64,
    pub fragment: u64,
    /// Số fragment mỗi khối; `download0.dat` luôn là 1.
    pub frag: u64,
    pub groups: u32,
    pub inodes_per_group: u32,
    pub frags_per_group: u64,
    pub(super) backup_at: u64,
    pub(super) cg_at: u64,
    pub(super) inodes_at: u64,
    pub(super) data_at: u64,
    pub(super) cg_size: usize,
    pub(super) summary_at: u64,
    pub(super) summary_size: usize,
    pub(super) contig: usize,
    pub(super) flags: u32,
    pub min_free_percent: u64,
    /// Tính theo fragment.
    pub size: u64,
    pub data_size: u64,
}

impl Geometry {
    fn parse(b: &[u8], file: u64) -> Result<Self> {
        let n = |at| u64::from(u32_at(b, at));
        let g = Self {
            block: n(sb::BSIZE),
            fragment: n(sb::FSIZE),
            frag: n(sb::FRAG),
            groups: u32_at(b, sb::NCG),
            inodes_per_group: u32_at(b, sb::IPG),
            frags_per_group: n(sb::FPG),
            backup_at: n(sb::SBLKNO),
            cg_at: n(sb::CBLKNO),
            inodes_at: n(sb::IBLKNO),
            data_at: n(sb::DBLKNO),
            cg_size: u32_at(b, sb::CGSIZE) as usize,
            summary_at: u64_at(b, sb::CSADDR),
            summary_size: u32_at(b, sb::CSSIZE).max(u32_at(b, sb::NCG).saturating_mul(16)) as usize,
            contig: u32_at(b, sb::CONTIG) as usize,
            flags: u32_at(b, sb::FLAGS),
            min_free_percent: n(sb::MINFREE),
            size: u64_at(b, sb::SIZE),
            data_size: u64_at(b, sb::DSIZE),
        };
        let sane = (4096..=65536).contains(&g.block)
            && g.block.is_power_of_two()
            && g.fragment > 0
            && g.block.is_multiple_of(g.fragment)
            && g.block / g.fragment == g.frag
            && g.groups > 0
            && g.inodes_per_group > 0
            && g.frags_per_group > 0
            && g.size > 0
            && (cg::MIN_LEN as u64..=g.block).contains(&(g.cg_size as u64))
            && g.contig <= 1024
            && u64::from(g.groups - 1).checked_mul(g.frags_per_group).is_some_and(|last| last < g.size);
        if !sane {
            return Err(Error::corrupt(format!(
                "Superblock UFS2 không hợp lệ (bsize {}, fsize {}, ncg {}, ipg {}, fpg {}).",
                g.block, g.fragment, g.groups, g.inodes_per_group, g.frags_per_group
            )));
        }
        if g.size.checked_mul(g.fragment).is_none_or(|total| total > file) {
            return Err(Error::corrupt(format!("File bị cắt: ổ khai {} fragment × {} byte nhưng file chỉ có {file} byte.", g.size, g.fragment)));
        }
        let table = u64::from(g.inodes_per_group) * INODE as u64;
        let inside = g.summary_at.checked_mul(g.fragment).is_some_and(|at| at + g.summary_size as u64 <= g.size * g.fragment)
            && g.inodes_at + table.div_ceil(g.fragment) <= g.data_at
            && g.data_at <= g.frags_per_group
            && g.backup_at <= g.cg_at;
        if inside { Ok(g) } else { Err(Error::corrupt("Superblock UFS2 trỏ bảng inode hoặc bảng tổng ra ngoài ổ.")) }
    }

    #[must_use]
    pub fn total_bytes(&self) -> u64 {
        self.size * self.fragment
    }

    /// Phần dự trữ: dưới mức này game không ghi thêm được.
    #[must_use]
    pub fn reserve_bytes(&self) -> u64 {
        self.data_size * self.min_free_percent / 100 * self.fragment
    }

    pub(super) fn group_start(&self, group: u32) -> u64 {
        self.frags_per_group * u64::from(group)
    }

    pub(super) fn group_of(&self, fragment: u64) -> (u32, usize) {
        // Chỉ gọi với fragment < size, nên số nhóm luôn vừa u32 và phần dư vừa usize.
        let group = u32::try_from(fragment / self.frags_per_group).unwrap_or(u32::MAX);
        (group, usize::try_from(fragment % self.frags_per_group).unwrap_or(usize::MAX))
    }

    pub(super) fn summary_frags(&self) -> u64 {
        (self.summary_size as u64).div_ceil(self.fragment)
    }

    /// Superblock, bảng inode, bảng tổng: không bao giờ thuộc về một file. Vùng khởi động ở đầu ổ chỉ nhóm 0 mới có;
    /// ở các nhóm sau, chỗ đứng trước bản sao superblock là chỗ chứa dữ liệu bình thường.
    pub(super) fn is_metadata(&self, fragment: u64) -> bool {
        let first = if fragment < self.frags_per_group { 0 } else { self.backup_at };
        (first..self.data_at).contains(&(fragment % self.frags_per_group)) || (self.summary_at..self.summary_at + self.summary_frags()).contains(&fragment)
    }

    pub(super) fn inode_offset(&self, number: u32) -> Result<u64> {
        let group = number / self.inodes_per_group;
        if group >= self.groups {
            return Err(Error::corrupt(format!("Số inode {number} ngoài ổ.")));
        }
        Ok((self.group_start(group) + self.inodes_at) * self.fragment + u64::from(number % self.inodes_per_group) * INODE as u64)
    }

    pub(super) fn pointers_per_block(&self) -> u64 {
        self.block / 8
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NodeKind {
    File,
    Directory,
    Link,
}

#[derive(Debug, Clone)]
pub struct Node {
    pub name: String,
    pub path: String,
    pub kind: NodeKind,
    pub size: u64,
    /// Giây từ 1970.
    pub modified: i64,
    pub children: Vec<Node>,
}

impl Node {
    #[must_use]
    pub fn total_size(&self) -> u64 {
        self.size + self.children.iter().map(Self::total_size).sum::<u64>()
    }

    #[must_use]
    pub fn file_count(&self) -> usize {
        usize::from(self.kind != NodeKind::Directory) + self.children.iter().map(Self::file_count).sum::<usize>()
    }

    /// Nút này rồi tới mọi nút bên dưới.
    pub fn visit<'a>(&'a self, see: &mut impl FnMut(&'a Self)) {
        see(self);
        for child in &self.children {
            child.visit(see);
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Extracted {
    pub files: usize,
    pub bytes: u64,
}

#[derive(Debug, Clone)]
pub(super) struct DirEntry {
    pub(super) name: String,
    pub(super) inode: u32,
}

/// Địa chỉ mọi khối của một file; 0 = lỗ trong file thưa.
pub(super) struct BlockMap {
    pub(super) data: Vec<u64>,
    pub(super) indirect: Vec<u64>,
}

pub struct Image<F> {
    pub(super) disk: F,
    name: String,
    pub(super) sb: Vec<u8>,
    pub geometry: Geometry,
    pub(super) groups: HashMap<u32, Vec<u8>>,
}

#[must_use]
pub fn split_path(path: &str) -> Vec<&str> {
    path.split(['/', '\\']).filter(|p| !p.is_empty()).collect()
}

/// File này có phải ổ UFS2 không (chỉ xem magic).
#[must_use]
pub fn is_ufs2(path: &Path) -> bool {
    let read = || -> std::io::Result<[u8; 4]> {
        let mut file = File::open(path)?;
        file.seek(SeekFrom::Start(SUPERBLOCK + sb::MAGIC as u64))?;
        let mut magic = [0; 4];
        file.read_exact(&mut magic)?;
        Ok(magic)
    };
    read().is_ok_and(|m| m == MAGIC.to_le_bytes())
}

impl Image<File> {
    pub fn open(path: &Path) -> Result<Self> {
        let file = File::open(path).at(path)?;
        let length = file.metadata().at(path)?.len();
        Self::new(file, length, &path.display().to_string())
    }
}

impl<F: Read + Seek> Image<F> {
    /// `name` chỉ để ghi vào câu báo lỗi.
    pub fn new(mut disk: F, length: u64, name: &str) -> Result<Self> {
        if length < SUPERBLOCK + 8192 {
            return Err(Error::corrupt("File quá nhỏ, không phải download0.dat (UFS2)."));
        }
        let mut sb = read_at(&mut disk, name, SUPERBLOCK, sb::MIN_LEN)?;
        if u32_at(&sb, sb::MAGIC) != MAGIC {
            return Err(Error::corrupt("Không phải ổ UFS2: thiếu magic 0x19540119. download0.dat của PS5 là UFS2 trần, không mã hoá."));
        }
        let size = u32_at(&sb, sb::SBSIZE) as usize;
        let size = if (sb::MIN_LEN..=65536).contains(&size) && SUPERBLOCK + size as u64 <= length { size } else { 8192 };
        sb = read_at(&mut disk, name, SUPERBLOCK, size)?;
        let geometry = Geometry::parse(&sb, length)?;
        Ok(Self { disk, name: name.to_owned(), sb, geometry, groups: HashMap::new() })
    }

    /// Nơi máy gắn ổ này lần cuối, ví dụ `/mnt/sandbox/download/PPSA34579`.
    #[must_use]
    pub fn mount_point(&self) -> String {
        let raw = &self.sb[sb::MOUNT..sb::MOUNT + sb::MOUNT_LEN];
        String::from_utf8_lossy(raw.split(|b| *b == 0).next().unwrap_or_default()).into_owned()
    }

    #[must_use]
    pub fn title_id(&self) -> Option<String> {
        let mount = self.mount_point().to_ascii_uppercase();
        let is_id = |w: &&[u8]| (w.starts_with(b"PPSA") || w.starts_with(b"CUSA") || w.starts_with(b"NPXS")) && w[4..].iter().all(u8::is_ascii_digit);
        mount.as_bytes().windows(9).find(is_id).map(|w| String::from_utf8_lossy(w).into_owned())
    }

    fn total(&self, index: usize) -> u64 {
        u64_at(&self.sb, sb::TOTALS + index * 8)
    }
    #[must_use]
    pub fn directories(&self) -> u64 {
        self.total(0)
    }
    #[must_use]
    pub fn free_blocks(&self) -> u64 {
        self.total(1)
    }
    #[must_use]
    pub fn free_inodes(&self) -> u64 {
        self.total(2)
    }
    #[must_use]
    pub fn free_bytes(&self) -> u64 {
        self.free_blocks().saturating_mul(self.geometry.block).saturating_add(self.total(3).saturating_mul(self.geometry.fragment))
    }
    #[must_use]
    pub fn is_clean(&self) -> bool {
        self.sb[sb::CLEAN] != 0
    }

    /// Phần đầu ổ chứa mọi bảng quản lý của nhóm đầu tiên, tới hết bảng tổng.
    pub(in crate::ps5) fn metadata_len(&self) -> u64 {
        (self.geometry.summary_at + self.geometry.summary_frags()) * self.geometry.fragment
    }

    /// Vì sao không ghi được ổ này; `None` = ghi được.
    #[must_use]
    pub fn write_blocker(&self) -> Option<String> {
        use super::layout::{FLAG_GJOURNAL, FLAG_SU_JOURNAL};
        let g = &self.geometry;
        let why = if g.frag != 1 {
            return Some(format!("ổ dùng fragment (bsize {}, fsize {}), chỉ ghi được khi hai số bằng nhau", g.block, g.fragment));
        } else if g.flags & FLAG_SU_JOURNAL != 0 {
            "ổ bật journal soft-updates (SU+J), ghi ngoài máy sẽ lệch journal"
        } else if g.flags & FLAG_GJOURNAL != 0 {
            "ổ bật gjournal"
        } else if u32_at(&self.sb, sb::CHECK_HASH) != 0 {
            "ổ bật check-hash metadata (FreeBSD 12+), chưa tính lại được"
        } else if u64_at(&self.sb, sb::PENDING_BLOCKS) != 0 || u32_at(&self.sb, sb::PENDING_INODES) != 0 {
            "ổ còn khối hoặc inode đang chờ giải phóng"
        } else {
            return None;
        };
        Some(why.to_owned())
    }

    // ── đọc thô ──

    pub(super) fn read_into(&mut self, fragment: u64, buf: &mut [u8]) -> Result<()> {
        let at = fragment * self.geometry.fragment;
        self.disk.seek(SeekFrom::Start(at)).and_then(|_| self.disk.read_exact(buf)).map_err(net(format!("Đọc {} tại {at}", self.name)))
    }

    pub(super) fn read_block(&mut self, fragment: u64) -> Result<Vec<u8>> {
        let mut buf = vec![0; usize::try_from(self.geometry.block).unwrap_or(0)];
        self.read_into(fragment, &mut buf)?;
        Ok(buf)
    }

    pub(super) fn group(&mut self, index: u32) -> Result<&mut Vec<u8>> {
        let g = self.geometry;
        let at = (g.group_start(index) + g.cg_at) * g.fragment;
        match self.groups.entry(index) {
            Entry::Occupied(e) => Ok(e.into_mut()),
            Entry::Vacant(e) => {
                let data = read_at(&mut self.disk, &self.name, at, g.cg_size)?;
                check_group(&data, index, &g)?;
                Ok(e.insert(data))
            }
        }
    }

    pub(super) fn inode(&mut self, number: u32) -> Result<Inode> {
        let at = self.geometry.inode_offset(number)?;
        let mut inode = Inode::blank(number);
        self.disk.seek(SeekFrom::Start(at)).and_then(|_| self.disk.read_exact(&mut *inode.raw)).map_err(net(format!("Đọc inode {number} của {}", self.name)))?;
        Ok(inode)
    }

    pub(super) fn block_map(&mut self, inode: &Inode) -> Result<BlockMap> {
        let mut map = BlockMap { data: Vec::new(), indirect: Vec::new() };
        if inode.inline_target().is_some() {
            return Ok(map);
        }
        let g = self.geometry;
        let blocks = inode.size().div_ceil(g.block);
        // File thưa có thể lớn hơn ổ, nhưng không thể vô hạn: con số vô lý sẽ ăn hết RAM.
        if blocks > (g.size / g.frag).saturating_mul(16).saturating_add(1024) {
            return Err(Error::corrupt(format!("Inode {}: kích thước {} vô lý.", inode.number, inode.size())));
        }
        let blocks = usize::try_from(blocks).map_err(|_| Error::corrupt("file quá lớn"))?;
        map.data.extend((0..DIRECT.min(blocks)).map(|i| inode.pointer(i)));
        for level in 0..3 {
            if map.data.len() < blocks {
                self.walk_indirect(inode, inode.pointer(DIRECT + level), level, blocks, &mut map)?;
            }
        }
        for address in map.data.iter().filter(|a| **a != 0) {
            self.check_address(*address, inode.number)?;
        }
        Ok(map)
    }

    fn walk_indirect(&mut self, inode: &Inode, address: u64, level: usize, blocks: usize, map: &mut BlockMap) -> Result<()> {
        let per_block = usize::try_from(self.geometry.pointers_per_block()).unwrap_or(0);
        if address == 0 {
            let span = (0..=level).try_fold(1usize, |n, _| n.checked_mul(per_block)).unwrap_or(usize::MAX);
            map.data.resize(blocks.min(map.data.len().saturating_add(span)), 0);
            return Ok(());
        }
        self.check_address(address, inode.number)?;
        map.indirect.push(address);
        let pointers = self.read_block(address)?;
        for i in 0..per_block {
            if map.data.len() >= blocks {
                break;
            }
            let next = u64_at(&pointers, i * 8);
            if level == 0 { map.data.push(next) } else { self.walk_indirect(inode, next, level - 1, blocks, map)? }
        }
        Ok(())
    }

    fn check_address(&self, address: u64, number: u32) -> Result<()> {
        let g = &self.geometry;
        if address >= g.size {
            return Err(Error::corrupt(format!("Inode {number}: con trỏ khối {address} ngoài ổ (fs_size {}).", g.size)));
        }
        Ok(())
    }

    /// Đọc hết nội dung một inode, gộp các khối liền nhau.
    pub(super) fn read_data(&mut self, inode: &Inode, mut sink: impl FnMut(&[u8]) -> Result<()>) -> Result<()> {
        if let Some(target) = inode.inline_target() {
            return sink(target);
        }
        let g = self.geometry;
        let map = self.block_map(inode)?.data;
        let mut left = inode.size();
        let mut buf = vec![0; usize::try_from(MAX_RUN.min(left.next_multiple_of(g.block)).max(g.block)).unwrap_or(0)];
        let mut at = 0;
        while at < map.len() {
            let first = map[at];
            let most = usize::try_from(MAX_RUN / g.block).unwrap_or(1).max(1);
            let run = if first == 0 { 1 } else { (1..most.min(map.len() - at)).take_while(|i| map[at + i] == first + *i as u64 * g.frag).count() + 1 };
            let want = left.min(run as u64 * g.block);
            let part = &mut buf[..usize::try_from(want).unwrap_or(0)];
            if first == 0 {
                part.fill(0)
            } else {
                self.read_into(first, part)?
            }
            sink(part)?;
            left -= want;
            at += run;
        }
        Ok(())
    }

    /// Chỗ nằm của mọi tệp ngay trong thư mục `dir`: tên và các đoạn liền nhau (vị trí byte, độ dài). `None` là lỗ của tệp thưa.
    /// Đoạn cuối tính tròn khối nên có thể dài hơn tệp.
    #[expect(clippy::type_complexity, reason = "chỉ một nơi dùng, đặt tên kiểu riêng không rõ hơn")]
    pub(in crate::ps5) fn runs(&mut self, dir: &str) -> Result<Vec<(String, Vec<(Option<u64>, u64)>)>> {
        let g = self.geometry;
        let inode = self.require(dir)?;
        let mut out = Vec::new();
        for entry in self.entries(&inode)? {
            let file = self.inode(entry.inode)?;
            if !file.is_file() {
                continue;
            }
            let mut runs: Vec<(Option<u64>, u64)> = Vec::new();
            for address in self.block_map(&file)?.data {
                let at = (address != 0).then(|| address * g.fragment);
                match runs.last_mut() {
                    Some((None, len)) if at.is_none() => *len += g.block,
                    Some((Some(start), len)) if at == Some(*start + *len) => *len += g.block,
                    _ => runs.push((at, g.block)),
                }
            }
            out.push((entry.name, runs));
        }
        Ok(out)
    }

    // ── thư mục ──

    pub(super) fn dir_bytes(&mut self, dir: &Inode) -> Result<Vec<u8>> {
        if dir.size() > MAX_DIR {
            return Err(Error::corrupt(format!("Thư mục inode {} quá lớn ({} byte).", dir.number, dir.size())));
        }
        let mut all = Vec::new();
        self.read_data(dir, |part| {
            all.extend_from_slice(part);
            Ok(())
        })?;
        Ok(all)
    }

    /// Không gồm `.` và `..`.
    pub(super) fn entries(&mut self, dir: &Inode) -> Result<Vec<DirEntry>> {
        let bytes = self.dir_bytes(dir)?;
        let mut out = Vec::new();
        for chunk in bytes.as_chunks::<DIR_CHUNK>().0 {
            let mut at = 0;
            while at + 8 <= DIR_CHUNK {
                let (inode, len, name) = (u32_at(chunk, at), usize::from(u16_at(chunk, at + 4)), usize::from(chunk[at + 7]));
                if len < 8 || at + len > DIR_CHUNK || 8 + name > len {
                    break; // khúc hỏng: bỏ phần còn lại của khúc
                }
                let text = String::from_utf8_lossy(&chunk[at + 8..at + 8 + name]);
                if inode != 0 && text != "." && text != ".." {
                    out.push(DirEntry { name: text.into_owned(), inode });
                }
                at += len;
            }
        }
        Ok(out)
    }

    /// Đúng chữ trước, không có thì không phân biệt hoa thường: game PS5 hạ chữ thường mọi đường dẫn.
    pub(super) fn find(&mut self, dir: &Inode, name: &str) -> Result<Option<DirEntry>> {
        let entries = self.entries(dir)?;
        let folded = fold_case(name);
        Ok(entries.iter().find(|e| e.name == name).or_else(|| entries.iter().find(|e| fold_case(&e.name) == folded)).cloned())
    }

    pub(super) fn lookup(&mut self, path: &str) -> Result<Option<Inode>> {
        let mut inode = self.inode(ROOT)?;
        for part in split_path(path) {
            if !inode.is_dir() {
                return Ok(None);
            }
            let Some(entry) = self.find(&inode, part)? else { return Ok(None) };
            inode = self.inode(entry.inode)?;
        }
        Ok(Some(inode))
    }

    fn require(&mut self, path: &str) -> Result<Inode> {
        self.lookup(path)?.ok_or_else(|| Error::invalid(format!("Trong ổ không có {path}")))
    }

    pub fn exists(&mut self, path: &str) -> Result<bool> {
        Ok(self.lookup(path)?.is_some())
    }

    pub fn tree(&mut self) -> Result<Node> {
        let root = self.inode(ROOT)?;
        let mut node = Node { name: String::new(), path: "/".to_owned(), kind: NodeKind::Directory, size: 0, modified: root.modified(), children: Vec::new() };
        self.fill(&mut node, &root, &mut HashSet::from([ROOT]), 0)?;
        Ok(node)
    }

    fn fill(&mut self, parent: &mut Node, dir: &Inode, seen: &mut HashSet<u32>, depth: usize) -> Result<()> {
        if depth > MAX_DEPTH {
            return Err(Error::corrupt("Cây thư mục sâu bất thường."));
        }
        let mut entries = self.entries(dir)?;
        entries.sort_by(|a, b| cmp_ordinal(&a.name, &b.name));
        for e in entries {
            let inode = self.inode(e.inode)?;
            let kind = if inode.is_dir() {
                NodeKind::Directory
            } else if inode.is_link() {
                NodeKind::Link
            } else {
                NodeKind::File
            };
            let mut child = Node {
                path: format!("{}/{}", parent.path.trim_end_matches('/'), e.name),
                name: e.name,
                kind,
                size: if inode.is_dir() { 0 } else { inode.size() },
                modified: inode.modified(),
                children: Vec::new(),
            };
            // Hai thư mục trỏ cùng một inode là ổ hỏng: chỉ đi vào một lần.
            if inode.is_dir() && seen.insert(e.inode) {
                self.fill(&mut child, &inode, seen, depth + 1)?;
            }
            parent.children.push(child);
        }
        Ok(())
    }

    // ── rút file ──

    pub fn sha256(&mut self, path: &str) -> Result<String> {
        let inode = self.require(path)?;
        if !inode.is_file() {
            return Err(Error::invalid(format!("{path} không phải file.")));
        }
        let mut hash = Sha256::new();
        self.read_data(&inode, |part| {
            hash.update(part);
            Ok(())
        })?;
        Ok(hex_lower(&hash.finalize()))
    }

    /// Rút một file, hoặc cả thư mục, vào `dest`.
    pub fn extract(&mut self, path: &str, dest: &Path, ctx: JobCtx<'_>) -> Result<Extracted> {
        let inode = self.require(path)?;
        let name = match split_path(path).last() {
            Some(name) => (*name).to_owned(),
            None => self.title_id().map_or_else(|| "download0".to_owned(), |id| id + "_download0"),
        };
        let mut plan = Plan::default();
        let target = plan.claim(dest, &name);
        self.collect(inode, target, &mut plan, 0)?;
        let bytes = plan.files.iter().map(|(i, _)| i.size()).sum();
        crate::fsutil::require_space(dest, bytes)?;
        let meter = Meter::new(ctx, bytes);
        for (inode, path) in &plan.files {
            create_parent(path)?;
            let mut file = File::create(path).at(path)?;
            self.read_data(inode, |part| {
                ctx.cancel.check()?;
                file.write_all(part).at(path)?;
                meter.add(part.len() as u64, || format!("{} ({})", path.display(), format_size(inode.size())));
                Ok(())
            })?;
            if let Ok(seconds) = u64::try_from(inode.modified()) {
                // Giờ vô lý trong ổ thì bỏ qua: nội dung mới là thứ cần.
                let _ = OpenOptions::new().write(true).open(path).and_then(|f| f.set_modified(SystemTime::UNIX_EPOCH + Duration::from_secs(seconds)));
            }
        }
        meter.finish();
        Ok(Extracted { files: plan.files.len(), bytes })
    }

    fn collect(&mut self, inode: Inode, target: PathBuf, plan: &mut Plan, depth: usize) -> Result<()> {
        if depth > MAX_DEPTH {
            return Err(Error::corrupt("Cây thư mục sâu bất thường."));
        }
        if inode.is_dir() {
            fs::create_dir_all(&target).at(&target)?;
            for e in self.entries(&inode)? {
                let child = self.inode(e.inode)?;
                let path = plan.claim(&target, &e.name);
                self.collect(child, path, plan, depth + 1)?;
            }
        } else if inode.is_file() {
            plan.files.push((inode, target));
        }
        Ok(())
    }
}

#[derive(Default)]
struct Plan {
    files: Vec<(Inode, PathBuf)>,
    taken: HashSet<String>,
}

impl Plan {
    /// UFS2 phân biệt hoa thường còn Windows thì không: `A` và `a` phải ra hai tên khác nhau, không đè nhau.
    fn claim(&mut self, dir: &Path, name: &str) -> PathBuf {
        let name = windows_name(name);
        let mut path = dir.join(&name);
        let mut n = 2;
        while !self.taken.insert(fold_case(&path.to_string_lossy())) {
            path = dir.join(format!("{name} ({n})"));
            n += 1;
        }
        path
    }
}

fn read_at<F: Read + Seek>(disk: &mut F, name: &str, at: u64, len: usize) -> Result<Vec<u8>> {
    let mut buf = vec![0; len];
    disk.seek(SeekFrom::Start(at)).and_then(|_| disk.read_exact(&mut buf)).map_err(net(format!("Đọc {name} tại {at}")))?;
    Ok(buf)
}

/// Kiểm một lần lúc đọc, để mọi chỗ dùng bitmap sau đó không bao giờ ra ngoài mảng.
fn check_group(b: &[u8], index: u32, g: &Geometry) -> Result<()> {
    if u32_at(b, cg::MAGIC) != CG_MAGIC {
        return Err(Error::corrupt(format!("Cylinder group {index} hỏng (sai magic).")));
    }
    let n = |at| u32_at(b, at) as usize;
    let fits = |at: usize, bytes: usize| n(at).checked_add(bytes).is_some_and(|end| end <= b.len());
    let ok = n(cg::NDBLK) as u64 <= g.frags_per_group
        && u32_at(b, cg::NIBLK) <= g.inodes_per_group
        && u32_at(b, cg::INODES_READY) <= g.inodes_per_group
        && fits(cg::INODES_USED, (g.inodes_per_group as usize).div_ceil(8))
        && fits(cg::BLOCKS_FREE, n(cg::NDBLK).div_ceil(8))
        && (g.contig == 0
            || (n(cg::NCLUSTERS) as u64 * g.frag <= n(cg::NDBLK) as u64
                // Bản đồ cụm có một bit cho mỗi khối, không phải mỗi fragment (ổ PS4: 32 KB / 4 KB).
                && fits(cg::CLUSTERS, n(cg::NDBLK).div_ceil(usize::try_from(g.frag).unwrap_or(1)).div_ceil(8))
                && fits(cg::CLUSTER_SUMS, (g.contig + 1) * 4)));
    if ok { Ok(()) } else { Err(Error::corrupt(format!("Cylinder group {index} hỏng (bảng trỏ ra ngoài)."))) }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Số liệu lấy từ ổ 256 MB của một app PS4: khối 32 KB chia 8 fragment, bản đồ cụm dài 1 KB nằm sát bitmap khối.
    #[test]
    fn group_with_fragments_is_accepted() {
        let geometry = Geometry {
            block: 32768,
            fragment: 4096,
            frag: 8,
            groups: 1,
            inodes_per_group: 16384,
            frags_per_group: 65536,
            backup_at: 24,
            cg_at: 32,
            inodes_at: 40,
            data_at: 1064,
            cg_size: 12288,
            summary_at: 1064,
            summary_size: 4096,
            contig: 4,
            flags: 2,
            min_free_percent: 0,
            size: 65536,
            data_size: 64472,
        };
        let mut group = vec![0; geometry.cg_size];
        let fields = [
            (cg::MAGIC, CG_MAGIC),
            (cg::NDBLK, 65536),
            (cg::INODES_USED, 0xa8),
            (cg::BLOCKS_FREE, 0x8a8),
            (cg::CLUSTER_SUMS, 0x28a4),
            (cg::CLUSTERS, 0x28b8),
            (cg::NCLUSTERS, 8192),
            (cg::NIBLK, 16384),
            (cg::INODES_READY, 256),
        ];
        for (at, value) in fields {
            group[at..at + 4].copy_from_slice(&u32::to_le_bytes(value));
        }
        assert!(check_group(&group, 0, &geometry).is_ok());

        group[cg::CLUSTERS..cg::CLUSTERS + 4].copy_from_slice(&0x2c01_u32.to_le_bytes());
        assert!(check_group(&group, 0, &geometry).is_err(), "bản đồ cụm tràn ra ngoài nhóm");
    }
}
