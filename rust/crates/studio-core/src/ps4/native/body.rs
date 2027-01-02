//! Header và phần thân (metadata) của PKG: bảng mục, khoá, mã băm và chữ ký của gói giả.
#![expect(clippy::cast_possible_truncation, reason = "phần thân gói dưới 4 GiB, số mục dưới 65536")]

use super::{
    params::Parameters,
    seal::{self, sha256},
    writer::Written,
};
use crate::{
    bytes::{put_be16, put_be32, put_be64},
    package::crypto::{Hash, cbc_encrypt, hmac, passcode_key},
};

const BODY: usize = 0x2000;
const SYSTEM: usize = 6;
// Vị trí của các mục hệ thống trong danh sách.
const GENERAL: usize = 2;
const METAS: usize = 3;
const DIGESTS: usize = 4;
const NAMES: usize = 5;

/// Một mục metadata của gói (vùng Sc0), theo thứ tự nằm trong tệp.
pub(super) struct Entry {
    pub id: u32,
    pub name: String,
    pub data: Vec<u8>,
    pub flags1: u32,
    pub flags2: u32,
    name_at: u32,
    at: u64,
}

impl Entry {
    pub(super) fn new(id: u32, name: &str, data: Vec<u8>) -> Self {
        Self { id, name: name.to_owned(), data, flags1: 0, flags2: 0, name_at: 0, at: 0 }
    }

    pub(super) fn flags(self, flags1: u32, flags2: u32) -> Self {
        Self { flags1, flags2, ..self }
    }

    /// Mục có mã hoá đọc lại khi nào cũng theo khối 16 byte, nên mã băm tính trên cả phần đệm.
    fn stored_len(&self) -> usize {
        if self.flags1 & 0x8000_0000 != 0 { self.data.len().next_multiple_of(16) } else { self.data.len() }
    }

    fn row(&self) -> [u8; 32] {
        let mut row = [0; 32];
        for (i, value) in [self.id, self.name_at, self.flags1, self.flags2, self.at as u32, self.data.len() as u32].into_iter().enumerate() {
            put_be32(&mut row, 4 * i, value);
        }
        row
    }
}

/// Các giá trị header phụ thuộc loại gói.
pub(super) struct HeaderInfo {
    pub content_type: u32,
    pub content_flags: u32,
    pub full_digest: bool,
    /// Mã băm nội dung và mã băm game của base, chỉ bản update có.
    pub origin: Option<(Hash, Hash)>,
    pub referable_blocks: u32,
    pub pfs_offset: u64,
    /// Mã băm khối đầu PFS, và của toàn ảnh (0 khi không tính).
    pub signed_digest: Hash,
    pub image_digest: Hash,
}

pub(super) struct Body {
    content_id: String,
    passcode: String,
    entries: Vec<Entry>,
    /// Khoá gốc của PFS, suy từ passcode.
    pub ekpfs: Hash,
    digest_type: u16,
    /// Hạt giống PFS khi gói dùng cách suy khoá mới.
    new_seed: Option<[u8; 16]>,
}

impl Body {
    /// `files`: mục sau sáu mục hệ thống, đúng thứ tự trong tệp.
    pub(super) fn new(content_id: &str, passcode: &str, files: Vec<Entry>, patch: bool, new_seed: Option<[u8; 16]>) -> Self {
        let ekpfs = passcode_key(sha256, content_id, passcode, 1);
        let (digest_type, general) = match patch {
            _ if files.iter().any(|e| e.name.starts_with("keymap_rp/")) => (0x102, 0x1E0),
            true => (0x101, 0x1C0),
            false => (0x100, 0x180),
        };
        // Khoá ảnh lưu trong gói đã qua một lượt HMAC với hạt giống khi dùng cách suy khoá mới.
        let image_key = seal::image_key(&new_seed.map_or(ekpfs, |seed| hmac(&ekpfs, &seed)));
        let mut entries = vec![
            Entry::new(0x10, "", seal::entry_keys(content_id, passcode)).flags(0x6000_0000, 0),
            Entry::new(0x20, "", image_key).flags(0xE000_0000, 0x3000),
            Entry::new(0x80, "", vec![0; general]).flags(0x6000_0000, 0),
            Entry::new(0x100, "", Vec::new()).flags(0x6000_0000, 0),
            Entry::new(0x1, "", Vec::new()).flags(0x4000_0000, 0),
            Entry::new(0x200, "", Vec::new()).flags(0x4000_0000, 0),
        ];
        entries.extend(files);
        let mut named: Vec<_> = entries.iter_mut().filter(|e| !e.name.is_empty()).collect();
        named.sort_by_key(|e| e.id);
        let mut names = vec![0u8];
        for entry in named {
            entry.name_at = names.len() as u32;
            names.extend_from_slice(entry.name.as_bytes());
            names.push(0);
        }
        entries[NAMES].data = names;
        let mut body = Self { content_id: content_id.to_owned(), passcode: passcode.to_owned(), entries, ekpfs, digest_type, new_seed };
        body.place();
        body
    }

