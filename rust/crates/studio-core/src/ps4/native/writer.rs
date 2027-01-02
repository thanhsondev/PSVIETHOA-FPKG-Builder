//! Ghi PFS ngoài thẳng vào tệp PKG trong một lượt đọc nguồn: mọi nhân đọc và nén khối 64 KiB, luồng gọi xếp đúng thứ tự, rồi mọi nhân ký, mã hoá,
//! băm và ghi. Không có tệp tạm, không ghi ảnh hai lần.
//!
//! Vị trí dữ liệu phụ thuộc dung lượng sau nén (số khối chữ ký, độ dài `playgo-chunk.sha`). Vì vậy kết quả nén được giữ trong bộ nhớ tới khi vị trí
//! chắc chắn. Quá [`super::PENDING_LIMIT`] byte mà vẫn chưa chắc thì ghi theo cận trên rồi, khi đã biết vị trí thật, dời dữ liệu tại chỗ: kết quả giống hệt
//! chương trình của Sony ở mọi dung lượng, đổi lại một lượt đọc và ghi nữa.
#![expect(clippy::cast_possible_truncation, reason = "số khối đã chặn dưới 2^31; độ dài nhỏ hơn 64 KiB")]

use std::{
    collections::{HashMap, HashSet, VecDeque},
    fs::File,
    path::Path,
    sync::{Condvar, Mutex, MutexGuard, PoisonError},
};

use sha2::{Digest as _, Sha256};

use super::{
    deflate::Deflate,
    inner::{BLOCK, BLOCK64, Content, InnerImage, dirent, path_hash, write_inode, write_superblock},
    outer::OuterKeys,
};
use crate::{
    Error, Result,
    bytes::{put_u32, put_u64},
    error::IoContext as _,
    fsutil::{open_read, read_exact_at, write_all_at},
    job::CancelToken,
    package::crypto::Hash,
};

/// Khối nén ra lớn hơn mức này (15/16) thì để nguyên, như chương trình của Sony.
const COMPRESS_LIMIT: usize = 0xF000;
/// Khối chữ ký chứa được bấy nhiêu mục 36 byte.
pub(super) const SIGNATURES: u64 = BLOCK64 / 36;
const CHUNK: u64 = 32;
const GROUP: u64 = 16;
/// Khối toàn byte 0 nén ra 84 byte: không khối nào nhỏ hơn.
const SMALLEST: u64 = 84;

/// Bố trí của PFS ngoài, chọn theo dung lượng `pfs_image.dat`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub(super) struct Layout {
    /// Vị trí PFS trong PKG.
    pub pfs: u64,
    /// Số khối chữ ký gián tiếp dành cho `pfs_image.dat`.
    pub indirect: u64,
}

impl Layout {
    /// Khối đầu của `pfs_image.dat`: sau superblock, inode, thư mục gốc, bảng đường dẫn, khối trống, khối gián tiếp và thư mục uroot.
    pub(super) fn data_block(self) -> u64 {
        6 + self.indirect
    }

    fn at(self, block: u64) -> u64 {
        self.pfs + block * BLOCK64
    }
}

pub(super) struct Written {
    pub layout: Layout,
    pub outer_blocks: u64,
    /// Vị trí từng khối trong `pfs_image.dat`, thêm một mốc cuối.
    pub offsets: Vec<u64>,
    /// Phần đầu PFS mà máy đọc khi gắn ảnh.
    pub cache_size: u64,
    /// Bốn byte đầu SHA-256 của từng khối tính từ đầu gói; phần trước PFS để trống.
    pub chunk_hashes: Vec<[u8; 4]>,
    /// Băm từng khối nén của tệp cho nén, 0 cho khối không so. Rỗng nếu không yêu cầu.
    pub block_hashes: Vec<u128>,
}

impl Written {
    pub(super) fn pfs_size(&self) -> u64 {
        self.outer_blocks * BLOCK64
    }

    pub(super) fn package_size(&self) -> u64 {
        self.layout.pfs + self.pfs_size()
    }
}

