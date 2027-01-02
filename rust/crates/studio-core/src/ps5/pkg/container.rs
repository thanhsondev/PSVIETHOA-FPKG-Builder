//! Vỏ ngoài của gói PS5: header FIH, vùng CNT (metadata của Sony) và vùng bổ sung SI (một tệp ZIP).

use std::{
    borrow::Cow,
    fmt,
    fs::File,
    io::{Read as _, Seek as _, SeekFrom},
    sync::{Mutex, PoisonError},
};

use sha2::Sha256;
use sha3::{Digest as _, Sha3_256};

use crate::{
    Error, Result,
    bytes::{be32_at, be64_at, u16_at, u32_at, u64_at},
    fsutil::read_exact_at,
    net::remote_file::RemoteFile,
    package::{
        bad,
        crypto::{Xts, check_passcode, decrypt_entry, key_index, passcode_key, pfs_cipher},
        pfs,
    },
};

pub(super) const BLOCK: u64 = 0x1_0000;
const CNT_HEADER: usize = 0x1000;
const ENTRY: usize = 32;
/// Loại nội dung của gói PS5 bắt đầu từ số này; nhỏ hơn là gói PS4.
const FIRST_PS5_CONTENT: u32 = 0x20;
/// Bảng khoá dài chừng này là gói do Publishing Tools đời PS5: băm khoá bằng SHA3 thay cho SHA-256.
const PUBLISHER_KEYS: u32 = 2944;

/// Cờ của gói đời mới: băm khoá PFS thêm một lượt.
const NEW_KEYS: u64 = 0x2000_0000_0000_0000;
pub(super) const DIGESTS: u32 = 0x1;
const ENTRY_KEYS: u32 = 0x10;
pub(super) const IMAGE_DIGESTS: u32 = 0x40A;
pub(super) const PARAM_JSON: u32 = 0x2000;

#[derive(Debug, Clone)]
pub(super) struct Entry {
    pub id: u32,
    raw: [u8; ENTRY],
    offset: u64,
    size: u32,
}

impl Entry {
    fn encrypted(&self) -> bool {
        be32_at(&self.raw, 8) & 0x8000_0000 != 0
    }

    pub(super) fn size(&self) -> u32 {
        self.size
    }

    /// Tên trong thư mục game; `None` với bảng nội bộ mà SDK tự tạo lại mỗi lần đóng.
    pub(super) fn source_path(&self) -> Option<String> {
        entry_name(self.id).map(|name| format!("sce_sys/{name}"))
    }
}

pub(super) fn entry_name(id: u32) -> Option<String> {
    let name = match id {
        PARAM_JSON => "param.json",
        0x400 => "license.dat",
        0x401 => "license.info",
        0x402 => "nptitle.dat",
        0x403 => "npbind.dat",
        0x404 => "selfinfo.dat",
        0x406 => "imageinfo.dat",
        0x407 => "target-deltainfo.dat",
        0x408 => "origin-deltainfo.dat",
        0x409 => "psreserved.dat",
        0x1001 => "playgo-chunk.dat",
        0x1004 => "pronunciation.xml",
        0x1005 => "pronunciation.sig",
        0x1006 => "pic1.png",
        0x100B => "shareparam.json",
        0x100C => "shareoverlayimage.png",
        0x100D => "save_data.png",
        0x100E => "shareprivacyguardimage.png",
        0x1200 => "icon0.png",
        0x1220 => "pic0.png",
        0x1240 => "snd0.at9",
        0x1260 => "changeinfo/changeinfo.xml",
        0x1280 => "icon0.dds",
        0x12A0 => "pic0.dds",
        0x12C0 => "pic1.dds",
        0x1480 => "trophy2/trophy00.ucp",
        0x14A0 => "uds/uds00.ucp",
        0x2010 => "playgo-hash-table.dat",
        0x2011 => "playgo-ficm.dat",
        0x2020 => "uds/npbind.dat",
        0x2021 => "trophy2/npbind.dat",
        0x2040 => "pic2.png",
        0x2060 => "pic2.dds",
        0x3000 => "playgo-scenario.json",
        0x1201..=0x121F => return Some(format!("icon0_{:02}.png", id - 0x1201)),
        0x1241..=0x125F => return Some(format!("pic1_{:02}.png", id - 0x1241)),
        0x1261..=0x127F => return Some(format!("changeinfo/changeinfo_{:02}.xml", id - 0x1261)),
        0x1281..=0x129F => return Some(format!("icon0_{:02}.dds", id - 0x1281)),
        0x12C1..=0x12DF => return Some(format!("pic1_{:02}.dds", id - 0x12C1)),
        0x3010..=0x304F => return Some(format!("playgo-scenario{:02}.png", id - 0x3010)),
        0x3050..=0x308F => return Some(format!("playgo-scenario{:02}.dds", id - 0x3050)),
        _ => return None,
    };
    Some(name.to_owned())
}

