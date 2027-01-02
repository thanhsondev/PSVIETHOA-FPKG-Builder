//! Ghi mức thấp: cấp và trả khối, inode, mục thư mục, file. Chỉ dùng trên bản chép, không bao giờ trên file nguồn.
//!
//! Chỉ hỗ trợ khối = fragment, nên "khối" và "fragment" ở đây là một.

use std::{
    collections::{BTreeSet, HashMap},
    fs::File,
    io::{Read, Seek as _, SeekFrom, Write as _},
};

use jiff::Timestamp;
use sha2::{Digest as _, Sha256};

use super::{
    check::clusters,
    image::Image,
    layout::{
        DIR_CHUNK, DIRECT, DT_DIR, INODE, Inode, ROOT, SECTOR, SUPERBLOCK, TYPE_DIR, TYPE_FILE, bit, cg, dir_entry_len, put_u16, put_u32, put_u64, sb, set_bit, u16_at, u32_at,
        u64_at,
    },
};
use crate::{
    Error, Result,
    error::net,
    job::CancelToken,
    text::{format_size, hex_lower},
};

const MAX_DEPTH: usize = 128;
const WRITE_RUN: usize = 4 << 20;
const PERMISSIONS: u16 = 0x0FFF;

pub(super) struct Editor {
    pub(super) image: Image<File>,
    dirty: BTreeSet<u32>,
    zero_freed: bool,
    zeros: Vec<u8>,
    now: Timestamp,
}

/// Đếm thay đổi của một nhóm: thư mục, khối trống, inode trống.
struct Change {
    dirs: i32,
    blocks: i32,
    inodes: i32,
}

fn add(value: u32, change: i32) -> Result<u32> {
    value.checked_add_signed(change).ok_or_else(|| Error::corrupt("Số khối hoặc inode trống trong ổ bị sai, dừng ghi."))
}

impl Editor {
    pub(super) fn new(image: Image<File>, zero_freed: bool) -> Result<Self> {
        if let Some(why) = image.write_blocker() {
            return Err(Error::invalid(format!("Không ghi được download0.dat này: {why}.")));
        }
        let zeros = vec![0; block_len(&image)];
        Ok(Self { image, dirty: BTreeSet::new(), zero_freed, zeros, now: Timestamp::now() })
    }

    // ── ghi thô ──

    fn write_bytes(&mut self, at: u64, data: &[u8]) -> Result<()> {
        if at.checked_add(data.len() as u64).is_none_or(|end| end > self.image.geometry.total_bytes()) {
            return Err(Error::corrupt(format!("Ghi ra ngoài ổ (offset {at}).")));
        }
        self.image.disk.seek(SeekFrom::Start(at)).and_then(|_| self.image.disk.write_all(data)).map_err(net("Ghi download0.dat"))
    }

    fn write_block(&mut self, block: u64, data: &[u8]) -> Result<()> {
        self.write_bytes(block * self.image.geometry.fragment, data)
    }

    fn zero_block(&mut self, block: u64) -> Result<()> {
        let zeros = std::mem::take(&mut self.zeros);
        let result = self.write_block(block, &zeros);
        self.zeros = zeros;
        result
    }

    pub(super) fn write_inode(&mut self, inode: &Inode) -> Result<()> {
        let at = self.image.geometry.inode_offset(inode.number)?;
        self.write_bytes(at, &*inode.raw)
    }

    fn touch(&self, inode: &mut Inode, content: bool) {
        let (seconds, nanos) = self.clock();
        for (at, nano_at) in [(40, 64), (48, 72)].into_iter().skip(usize::from(!content)) {
            put_u64(&mut *inode.raw, at, seconds);
            put_u32(&mut *inode.raw, nano_at, nanos);
        }
    }

    fn clock(&self) -> (u64, u32) {
        (self.now.as_second().cast_unsigned(), self.now.subsec_nanosecond().unsigned_abs())
    }

    // ── bảng đếm ──