    /// Bỏ một mục không tên; hai bảng của mọi mục ngắn lại theo.
    pub(super) fn remove(&mut self, id: u32) {
        self.entries.retain(|e| e.id != id || !e.name.is_empty());
    }

    pub(super) fn set(&mut self, id: u32, data: Vec<u8>) {
        if let Some(entry) = self.entries.iter_mut().find(|e| e.id == id) {
            entry.data = data;
        }
    }

    /// Xếp chỗ mọi mục theo độ dài hiện tại; trả về chỗ trống đầu tiên sau chúng.
    fn place(&mut self) -> u64 {
        let size = self.entries.len() * 32;
        for table in [METAS, DIGESTS] {
            self.entries[table].data = vec![0; size];
        }
        let mut position = BODY as u64;
        for entry in &mut self.entries {
            entry.at = position;
            position = (position + entry.data.len() as u64).next_multiple_of(16);
        }
        position
    }

    /// Dung lượng gói không có PFS (DLC không dữ liệu): căn 64 KiB, ít nhất 128 KiB.
    pub(super) fn bare_size(&mut self) -> u64 {
        self.place().next_multiple_of(0x10000).max(0x20000)
    }

    /// Vị trí PFS (hết phần thân, căn 512 KiB) nếu các mục dài như `length` trả về (`None` là độ dài hiện tại) và sau chúng
    /// còn chừa `reserve` byte.
    pub(super) fn offset_with(&self, reserve: u64, length: impl Fn(u32) -> Option<u64>) -> u64 {
        let end = self.entries.iter().fold(BODY as u64, |at, e| (at + length(e.id).unwrap_or(e.data.len() as u64)).next_multiple_of(16));
        (end + reserve).next_multiple_of(0x80000)
    }

    /// Header và thân gói, dài đúng `info.pfs_offset` byte.
    pub(super) fn build(mut self, info: &HeaderInfo, parameters: &Parameters, image: Option<&Written>) -> Vec<u8> {
        // Cỡ thân không tính phần `offset_with` chừa thêm.
        let end = self.place().next_multiple_of(0x80000).min(info.pfs_offset);
        let mut out = vec![0u8; info.pfs_offset as usize];
        let mut table: Vec<usize> = (0..self.entries.len()).collect();
        table.sort_by_key(|i| self.entries[*i].id);
        self.entries[METAS].data = table.iter().flat_map(|i| self.entries[*i].row()).collect();
        let sizes: Vec<usize> = self.entries[..5].iter().map(|e| e.data.len()).collect();

        let count = table.len() as u32;
        out[..4].copy_from_slice(b"\x7FCNT");
        for (at, value) in [
            (0x04, if info.full_digest { 1 } else { 0x4000_0001 }),
            (0x0C, if image.is_some() { 0xF } else { 0xC }),
            (0x10, count),
            (0x14, (SYSTEM as u32) << 16 | count),
            (0x18, self.entries[METAS].at as u32),
            (0x1C, sizes.iter().sum::<usize>() as u32),
            (0x70, 0xF),
            (0x74, info.content_type),
            (0x78, info.content_flags),
            (0x7C, if info.content_type == seal::GAME { info.pfs_offset as u32 } else { 0 }),
            (0x80, 0x2019_0801),
            (0x84, 0x0EA8_A9BD),
            (0x88, info.referable_blocks),
            (0x94, info.referable_blocks),
            (0x9C, 1),
        ] {
            put_be32(&mut out, at, value);
        }
        put_be64(&mut out, 0x20, BODY as u64);
        put_be64(&mut out, 0x28, end - BODY as u64);
        out[0x40..0x40 + self.content_id.len()].copy_from_slice(self.content_id.as_bytes());
        if let Some(image) = image {
            let new = if self.new_seed.is_some() { 0x2000_0000_0000_0000 } else { 0 };
            for (at, value) in
                [(0x408, 0x8000_0000_0000_03CC | new), (0x410, info.pfs_offset), (0x418, image.pfs_size()), (0x428, image.package_size()), (0x430, image.package_size())]
            {
                put_be64(&mut out, at, value);
            }
            for (at, value) in [(0x400, 1), (0x404, 1), (0x438, 0x10000), (0x43C, image.cache_size as u32)] {
                put_be32(&mut out, at, value);
            }
            out[0x440..0x460].copy_from_slice(&info.image_digest);
            out[0x460..0x480].copy_from_slice(&info.signed_digest);
            if let Some(seed) = self.new_seed {
                out[0x4A0..0x4B0].copy_from_slice(&seed);
            }
        }

        self.entries[GENERAL].data = self.general_digests(info, parameters, &out[..0x480], image.is_some());
        for entry in &self.entries {
            let stored = self.stored(entry);
            out[entry.at as usize..][..stored.len()].copy_from_slice(&stored);
        }
        let hash_of = |i: &usize| {
            let entry = &self.entries[*i];
            if *i == DIGESTS { [0; 32] } else { sha256(&out[entry.at as usize..][..entry.stored_len()]) }
        };
        let digests: Vec<u8> = table.iter().flat_map(hash_of).collect();
        out[self.entries[DIGESTS].at as usize..][..digests.len()].copy_from_slice(&digests);

        let system: Vec<u8> = self.entries[..5].iter().zip(&sizes).flat_map(|(e, size)| out[e.at as usize..][..*size].to_vec()).collect();
        let head = sizes[..3].iter().sum::<usize>() + SYSTEM * 32;
        for (at, hash) in [(0x100, sha256(&system)), (0x120, sha256(&system[..head])), (0x140, sha256(&digests)), (0x160, sha256(&out[BODY..end as usize]))] {
            out[at..at + 32].copy_from_slice(&hash);
        }
        let own = sha256(&out[..0xFE0]);
        out[0xFE0..0x1000].copy_from_slice(&own);
        let signature = seal::header_signature(&sha256(&out[..0x1000]));
        out[0x1000..0x1100].copy_from_slice(&signature);
        out
    }