/// Nơi gói đang nằm: tệp trên máy này, hoặc trên PS5 đọc qua FTP.
pub(super) enum Disk {
    Local(File),
    Console(Box<Mutex<RemoteFile>>),
}

impl fmt::Debug for Disk {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(if self.is_remote() { "Console" } else { "Local" })
    }
}

impl Disk {
    pub(super) fn is_remote(&self) -> bool {
        matches!(self, Self::Console(_))
    }

    fn len(&self) -> Result<u64> {
        match self {
            Self::Local(file) => Ok(file.metadata().map_err(bad)?.len()),
            Self::Console(file) => Ok(file.lock().unwrap_or_else(PoisonError::into_inner).length()),
        }
    }

    pub(super) fn read_at(&self, buf: &mut [u8], at: u64) -> Result<()> {
        match self {
            Self::Local(file) => read_exact_at(file, buf, at).map_err(bad),
            Self::Console(file) => {
                let mut file = file.lock().unwrap_or_else(PoisonError::into_inner);
                // Giữ nguyên lỗi mạng và việc huỷ, đừng báo thành "gói hỏng".
                file.seek(SeekFrom::Start(at)).and_then(|_| file.read_exact(buf)).map_err(|e| e.downcast::<Error>().unwrap_or_else(bad))
            }
        }
    }
}

/// Lớp ngoài mã hoá AES-XTS, mỗi khối 64 KiB là một sector.
pub(super) struct Cipher {
    xts: Xts,
    /// Khối chứa dữ liệu nén, đứng đầu lớp ngoài; sau chúng là các khối có chữ ký.
    data: u64,
    /// Khối superblock để nguyên không mã hoá.
    plain: u64,
    /// Số sector của từng khối dữ liệu, theo bảng NAPS.
    pub sectors: Vec<u64>,
}

impl fmt::Debug for Cipher {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("Cipher")
    }
}

impl Cipher {
    const SIGNED: u64 = 0x8000_0000_0000;

    fn open(&self, block: u64, data: &mut [u8]) {
        if block == self.plain {
            return;
        }
        let known = usize::try_from(block).ok().and_then(|i| self.sectors.get(i)).copied().filter(|s| *s != u64::MAX);
        let sector = if block < self.data { known.unwrap_or(block) } else { block | Self::SIGNED };
        self.xts.decrypt(sector, data);
    }
}

#[derive(Debug)]
pub(super) struct Container {
    pub file: Disk,
    pub len: u64,
    /// Lớp PFS ngoài trong tệp gói.
    pub outer: u64,
    pub outer_size: u64,
    /// Vị trí superblock của lớp ngoài, tính từ đầu tệp gói.
    pub superblock_at: u64,
    pub superblock: Vec<u8>,
    pub cnt: u64,
    pub cnt_size: u64,
    pub header: Vec<u8>,
    pub fih: Vec<u8>,
    pub entries: Vec<Entry>,
    pub content_id: String,
    pub cipher: Option<Cipher>,
    /// Lý do không đọc được ảnh game: gói bán lẻ, gói chỉ có metadata, lớp ngoài mã hoá.
    pub blocked: Option<&'static str>,
}