    fn count(&mut self, group: u32, change: &Change) -> Result<()> {
        self.dirty.insert(group);
        let changes = [change.dirs, change.blocks, change.inodes];
        let g = self.image.group(group)?;
        for (i, change) in changes.into_iter().enumerate() {
            let at = cg::COUNTS + i * 4;
            let value = add(u32_at(g, at), change)?;
            put_u32(g, at, value);
        }
        for (i, change) in changes.into_iter().enumerate() {
            let at = sb::TOTALS + i * 8;
            let value = u64_at(&self.image.sb, at).checked_add_signed(change.into()).ok_or_else(|| Error::corrupt("Bảng tổng của ổ bị sai, dừng ghi."))?;
            put_u64(&mut self.image.sb, at, value);
        }
        Ok(())
    }

    /// Đánh dấu một khối trống / đang dùng, ở cả bitmap khối lẫn bản đồ cụm.
    fn mark(group: &mut [u8], contig: usize, index: usize, free: bool) {
        let blocks = u32_at(group, cg::BLOCKS_FREE) as usize;
        set_bit(&mut group[blocks..], index, free);
        if contig > 0 {
            let map = u32_at(group, cg::CLUSTERS) as usize;
            set_bit(&mut group[map..], index, free);
        }
    }

    // ── khối ──

    /// Cấp `count` khối, càng liền nhau càng tốt, tìm từ `near` trở đi rồi vòng lại.
    fn take_blocks(&mut self, count: u64, near: u64) -> Result<Vec<u64>> {
        let geo = self.image.geometry;
        let free = self.image.free_blocks();
        if count > free {
            return Err(Error::invalid(format!("Hết chỗ trong download0.dat: cần {}, còn {}.", format_size(count * geo.block), format_size(free * geo.block))));
        }
        let want = usize::try_from(count).unwrap_or(usize::MAX);
        let mut got = Vec::with_capacity(want);
        let (first, near) = geo.group_of(near.min(geo.size - 1));
        for step in 0..geo.groups {
            if got.len() == want {
                break;
            }
            let index = (first + step) % geo.groups;
            let start = geo.group_start(index);
            let group = self.image.group(index)?;
            if u32_at(group, cg::COUNTS + 4) == 0 {
                continue;
            }
            let (map, total) = (u32_at(group, cg::BLOCKS_FREE) as usize, u32_at(group, cg::NDBLK) as usize);
            let from = if step == 0 { near.min(total) } else { 0 };
            let (mut taken, mut last) = (0, 0);
            for rel in (from..total).chain(0..from) {
                if got.len() == want {
                    break;
                }
                if !bit(&group[map..], rel) {
                    continue;
                }
                let address = start + rel as u64;
                if geo.is_metadata(address) {
                    return Err(Error::corrupt(format!("Bitmap cg {index} đánh dấu trống một khối metadata ({address}): ổ hỏng, dừng ghi.")));
                }
                Self::mark(group, geo.contig, rel, false);
                got.push(address);
                taken += 1;
                last = u32::try_from(rel).unwrap_or(0);
            }
            if taken > 0 {
                put_u32(group, cg::ROTOR, last);
                put_u32(group, cg::FRAG_ROTOR, last);
                self.count(index, &Change { dirs: 0, blocks: -taken, inodes: 0 })?;
            }
        }
        if got.len() == want { Ok(got) } else { Err(Error::corrupt("Bitmap khối không khớp tổng khối trống: ổ hỏng, dừng ghi.")) }
    }

    fn free_block(&mut self, address: u64) -> Result<()> {
        let geo = self.image.geometry;
        if address == 0 || address >= geo.size || geo.is_metadata(address) {
            return Err(Error::corrupt(format!("Không trả được khối {address} (ngoài vùng dữ liệu).")));
        }
        let (index, rel) = geo.group_of(address);
        let group = self.image.group(index)?;
        let map = u32_at(group, cg::BLOCKS_FREE) as usize;
        if bit(&group[map..], rel) {
            return Err(Error::corrupt(format!("Khối {address} đã trống sẵn: ổ hỏng, dừng ghi.")));
        }
        Self::mark(group, geo.contig, rel, true);
        self.count(index, &Change { dirs: 0, blocks: 1, inodes: 0 })?;
        if self.zero_freed { self.zero_block(address) } else { Ok(()) }
    }

