//! Bảng `ampr_zstd.index` (AMPRZPK1) và header volume (AMPRZDT1).

use std::{cmp::Ordering, collections::HashSet};

use super::{
    CHUNK_SHIFT, CHUNK_SIZE, INDEX_HEADER, MAX_VOLUMES, VOLUME_HEADER, VOLUME_LIMIT, bad,
    bytes::{crc_with_hole, fnv1a, le16, le32, le64, put},
    chunk_count, chunk_len,
    rules::{valid_path, volume_name},
};
use crate::Result;

const INDEX_MAGIC: &[u8; 8] = b"AMPRZPK1";
const VOLUME_MAGIC: &[u8; 8] = b"AMPRZDT1";
const FILE_RECORD: usize = 32;
const FNV_BASIS: u64 = 14_695_981_039_346_656_037;
const HEADER_LEN_FIELD: u32 = 128;
const VOLUME_LEN_FIELD: u32 = 64;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FileRec {
    pub path: String,
    pub size: u64,
    pub first_chunk: u32,
    /// Người đóng gói yêu cầu không nén file này.
    pub store_only: bool,
}

impl FileRec {
    /// Các khối của file trong [`Index::chunks`]. Chỉ đúng sau [`Index::validate`].
    #[must_use]
    pub fn chunk_range(&self) -> std::ops::Range<usize> {
        let first = self.first_chunk as usize;
        first..first + usize::try_from(chunk_count(self.size)).unwrap_or(usize::MAX - first)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Chunk {
    pub offset: u32,
    pub volume: u16,
    pub stored: u32,
    pub zstd: bool,
}

impl Chunk {
    fn check(self) -> Result<()> {
        let end = u64::from(self.offset) + u64::from(self.stored);
        let ok = usize::from(self.volume) < MAX_VOLUMES && (1..=CHUNK_SIZE).contains(&(self.stored as usize)) && self.offset as usize >= VOLUME_HEADER && end <= VOLUME_LIMIT;
        if ok { Ok(()) } else { Err(bad("mô tả khối không hợp lệ")) }
    }

    /// `offset:32 | volume:12 | (stored-1):18 | codec:2`
    fn to_word(self) -> u64 {
        u64::from(self.offset) | u64::from(self.volume) << 32 | u64::from(self.stored - 1) << 44 | u64::from(self.zstd) << 62
    }

    #[expect(clippy::cast_possible_truncation, reason = "mỗi trường đã được che bit đúng cỡ")]
    fn from_word(w: u64) -> Result<Self> {
        if w >> 62 > 1 {
            return Err(bad("codec khối không hợp lệ"));
        }
        let c = Self { offset: w as u32, volume: (w >> 32 & 0xFFF) as u16, stored: (w >> 44 & 0x3_FFFF) as u32 + 1, zstd: w >> 62 == 1 };
        c.check()?;
        Ok(c)
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Index {
    pub archive_id: [u8; 16],
    pub level: u8,
    pub files: Vec<FileRec>,
    pub chunks: Vec<Chunk>,
    pub volume_sizes: Vec<u64>,
}

/// FNV-1a 64 trên UTF-8 của đường dẫn, giữ hoa thường.
pub(super) fn path_hash(path: &str) -> u64 {
    fnv1a(FNV_BASIS, path.bytes())
}

/// Thứ tự file trong gói: theo băm rồi tới byte đường dẫn. Runtime tìm nhị phân nên sai thứ tự là không thấy file.
pub(super) fn cmp_pack_order(a: &str, b: &str) -> Ordering {
    path_hash(a).cmp(&path_hash(b)).then_with(|| a.as_bytes().cmp(b.as_bytes()))
}

impl Index {
    /// Tổng dung lượng gốc của các file trong gói.
    #[must_use]
    pub fn logical(&self) -> u64 {
        self.files.iter().map(|f| f.size).sum()
    }

    /// Tổng byte đã ghi trong các volume, không tính header.
    #[must_use]
    pub fn stored(&self) -> u64 {
        self.volume_sizes.iter().map(|s| s - VOLUME_HEADER as u64).sum()
    }

    #[must_use]
    pub fn zstd_chunks(&self) -> usize {
        self.chunks.iter().filter(|c| c.zstd).count()
    }

    pub fn validate(&self) -> Result<()> {
        if !(1..=22).contains(&self.level) || self.volume_sizes.len() > MAX_VOLUMES {
            return Err(bad("giới hạn index"));
        }
        self.validate_files()?;
        self.validate_volumes()
    }

    fn validate_files(&self) -> Result<()> {
        let mut next = 0usize;
        let mut prev: Option<&str> = None;
        for f in &self.files {
            if !valid_path(&f.path) || f.path.len() > usize::from(u16::MAX) || f.first_chunk as usize != next {
                return Err(bad(format_args!("bản ghi file {}", f.path)));
            }
            if prev.is_some_and(|p| cmp_pack_order(p, &f.path) != Ordering::Less) {
                return Err(bad("thứ tự file"));
            }
            prev = Some(&f.path);
            let chunks = self.chunks.get(f.chunk_range()).ok_or_else(|| bad(format_args!("dải khối của {}", f.path)))?;
            for (k, c) in (0u64..).zip(chunks) {
                c.check()?;
                let logical = chunk_len(f.size, k);
                let stored = c.stored as usize;
                let size_ok = if c.zstd { stored < logical && !f.store_only } else { stored == logical };
                if !size_ok {
                    return Err(bad(format_args!("cỡ khối của {}", f.path)));
                }
            }
            next += chunks.len();
        }
        if next != self.chunks.len() {
            return Err(bad("thừa khối"));
        }
        let names: HashSet<&str> = self.files.iter().map(|f| f.path.as_str()).collect();
        for f in &self.files {
            if let Some((at, _)) = f.path.match_indices('/').find(|(at, _)| names.contains(&f.path[..*at])) {
                return Err(bad(format_args!("{} vừa là file vừa là thư mục", &f.path[..at])));
            }
        }
        Ok(())
    }

    /// Khối phải nằm liền nhau, volume này đầy rồi mới sang volume kế.
    fn validate_volumes(&self) -> Result<()> {
        let mut sizes = Vec::with_capacity(self.volume_sizes.len());
        let mut cursor = VOLUME_HEADER as u64;
        for c in &self.chunks {
            if usize::from(c.volume) == sizes.len() + 1 && cursor > VOLUME_HEADER as u64 {
                sizes.push(cursor);
                cursor = VOLUME_HEADER as u64;
            }
            if usize::from(c.volume) != sizes.len() || u64::from(c.offset) != cursor {
                return Err(bad("vị trí khối / thứ tự volume"));
            }
            cursor += u64::from(c.stored);
        }
        if !self.chunks.is_empty() {
            sizes.push(cursor);
        }
        if sizes == self.volume_sizes { Ok(()) } else { Err(bad("cỡ volume")) }
    }

    pub fn encode(&self) -> Result<Vec<u8>> {
        self.validate()?;
        let files_at = INDEX_HEADER;
        let chunks_at = files_at + self.files.len() * FILE_RECORD;
        let volumes_at = chunks_at + self.chunks.len() * 8;
        let strings_at = volumes_at + self.volume_sizes.len() * 8;
        let strings_len: usize = self.files.iter().map(|f| f.path.len()).sum();
        if u32::try_from(strings_len).is_err() {
            return Err(bad("bảng chuỗi quá lớn"));
        }

        let mut b = vec![0; strings_at + strings_len];
        put(&mut b, 0, INDEX_MAGIC);
        put(&mut b, 8, &1u32.to_le_bytes());
        put(&mut b, 12, &HEADER_LEN_FIELD.to_le_bytes());
        put(&mut b, 16, &[18, self.level]);
        put(&mut b, 20, &le_u32(self.volume_sizes.len())?);
        put(&mut b, 24, &self.archive_id);
        for (at, value) in [(40, self.files.len()), (48, self.chunks.len()), (56, files_at), (64, chunks_at), (72, volumes_at), (80, strings_at), (88, strings_len)] {
            put(&mut b, at, &(value as u64).to_le_bytes());
        }
        put(&mut b, 96, &self.logical().to_le_bytes());

        let mut path_at = 0;
        for (i, f) in self.files.iter().enumerate() {
            let r = files_at + i * FILE_RECORD;
            put(&mut b, r, &path_hash(&f.path).to_le_bytes());
            put(&mut b, r + 8, &f.size.to_le_bytes());
            put(&mut b, r + 16, &f.first_chunk.to_le_bytes());
            put(&mut b, r + 20, &le_u32(path_at)?);
            // `validate` đã giới hạn độ dài ở 65.535.
            put(&mut b, r + 24, &le_u32(f.path.len())?[..2]);
            put(&mut b, r + 26, &u16::from(f.store_only).to_le_bytes());
            put(&mut b, strings_at + path_at, f.path.as_bytes());
            path_at += f.path.len();
        }
        for (i, c) in self.chunks.iter().enumerate() {
            put(&mut b, chunks_at + i * 8, &c.to_word().to_le_bytes());
        }
        for (i, size) in self.volume_sizes.iter().enumerate() {
            put(&mut b, volumes_at + i * 8, &size.to_le_bytes());
        }
        let body_crc = crc32fast::hash(&b[INDEX_HEADER..]);
        put(&mut b, 112, &body_crc.to_le_bytes());
        let header_crc = crc_with_hole(&b[..INDEX_HEADER], 112, 8);
        put(&mut b, 116, &header_crc.to_le_bytes());
        Ok(b)
    }

    pub fn decode(b: &[u8]) -> Result<Self> {
        if b.len() < INDEX_HEADER || !b.starts_with(INDEX_MAGIC) {
            return Err(bad("không phải AMPRZPK1"));
        }
        if le32(b, 8) != 1 || le32(b, 12) != HEADER_LEN_FIELD {
            return Err(bad("phiên bản / cỡ header"));
        }
        if u32::from(b[16]) != CHUNK_SHIFT {
            return Err(bad(format_args!("chunk_shift {} (chỉ nhận 18)", b[16])));
        }
        if le32(b, 116) != crc_with_hole(&b[..INDEX_HEADER], 112, 8) {
            return Err(bad("CRC header"));
        }
        if b[18..20] != [0, 0] || le64(b, 104) != 0 || le64(b, 120) != 0 {
            return Err(bad("header"));
        }
        let t = Tables::locate(b)?;
        if le32(b, 112) != crc32fast::hash(&b[INDEX_HEADER..]) {
            return Err(bad("CRC dữ liệu index"));
        }

        let strings = &b[t.strings_at..];
        let mut files = Vec::with_capacity(t.files);
        let mut path_at = 0;
        for (i, r) in b[INDEX_HEADER..t.chunks_at].as_chunks::<FILE_RECORD>().0.iter().enumerate() {
            let (len, flags) = (usize::from(le16(r, 24)), le16(r, 26));
            let raw = strings.get(path_at..path_at + len).ok_or_else(|| bad(format_args!("bản ghi file {i}")))?;
            if le32(r, 20) as usize != path_at || flags & !1 != 0 || le32(r, 28) != 0 {
                return Err(bad(format_args!("bản ghi file {i}")));
            }
            let path = std::str::from_utf8(raw).map_err(|_| bad("đường dẫn không phải UTF-8"))?;
            if path_hash(path) != le64(r, 0) {
                return Err(bad(format_args!("băm đường dẫn file {i}")));
            }
            files.push(FileRec { path: path.to_owned(), size: le64(r, 8), first_chunk: le32(r, 16), store_only: flags & 1 != 0 });
            path_at += len;
        }
        if path_at != strings.len() {
            return Err(bad("bảng chuỗi thừa byte"));
        }
        // Cộng có kiểm tràn: cỡ file lấy từ dữ liệu ngoài.
        let total = files.iter().try_fold(0u64, |sum, f| sum.checked_add(f.size));
        if total != Some(le64(b, 96)) {
            return Err(bad("tổng dung lượng"));
        }
        let index = Self {
            archive_id: std::array::from_fn(|i| b[24 + i]),
            level: b[17],
            files,
            chunks: words(&b[t.chunks_at..t.volumes_at]).map(Chunk::from_word).collect::<Result<_>>()?,
            volume_sizes: words(&b[t.volumes_at..t.strings_at]).collect(),
        };
        index.validate()?;
        Ok(index)
    }

    pub(super) fn volume_header(&self, id: usize) -> Result<[u8; VOLUME_HEADER]> {
        let mut b = [0; VOLUME_HEADER];
        put(&mut b, 0, VOLUME_MAGIC);
        put(&mut b, 8, &1u32.to_le_bytes());
        put(&mut b, 12, &VOLUME_LEN_FIELD.to_le_bytes());
        put(&mut b, 16, &le_u32(id)?);
        put(&mut b, 20, &le_u32(self.volume_sizes.len())?);
        put(&mut b, 24, &self.archive_id);
        put(&mut b, 40, &(self.volume_sizes[id] - VOLUME_HEADER as u64).to_le_bytes());
        let crc = crc_with_hole(&b, 60, 4);
        put(&mut b, 60, &crc.to_le_bytes());
        Ok(b)
    }

    pub(super) fn check_volume_header(&self, id: usize, b: &[u8; VOLUME_HEADER]) -> Result<()> {
        // Header của volume được suy ra hoàn toàn từ index, nên so thẳng với bản đúng.
        if *b == self.volume_header(id)? {
            return Ok(());
        }
        let name = volume_name(id);
        let intact = b.starts_with(VOLUME_MAGIC) && le32(b, 60) == crc_with_hole(b, 60, 4);
        Err(bad(if intact { format!("{name} không thuộc gói này (id / số volume / archive id / cỡ)") } else { format!("header {name}") }))
    }
}

fn words(table: &[u8]) -> impl Iterator<Item = u64> {
    table.as_chunks::<8>().0.iter().map(|w| u64::from_le_bytes(*w))
}

fn le_u32(n: usize) -> Result<[u8; 4]> {
    u32::try_from(n).map(u32::to_le_bytes).map_err(|_| bad("số vượt 32 bit"))
}

/// Vị trí các bảng, đã đối chiếu với độ dài file nên cắt lát sau đó không thể tràn.
struct Tables {
    files: usize,
    chunks_at: usize,
    volumes_at: usize,
    strings_at: usize,
}

impl Tables {
    fn locate(b: &[u8]) -> Result<Self> {
        let layout = || bad("bố cục bảng");
        let field = |at| usize::try_from(le64(b, at)).map_err(|_| layout());
        let (files, chunks, volumes) = (field(40)?, field(48)?, le32(b, 20) as usize);
        let end_of = |start: usize, n: usize, each: usize| n.checked_mul(each).and_then(|len| start.checked_add(len)).ok_or_else(layout);
        let chunks_at = end_of(INDEX_HEADER, files, FILE_RECORD)?;
        let volumes_at = end_of(chunks_at, chunks, 8)?;
        let strings_at = end_of(volumes_at, volumes, 8)?;
        let declared = [field(56)?, field(64)?, field(72)?, field(80)?];
        if declared != [INDEX_HEADER, chunks_at, volumes_at, strings_at] || strings_at.checked_add(field(88)?) != Some(b.len()) {
            return Err(layout());
        }
        Ok(Self { files, chunks_at, volumes_at, strings_at })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> Index {
        let mut names = ["data/a.bin", "data/b.bin", "Việt.txt", "z"];
        names.sort_by(|a, b| cmp_pack_order(a, b));
        let mut ix = Index { archive_id: [9; 16], level: 5, files: vec![], chunks: vec![], volume_sizes: vec![] };
        let mut offset = 64;
        for (i, n) in names.iter().enumerate() {
            let size = 300_000 * (i as u64 + 1);
            ix.files.push(FileRec { path: (*n).to_owned(), size, first_chunk: u32::try_from(ix.chunks.len()).expect("nhỏ"), store_only: false });
            for k in 0..chunk_count(size) {
                let logical = u32::try_from(chunk_len(size, k)).expect("nhỏ");
                let (stored, zstd) = if k == 0 { (1000, true) } else { (logical, false) };
                ix.chunks.push(Chunk { offset, volume: 0, stored, zstd });
                offset += stored;
            }
        }
        ix.volume_sizes.push(u64::from(offset));
        ix
    }

    #[test]
    fn encode_then_decode_gives_the_same_index() {
        let ix = sample();
        assert_eq!(Index::decode(&ix.encode().expect("ghi")).expect("đọc"), ix);
    }

    #[test]
    fn every_flipped_byte_is_detected() {
        let good = sample().encode().expect("ghi");
        for at in 0..good.len() {
            let mut b = good.clone();
            b[at] ^= 0x10;
            assert!(Index::decode(&b).is_err(), "byte {at}");
        }
    }

    #[test]
    fn truncated_or_absurd_tables_fail_without_panicking() {
        let good = sample().encode().expect("ghi");
        for len in 0..good.len() {
            assert!(Index::decode(&good[..len]).is_err());
        }
        let mut b = good;
        put(&mut b, 40, &u64::MAX.to_le_bytes());
        let crc = crc_with_hole(&b[..INDEX_HEADER], 112, 8);
        put(&mut b, 116, &crc.to_le_bytes());
        assert!(Index::decode(&b).is_err());
    }

    #[test]
    fn gaps_and_wrong_order_are_rejected() {
        let mut gap = sample();
        gap.chunks[1].offset += 1;
        assert!(gap.validate().is_err());
        let mut order = sample();
        order.files.swap(0, 1);
        assert!(order.validate().is_err());
    }

    #[test]
    fn volume_header_belongs_to_one_archive_only() {
        let ix = sample();
        let h = ix.volume_header(0).expect("header");
        assert!(ix.check_volume_header(0, &h).is_ok());
        let other = Index { archive_id: [1; 16], ..ix };
        assert!(other.check_volume_header(0, &h).expect_err("khác gói").to_string().contains("không thuộc gói này"));
    }
}