impl Container {
    pub(super) fn open(file: Disk, passcode: &str) -> Result<Self> {
        let len = file.len()?;
        if len < BLOCK {
            return Err(Error::invalid("Đây không phải gói PS5 (tệp quá ngắn)."));
        }
        let mut fih = vec![0u8; usize::try_from(BLOCK).unwrap_or(0)];
        file.read_at(&mut fih, 0)?;
        let blocked = match (&fih[..4], fih[5]) {
            (b"\x7FFIH", 0) => None,
            (b"\x7FFIH", _) => Some("Gói bán lẻ đã ký của Sony: chỉ xem được thông tin, không có khoá để giải nén."),
            (b"\x7FCNT", _) if be32_at(&fih, 0x74) >= FIRST_PS5_CONTENT => {
                return Self::metadata(file, len, 0, Vec::new(), "Gói chỉ có metadata (CNT), không có ảnh game: chỉ trích được các tệp sce_sys.");
            }
            (b"\x7FCNT", _) => return Err(Error::invalid("Đây là gói PS4: mở ở mục PS4 PKG.")),
            _ => return Err(Error::invalid("Đây không phải gói PS5.")),
        };
        let (outer, outer_size, cnt) = (u64_at(&fih, 0x10), u64_at(&fih, 0x18), u64_at(&fih, 0x58));
        if outer.checked_add(outer_size) != Some(cnt) || cnt.checked_add(CNT_HEADER as u64).is_none_or(|end| end > len) || outer_size == 0 || !outer_size.is_multiple_of(BLOCK) {
            return Err(bad("các vùng không khớp cỡ tệp, có thể tải thiếu"));
        }
        if let Some(why) = blocked {
            return Self::metadata(file, len, cnt, fih, why);
        }
        let superblock_index = u64::from(u32_at(&fih, 0x90)) + u64_at(&fih, 0xA8).div_ceil(BLOCK);
        if superblock_index >= outer_size / BLOCK {
            return Err(bad("vị trí superblock nằm ngoài gói"));
        }
        let superblock_at = outer + superblock_index * BLOCK;
        let mut superblock = vec![0u8; usize::try_from(BLOCK).unwrap_or(0)];
        file.read_at(&mut superblock, superblock_at)?;
        if u64_at(&superblock, 8) != pfs::MAGIC || u16_at(&superblock, 0x1C) != 0x0D {
            return Err(bad("lớp PFS ngoài sai dạng"));
        }
        let data = u64::from(u32_at(&fih, 0x90));
        let container = Self { outer, outer_size, superblock_at, blocked: None, ..Self::metadata(file, len, cnt, fih, "")? };
        let cipher = if &superblock[0x370..0x380] == b"PPRPLAIN-NOAUTH!" {
            None
        } else {
            check_passcode(passcode)?;
            let key = passcode_key(|d| Sha3_256::digest(d).into(), &container.content_id, passcode, 1);
            let new = be64_at(&container.header, 0x408) & NEW_KEYS != 0;
            Some(Cipher { xts: pfs_cipher(&key, &superblock[0x370..0x380], new), data, plain: superblock_index, sectors: Vec::new() })
        };
        Ok(Self { superblock, cipher, ..container })
    }

