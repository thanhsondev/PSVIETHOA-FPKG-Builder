//! Kiểm ổ kiểu `fsck_ffs`, bản rút gọn và chỉ đọc: cây thư mục, số liên kết, bitmap inode và khối, các bảng tổng, bản đồ cụm.
//! Không kiểm superblock dự phòng và thuộc tính mở rộng (ổ của PS5 không dùng).

use std::{
    collections::{HashMap, HashSet, VecDeque},
    fmt,
    io::{Read, Seek},
};

use super::{
    image::Image,
    layout::{DIR_CHUNK, DIRECT, DT_DIR, DT_FILE, DT_LINK, FLAG_SOFT_UPDATES, Inode, ROOT, SECTOR, bit, cg, dir_entry_len, u16_at, u32_at},
};
use crate::{Result, job::CancelToken, text::group_digits};

const MAX_ERRORS: usize = 200;
const MAX_NOTES: usize = 50;
const MAX_PER_GROUP: usize = 20;

#[derive(Debug, Clone, Default)]
pub struct Report {
    pub errors: Vec<String>,
    pub notes: Vec<String>,
    pub inodes: usize,
    pub directories: usize,
    pub files: usize,
    pub used_blocks: u64,
    pub free_blocks: u64,
}

impl Report {
    #[must_use]
    pub fn is_ok(&self) -> bool {
        self.errors.is_empty()
    }

    fn error(&mut self, message: String) {
        match self.errors.len() {
            0..MAX_ERRORS => self.errors.push(message),
            MAX_ERRORS => self.errors.push("… (còn nữa)".to_owned()),
            _ => {}
        }
    }
}

impl fmt::Display for Report {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        if self.is_ok() {
            let n = |v: usize| group_digits(v as u64);
            writeln!(
                f,
                "Nhất quán: {} inode ({} thư mục, {} file), {} khối dùng, {} khối trống.",
                n(self.inodes),
                n(self.directories),
                n(self.files),
                group_digits(self.used_blocks),
                group_digits(self.free_blocks)
            )?;
        } else {
            writeln!(f, "LỖI ({}):", self.errors.len())?;
        }
        for e in &self.errors {
            writeln!(f, "  ✗ {e}")?;
        }
        for n in &self.notes {
            writeln!(f, "  · {n}")?;
        }
        Ok(())
    }
}

struct Checker<'a, F> {
    image: &'a mut Image<F>,
    report: Report,
    /// Fragment → inode đang giữ nó, 0 = chưa ai.
    owner: Vec<u32>,
    links: HashMap<u32, u32>,
    seen: HashMap<u32, Inode>,
    /// Theo thứ tự gặp, để báo lỗi luôn ra cùng một thứ tự.
    order: Vec<u32>,
}

impl<F: Read + Seek> Image<F> {
    /// `Err` chỉ khi bị huỷ hoặc không đọc được file; ổ hỏng thì nằm trong [`Report::errors`].
    pub fn check(&mut self, cancel: &CancelToken) -> Result<Report> {
        let fragments = usize::try_from(self.geometry.size).unwrap_or(0);
        let mut c = Checker { image: self, report: Report::default(), owner: vec![0; fragments], links: HashMap::new(), seen: HashMap::new(), order: Vec::new() };
        c.walk(cancel)?;
        if c.report.directories > 0 {
            c.check_links();
            c.check_groups(cancel)?;
        }
        let mut distinct = HashSet::new();
        c.report.notes.retain(|n| distinct.insert(n.clone()));
        c.report.notes.truncate(MAX_NOTES);
        c.report.inodes = c.seen.len();
        Ok(c.report)
    }
}