    fn free_all_blocks(&mut self, inode: &Inode) -> Result<()> {
        let map = self.image.block_map(inode)?;
        map.data.into_iter().filter(|a| *a != 0).chain(map.indirect).try_for_each(|a| self.free_block(a))
    }

    /// Ghi 0 lên mọi khối trống, để bản share nén nhỏ và không lộ dữ liệu cũ.
    pub(super) fn zero_all_free(&mut self, cancel: &CancelToken, mut progress: impl FnMut(u64, u64)) -> Result<()> {
        let (geo, total) = (self.image.geometry, self.image.free_blocks());
        let mut done = 0;
        for index in 0..geo.groups {
            let start = geo.group_start(index);
            let group = self.image.group(index)?;
            let map = u32_at(group, cg::BLOCKS_FREE) as usize;
            let free: Vec<u64> = (0..u32_at(group, cg::NDBLK) as usize).filter(|i| bit(&group[map..], *i)).map(|i| start + i as u64).collect();
            for address in free.into_iter().filter(|a| !geo.is_metadata(*a)) {
                cancel.check()?;
                self.zero_block(address)?;
                done += 1;
                progress(done, total);
            }
        }
        Ok(())
    }

    // ── inode ──

    fn take_inode(&mut self, dir: bool, near_group: u32) -> Result<Inode> {
        let geo = self.image.geometry;
        for step in 0..geo.groups {
            let index = (near_group + step) % geo.groups;
            let group = self.image.group(index)?;
            if u32_at(group, cg::COUNTS + 8) == 0 {
                continue;
            }
            let (map, usable) = (u32_at(group, cg::INODES_USED) as usize, u32_at(group, cg::NIBLK).min(geo.inodes_per_group));
            let first = index * geo.inodes_per_group;
            let Some(slot) = (0..usable).find(|i| first + i > ROOT && !bit(&group[map..], *i as usize)) else { continue };
            set_bit(&mut group[map..], slot as usize, true);
            put_u32(group, cg::INODE_ROTOR, slot);
            self.prepare_inodes(index, slot, usable)?;
            self.count(index, &Change { dirs: dir.into(), blocks: 0, inodes: -1 })?;
            let mut inode = Inode::blank(first + slot);
            inode.set_generation(random_generation()?);
            let (seconds, nanos) = self.clock();
            for i in 0..4 {
                put_u64(&mut *inode.raw, 32 + i * 8, seconds);
                put_u32(&mut *inode.raw, 64 + i * 4, nanos);
            }
            put_u64(&mut *inode.raw, 232, 1); // di_modrev
            return Ok(inode);
        }
        Err(Error::invalid("Hết inode trong download0.dat: ổ có quá nhiều file."))
    }

    /// Bảng inode chỉ được ghi 0 tới một mức; lấn qua mức đó thì phải ghi 0 thêm trước khi dùng, như kernel.
    fn prepare_inodes(&mut self, index: u32, slot: u32, usable: u32) -> Result<()> {
        let geo = self.image.geometry;
        let per_block = u32::try_from(geo.block / INODE as u64).unwrap_or(1);
        let mut ready = u32_at(self.image.group(index)?, cg::INODES_READY);
        while slot + per_block > ready && ready < usable {
            let at = (geo.group_start(index) + geo.inodes_at) * geo.fragment + u64::from(ready) * INODE as u64;
            let zeros = vec![0; block_len(&self.image)];
            self.write_bytes(at, &zeros)?;
            ready += per_block;
            put_u32(self.image.group(index)?, cg::INODES_READY, ready);
        }
        Ok(())
    }

    fn free_inode(&mut self, inode: &Inode) -> Result<()> {
        let per_group = self.image.geometry.inodes_per_group;
        let (index, slot) = (inode.number / per_group, (inode.number % per_group) as usize);
        let group = self.image.group(index)?;
        let map = u32_at(group, cg::INODES_USED) as usize;
        if !bit(&group[map..], slot) {
            return Err(Error::corrupt(format!("Inode {} đã trống sẵn: ổ hỏng, dừng ghi.", inode.number)));
        }
        set_bit(&mut group[map..], slot, false);
        self.count(index, &Change { dirs: -i32::from(inode.is_dir()), blocks: 0, inodes: 1 })?;
        let mut blank = Inode::blank(inode.number);
        blank.set_generation(inode.generation().wrapping_add(1));
        self.write_inode(&blank)
    }