    /// Bản rõ của một khối 64 KiB ở lớp ngoài.
    pub(super) fn plain_block<'a>(&self, block: u64, data: &'a [u8]) -> Cow<'a, [u8]> {
        let Some(cipher) = &self.cipher else { return Cow::Borrowed(data) };
        let mut data = data.to_vec();
        cipher.open(block, &mut data);
        Cow::Owned(data)
    }

    /// Đọc lớp ngoài, giải mã nếu cần. `at` tính từ đầu tệp gói.
    pub(super) fn read_outer(&self, out: &mut [u8], at: u64) -> Result<()> {
        let Some(cipher) = &self.cipher else { return self.file.read_at(out, at) };
        let end = at + out.len() as u64;
        let (first, last) = ((at - self.outer) / BLOCK, (end - self.outer).div_ceil(BLOCK));
        let mut buf = vec![0u8; usize::try_from((last - first) * BLOCK).unwrap_or(0)];
        self.file.read_at(&mut buf, self.outer + first * BLOCK)?;
        for (block, data) in (first..).zip(buf.chunks_mut(usize::try_from(BLOCK).unwrap_or(1))) {
            cipher.open(block, data);
        }
        let from = usize::try_from((at - self.outer) - first * BLOCK).unwrap_or(0);
        out.copy_from_slice(&buf[from..from + out.len()]);
        Ok(())
    }

    /// Phần CNT, có ở mọi gói và không cần khoá.
    fn metadata(file: Disk, len: u64, cnt: u64, fih: Vec<u8>, why: &'static str) -> Result<Self> {
        let mut header = vec![0u8; CNT_HEADER];
        file.read_at(&mut header, cnt)?;
        if &header[..4] != b"\x7FCNT" {
            return Err(bad("không thấy vùng CNT"));
        }
        let count = be32_at(&header, 0x10) as usize;
        let table = u64::from(be32_at(&header, 0x18));
        if count > 0x1_0000 || cnt + table + (count * ENTRY) as u64 > len {
            return Err(bad("bảng mục CNT nằm ngoài tệp"));
        }
        let mut raw = vec![0u8; count * ENTRY];
        file.read_at(&mut raw, cnt + table)?;
        let entries: Vec<_> =
            raw.as_chunks::<ENTRY>().0.iter().map(|raw| Entry { id: be32_at(raw, 0), raw: *raw, offset: u64::from(be32_at(raw, 16)), size: be32_at(raw, 20) }).collect();
        let body = be64_at(&header, 0x20).saturating_add(be64_at(&header, 0x28));
        let end = entries.iter().map(|e| e.offset + u64::from(e.size)).chain([body, table + raw.len() as u64]).max().unwrap_or(0).next_multiple_of(16);
        if cnt.checked_add(end).is_none_or(|end| end > len) {
            return Err(bad("vùng CNT dài hơn tệp, có thể tải thiếu"));
        }
        let id = &header[0x40..0x70];
        let content_id = String::from_utf8_lossy(&id[..id.iter().position(|b| *b == 0).unwrap_or(id.len())]).into_owned();
        Ok(Self {
            file,
            len,
            outer: 0,
            outer_size: 0,
            superblock_at: 0,
            superblock: Vec::new(),
            cnt,
            cnt_size: end,
            header,
            fih,
            entries,
            content_id,
            cipher: None,
            blocked: Some(why),
        })
    }

    pub(super) fn find(&self, id: u32) -> Option<&Entry> {
        self.entries.iter().find(|e| e.id == id)
    }

    fn stored(&self, entry: &Entry) -> Result<Vec<u8>> {
        let size = if entry.encrypted() { entry.size.next_multiple_of(16) } else { entry.size };
        let mut data = vec![0u8; size as usize];
        self.file.read_at(&mut data, self.cnt + entry.offset)?;
        Ok(data)
    }

    /// Nội dung một mục, đã giải mã nếu cần.
    pub(super) fn read(&self, entry: &Entry, passcode: &str) -> Result<Vec<u8>> {
        let mut data = self.stored(entry)?;
        if entry.encrypted() {
            check_passcode(passcode)?;
            let sha3 = self.entries.iter().any(|e| e.id == ENTRY_KEYS && e.size >= PUBLISHER_KEYS);
            let hash = |data: &[u8]| -> [u8; 32] { if sha3 { Sha3_256::digest(data).into() } else { Sha256::digest(data).into() } };
            let seed = passcode_key(hash, &self.content_id, passcode, key_index(&entry.raw));
            decrypt_entry(hash, &entry.raw, &seed, &mut data);
            data.truncate(entry.size as usize);
        }
        Ok(data)
    }

    /// Các mục CNT có mã băm không khớp bảng `.digests`.
    pub(super) fn bad_entries(&self, passcode: &str) -> Result<Vec<String>> {
        let table = self.find(DIGESTS).ok_or_else(|| bad("thiếu bảng mã băm CNT"))?;
        let table = self.read(table, passcode)?;
        if table.len() < self.entries.len() * 32 {
            return Err(bad("bảng mã băm CNT bị cụt"));
        }
        let mut wrong = Vec::new();
        for (entry, digest) in self.entries.iter().zip(table.as_chunks::<32>().0) {
            let ok = if entry.id == DIGESTS {
                *digest == [0; 32]
            } else {
                *digest == <[u8; 32]>::from(Sha3_256::digest(self.read(entry, passcode)?)) || *digest == <[u8; 32]>::from(Sha3_256::digest(self.stored(entry)?))
            };
            if !ok {
                wrong.push(entry_name(entry.id).unwrap_or_else(|| format!("mục {:#x}", entry.id)));
            }
        }
        Ok(wrong)
    }

    /// Mã băm chéo giữa FIH, superblock và CNT; trả về tên các mục sai.
    pub(super) fn bad_cross_digests(&self) -> Result<Vec<&'static str>> {
        let sha3 = |data: &[u8]| -> [u8; 32] { Sha3_256::digest(data).into() };
        let h = &self.header;
        let range = |offset: u64, size: u64| -> Result<Vec<u8>> {
            if offset.checked_add(size).is_none_or(|end| end > self.cnt_size) {
                return Err(bad("CNT trỏ ra ngoài vùng của nó"));
            }
            let mut data = vec![0u8; usize::try_from(size).unwrap_or(0)];
            self.file.read_at(&mut data, self.cnt + offset)?;
            Ok(data)
        };
        let mut covered = self.superblock[..0x5A0].to_vec();
        covered[0x380..0x3A0].fill(0);
        let descriptors = [0x510, 0x518].map(|at| range(u64::from(be32_at(h, at)), u64::from(be32_at(h, at + 4))).map(|d| sha3(&d)));
        let [image_key, mandatory] = descriptors;
        let rollup = range(be64_at(h, 0x20), u64::from(be32_at(h, 0x1C)))?;
        let game = super::game_digest(&self.superblock);
        let checks = [
            ("superblock", sha3(&covered)[..] == self.superblock[0x380..0x3A0]),
            ("mã băm game trong FIH", game[..] == self.fih[0x30..0x50]),
            ("mã băm game trong CNT", game[..] == h[0x440..0x460]),
            ("mã băm header FIH", sha3(&self.fih)[..] == h[0x460..0x480]),
            ("mã băm header CNT", sha3(&h[..0xFE0])[..] == h[0xFE0..0x1000]),
            ("hạt giống ảnh PFS", h[0x4A0..0x4B0] == self.superblock[0x370..0x380]),
            ("mã băm thân CNT", sha3(&rollup)[..] == h[0x100..0x120]),
            ("mã băm khoá ảnh", image_key?[..] == h[0x520..0x540]),
            ("mã băm phần bắt buộc", mandatory?[..] == h[0x540..0x560]),
        ];
        Ok(checks.into_iter().filter(|(_, ok)| !ok).map(|(name, _)| name).collect())
    }

    /// Vùng SI: ZIP đứng ngay sau CNT tới hết tệp. `None` khi tệp dừng ngay sau CNT: PS5 cắt bỏ vùng này lúc cài,
    /// nên mọi `app.pkg` lấy từ máy đều như vậy.
    pub(super) fn supplement(&self) -> Result<Option<Zip>> {
        let at = self.mounted_size();
        if self.len <= at {
            return Ok(None);
        }
        let mut data = vec![0u8; usize::try_from(self.len - at).map_err(|_| bad("vùng SI quá lớn"))?];
        self.file.read_at(&mut data, at)?;
        Zip::parse(data).map(Some)
    }

    pub(super) fn mounted_size(&self) -> u64 {
        self.cnt + self.cnt_size
    }
}

