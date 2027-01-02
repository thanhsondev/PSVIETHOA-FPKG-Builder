//! Ảnh PFS bên trong (không mã hoá, không ký): superblock, inode, thư mục, bảng đường dẫn rồi dữ liệu tệp, mỗi thứ căn 64 KiB. Mọi khối trừ dữ
//! liệu tệp được dựng sẵn trong bộ nhớ vì chỉ phụ thuộc tên và kích thước.
#![expect(clippy::cast_possible_truncation, reason = "số khối và số inode đã chặn dưới 2^31, kích thước bảng đều nằm trong bộ nhớ")]

use std::{collections::BTreeMap, path::PathBuf};

use super::invalid_path;
use crate::{
    Error, Result,
    bytes::{put_u16, put_u32, put_u64},
};

pub(super) const BLOCK: usize = 0x10000;
pub(super) const BLOCK64: u64 = BLOCK as u64;
pub(super) const INODE: usize = 0xA8;
const DIRECTORY_MODE: u16 = 0x416D;
const FILE_MODE: u16 = 0x816D;

/// `sce_sys` từ SDK 3.00: cờ hệ thống trong inode và bảng đường dẫn, bỏ quyền đọc của "other".
const PROTECTED: &str = "/sce_sys";
const PROTECTED_INODE: u32 = 0x20000;
const PROTECTED_PATH: u32 = 0x4000_0000;
const OTHER_PERMISSIONS: u16 = 7;

/// Nội dung một tệp trong ảnh.
pub(super) enum Content {
    File {
        path: PathBuf,
        length: u64,
    },
    Memory(Vec<u8>),
    /// Toàn byte 0: chỗ dành sẵn, nội dung thật được ghi sau khi biết vị trí mọi tệp.
    Zero(u64),
}

impl Content {
    pub(super) fn len(&self) -> u64 {
        match self {
            Self::File { length, .. } | Self::Zero(length) => *length,
            Self::Memory(data) => data.len() as u64,
        }
    }
}

/// Một tệp trong ảnh. Thứ tự danh sách là thứ tự dữ liệu trong ảnh.
pub(super) struct ImageFile {
    /// Đường dẫn trong gói, không có dấu `/` đầu.
    pub path: String,
    pub content: Content,
    /// Cho nén (cờ 0x20). SELF và bảng discmap của chính gói luôn để nguyên.
    pub compress: bool,
    pub chunks: Vec<u16>,
    pub start: u64,
}

impl ImageFile {
    pub(super) fn new(path: String, content: Content, compress: bool, chunks: Vec<u16>) -> Self {
        Self { path, content, compress, chunks, start: 0 }
    }

    pub(super) fn blocks(&self) -> u64 {
        self.content.len().div_ceil(BLOCK64).max(1)
    }
}

#[derive(Default)]
struct Directory {
    path: String,
    parent: usize,
    directories: BTreeMap<String, usize>,
    files: BTreeMap<String, usize>,
    inode: u32,
    start: u64,
    data: Vec<u8>,
}

/// Cây thư mục phẳng, số 0 là gốc.
struct Tree(Vec<Directory>);

impl Tree {
    fn find(&mut self, path: &str) -> Result<usize> {
        let mut current = 0;
        for part in path.split('/').filter(|p| !p.is_empty()) {
            check_name(part)?;
            current = match self.0[current].directories.get(part) {
                Some(next) => *next,
                None => {
                    let next = self.0.len();
                    self.0[current].directories.insert(part.to_owned(), next);
                    self.0.push(Directory { path: format!("{}/{part}", self.0[current].path), parent: current, ..Directory::default() });
                    next
                }
            };
        }
        Ok(current)
    }

    /// Mọi thư mục trừ gốc, cha trước con.
    fn all_directories(&self, at: usize, out: &mut Vec<usize>) {
        for child in self.0[at].directories.values() {
            out.push(*child);
            self.all_directories(*child, out);
        }
    }

    /// Mọi tệp, của thư mục con trước.
    fn all_files(&self, at: usize, out: &mut Vec<usize>) {
        self.0[at].directories.values().for_each(|child| self.all_files(*child, out));
        out.extend(self.0[at].files.values());
    }
}