    // ── mục thư mục ──

    fn write_chunk(&mut self, dir: &Inode, at: usize, chunk: &[u8]) -> Result<()> {
        let block = self.image.geometry.block;
        let blocks = self.image.block_map(dir)?.data;
        let address = usize::try_from(at as u64 / block).ok().and_then(|i| blocks.get(i)).copied().filter(|a| *a != 0);
        let address = address.ok_or_else(|| Error::corrupt(format!("Thư mục inode {} thiếu khối.", dir.number)))?;
        self.write_bytes(address * block + at as u64 % block, chunk)
    }

    /// Nhét vào chỗ thừa của một khúc 512 byte; không còn chỗ thì nối thêm khúc.
    pub(super) fn add_entry(&mut self, dir: &mut Inode, name: &str, inode: u32, kind: u8) -> Result<()> {
        let name = checked_name(name)?;
        let need = dir_entry_len(name.len());
        let mut bytes = self.image.dir_bytes(dir)?;
        for (index, chunk) in bytes.as_chunks_mut::<DIR_CHUNK>().0.iter_mut().enumerate() {
            let mut at = 0;
            while at + 8 <= DIR_CHUNK {
                let len = entry_len(chunk, at, dir.number)?;
                let used = if u32_at(chunk, at) == 0 { 0 } else { dir_entry_len(usize::from(chunk[at + 7])) };
                if len >= used + need {
                    if used > 0 {
                        put_len(chunk, at, used);
                    }
                    put_entry(chunk, at + used, inode, len - used, kind, name);
                    self.write_chunk(dir, index * DIR_CHUNK, chunk)?;
                    self.touch(dir, true);
                    return self.write_inode(dir);
                }
                at += len;
            }
        }
        let (old, block) = (dir.size(), self.image.geometry.block);
        if !old.is_multiple_of(DIR_CHUNK as u64) {
            return Err(Error::corrupt(format!("Thư mục inode {} có cỡ {old} không chia hết 512.", dir.number)));
        }
        if old.is_multiple_of(block) {
            let slot = usize::try_from(old / block).ok().filter(|i| *i < DIRECT);
            let slot = slot.ok_or_else(|| Error::invalid("Thư mục có quá nhiều file (cần khối gián tiếp), chưa hỗ trợ."))?;
            let address = self.take_one(dir.pointer(0))?;
            self.zero_block(address)?;
            dir.set_pointer(slot, address);
            dir.set_sectors(dir.sectors() + block / SECTOR);
        }
        let mut chunk = [0; DIR_CHUNK];
        put_entry(&mut chunk, 0, inode, DIR_CHUNK, kind, name);
        dir.set_size(old + DIR_CHUNK as u64);
        self.write_chunk(dir, bytes.len(), &chunk)?;
        self.touch(dir, true);
        self.write_inode(dir)
    }

    fn take_one(&mut self, near: u64) -> Result<u64> {
        self.take_blocks(1, near)?.first().copied().ok_or(Error::Internal("không cấp được khối"))
    }

    /// Dồn chỗ của mục bị bỏ vào mục đứng trước; mục đầu khúc thì chỉ xoá số inode (như kernel).
    fn remove_entry(&mut self, dir: &mut Inode, name: &str) -> Result<()> {
        let mut bytes = self.image.dir_bytes(dir)?;
        for (index, chunk) in bytes.as_chunks_mut::<DIR_CHUNK>().0.iter_mut().enumerate() {
            let (mut at, mut before) = (0, None);
            while at + 8 <= DIR_CHUNK {
                let len = entry_len(chunk, at, dir.number)?;
                let end = (at + 8 + usize::from(chunk[at + 7])).min(DIR_CHUNK);
                if u32_at(chunk, at) != 0 && String::from_utf8_lossy(&chunk[at + 8..end]) == name {
                    match before {
                        Some(p) => {
                            let joined = entry_len(chunk, p, dir.number)? + len;
                            put_len(chunk, p, joined);
                        }
                        None => put_u32(chunk, at, 0),
                    }
                    self.write_chunk(dir, index * DIR_CHUNK, chunk)?;
                    self.touch(dir, true);
                    return self.write_inode(dir);
                }
                before = Some(at);
                at += len;
            }
        }
        Err(Error::corrupt(format!("Không thấy \"{name}\" trong thư mục inode {}.", dir.number)))
    }