/// ZIP nằm gọn trong bộ nhớ, đủ cho vùng SI: không mã hoá, nén deflate hoặc để nguyên.
#[derive(Debug)]
pub(super) struct Zip {
    data: Vec<u8>,
    members: Vec<Member>,
}

#[derive(Debug)]
struct Member {
    name: String,
    method: u16,
    packed: usize,
    size: usize,
    at: usize,
}

impl Zip {
    fn parse(data: Vec<u8>) -> Result<Self> {
        let broken = || bad("vùng SI không phải ZIP hợp lệ");
        let end = data.windows(4).rposition(|w| w == b"PK\x05\x06").filter(|at| at + 22 <= data.len()).ok_or_else(broken)?;
        let mut at = u32_at(&data, end + 16) as usize;
        let mut members = Vec::new();
        for _ in 0..u16_at(&data, end + 10) {
            let head = data.get(at..at + 46).filter(|h| h.starts_with(b"PK\x01\x02")).ok_or_else(broken)?;
            let name_len = usize::from(u16_at(head, 28));
            let name = data.get(at + 46..at + 46 + name_len).ok_or_else(broken)?;
            members.push(Member {
                name: String::from_utf8_lossy(name).replace('\\', "/"),
                method: u16_at(head, 10),
                packed: u32_at(head, 20) as usize,
                size: u32_at(head, 24) as usize,
                at: u32_at(head, 42) as usize,
            });
            at += 46 + name_len + usize::from(u16_at(head, 30)) + usize::from(u16_at(head, 32));
        }
        Ok(Self { data, members })
    }