pub(super) struct InnerImage {
    pub files: Vec<ImageFile>,
    /// Số khối đứng trước dữ liệu tệp: superblock, inode, bảng đường dẫn và các thư mục.
    pub metadata_blocks: u64,
    pub total_blocks: u64,
    /// Khối đầu của thư mục gốc: mọi khối trước nó là phần máy đọc ngay khi gắn ảnh.
    pub root_block: u64,
    head: Vec<u8>,
    /// Thư mục gốc rồi mọi thư mục khác, theo thứ tự khối. Không giữ phần đệm: mỗi thư mục chiếm trọn 64 KiB trong ảnh.
    directories: Vec<(u64, Vec<u8>)>,
}

impl InnerImage {
    /// `protect`: đánh dấu `sce_sys` là thư mục hệ thống (SDK từ 3.00).
    pub(super) fn build(mut files: Vec<ImageFile>, directories: &[String], unix_time: i64, protect: bool) -> Result<Self> {
        let protected = |path: &str| protect && path.strip_prefix(PROTECTED).is_some_and(|rest| rest.is_empty() || rest.starts_with('/'));
        let mut tree = Tree(vec![Directory::default()]);
        for directory in directories {
            tree.find(directory)?;
        }
        for (i, file) in files.iter().enumerate() {
            let (parent, name) = file.path.rsplit_once('/').unwrap_or(("", &file.path));
            check_name(name)?;
            let parent = tree.find(parent)?;
            let parent = &mut tree.0[parent];
            if parent.directories.contains_key(name) || parent.files.insert(name.to_owned(), i).is_some() {
                return Err(invalid_path(&file.path));
            }
        }
        let (mut dirs, mut ordered) = (Vec::new(), Vec::new());
        tree.all_directories(0, &mut dirs);
        tree.all_files(0, &mut ordered);

        // Băm đường dẫn → các mục cùng băm: (đường dẫn, là thư mục, số thứ tự).
        let mut hashes: BTreeMap<u32, Vec<(String, bool, usize)>> = BTreeMap::new();
        for dir in &dirs {
            let path = tree.0[*dir].path.clone();
            hashes.entry(path_hash(&path)).or_default().push((path, true, *dir));
        }
        for file in &ordered {
            let path = format!("/{}", files[*file].path);
            hashes.entry(path_hash(&path)).or_default().push((path, false, *file));
        }
        let collision = hashes.values().any(|l| l.len() > 1);
        let mut inode = if collision { 3 } else { 2 };
        let mut next = || {
            inode += 1;
            inode - 1
        };
        tree.0[0].inode = next();
        for dir in &dirs {
            tree.0[*dir].inode = next();
        }
        let mut file_inodes = vec![0u32; files.len()];
        for file in &ordered {
            file_inodes[*file] = next();
        }

        // flat_path_table: băm đường dẫn → inode; trùng băm thì trỏ vào collision_resolver.
        let number = |directory: bool, i: usize| if directory { tree.0[i].inode } else { file_inodes[i] };
        let (mut table, mut resolver) = (Vec::with_capacity(hashes.len() * 8), Vec::new());
        for (key, list) in &hashes {
            let value = if let [(path, directory, i)] = &list[..] {
                number(*directory, *i) | if *directory { 0x2000_0000 } else { 0 } | if protected(path) { PROTECTED_PATH } else { 0 }
            } else {
                let at = 0x8000_0000 | resolver.len() as u32;
                for (path, directory, i) in list {
                    resolver.extend(dirent(number(*directory, *i), if *directory { 3 } else { 2 }, &path.to_ascii_uppercase()));
                }
                resolver.extend([0; 0x18]);
                at
            };
            table.extend(key.to_le_bytes());
            table.extend(value.to_le_bytes());
        }
        for dir in std::iter::once(0).chain(dirs.iter().copied()) {
            tree.0[dir].data = directory_data(&tree, dir, &file_inodes);
        }

        // Bố trí khối: superblock, inode, thư mục gốc hệ thống, flat_path_table, khối trống (hoặc collision_resolver), thư mục, tệp.
        let blocks = |length: usize| (length as u64).div_ceil(BLOCK64);
        let per_block = (BLOCK / INODE) as u32;
        let inode_blocks = u64::from(inode.div_ceil(per_block));
        let table_blocks = blocks(table.len()).max(1);
        let super_root = 1 + inode_blocks;
        let table_start = super_root + 1;
        let resolver_start = table_start + table_blocks;
        let resolver_blocks = blocks(resolver.len()).max(1);
        let root_block = resolver_start + resolver_blocks;
        let mut block = root_block;
        for dir in std::iter::once(0).chain(dirs.iter().copied()) {
            tree.0[dir].start = block;
            block += blocks(tree.0[dir].data.len());
        }
        let metadata_blocks = block;
        for file in &mut files {
            file.start = block;
            block += file.blocks();
        }
        if block > i32::MAX as u64 {
            return Err(Error::invalid("Game quá lớn cho một gói PS4."));
        }

        let mut head = vec![0u8; root_block as usize * BLOCK];
        write_superblock(&mut head, 8, u64::from(inode), block, inode_blocks, unix_time, 0x10);
        put_u32(&mut head, 0x368, 1);
        let mut write = |number: u32, mode: u16, links: usize, flags: u32, size: u64, start: u64, blocks: u64| {
            let at = BLOCK * (1 + number / per_block) as usize + (number % per_block) as usize * INODE;
            let data = &mut head[at..at + INODE];
            write_inode(data, mode, links as u16, flags, size, size, unix_time, blocks as u32);
            put_u32(data, 0x64, start as u32);
            for i in 1..blocks.min(12) as usize {
                put_u32(data, 0x64 + 4 * i, u32::MAX);
            }
        };
        write(0, DIRECTORY_MODE, 1, 0x20010, BLOCK64, super_root, 1);
        write(1, FILE_MODE, 1, 0x20010, table.len() as u64, table_start, table_blocks);
        if collision {
            write(2, FILE_MODE, 1, 0x20010, resolver.len() as u64, resolver_start, resolver_blocks);
        }
        for dir in std::iter::once(0).chain(dirs.iter().copied()) {
            let d = &tree.0[dir];
            let hidden = protected(&d.path);
            let links = d.directories.len() + if dir == 0 { 3 } else { 2 };
            let mode = if hidden { DIRECTORY_MODE & !OTHER_PERMISSIONS } else { DIRECTORY_MODE };
            let blocks = blocks(d.data.len());
            write(d.inode, mode, links, 0x10 | if hidden { PROTECTED_INODE } else { 0 }, blocks * BLOCK64, d.start, blocks);
        }
        for i in &ordered {
            let file = &files[*i];
            let hidden = protected(&format!("/{}", file.path));
            let mode = if hidden { FILE_MODE & !OTHER_PERMISSIONS } else { FILE_MODE };
            let flags = 0x10 | if file.compress { 0x20 } else { 0 } | if hidden { PROTECTED_INODE } else { 0 };
            write(file_inodes[*i], mode, 1, flags, file.content.len(), file.start, file.blocks());
        }

        let mut root = dirent(1, 2, "flat_path_table");
        if collision {
            root.extend(dirent(2, 2, "collision_resolver"));
        }
        root.extend(dirent(tree.0[0].inode, 3, "uroot"));
        for (at, data) in [(super_root, &root), (table_start, &table), (resolver_start, &resolver)] {
            head[at as usize * BLOCK..][..data.len()].copy_from_slice(data);
        }
        let directories = std::iter::once(0).chain(dirs).map(|dir| (tree.0[dir].start, std::mem::take(&mut tree.0[dir].data))).collect();
        Ok(Self { files, metadata_blocks, total_blocks: block, root_block, head, directories })
    }