impl<F: Read + Seek> Checker<'_, F> {
    fn walk(&mut self, cancel: &CancelToken) -> Result<()> {
        let root = self.image.inode(ROOT)?;
        if !root.is_dir() {
            self.report.error("Inode gốc (2) không phải thư mục.".to_owned());
            return Ok(());
        }
        self.visit(root);
        let mut queue = VecDeque::from([(ROOT, ROOT)]);
        while let Some((number, parent)) = queue.pop_front() {
            cancel.check()?;
            self.report.directories += 1;
            let Some(dir) = self.seen.get(&number).cloned() else { continue };
            let bytes = match self.image.dir_bytes(&dir) {
                Ok(bytes) => bytes,
                Err(e) => {
                    self.report.error(format!("Thư mục {number}: {e}"));
                    continue;
                }
            };
            if bytes.is_empty() || bytes.len() % DIR_CHUNK != 0 {
                self.report.error(format!("Thư mục {number}: cỡ {} không phải bội 512.", bytes.len()));
            }
            let mut dots = (false, false);
            for (index, chunk) in bytes.as_chunks::<DIR_CHUNK>().0.iter().enumerate() {
                self.check_chunk(number, parent, index, chunk, &mut dots, &mut queue)?;
            }
            if dots != (true, true) {
                self.report.error(format!("Thư mục {number}: thiếu \".\" hoặc \"..\"."));
            }
        }
        Ok(())
    }

    fn check_chunk(&mut self, dir: u32, parent: u32, index: usize, chunk: &[u8], dots: &mut (bool, bool), queue: &mut VecDeque<(u32, u32)>) -> Result<()> {
        let mut at = 0;
        while at < DIR_CHUNK {
            let shown = index * DIR_CHUNK + at;
            if at + 8 > DIR_CHUNK {
                self.report.error(format!("Thư mục {dir}: chunk {index} không khép kín (offset {shown})."));
                break;
            }
            let (child, len, kind, name_len) = (u32_at(chunk, at), usize::from(u16_at(chunk, at + 4)), chunk[at + 6], usize::from(chunk[at + 7]));
            if len < 8 || !len.is_multiple_of(4) || at + len > DIR_CHUNK {
                self.report.error(format!("Thư mục {dir}: reclen {len} sai ở offset {shown}."));
                break;
            }
            if child != 0 {
                if dir_entry_len(name_len) > len {
                    self.report.error(format!("Thư mục {dir}: tên dài hơn reclen ở offset {shown}."));
                    break;
                }
                let name = String::from_utf8_lossy(&chunk[at + 8..at + 8 + name_len]).into_owned();
                if chunk[at + 8 + name_len] != 0 {
                    self.report.notes.push(format!("Thư mục {dir}: tên \"{name}\" thiếu byte 0 kết thúc."));
                }
                *self.links.entry(child).or_default() += 1;
                match name.as_str() {
                    "." => {
                        dots.0 = true;
                        if child != dir {
                            self.report.error(format!("Thư mục {dir}: \".\" trỏ {child}."));
                        }
                    }
                    ".." => {
                        dots.1 = true;
                        if child != parent {
                            self.report.error(format!("Thư mục {dir}: \"..\" trỏ {child}, đúng ra {parent}."));
                        }
                    }
                    _ => self.check_child(dir, child, kind, &name, queue)?,
                }
            }
            at += len;
        }
        Ok(())
    }

    fn check_child(&mut self, dir: u32, child: u32, kind: u8, name: &str, queue: &mut VecDeque<(u32, u32)>) -> Result<()> {
        let g = self.image.geometry;
        if child <= 1 || u64::from(child) >= u64::from(g.groups) * u64::from(g.inodes_per_group) {
            self.report.error(format!("Thư mục {dir}: \"{name}\" trỏ inode {child} không hợp lệ."));
            return Ok(());
        }
        let inode = self.image.inode(child)?;
        if inode.mode() == 0 {
            self.report.error(format!("Thư mục {dir}: \"{name}\" trỏ inode {child} chưa cấp (mode 0)."));
        }
        let want = if inode.is_dir() {
            DT_DIR
        } else if inode.is_file() {
            DT_FILE
        } else if inode.is_link() {
            DT_LINK
        } else {
            kind
        };
        if kind != want {
            self.report.error(format!("Thư mục {dir}: \"{name}\" d_type {kind} ≠ {want}."));
        }
        if name != name.to_lowercase() {
            self.report.notes.push(format!("Có chữ hoa: \"{name}\" (game PS5 hạ chữ thường mọi đường dẫn — có thể không mở được)."));
        }
        if self.seen.contains_key(&child) {
            if inode.is_dir() {
                self.report.error(format!("Thư mục {child} có hai cha."));
            }
            return Ok(());
        }
        if inode.is_dir() {
            queue.push_back((child, dir))
        } else {
            self.report.files += 1
        }
        self.visit(inode);
        Ok(())
    }

    /// Ghi nhận một inode và mọi khối của nó.
    fn visit(&mut self, inode: Inode) {
        let number = inode.number;
        match self.image.block_map(&inode) {
            Ok(map) => {
                let g = self.image.geometry;
                let mut held = 0;
                for (index, address) in map.data.iter().enumerate().filter(|(_, a)| **a != 0) {
                    // Khối cuối của file nhỏ chỉ chiếm vừa đủ số fragment nó cần.
                    let rest = inode.size() - index as u64 * g.block;
                    let count = if map.data.len() <= DIRECT { rest.min(g.block).div_ceil(g.fragment) } else { g.frag };
                    self.claim(number, *address, count, "khối dữ liệu");
                    held += count;
                }
                for address in &map.indirect {
                    self.claim(number, *address, g.frag, "khối gián tiếp");
                    held += g.frag;
                }
                let want = held * (g.fragment / SECTOR);
                if inode.sectors() != want {
                    self.report.error(format!("Inode {number}: di_blocks {} ≠ {want} ({} khối).", inode.sectors(), held.div_ceil(g.frag)));
                }
                let holes = map.data.iter().filter(|a| **a == 0).count();
                if holes > 0 {
                    self.report.notes.push(format!("Inode {number}: file thưa ({holes} lỗ)."));
                }
            }
            Err(e) => self.report.error(format!("Inode {number}: không đọc được bản đồ khối — {e}")),
        }
        self.order.push(number);
        self.seen.insert(number, inode);
    }

    /// Ghi tên `inode` lên `count` fragment từ `first`; mỗi khối chỉ báo lỗi một lần.
    fn claim(&mut self, inode: u32, first: u64, count: u64, what: &str) {
        for address in first..first + count {
            if self.image.geometry.is_metadata(address) {
                self.report.error(format!("Inode {inode}: {what} {address} trỏ vào vùng metadata."));
                return;
            }
            let Some(owner) = usize::try_from(address).ok().and_then(|a| self.owner.get_mut(a)) else {
                self.report.error(format!("Inode {inode}: {what} {address} ngoài ổ."));
                return;
            };
            if *owner != 0 {
                let before = *owner;
                self.report.error(format!("Khối {address} bị dùng chung: inode {before} và inode {inode}."));
                return;
            }
            *owner = inode;
        }
    }

    fn check_links(&mut self) {
        for number in &self.order {
            let have = u32::from(self.seen[number].links());
            let want = self.links.get(number).copied().unwrap_or(0);
            if have != want {
                self.report.error(format!("Inode {number}: nlink {have} ≠ {want} tham chiếu."));
            }
        }
    }

    fn check_groups(&mut self, cancel: &CancelToken) -> Result<()> {
        let g = self.image.geometry;
        let mut summary = vec![0; g.summary_size];
        self.image.read_into(g.summary_at, &mut summary)?;
        let mut totals = [0u64; 3];
        for index in 0..g.groups {
            cancel.check()?;
            let group = match self.image.group(index) {
                Ok(group) => group.clone(),
                Err(e) => {
                    self.report.error(e.to_string());
                    continue;
                }
            };
            let (dirs, free_inodes) = self.check_inode_bitmap(index, &group);
            let (free_blocks, free_frags) = self.check_block_bitmap(index, &group);
            for (k, (name, want)) in [("ndir", dirs), ("nbfree", free_blocks), ("nifree", free_inodes), ("nffree", free_frags)].into_iter().enumerate() {
                let have = u32_at(&group, cg::COUNTS + k * 4);
                if u64::from(have) != want {
                    self.report.error(format!("cg {index}: cs_{name} {have} ≠ {want}."));
                }
                let copy = u32_at(&summary, index as usize * 16 + k * 4);
                if copy != have {
                    self.report.error(format!("Mảng cs (fs_csaddr) cg {index} trường {k}: {copy} ≠ cg_cs {have}."));
                }
            }
            if g.contig > 0 {
                self.check_clusters(index, &group);
            }
            totals = [totals[0] + dirs, totals[1] + free_blocks, totals[2] + free_inodes];
        }
        let have = [self.image.directories(), self.image.free_blocks(), self.image.free_inodes()];
        for (name, (have, want)) in ["ndir", "nbfree", "nifree"].into_iter().zip(have.into_iter().zip(totals)) {
            if have != want {
                self.report.error(format!("fs_cstotal.{name} {have} ≠ {want}."));
            }
        }
        self.report.free_blocks = totals[1];
        if !self.image.is_clean() {
            self.report.notes.push("fs_clean = 0 (giữ nguyên như lúc máy ghi; kernel PS5 vẫn gắn ổ soft-updates).".to_owned());
        }
        if g.flags & FLAG_SOFT_UPDATES != 0 {
            self.report.notes.push("Soft-updates bật (không journal).".to_owned());
        }
        Ok(())
    }

    /// (số thư mục, số inode trống)
    fn check_inode_bitmap(&mut self, index: u32, group: &[u8]) -> (u64, u64) {
        let g = self.image.geometry;
        if u32_at(group, cg::INDEX) != index {
            self.report.error(format!("cg {index}: cg_cgx = {}.", u32_at(group, cg::INDEX)));
        }
        let (map, ready) = (&group[u32_at(group, cg::INODES_USED) as usize..], u32_at(group, cg::INODES_READY));
        let (mut dirs, mut free, mut bad) = (0, 0, 0);
        for i in 0..g.inodes_per_group {
            let number = index * g.inodes_per_group + i;
            let (used, inode) = (bit(map, i as usize), self.seen.get(&number));
            let want = number < ROOT || inode.is_some();
            free += u64::from(!used);
            dirs += u64::from(inode.is_some_and(Inode::is_dir));
            if used != want {
                bad += 1;
                if bad <= MAX_PER_GROUP {
                    self.report.error(if used {
                        format!("Inode {number} đánh dấu đang dùng nhưng không thư mục nào trỏ tới (mồ côi).")
                    } else {
                        format!("Inode {number} đang được dùng nhưng bitmap inode ghi trống.")
                    });
                }
            }
            if want && number >= ROOT && i >= ready {
                self.report.error(format!("Inode {number} nằm ngoài vùng đã khởi tạo (cg_initediblk {ready})."));
            }
        }
        (dirs, free)
    }

    /// (số khối trống trọn vẹn, số fragment trống lẻ)
    fn check_block_bitmap(&mut self, index: u32, group: &[u8]) -> (u64, u64) {
        let g = self.image.geometry;
        let (map, count) = (&group[u32_at(group, cg::BLOCKS_FREE) as usize..], u64::from(u32_at(group, cg::NDBLK)));
        let start = g.group_start(index);
        let want = g.frags_per_group.min(g.size - start);
        if count != want {
            self.report.error(format!("cg {index}: cg_ndblk {count} ≠ {want}."));
        }
        let (mut blocks, mut frags, mut bad) = (0, 0, 0);
        for first in (0..count).step_by(usize::try_from(g.frag).unwrap_or(1)) {
            let mut free_here = 0;
            for rel in first..(first + g.frag).min(count) {
                let address = start + rel;
                let free = usize::try_from(rel).is_ok_and(|i| bit(map, i));
                let owner = usize::try_from(address).ok().and_then(|a| self.owner.get(a)).copied().unwrap_or(0);
                let used = owner != 0 || g.is_metadata(address);
                free_here += u64::from(free);
                self.report.used_blocks += u64::from(!free);
                if free == used {
                    bad += 1;
                    if bad <= MAX_PER_GROUP {
                        self.report.error(match (free, owner) {
                            (true, 0) => format!("Khối {address} đang được dùng (metadata) nhưng bitmap ghi trống."),
                            (true, _) => format!("Khối {address} đang được dùng (inode {owner}) nhưng bitmap ghi trống."),
                            (false, _) => format!("Khối {address} bitmap ghi đang dùng nhưng không ai tham chiếu (rò khối)."),
                        });
                    }
                }
            }
            if free_here == g.frag { blocks += 1 } else { frags += free_here }
        }
        if bad > MAX_PER_GROUP {
            self.report.error(format!("cg {index}: còn {} lỗi bitmap khối nữa.", bad - MAX_PER_GROUP));
        }
        (blocks, frags)
    }

    fn check_clusters(&mut self, index: u32, group: &[u8]) {
        let g = self.image.geometry;
        let (sums, wrong) = clusters(&mut group.to_vec(), g.frag, g.contig);
        if wrong > 0 {
            self.report.error(format!("cg {index}: bản đồ cluster lệch bitmap khối {wrong} bit."));
        }
        let table = u32_at(group, cg::CLUSTER_SUMS) as usize;
        for (i, want) in sums.iter().enumerate().skip(1) {
            let have = u32_at(group, table + i * 4);
            if have != *want {
                self.report.error(format!("cg {index}: cg_clustersum[{i}] {have} ≠ {want}."));
            }
        }
    }
}

/// Tính lại bản đồ cụm khối trống từ bitmap khối và ghi vào `group` (như `ffs_clusteracct`).
/// Trả về số cụm theo độ dài, và số bit trước đó bị sai.
pub(super) fn clusters(group: &mut [u8], frag: u64, contig: usize) -> (Vec<u32>, usize) {
    let frag = usize::try_from(frag).unwrap_or(1);
    let (free_at, map_at) = (u32_at(group, cg::BLOCKS_FREE) as usize, u32_at(group, cg::CLUSTERS) as usize);
    let (mut sums, mut wrong, mut run) = (vec![0; contig + 1], 0, 0);
    for block in 0..u32_at(group, cg::NCLUSTERS) as usize {
        let free = (0..frag).all(|f| bit(&group[free_at..], block * frag + f));
        if bit(&group[map_at..], block) != free {
            wrong += 1;
            super::layout::set_bit(&mut group[map_at..], block, free);
        }
        if free {
            run += 1;
        } else if run > 0 {
            sums[run.min(contig)] += 1;
            run = 0;
        }
    }
    if run > 0 {
        sums[run.min(contig)] += 1;
    }
    (sums, wrong)
}