    // ── thư mục và file ──

    /// `like`: lấy quyền và chủ sở hữu theo inode này.
    pub(super) fn make_dir(&mut self, parent: &mut Inode, name: &str, like: &Inode) -> Result<Inode> {
        checked_name(name)?;
        let block = self.image.geometry.block;
        let mut dir = self.take_inode(true, parent.number / self.image.geometry.inodes_per_group)?;
        let address = self.take_one(parent.pointer(0))?;
        let mut content = vec![0; block_len(&self.image)];
        put_entry(&mut content, 0, dir.number, 12, DT_DIR, b".");
        put_entry(&mut content, 12, parent.number, DIR_CHUNK - 12, DT_DIR, b"..");
        self.write_block(address, &content)?;
        dir.set_mode(TYPE_DIR | like.mode() & PERMISSIONS);
        dir.copy_owner(like);
        dir.set_links(2);
        dir.set_size(DIR_CHUNK as u64);
        dir.set_sectors(block / SECTOR);
        dir.set_pointer(0, address);
        self.write_inode(&dir)?;
        self.add_entry(parent, name, dir.number, DT_DIR)?;
        parent.set_links(parent.links() + 1);
        self.write_inode(parent)?;
        Ok(dir)
    }

    /// Chép `source` thành file mới, chưa gắn vào thư mục nào. Trả kèm SHA-256 của đúng các byte đã ghi.
    pub(super) fn create_file(
        &mut self,
        source: &mut impl Read,
        size: u64,
        like: &Inode,
        near_group: u32,
        cancel: &CancelToken,
        mut wrote: impl FnMut(u64),
    ) -> Result<(Inode, String)> {
        let geo = self.image.geometry;
        let blocks = size.div_ceil(geo.block);
        let total = blocks + indirect_blocks(blocks, geo.pointers_per_block());
        if total > self.image.free_blocks() {
            let free = format_size(self.image.free_blocks() * geo.block);
            return Err(Error::invalid(format!("Hết chỗ trong download0.dat: file cần {}, còn {free}.", format_size(total * geo.block))));
        }
        let mut inode = self.take_inode(false, near_group)?;
        let mut map = Mapper { free: self.take_blocks(total, geo.group_start(near_group) + geo.data_at)?.into_iter(), tables: HashMap::new(), per_block: geo.pointers_per_block() };
        let mut hash = Sha256::new();
        let block = block_len(&self.image);
        let mut run = Vec::with_capacity(WRITE_RUN);
        let (mut run_at, mut left) = (0, size);
        for index in 0..blocks {
            let address = map.place(&mut inode, index)?;
            let follows = !run.is_empty() && address == run_at + (run.len() / block) as u64;
            if !follows || run.len() >= WRITE_RUN {
                cancel.check()?;
                self.write_block(run_at, &run)?;
                wrote(run.len() as u64);
                run.clear();
                run_at = address;
            }
            let start = run.len();
            run.resize(start + block, 0);
            let want = usize::try_from(left.min(geo.block)).unwrap_or(block);
            source.read_exact(&mut run[start..start + want]).map_err(net("Đọc file nguồn (bị sửa trong lúc ghi?)"))?;
            hash.update(&run[start..start + want]);
            left -= want as u64;
        }
        self.write_block(run_at, &run)?;
        wrote(run.len() as u64);
        if map.free.next().is_some() {
            return Err(Error::Internal("lệch số khối khi ghi file"));
        }
        for (address, table) in map.tables {
            let bytes: Vec<u8> = table.iter().flat_map(|p| p.to_le_bytes()).collect();
            self.write_block(address, &bytes)?;
        }
        inode.set_mode(TYPE_FILE | like.mode() & PERMISSIONS);
        inode.copy_owner(like);
        inode.set_links(1);
        inode.set_size(size);
        inode.set_sectors(total * (geo.block / SECTOR));
        self.write_inode(&inode)?;
        Ok((inode, hex_lower(&hash.finalize())))
    }