    /// Chép một khối trong `metadata_blocks` khối đầu.
    pub(super) fn read_metadata(&self, block: u64, target: &mut [u8]) {
        if block < self.root_block {
            target.copy_from_slice(&self.head[block as usize * BLOCK..][..BLOCK]);
            return;
        }
        let (start, data) = &self.directories[self.directories.partition_point(|(start, _)| *start <= block) - 1];
        let data = &data[((block - start) as usize * BLOCK).min(data.len())..];
        let used = data.len().min(BLOCK);
        target[..used].copy_from_slice(&data[..used]);
        target[used..].fill(0);
    }

    /// Tệp chứa khối dữ liệu `block`.
    pub(super) fn file_at(&self, block: u64) -> usize {
        self.files.partition_point(|f| f.start <= block).saturating_sub(1)
    }
}

fn check_name(name: &str) -> Result<()> {
    if name.is_empty() || name.len() > 255 { Err(invalid_path(name)) } else { Ok(()) }
}

/// Phần đầu superblock dùng chung cho ảnh trong và ảnh ngoài.
pub(super) fn write_superblock(block: &mut [u8], mode: u16, inodes: u64, blocks: u64, inode_blocks: u64, unix_time: i64, inode_flags: u32) {
    put_u64(block, 0, 1);
    put_u64(block, 8, 20_130_315);
    block[0x1A] = 1;
    put_u16(block, 0x1C, mode);
    put_u32(block, 0x20, BLOCK as u32);
    put_u64(block, 0x28, 1);
    put_u64(block, 0x30, inodes);
    put_u64(block, 0x38, blocks);
    put_u64(block, 0x40, inode_blocks);
    let size = inode_blocks * BLOCK64;
    write_inode(&mut block[0x50..], 0, 1, inode_flags, size, size, unix_time, inode_blocks as u32);
    // Bản ghi inode của superblock dùng số khối 64 bit: 32 byte chữ ký rồi 8 byte số khối.
    for i in 0..inode_blocks.min(12) {
        put_u64(block, 0xB8 + 40 * i as usize + 32, if mode & 1 != 0 || i == 0 { 1 + i } else { u64::MAX });
    }
}