/// Số khối gián tiếp cho `blocks` khối dữ liệu (12 trực tiếp, một cấp, hai cấp).
pub(super) fn indirect_blocks(blocks: u64) -> u64 {
    match blocks {
        ..=12 => 0,
        _ if blocks <= 12 + SIGNATURES => 1,
        _ => 2 + (blocks - 12 - SIGNATURES).div_ceil(SIGNATURES),
    }
}

/// Dung lượng phần đầu PFSC: bảng vị trí mỗi khối 8 byte, căn 64 KiB.
pub(super) fn pfsc_header(blocks: u64) -> u64 {
    (0x400 + 8 * (blocks + 1)).next_multiple_of(BLOCK64)
}

/// Băm để so khối với gói base.
pub(super) fn block_hash(data: &[u8]) -> u128 {
    Sha256::digest(data).first_chunk().map_or(0, |b| u128::from_le_bytes(*b))
}

type Fill<'a> = dyn Fn(&[u64], Layout, u64) -> Vec<u8> + 'a;

/// Tệp chừa chỗ và số byte đầu của nó cần ghi sau cùng, khi đã biết vị trí từng khối.
///
/// `fill` nhận (vị trí từng khối, bố trí, số khối PFS ngoài).
pub(super) struct Reserved<'a> {
    pub file: usize,
    pub bytes: usize,
    pub fill: &'a Fill<'a>,
}

pub(super) struct ImageWriter<'a> {
    pub image: &'a InnerImage,
    pub output: &'a File,
    pub output_path: &'a Path,
    pub keys: &'a OuterKeys,
    /// Bố trí ứng với dung lượng `pfs_image.dat` (không giảm khi dung lượng tăng).
    pub layout_for: &'a dyn Fn(u64) -> Layout,
    pub unix_time: i64,
    pub threads: usize,
    pub pending_limit: u64,
    /// Băm mọi khối nén của tệp cho nén, để so với gói base.
    pub want_hashes: bool,
    pub cancel: &'a CancelToken,
    /// (số byte nguồn đã đọc, số byte `pfs_image.dat` tới giờ).
    pub progress: &'a dyn Fn(u64, u64),
    /// Tiến độ của lượt dời dữ liệu: (đã xong, tổng).
    pub move_progress: &'a dyn Fn(u64, u64),
}

struct Chunk {
    data: Vec<u8>,
    sizes: Vec<u32>,
    hashes: Vec<u128>,
}

struct Group {
    buffer: Vec<u8>,
    first: u64,
    count: u64,
    layout: Layout,
    /// Nhóm đã nằm trong tệp ở bố trí này, chỉ cần dời sang `layout`.
    moved_from: Option<Layout>,
}

impl Group {
    fn bytes(&self) -> usize {
        self.count as usize * BLOCK
    }
}

#[derive(Default)]
struct State {
    groups: VecDeque<Group>,
    running: usize,
    group_buffers: Vec<Vec<u8>>,
    chunk_buffers: Vec<Vec<u8>>,
    ready: HashMap<u64, Chunk>,
    next: u64,
    consumed: u64,
    source_bytes: u64,
    stop: bool,
    failed: bool,
    failure: Option<Error>,
    signatures: Vec<Hash>,
    hashes: Vec<[u8; 4]>,
    /// Lượt dời: các nhóm đã đọc xong, và mốc mà mọi nhóm trước đã đọc xong.
    moved: HashSet<u64>,
    moved_to: u64,
}

struct Shared<'a> {
    image: &'a InnerImage,
    output: &'a File,
    output_path: &'a Path,
    keys: &'a OuterKeys,
    cancel: &'a CancelToken,
    want_hashes: bool,
    threads: usize,
    chunks: u64,
    zero: Vec<u8>,
    state: Mutex<State>,
    wake: Condvar,
}

/// Báo dừng khi ra khỏi phạm vi, kể cả khi lỗi, để các luồng không chờ mãi.
struct StopOnDrop<'a, 'b>(&'a Shared<'b>);

impl Drop for StopOnDrop<'_, '_> {
    fn drop(&mut self) {
        let mut state = self.0.lock();
        if std::thread::panicking() {
            state.failed = true;
        }
        state.stop = true;
        drop(state);
        self.0.wake.notify_all();
    }
}