    /// Xoá `name` khỏi `parent`, thư mục thì xoá cả cây. Trả về số file đã xoá.
    pub(super) fn remove_tree(&mut self, parent: &mut Inode, name: &str, depth: usize) -> Result<usize> {
        if depth > MAX_DEPTH {
            return Err(Error::corrupt("Cây thư mục sâu bất thường."));
        }
        let entry = self.image.entries(parent)?.into_iter().find(|e| e.name == name);
        let mut inode = self.image.inode(entry.ok_or(Error::Internal("mục cần xoá không còn"))?.inode)?;
        if !inode.is_dir() {
            self.remove_entry(parent, name)?;
            if inode.links() > 1 {
                inode.set_links(inode.links() - 1); // còn tên khác trỏ tới
                self.touch(&mut inode, false);
                self.write_inode(&inode)?;
            } else {
                self.free_all_blocks(&inode)?;
                self.free_inode(&inode)?;
            }
            return Ok(1);
        }
        let mut files = 0;
        for child in self.image.entries(&inode)? {
            files += self.remove_tree(&mut inode, &child.name, depth + 1)?;
        }
        self.remove_entry(parent, name)?;
        parent.set_links(parent.links().saturating_sub(1));
        self.write_inode(parent)?;
        self.free_all_blocks(&inode)?;
        self.free_inode(&inode)?;
        Ok(files)
    }

    /// Ghi các nhóm đã đổi, bảng tổng và superblock chính. Superblock dự phòng giữ nguyên, kernel cũng không cập nhật chúng.
    pub(super) fn finish(mut self) -> Result<Image<File>> {
        let geo = self.image.geometry;
        let seconds = self.now.as_second().cast_unsigned();
        let mut summary = vec![0; geo.summary_size];
        self.image.read_into(geo.summary_at, &mut summary)?;
        for index in std::mem::take(&mut self.dirty) {
            let group = self.image.group(index)?;
            if geo.contig > 0 {
                let (sums, _) = clusters(group, geo.frag, geo.contig);
                let table = u32_at(group, cg::CLUSTER_SUMS) as usize;
                for (i, sum) in sums.iter().enumerate().skip(1) {
                    put_u32(group, table + i * 4, *sum);
                }
            }
            put_u32(group, cg::OLD_TIME, u32::try_from(seconds).unwrap_or(u32::MAX));
            put_u64(group, cg::TIME, seconds);
            let at = index as usize * 16;
            summary[at..at + 16].copy_from_slice(&group[cg::COUNTS..cg::COUNTS + 16]);
            let group = group.clone();
            self.write_block(geo.group_start(index) + geo.cg_at, &group)?;
        }
        self.write_block(geo.summary_at, &summary[..geo.groups as usize * 16])?;
        put_u64(&mut self.image.sb, sb::TIME, seconds);
        let superblock = self.image.sb.clone();
        self.write_bytes(SUPERBLOCK, &superblock)?;
        self.image.disk.sync_all().map_err(net("Ghi download0.dat"))?;
        Ok(self.image)
    }
}

/// Phát địa chỉ cho từng khối của một file, kèm các bảng con trỏ gián tiếp, theo đúng thứ tự kernel hay dùng.
struct Mapper {
    free: std::vec::IntoIter<u64>,
    tables: HashMap<u64, Vec<u64>>,
    per_block: u64,
}

impl Mapper {
    fn next(&mut self) -> Result<u64> {
        self.free.next().ok_or(Error::Internal("lệch số khối khi ghi file"))
    }

    fn new_table(&mut self) -> Result<u64> {
        let address = self.next()?;
        self.tables.insert(address, vec![0; usize::try_from(self.per_block).unwrap_or(0)]);
        Ok(address)
    }