    pub(super) fn len(&self) -> usize {
        self.members.iter().filter(|m| !m.name.ends_with('/')).count()
    }

    pub(super) fn names(&self) -> impl Iterator<Item = &str> {
        self.members.iter().map(|m| m.name.as_str()).filter(|n| !n.ends_with('/'))
    }

    fn member(&self, suffix: &str) -> Option<&Member> {
        self.members
            .iter()
            .find(|m| m.name.len() >= suffix.len() && m.name.is_char_boundary(m.name.len() - suffix.len()) && m.name[m.name.len() - suffix.len()..].eq_ignore_ascii_case(suffix))
    }

    pub(super) fn read(&self, suffix: &str) -> Result<Option<Vec<u8>>> {
        let Some(m) = self.member(suffix) else { return Ok(None) };
        let broken = || bad(format!("{} trong vùng SI hỏng", m.name));
        let head = self.data.get(m.at..m.at + 30).filter(|h| h.starts_with(b"PK\x03\x04")).ok_or_else(broken)?;
        let start = m.at + 30 + usize::from(u16_at(head, 26)) + usize::from(u16_at(head, 28));
        let packed = self.data.get(start..start + m.packed).ok_or_else(broken)?;
        let mut out = Vec::with_capacity(m.size);
        match m.method {
            0 => out.extend_from_slice(packed),
            8 => {
                flate2::read::DeflateDecoder::new(packed).take(m.size as u64 + 1).read_to_end(&mut out).map_err(|_| broken())?;
            }
            _ => return Err(broken()),
        }
        if out.len() == m.size { Ok(Some(out)) } else { Err(broken()) }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn entry_names_cover_numbered_images() {
        assert_eq!(entry_name(0x1201).as_deref(), Some("icon0_00.png"));
        assert_eq!(entry_name(0x12DF).as_deref(), Some("pic1_30.dds"));
        assert_eq!(entry_name(0x10), None);
    }
}