impl ImageWriter<'_> {
    pub(super) fn run(&self, reserved: Option<&Reserved>) -> Result<Written> {
        let threads = self.threads.max(1);
        let shared = Shared {
            image: self.image,
            output: self.output,
            output_path: self.output_path,
            keys: self.keys,
            cancel: self.cancel,
            want_hashes: self.want_hashes,
            threads,
            chunks: self.image.total_blocks.div_ceil(CHUNK),
            zero: Deflate::new().compress(&[0; BLOCK], COMPRESS_LIMIT).map(<[u8]>::to_vec).unwrap_or_default(),
            state: Mutex::default(),
            wake: Condvar::new(),
        };
        std::thread::scope(|scope| {
            for _ in 0..threads {
                scope.spawn(|| shared.work());
            }
            let _stop = StopOnDrop(&shared);
            self.assemble(&shared, reserved)
        })
    }

    fn assemble(&self, shared: &Shared, reserved: Option<&Reserved>) -> Result<Written> {
        let total = self.image.total_blocks;
        let header = pfsc_header(total);
        let mut offsets = Vec::with_capacity(total as usize + 1);
        offsets.push(header);
        let mut block_hashes = vec![0u128; if self.want_hashes { total as usize } else { 0 }];
        // Phần đầu pfs_image.dat (bảng PFSC, và tới hết các byte chừa chỗ) được giữ lại, ghi sau cùng.
        let held_blocks = reserved.map_or(0, |r| self.image.files[r.file].start + (r.bytes as u64).div_ceil(BLOCK64));
        let mut stream = Stream { held: vec![0; header as usize], held_blocks, index: 0, streaming: false, group: None, used: 0, block: 0, layout: Layout::default() };
        let mut pending: Vec<Chunk> = Vec::new();
        let (mut pending_bytes, mut position, mut started) = (0, header, false);
        let stored = self.stored_per_chunk(shared.chunks);
        let mut most = total * BLOCK64;
        let mut least = stored.iter().sum::<u64>() * (BLOCK64 - SMALLEST) + total * SMALLEST;
        for number in 0..shared.chunks {
            let (mut chunk, read) = shared.take(number)?;
            for size in &chunk.sizes {
                position += u64::from(*size);
                offsets.push(position);
            }
            (self.progress)(read, position);
            if self.want_hashes {
                block_hashes[(number * CHUNK) as usize..][..chunk.hashes.len()].copy_from_slice(&chunk.hashes);
            }
            let count = chunk.sizes.len() as u64;
            most -= count * BLOCK64;
            least -= stored[number as usize] * (BLOCK64 - SMALLEST) + count * SMALLEST;
            if !started {
                // Số byte còn lại chưa biết chỉ còn trong khoảng này; hai đầu cho cùng bố trí thì vị trí đã chắc chắn.
                let layout = (self.layout_for)(position + most);
                if layout == (self.layout_for)(position + least) || pending_bytes > self.pending_limit {
                    started = true;
                    stream.layout = layout;
                    shared.prepare(layout, (position + most).div_ceil(BLOCK64));
                    for waiting in pending.drain(..) {
                        stream.emit(shared, &waiting)?;
                    }
                } else {
                    pending_bytes += chunk.data.len() as u64;
                    let data = chunk.data.clone();
                    pending.push(Chunk { data, sizes: std::mem::take(&mut chunk.sizes), hashes: Vec::new() });
                }
            }
            if started {
                stream.emit(shared, &chunk)?;
            }
            shared.release(chunk);
        }
        let data_blocks = position.div_ceil(BLOCK64);
        stream.finish(shared)?;
        shared.wait_for_groups()?;
        let mut layout = stream.layout;
        let exact = (self.layout_for)(position);
        let held_count = stream.held.len().div_ceil(BLOCK) as u64;
        if exact != layout {
            self.relocate(shared, layout, exact, held_count, data_blocks)?;
            layout = exact;
        }
        let outer_blocks = layout.data_block() + data_blocks;

        let mut held = stream.held;
        held.resize(held_count as usize * BLOCK, 0);
        self.fill_header(&mut held, &offsets, header);
        if let Some(r) = reserved {
            let content = (r.fill)(&offsets, layout, outer_blocks);
            if content.len() > r.bytes {
                return Err(Error::Internal("bảng discmap dài hơn chỗ đã chừa"));
            }
            held[offsets[self.image.files[r.file].start as usize] as usize..][..content.len()].copy_from_slice(&content);
        }
        for (i, part) in held.chunks(GROUP as usize * BLOCK).enumerate() {
            let mut buffer = shared.rent()?;
            buffer[..part.len()].copy_from_slice(part);
            shared.submit(Group { buffer, first: i as u64 * GROUP, count: (part.len() / BLOCK) as u64, layout, moved_from: None })?;
        }
        shared.wait_for_groups()?;
        self.outer_metadata(shared, layout, position, data_blocks, outer_blocks)?;
        let mut state = shared.lock();
        let mut chunk_hashes = std::mem::take(&mut state.hashes);
        chunk_hashes.truncate((layout.pfs / BLOCK64 + outer_blocks) as usize);
        let cache_size = (layout.data_block() + offsets[self.image.root_block as usize].div_ceil(BLOCK64)) * BLOCK64;
        Ok(Written { layout, outer_blocks, offsets, cache_size, chunk_hashes, block_hashes })
    }

    fn fill_header(&self, held: &mut [u8], offsets: &[u64], header: u64) {
        held[..4].copy_from_slice(b"PFSC");
        // 6 khi tệp cuối ảnh không cho nén, 2 trong các trường hợp khác (đo từ orbis-pub-cmd).
        put_u32(held, 8, if self.image.files.last().is_some_and(|f| !f.compress) { 6 } else { 2 });
        put_u32(held, 12, BLOCK as u32);
        for (at, value) in [(16, BLOCK64), (24, 0x400), (32, header), (40, self.image.total_blocks * BLOCK64)] {
            put_u64(held, at, value);
        }
        for (to, offset) in held[0x400..].as_chunks_mut::<8>().0.iter_mut().zip(offsets) {
            *to = offset.to_le_bytes();
        }
    }

    /// Dời các khối dữ liệu đã ghi về bố trí thật (luôn ở phía trước bố trí cận trên) ngay trong tệp. Khoá XTS theo số khối nên mỗi khối được giải mã
    /// rồi mã hoá lại; chữ ký tính trên bản rõ nên giữ nguyên.
    fn relocate(&self, shared: &Shared, from: Layout, to: Layout, first: u64, data_blocks: u64) -> Result<()> {
        if to.at(to.data_block()) > from.at(from.data_block()) {
            return Err(Error::Internal("bố trí thật nằm sau bố trí ước lượng"));
        }
        {
            let mut state = shared.lock();
            state.moved_to = first;
            state.hashes.fill([0; 4]);
        }
        for block in (first..data_blocks).step_by(GROUP as usize) {
            let buffer = shared.rent()?;
            shared.submit(Group { buffer, first: block, count: GROUP.min(data_blocks - block), layout: to, moved_from: Some(from) })?;
            (self.move_progress)((block - first) * BLOCK64, (data_blocks - first) * BLOCK64);
        }
        shared.wait_for_groups()?;
        self.output.set_len(to.at(to.data_block() + data_blocks)).at(self.output_path)
    }

    /// Superblock, inode, thư mục và chữ ký của PFS ngoài.
    fn outer_metadata(&self, shared: &Shared, layout: Layout, data_length: u64, data_blocks: u64, outer_blocks: u64) -> Result<()> {
        const SIZE: usize = 0x2C8;
        const FLAGS: u32 = 0xC;
        let signatures = std::mem::take(&mut shared.lock().signatures);
        let mut inodes = vec![0u8; BLOCK];
        let image_size = self.image.total_blocks * BLOCK64;
        for (i, (mode, links, flags, size, plain, blocks)) in [
            (0x416D, 1, 0x20000 | FLAGS, BLOCK64, BLOCK64, 1),
            (0x816D, 1, 0x20000 | FLAGS, 8, 8, 1),
            (0x416D, 3, FLAGS, BLOCK64, BLOCK64, 1),
            (0x816D, 1, FLAGS | 1, data_length, image_size, data_blocks as u32),
        ]
        .into_iter()
        .enumerate()
        {
            write_inode(&mut inodes[i * SIZE..], mode, links, flags, size, plain, self.unix_time, blocks);
        }
        let record = |to: &mut [u8], signature: &Hash, number: u64| {
            to[..32].copy_from_slice(signature);
            put_u32(to, 32, number as u32);
        };
        let slot = |inode: usize, slot: usize| inode * SIZE + 0x64 + 36 * slot;
        let write = |number: u64, mut block: Vec<u8>| {
            if !matches!(number, 0 | 4) {
                self.keys.encrypt(number, &mut block);
            }
            shared.store(layout, number, &block);
            write_all_at(self.output, &block, layout.at(number)).at(self.output_path)
        };

        // Chữ ký của dữ liệu: 12 khối đầu nằm trong inode, còn lại qua một hoặc hai cấp khối gián tiếp.
        let copy = |to: &mut [u8], from: u64, count: u64| {
            for (i, block) in (from..data_blocks.min(from + count)).enumerate() {
                record(&mut to[36 * i..], &signatures[block as usize], layout.data_block() + block);
            }
        };
        copy(&mut inodes[slot(3, 0)..], 0, 12);
        let signature_block = |from: u64| {
            let mut block = vec![0u8; BLOCK];
            copy(&mut block, from, SIGNATURES);
            block
        };
        let mut used = 5;
        if data_blocks > 12 {
            let block = signature_block(12);
            record(&mut inodes[slot(3, 12)..], &self.keys.sign(&block), used);
            write(used, block)?;
            used += 1;
        }
        if data_blocks > 12 + SIGNATURES {
            let (mut parent, number) = (vec![0u8; BLOCK], used);
            used += 1;
            for (i, from) in (12 + SIGNATURES..data_blocks).step_by(SIGNATURES as usize).enumerate() {
                let block = signature_block(from);
                record(&mut parent[36 * i..], &self.keys.sign(&block), used);
                write(used, block)?;
                used += 1;
            }
            record(&mut inodes[slot(3, 13)..], &self.keys.sign(&parent), number);
            write(number, parent)?;
        }
        for number in used..layout.data_block() - 1 {
            write(number, vec![0; BLOCK])?;
        }
        let page = |parts: &[Vec<u8>]| {
            let mut block = parts.concat();
            block.resize(BLOCK, 0);
            block
        };
        let hash = [path_hash("/pfs_image.dat").to_le_bytes(), 3u32.to_le_bytes()].concat();
        for (inode, number, block) in [
            (0, 2, page(&[dirent(1, 2, "flat_path_table"), dirent(2, 3, "uroot")])),
            (1, 3, page(&[hash])),
            (2, layout.data_block() - 1, page(&[dirent(2, 4, "."), dirent(2, 5, ".."), dirent(3, 2, "pfs_image.dat")])),
        ] {
            record(&mut inodes[slot(inode, 0)..], &self.keys.sign(&block), number);
            write(number, block)?;
        }
        write(4, vec![0; BLOCK])?;

        let mut head = vec![0u8; BLOCK];
        write_superblock(&mut head, 0xD, 4, outer_blocks, 1, self.unix_time, 0);
        head[0xB8..0xD8].copy_from_slice(&self.keys.sign(&inodes));
        put_u32(&mut head, 0x36C, 1);
        head[0x370..0x380].copy_from_slice(&self.keys.seed);
        let own = self.keys.sign(&head[..0x5A0]);
        head[0x380..0x3A0].copy_from_slice(&own);
        write(1, inodes)?;
        write(0, head)
    }

    /// Mỗi đoạn có bao nhiêu khối chắc chắn không nén (SELF, discmap): biết trước thì cận dưới của dung lượng chặt hơn.
    fn stored_per_chunk(&self, chunks: u64) -> Vec<u64> {
        let mut stored = vec![0; chunks as usize];
        for file in self.image.files.iter().filter(|f| !f.compress) {
            let (mut block, end) = (file.start, file.start + file.blocks());
            while block < end {
                let stop = end.min((block / CHUNK + 1) * CHUNK);
                stored[(block / CHUNK) as usize] += stop - block;
                block = stop;
            }
        }
        stored
    }
}