    fn place(&mut self, inode: &mut Inode, index: u64) -> Result<u64> {
        let n = self.per_block;
        let direct = DIRECT as u64;
        if index < direct {
            let address = self.next()?;
            inode.set_pointer(usize::try_from(index).unwrap_or(0), address);
            return Ok(address);
        }
        // Bao nhiêu tầng gián tiếp, và đường đi qua từng tầng.
        let mut rest = index - direct;
        let (level, path) = if rest < n {
            (0, vec![rest])
        } else if rest - n < n * n {
            rest -= n;
            (1, vec![rest / n, rest % n])
        } else {
            rest -= n + n * n;
            (2, vec![rest / (n * n), rest / n % n, rest % n])
        };
        let mut table = inode.pointer(DIRECT + level);
        if table == 0 {
            table = self.new_table()?;
            inode.set_pointer(DIRECT + level, table);
        }
        for (depth, slot) in path.iter().enumerate() {
            let slot = usize::try_from(*slot).unwrap_or(usize::MAX);
            let known = self.tables.get(&table).and_then(|t| t.get(slot)).copied().ok_or_else(|| Error::invalid("File quá lớn cho ổ này."))?;
            let leaf = depth + 1 == path.len();
            let next = match (leaf, known) {
                (true, _) => self.next()?,
                (false, 0) => self.new_table()?,
                (false, known) => known,
            };
            if let Some(entry) = self.tables.get_mut(&table).and_then(|t| t.get_mut(slot)) {
                *entry = next;
            }
            table = next;
        }
        Ok(table)
    }
}

/// Số bảng con trỏ gián tiếp cho file dài `blocks` khối, mỗi bảng `n` con trỏ.
pub(super) fn indirect_blocks(blocks: u64, n: u64) -> u64 {
    let mut left = blocks.saturating_sub(DIRECT as u64);
    if left == 0 {
        return 0;
    }
    let mut tables = 1;
    left = left.saturating_sub(n);
    if left > 0 {
        tables += 1 + left.min(n * n).div_ceil(n);
        left = left.saturating_sub(n * n);
    }
    if left > 0 {
        tables += 1 + left.div_ceil(n * n) + left.div_ceil(n);
    }
    tables
}

fn block_len<F>(image: &Image<F>) -> usize {
    usize::try_from(image.geometry.block).unwrap_or(0)
}

fn random_generation() -> Result<u32> {
    let random = getrandom::u32().map_err(|_| Error::Internal("không lấy được số ngẫu nhiên"))?;
    Ok((random >> 1).max(1))
}

fn checked_name(name: &str) -> Result<&[u8]> {
    if name.is_empty() || matches!(name, "." | "..") || name.contains(['/', '\0']) || name.len() > 255 {
        return Err(Error::invalid(format!("Tên không dùng được trong ổ: \"{name}\".")));
    }
    Ok(name.as_bytes())
}

fn entry_len(chunk: &[u8], at: usize, dir: u32) -> Result<usize> {
    let len = usize::from(u16_at(chunk, at + 4));
    if len < 8 || at + len > DIR_CHUNK {
        return Err(Error::corrupt(format!("Thư mục inode {dir} hỏng, dừng ghi.")));
    }
    Ok(len)
}

fn put_len(chunk: &mut [u8], at: usize, len: usize) {
    // Mọi độ dài đều ≤ 512.
    put_u16(chunk, at + 4, u16::try_from(len).unwrap_or(0));
}

fn put_entry(chunk: &mut [u8], at: usize, inode: u32, len: usize, kind: u8, name: &[u8]) {
    put_u32(chunk, at, inode);
    put_len(chunk, at, len);
    chunk[at + 6] = kind;
    chunk[at + 7] = u8::try_from(name.len()).unwrap_or(u8::MAX);
    chunk[at + 8..at + dir_entry_len(name.len())].fill(0);
    chunk[at + 8..at + 8 + name.len()].copy_from_slice(name);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn indirect_table_count_matches_the_mapper() {
        let n = 8;
        for blocks in [0, 1, 12, 13, 20, 21, 28, 29, 84, 85, 86, 93, 148, 149, 400, 596] {
            let tables = indirect_blocks(blocks, n);
            let mut map = Mapper { free: (1..=blocks + tables).collect::<Vec<_>>().into_iter(), tables: HashMap::new(), per_block: n };
            let mut inode = Inode::blank(3);
            for i in 0..blocks {
                map.place(&mut inode, i).expect("đủ khối");
            }
            assert_eq!(map.free.next(), None, "{blocks} khối");
            assert_eq!(map.tables.len() as u64, tables, "{blocks} khối");
        }
    }
}