#[expect(clippy::too_many_arguments, reason = "đúng các trường của một inode")]
pub(super) fn write_inode(data: &mut [u8], mode: u16, links: u16, flags: u32, size: u64, plain_size: u64, unix_time: i64, blocks: u32) {
    put_u16(data, 0, mode);
    put_u16(data, 2, links);
    put_u32(data, 4, flags);
    put_u64(data, 8, size);
    put_u64(data, 16, plain_size);
    for i in 0..4 {
        put_u64(data, 24 + 8 * i, unix_time.cast_unsigned());
    }
    put_u32(data, 0x60, blocks);
}

pub(super) fn dirent(inode: u32, kind: u32, name: &str) -> Vec<u8> {
    let mut data = vec![0u8; (name.len() + 17).next_multiple_of(8)];
    let size = data.len() as u32;
    for (i, value) in [inode, kind, name.len() as u32, size].into_iter().enumerate() {
        put_u32(&mut data, 4 * i, value);
    }
    data[16..16 + name.len()].copy_from_slice(name.as_bytes());
    data
}

fn directory_data(tree: &Tree, at: usize, file_inodes: &[u32]) -> Vec<u8> {
    let directory = &tree.0[at];
    let (mut out, mut last) = (Vec::new(), 0);
    let mut add = |entry: Vec<u8>| {
        // Mục thư mục không vắt qua hai khối, và cũng không kết thúc đúng ở cuối khối (đo từ orbis-pub-cmd): mục cuối khối kéo dài tới hết khối.
        if out.len() % BLOCK + entry.len() >= BLOCK {
            let end = (out.len() / BLOCK + 1) * BLOCK;
            put_u32(&mut out, last + 12, (end - last) as u32);
            out.resize(end, 0);
        }
        last = out.len();
        out.extend(entry);
    };
    add(dirent(directory.inode, 4, "."));
    add(dirent(tree.0[directory.parent].inode, 5, ".."));
    for (name, child) in &directory.directories {
        add(dirent(tree.0[*child].inode, 3, name));
    }
    for (name, file) in &directory.files {
        add(dirent(file_inodes[*file], 2, name));
    }
    out
}

pub(super) fn path_hash(path: &str) -> u32 {
    path.bytes().fold(0, |hash: u32, b| u32::from(b.to_ascii_uppercase()).wrapping_add(hash.wrapping_mul(31)))
}