    fn stored(&self, entry: &Entry) -> Vec<u8> {
        let mut data = entry.data.clone();
        if entry.stored_len() != data.len() || entry.flags1 & 0x8000_0000 != 0 {
            data.resize(entry.stored_len(), 0);
            let own = passcode_key(sha256, &self.content_id, &self.passcode, (entry.flags2 & 0xF000) >> 12);
            let key = sha256(&[&entry.row()[..], &own].concat());
            cbc_encrypt(&key[16..], &key[..16], &mut data);
        }
        data
    }

    fn general_digests(&self, info: &HeaderInfo, parameters: &Parameters, header: &[u8], has_image: bool) -> Vec<u8> {
        let mut data = vec![0u8; self.entries[GENERAL].data.len()];
        let mut set = 0u32;
        let mut put = |bit: usize, digest: &Hash| {
            data[32 * bit..][..32].copy_from_slice(digest);
            set |= 1 << bit;
        };
        let major = parameters.major_digest();
        let image: &[u8] = if has_image { &info.image_digest } else { &[] };
        put(1, &content_digest(&self.content_id, info.content_type, image, &major));
        if has_image {
            put(2, &info.image_digest);
        }
        put(3, &sha256(&[&header[..0x40], &header[0x400..0x480]].concat()));
        put(5, &major);
        if let Some(sfo) = self.entries.iter().find(|e| e.id == 0x1000) {
            put(6, &sha256(&sfo.data));
        }
        type Member = fn(u32) -> bool;
        let groups: [(usize, Member); 4] = [
            (4, |id| matches!(id, 0x1004..=0x1006 | 0x100B..=0x100E | 0x1200..=0x13FF)),
            (7, |id| matches!(id, 0x1001..=0x1003 | 0x1008..=0x100A)),
            (8, |id| matches!(id, 0x1400..=0x14FF)),
            (14, |id| matches!(id, 0x1600..=0x17FF)),
        ];
        for (bit, member) in groups {
            let hashes: Vec<u8> = self.entries.iter().filter(|e| member(e.id)).flat_map(|e| sha256(&e.data)).collect();
            if !hashes.is_empty() {
                put(bit, &sha256(&hashes));
            }
        }
        if let Some((content, game)) = &info.origin {
            put(10, content);
            put(12, game);
        }
        put_be16(&mut data, 0, 0xD256);
        put_be16(&mut data, 2, self.digest_type);
        put_be32(&mut data, 0x1C, set);
        data
    }
}

/// Mã băm nội dung: CONTENT_ID, loại gói, mã băm ảnh (nếu có ảnh) và mã băm các trường chính.
pub(super) fn content_digest(content_id: &str, content_type: u32, image: &[u8], major: &Hash) -> Hash {
    let mut head = [0u8; 0x38];
    head[..content_id.len()].copy_from_slice(content_id.as_bytes());
    put_be32(&mut head, 0x30, 0xF);
    put_be32(&mut head, 0x34, content_type);
    sha256(&[&head[..], image, major].concat())
}