/// Xếp các khối nén liền nhau thành nhóm 1 MiB rồi giao cho các luồng.
struct Stream {
    /// Phần đầu ảnh được giữ lại, tới tròn khối.
    held: Vec<u8>,
    held_blocks: u64,
    index: u64,
    streaming: bool,
    group: Option<Vec<u8>>,
    used: usize,
    block: u64,
    layout: Layout,
}

impl Stream {
    fn emit(&mut self, shared: &Shared, chunk: &Chunk) -> Result<()> {
        let mut rest = &chunk.data[..];
        for size in &chunk.sizes {
            let (mut data, later) = rest.split_at(*size as usize);
            rest = later;
            if !self.streaming {
                let room = self.held.len().next_multiple_of(BLOCK) - self.held.len();
                let keep = if self.index < self.held_blocks { data.len() } else { data.len().min(room) };
                self.held.extend_from_slice(&data[..keep]);
                data = &data[keep..];
                if self.index >= self.held_blocks && self.held.len().is_multiple_of(BLOCK) {
                    self.streaming = true;
                    self.block = (self.held.len() / BLOCK) as u64;
                }
            }
            self.index += 1;
            self.append(shared, data)?;
        }
        Ok(())
    }

    fn append(&mut self, shared: &Shared, mut data: &[u8]) -> Result<()> {
        while !data.is_empty() {
            let group = match &mut self.group {
                Some(group) => group,
                None => self.group.insert(shared.rent()?),
            };
            let (now, later) = data.split_at(data.len().min(group.len() - self.used));
            group[self.used..self.used + now.len()].copy_from_slice(now);
            self.used += now.len();
            data = later;
            if self.used == group.len() {
                self.send(shared)?;
            }
        }
        Ok(())
    }

    fn send(&mut self, shared: &Shared) -> Result<()> {
        if let Some(buffer) = self.group.take() {
            let count = self.used.div_ceil(BLOCK) as u64;
            shared.submit(Group { buffer, first: self.block, count, layout: self.layout, moved_from: None })?;
            self.block += count;
            self.used = 0;
        }
        Ok(())
    }

    fn finish(&mut self, shared: &Shared) -> Result<()> {
        if let Some(group) = &mut self.group {
            group[self.used..].fill(0);
        }
        self.send(shared)
    }
}

impl Shared<'_> {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn wait<'s>(&self, state: MutexGuard<'s, State>) -> MutexGuard<'s, State> {
        // Dậy định kỳ để thấy nút huỷ.
        self.wake.wait_timeout(state, std::time::Duration::from_millis(200)).unwrap_or_else(PoisonError::into_inner).0
    }

    fn check(&self, state: &mut State) -> Result<()> {
        if state.failed {
            return Err(state.failure.take().unwrap_or(Error::Internal("luồng đóng gói PS4 dừng giữa chừng")));
        }
        self.cancel.check()
    }

    fn prepare(&self, layout: Layout, data_blocks: u64) {
        let mut state = self.lock();
        state.signatures = vec![[0; 32]; data_blocks as usize];
        state.hashes = vec![[0; 4]; (layout.pfs / BLOCK64 + layout.data_block() + data_blocks) as usize];
    }

    /// Đoạn thứ `number`, kèm số byte nguồn đã đọc tới giờ.
    fn take(&self, number: u64) -> Result<(Chunk, u64)> {
        let mut state = self.lock();
        loop {
            self.check(&mut state)?;
            if let Some(chunk) = state.ready.remove(&number) {
                return Ok((chunk, state.source_bytes));
            }
            state = self.wait(state);
        }
    }

    fn release(&self, chunk: Chunk) {
        let mut state = self.lock();
        state.chunk_buffers.push(chunk.data);
        state.consumed += 1;
        drop(state);
        self.wake.notify_all();
    }

    fn rent(&self) -> Result<Vec<u8>> {
        let mut state = self.lock();
        while state.running + state.groups.len() >= 2 * self.threads + 4 {
            self.check(&mut state)?;
            state = self.wait(state);
        }
        let old = state.group_buffers.pop();
        drop(state);
        Ok(old.unwrap_or_else(|| vec![0; GROUP as usize * BLOCK]))
    }

    fn submit(&self, group: Group) -> Result<()> {
        let mut state = self.lock();
        self.check(&mut state)?;
        state.groups.push_back(group);
        drop(state);
        self.wake.notify_all();
        Ok(())
    }

    fn wait_for_groups(&self) -> Result<()> {
        let mut state = self.lock();
        loop {
            self.check(&mut state)?;
            if state.groups.is_empty() && state.running == 0 {
                return Ok(());
            }
            state = self.wait(state);
        }
    }

    fn store(&self, layout: Layout, block: u64, encrypted: &[u8]) {
        let hash = short_hash(encrypted);
        self.lock().hashes[(layout.pfs / BLOCK64 + block) as usize] = hash;
    }

    /// Thân của mỗi luồng làm việc.
    fn work(&self) {
        struct Failed<'a, 'b>(&'a Shared<'b>);
        impl Drop for Failed<'_, '_> {
            fn drop(&mut self) {
                if std::thread::panicking() {
                    self.0.lock().failed = true;
                    self.0.wake.notify_all();
                }
            }
        }
        let _guard = Failed(self);
        if let Err(e) = self.work_loop() {
            let mut state = self.lock();
            state.failed = true;
            state.failure.get_or_insert(e);
            drop(state);
            self.wake.notify_all();
        }
    }

    fn work_loop(&self) -> Result<()> {
        enum Job {
            Group(Group),
            Chunk(u64, Vec<u8>),
        }
        let mut compressor = Compressor { deflate: Deflate::new(), open: None, plain: vec![0; BLOCK] };
        loop {
            let mut state = self.lock();
            let job = loop {
                if state.stop || state.failed {
                    return Ok(());
                }
                if let Some(group) = state.groups.pop_front() {
                    state.running += 1;
                    break Job::Group(group);
                }
                if state.next < self.chunks && state.next < state.consumed + 2 * self.threads as u64 + 2 {
                    state.next += 1;
                    break Job::Chunk(state.next - 1, state.chunk_buffers.pop().unwrap_or_default());
                }
                state = self.wake.wait(state).unwrap_or_else(PoisonError::into_inner);
            };
            drop(state);
            match job {
                Job::Group(mut group) => {
                    self.finish(&mut group)?;
                    let mut state = self.lock();
                    state.running -= 1;
                    state.group_buffers.push(group.buffer);
                }
                Job::Chunk(number, buffer) => {
                    let (chunk, read) = self.compress(number, buffer, &mut compressor)?;
                    let mut state = self.lock();
                    state.ready.insert(number, chunk);
                    state.source_bytes += read;
                }
            }
            self.wake.notify_all();
        }
    }

    /// Đọc và nén đoạn thứ `number`; trả về kèm số byte nguồn đã đọc.
    fn compress(&self, number: u64, mut data: Vec<u8>, with: &mut Compressor) -> Result<(Chunk, u64)> {
        data.clear();
        let first = number * CHUNK;
        let (mut sizes, mut hashes, mut read) = (Vec::with_capacity(CHUNK as usize), Vec::new(), 0);
        let mut file = self.image.file_at(first);
        for block in first..self.image.total_blocks.min(first + CHUNK) {
            self.cancel.check()?;
            let mut compress = true;
            let inner = block >= self.image.metadata_blocks;
            if inner {
                while block >= self.image.files[file].start + self.image.files[file].blocks() {
                    file += 1;
                }
                let source = &self.image.files[file];
                let offset = (block - source.start) * BLOCK64;
                let length = (source.content.len() - offset).min(BLOCK64) as usize;
                let (plain, rest) = with.plain.split_at_mut(length);
                match &source.content {
                    Content::Zero(_) => plain.fill(0),
                    Content::Memory(bytes) => plain.copy_from_slice(&bytes[offset as usize..][..length]),
                    Content::File { path, .. } => {
                        let handle = match &mut with.open {
                            Some((index, handle)) if *index == file => handle,
                            open => &mut open.insert((file, open_read(path)?)).1,
                        };
                        read_exact_at(handle, plain, offset).at(path)?;
                    }
                }
                rest.fill(0);
                compress = source.compress;
                read += length as u64;
            } else {
                self.image.read_metadata(block, &mut with.plain);
            }
            let at = data.len();
            let packed = if !compress {
                None
            } else if is_zero(&with.plain) {
                Some(&self.zero[..]) // vùng đệm toàn số 0 rất hay gặp: không nén lại
            } else {
                with.deflate.compress(&with.plain, COMPRESS_LIMIT)
            };
            data.extend_from_slice(packed.unwrap_or(&with.plain));
            if self.want_hashes {
                hashes.push(if inner && compress { block_hash(&data[at..]) } else { 0 });
            }
            sizes.push((data.len() - at) as u32);
        }
        Ok((Chunk { data, sizes, hashes }, read))
    }

    /// Ký, mã hoá, băm và ghi một nhóm khối liên tiếp của `pfs_image.dat`.
    fn finish(&self, group: &mut Group) -> Result<()> {
        if let Some(from) = group.moved_from {
            return self.relocate(group, from);
        }
        let size = group.bytes();
        let data = &mut group.buffer[..size];
        let first = group.layout.data_block() + group.first;
        let mut done = Vec::with_capacity(GROUP as usize);
        for (number, block) in (first..).zip(data.as_chunks_mut::<BLOCK>().0) {
            let signature = self.keys.sign(block);
            self.keys.encrypt(number, block);
            done.push((signature, short_hash(block)));
        }
        write_all_at(self.output, data, group.layout.at(first)).at(self.output_path)?;
        let mut state = self.lock();
        let base = (group.layout.pfs / BLOCK64 + first) as usize;
        for (i, (signature, hash)) in done.into_iter().enumerate() {
            state.signatures[group.first as usize + i] = signature;
            state.hashes[base + i] = hash;
        }
        Ok(())
    }

    /// Dời một nhóm. Chỗ ghi của nhóm này là chỗ cũ của chính nó và các nhóm trước, nên chỉ ghi khi mọi nhóm trước đã đọc xong; các nhóm được lấy ra
    /// theo thứ tự và việc đọc không chờ ai nên không khoá nhau.
    fn relocate(&self, group: &mut Group, from: Layout) -> Result<()> {
        let size = group.bytes();
        let data = &mut group.buffer[..size];
        let (old, new) = (from.data_block() + group.first, group.layout.data_block() + group.first);
        read_exact_at(self.output, data, from.at(old)).at(self.output_path)?;
        {
            let mut state = self.lock();
            state.moved.insert(group.first);
            loop {
                let next = state.moved_to;
                if !state.moved.remove(&next) {
                    break;
                }
                state.moved_to += GROUP;
            }
        }
        self.wake.notify_all();
        if old != new {
            self.keys.decrypt(old, data);
            self.keys.encrypt(new, data);
        }
        let hashes: Vec<_> = data.as_chunks::<BLOCK>().0.iter().map(|b| short_hash(b)).collect();
        {
            let mut state = self.lock();
            let base = (group.layout.pfs / BLOCK64 + new) as usize;
            state.hashes[base..base + hashes.len()].copy_from_slice(&hashes);
            while state.moved_to <= group.first {
                if state.stop || state.failed {
                    return Ok(());
                }
                state = self.wake.wait(state).unwrap_or_else(PoisonError::into_inner);
            }
        }
        write_all_at(self.output, data, group.layout.at(new)).at(self.output_path)
    }
}

/// Đồ riêng của một luồng nén.
struct Compressor {
    deflate: Deflate,
    /// Tệp nguồn đang mở: đọc liên tiếp các khối của cùng một tệp thì không mở lại.
    open: Option<(usize, File)>,
    plain: Vec<u8>,
}

fn is_zero(data: &[u8]) -> bool {
    data.chunks(64).all(|c| c.iter().fold(0, |a, b| a | b) == 0)
}

fn short_hash(data: &[u8]) -> [u8; 4] {
    let hash = Sha256::digest(data);
    [hash[0], hash[1], hash[2], hash[3]]
}
