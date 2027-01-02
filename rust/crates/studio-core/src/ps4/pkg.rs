//! Đọc gói FPKG PS4. Mở được bằng passcode, hoặc bằng khoá chung của gói fake khi không biết passcode; gói bán lẻ thì không.

use std::{collections::HashSet, fs::File, path::Path};

use num_bigint::BigUint;
use sha2::{Digest as _, Sha256};

use super::sfo::Sfo;
pub use crate::package::unpack::{PackageFile, Report};
use crate::{
    Error, Result,
    bytes::{be32_at, be64_at, u16_at, u32_at, u64_at},
    fsutil::{open_read, read_exact_at},
    job::{JobCtx, Meter},
    package::{
        ReadAt, bad,
        crypto::{Hash, XTS_SECTOR, Xts, cbc_decrypt, check_passcode, decrypt_entry, key_index, passcode_key, pfs_cipher},
        pfs::{self, Pfs},
        unpack::{self, Contents, Place, Problems, each_piece},
    },
    pipeline::thread_count,
};

pub const DEFAULT_PASSCODE: &str = "00000000000000000000000000000000";
const HEADER: usize = 0x1000;
const ROW: usize = 32;
const MAX_ENTRY: u32 = 256 << 20;
/// Lớp PFS ngoài và khối nén PFSC đều chia theo cỡ này.
const BLOCK: u64 = 0x1_0000;
const MODE_ENCRYPTED: u16 = 4;
/// Gói đời mới băm thêm một lượt khi sinh khoá PFS.
const FLAG_NEW_KEYS: u64 = 0x2000_0000_0000_0000;

const DIGESTS: u32 = 0x1;
const ENTRY_KEYS: u32 = 0x10;
const IMAGE_KEY: u32 = 0x20;
const LICENSE: u32 = 0x400;
const GENERAL_DIGESTS: u32 = 0x80;
const PARAM_SFO: u32 = 0x1000;
const CHUNK_SHA: u32 = 0x1002;
/// Từ đây trở đi là tệp của `sce_sys`; trước đó là bảng nội bộ.
const FIRST_FILE: u32 = LICENSE;
/// Mục mã hoá bằng khoá này thì gói fake nào cũng mở được.
const SHARED_KEY: u32 = 3;

/// Khoá RSA của gói fake: (modulus, số mũ bí mật) cho khoá mục số 3, rồi cho khoá ảnh; cuối cùng là khoá AES của license debug.
pub(super) static FAKE_KEYS: &[u8; 1040] = include_bytes!("../../assets/ps4_fpkg_keys.bin");

fn sha256(data: &[u8]) -> Hash {
    Sha256::digest(data).into()
}

/// Giải RSA-2048 với đệm PKCS#1 v1.5. `pair`: 0 hoặc 1 trong [`FAKE_KEYS`].
fn rsa_open(pair: usize, sealed: &[u8]) -> Option<Vec<u8>> {
    let number = |i: usize| BigUint::from_bytes_be(&FAKE_KEYS[pair * 512 + i * 256..][..256]);
    let plain = BigUint::from_bytes_be(sealed).modpow(&number(1), &number(0)).to_bytes_be();
    // Số 0 đứng đầu đã mất khi đổi sang số nguyên.
    let body = plain.strip_prefix(&[2]).filter(|_| plain.len() == 255)?;
    Some(body[body.iter().position(|b| *b == 0)? + 1..].to_vec())
}

#[derive(Debug, Clone)]
struct Entry {
    id: u32,
    row: [u8; ROW],
}

impl Entry {
    fn at(&self) -> u64 {
        u64::from(be32_at(&self.row, 16))
    }

    fn size(&self) -> u32 {
        be32_at(&self.row, 20)
    }

    fn encrypted(&self) -> bool {
        be32_at(&self.row, 8) & 0x8000_0000 != 0
    }
}

pub(super) fn entry_name(id: u32) -> String {
    let name = match id {
        0x400 => "license.dat",
        0x401 => "license.info",
        0x402 => "nptitle.dat",
        0x403 => "npbind.dat",
        0x404 => "selfinfo.dat",
        0x406 => "imageinfo.dat",
        0x407 => "target-deltainfo.dat",
        0x408 => "origin-deltainfo.dat",
        0x409 => "psreserved.dat",
        PARAM_SFO => "param.sfo",
        0x1001 => "playgo-chunk.dat",
        CHUNK_SHA => "playgo-chunk.sha",
        0x1003 => "playgo-manifest.xml",
        0x1004 => "pronunciation.xml",
        0x1005 => "pronunciation.sig",
        0x1006 => "pic1.png",
        0x1007 => "pubtoolinfo.dat",
        0x1008 => "app/playgo-chunk.dat",
        0x1009 => "app/playgo-chunk.sha",
        0x100A => "app/playgo-manifest.xml",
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
        0x1201..=0x121F => return format!("icon0_{:02}.png", id - 0x1201),
        0x1241..=0x125F => return format!("pic1_{:02}.png", id - 0x1241),
        0x1261..=0x127F => return format!("changeinfo/changeinfo_{:02}.xml", id - 0x1261),
        0x1281..=0x129F => return format!("icon0_{:02}.dds", id - 0x1281),
        0x12C1..=0x12DF => return format!("pic1_{:02}.dds", id - 0x12C1),
        0x1400..=0x1463 => return format!("trophy/trophy{:02}.trp", id - 0x1400),
        0x1600..=0x1609 => return format!("keymap_rp/{:03}.png", id - 0x15FF),
        0x1610..=0x17FF if id & 15 < 10 => return format!("keymap_rp/{:02}/{:03}.png", (id - 0x1610) >> 4, (id & 15) + 1),
        _ => return format!("_unknown/meta_{id:08X}.bin"),
    };
    name.to_owned()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Content {
    /// Game hoặc update; `CATEGORY` trong param.sfo cho biết cái nào.
    Game,
    Dlc,
    /// DLC chỉ mở quyền, không có dữ liệu.
    LicenseOnly,
    Other(u32),
}

#[derive(Debug)]
pub struct Package {
    file: File,
    len: u64,
    header: Vec<u8>,
    entries: Vec<Entry>,
    content_id: String,
    pub sfo: Sfo,
    keys: Keys,
    image: Option<Compressed>,
    pub files: Vec<PackageFile>,
    pub dirs: Vec<String>,
}

#[derive(Debug, Default)]
struct Keys {
    /// Chỉ có khi passcode khớp.
    passcode: Option<String>,
    /// Khoá mục số 3, lấy từ gói fake.
    shared: Option<Vec<u8>>,
}

/// `pfs_image.dat`: ảnh trong, chia khối 64 KiB nén deflate (định dạng PFSC).
struct Compressed {
    xts: Option<Xts>,
    outer: (u64, u64),
    /// Các đoạn liền nhau trong lớp ngoài.
    extents: Vec<(u64, u64)>,
    /// Vị trí từng khối nén, thêm một mốc cuối.
    blocks: Vec<u64>,
    size: u64,
}

impl std::fmt::Debug for Compressed {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Compressed").field("blocks", &self.blocks.len()).field("size", &self.size).finish_non_exhaustive()
    }
}

/// Dữ liệu còn nén của một gói có sẵn, để bản update đối chiếu từng khối 64 KiB.
pub(super) struct Origin<'a> {
    file: &'a File,
    image: &'a Compressed,
    /// Hạt giống PFS của gói.
    pub seed: [u8; 16],
    /// Vị trí `pfs_image.dat` trong lớp PFS.
    pub start: u64,
}

impl<'a> Origin<'a> {
    /// Vị trí PFS trong gói.
    pub(super) fn pfs_start(&self) -> u64 {
        self.image.outer.0
    }

    /// Vị trí từng khối nén trong `pfs_image.dat`, thêm một mốc cuối.
    pub(super) fn blocks(&self) -> &'a [u64] {
        &self.image.blocks
    }

    pub(super) fn pfs_size(&self) -> u64 {
        self.image.outer.1
    }

    /// Đọc `pfs_image.dat` (còn nén), vị trí tính từ [`Self::start`].
    pub(super) fn packed(&self) -> impl ReadAt + use<'a> {
        Outer { file: self.file, range: self.image.outer, xts: self.image.xts.as_ref(), buf: Vec::new() }
    }

    /// Đọc ảnh đã giải nén.
    pub(super) fn plain(&self) -> Image<'a> {
        Image::new(self.file, self.image)
    }
}

/// Lớp PFS ngoài, giải mã từng sector.
struct Outer<'a> {
    file: &'a File,
    range: (u64, u64),
    xts: Option<&'a Xts>,
    buf: Vec<u8>,
}

impl ReadAt for Outer<'_> {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        const SECTOR: u64 = XTS_SECTOR as u64;
        let (start, size) = self.range;
        let end = at.checked_add(out.len() as u64).filter(|end| *end <= size).ok_or_else(|| bad("lớp ngoài trỏ ra ngoài gói"))?;
        let Some(xts) = self.xts else { return read_exact_at(self.file, out, start + at).map_err(bad) };
        let first = at / SECTOR;
        self.buf.resize(usize::try_from(end.next_multiple_of(SECTOR).min(size) - first * SECTOR).unwrap_or(0), 0);
        read_exact_at(self.file, &mut self.buf, start + first * SECTOR).map_err(bad)?;
        for (number, sector) in (first..).zip(self.buf.as_chunks_mut::<XTS_SECTOR>().0) {
            // Khối superblock để nguyên.
            if number >= BLOCK / SECTOR {
                xts.decrypt(number, sector);
            }
        }
        let skip = usize::try_from(at - first * SECTOR).unwrap_or(0);
        out.copy_from_slice(&self.buf[skip..skip + out.len()]);
        Ok(())
    }
}

/// Ảnh trong, giải nén từng khối khi cần.
pub(crate) struct Image<'a> {
    outer: Outer<'a>,
    from: &'a Compressed,
    inflate: flate2::Decompress,
    packed: Vec<u8>,
    plain: Vec<u8>,
}

impl<'a> Image<'a> {
    fn new(file: &'a File, from: &'a Compressed) -> Self {
        let outer = Outer { file, range: from.outer, xts: from.xts.as_ref(), buf: Vec::new() };
        Self { outer, from, inflate: flate2::Decompress::new(false), packed: Vec::new(), plain: Vec::new() }
    }
}

fn read_extents(source: &mut impl ReadAt, extents: &[(u64, u64)], mut at: u64, mut out: &mut [u8]) -> Result<()> {
    if out.is_empty() {
        return Ok(());
    }
    for (start, size) in extents {
        if at < *size {
            let (now, later) = out.split_at_mut(out.len().min(usize::try_from(size - at).unwrap_or(usize::MAX)));
            source.read_at(start + at, now)?;
            (out, at) = (later, 0);
        } else {
            at -= size;
        }
        if out.is_empty() {
            return Ok(());
        }
    }
    Err(bad("đọc quá cuối pfs_image.dat"))
}

fn inflate(decoder: &mut flate2::Decompress, packed: &[u8], out: &mut [u8]) -> Result<()> {
    let broken = || bad("khối nén không giải được");
    decoder.reset(false);
    // Hai byte đầu là header zlib.
    let done = decoder.decompress(packed.get(2..).ok_or_else(broken)?, out, flate2::FlushDecompress::Finish);
    if done.is_ok() && decoder.total_out() == out.len() as u64 { Ok(()) } else { Err(broken()) }
}

impl ReadAt for Image<'_> {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        let end = at.checked_add(out.len() as u64).filter(|end| *end <= self.from.size).ok_or_else(|| bad("đọc quá cuối ảnh trong"))?;
        if out.is_empty() {
            return Ok(());
        }
        let index = |v: u64| usize::try_from(v).unwrap_or(0);
        let marks = &self.from.blocks[index(at / BLOCK)..=index(end.div_ceil(BLOCK))];
        let size = |i: usize| marks[i + 1] - marks[i];
        let mut i = 0;
        while i + 1 < marks.len() {
            // Các khối có dữ liệu nằm sát nhau thì đọc một lần.
            let run = (i..marks.len() - 1).take_while(|k| size(*k) <= BLOCK).count();
            let base = marks[i];
            self.packed.resize(index(marks[i + run] - base), 0);
            read_extents(&mut self.outer, &self.from.extents, base, &mut self.packed)?;
            for k in i..(i + run.max(1)) {
                let start = (at / BLOCK + k as u64) * BLOCK;
                let (low, high) = (start.max(at), (start + BLOCK).min(end));
                let to = &mut out[index(low - at)..index(high - at)];
                if size(k) > BLOCK {
                    // Chỗ nhảy cóc trong bảng: khối toàn số 0, không lưu gì.
                    to.fill(0);
                    continue;
                }
                let packed = &self.packed[index(marks[k] - base)..index(marks[k + 1] - base)];
                let skip = index(low - start);
                if size(k) == BLOCK {
                    to.copy_from_slice(&packed[skip..skip + to.len()]);
                } else if to.len() == index(BLOCK) {
                    inflate(&mut self.inflate, packed, to)?;
                } else {
                    self.plain.resize(index(BLOCK), 0);
                    inflate(&mut self.inflate, packed, &mut self.plain)?;
                    to.copy_from_slice(&self.plain[skip..skip + to.len()]);
                }
            }
            i += run.max(1);
        }
        Ok(())
    }
}

impl Package {
    /// # Errors
    /// Như [`Self::open_with`].
    pub fn open(path: &Path) -> Result<Self> {
        Self::open_with(path, DEFAULT_PASSCODE)
    }

    /// # Errors
    /// Không phải gói PS4, tải thiếu, hỏng, hoặc không có khoá để mở.
    pub fn open_with(path: &Path, passcode: &str) -> Result<Self> {
        check_passcode(passcode)?;
        let file = open_read(path)?;
        let len = file.metadata().map_err(bad)?.len();
        let mut header = vec![0u8; HEADER];
        read_exact_at(&file, &mut header, 0).map_err(|_| Error::invalid("Đây không phải gói PS4 (tệp quá ngắn)."))?;
        if !header.starts_with(b"\x7FCNT") {
            return Err(Error::invalid(if header.starts_with(b"\x7FFIH") { "Đây là gói PS5, không phải PS4." } else { "Đây không phải gói PS4." }));
        }
        let (count, table) = (be32_at(&header, 0x10) as usize, u64::from(be32_at(&header, 0x18)));
        if count > 0x1_0000 || table + (count * ROW) as u64 > len {
            return Err(bad("bảng mục nằm ngoài tệp"));
        }
        let mut raw = vec![0u8; count * ROW];
        read_exact_at(&file, &mut raw, table).map_err(bad)?;
        let entries: Vec<_> = raw.as_chunks::<ROW>().0.iter().map(|row| Entry { id: be32_at(row, 0), row: *row }).collect();
        if let Some(e) = entries.iter().find(|e| e.size() > MAX_ENTRY || e.at() + u64::from(e.size().next_multiple_of(16)) > len) {
            return Err(bad(format!("mục {} nằm ngoài tệp, có thể tải thiếu", entry_name(e.id))));
        }
        let outer = (be64_at(&header, 0x410), be64_at(&header, 0x418));
        if outer.0.checked_add(outer.1).is_none_or(|end| end > len) {
            return Err(bad("tệp ngắn hơn cỡ ghi trong gói, có thể tải thiếu"));
        }
        let content_id = String::from_utf8_lossy(header[0x40..0x70].split(|b| *b == 0).next().unwrap_or_default()).into_owned();
        let mut package =
            Self { file, len, header, entries, content_id, sfo: Sfo { entries: Vec::new() }, keys: Keys::default(), image: None, files: Vec::new(), dirs: Vec::new() };
        package.sfo = Sfo::parse(&package.stored(package.find(PARAM_SFO)?)?)?;
        let image_keys = package.unlock(passcode)?;
        if outer.1 > 0 {
            package.image = Some(open_image(&package.file, outer, be64_at(&package.header, 0x408), &image_keys)?);
        }
        package.list()?;
        Ok(package)
    }

    /// Tìm khoá mở được gói; trả về các khoá có thể dùng cho lớp PFS.
    fn unlock(&mut self, passcode: &str) -> Result<Vec<Hash>> {
        let sealed = self.stored(self.find(ENTRY_KEYS)?)?;
        if sealed.len() < 0x800 {
            return Err(bad("bảng khoá bị cụt"));
        }
        let mut found = Vec::new();
        let first = passcode_key(sha256, &self.content_id, passcode, 0);
        let mut check = sha256(&first);
        check.iter_mut().zip(first).for_each(|(c, k)| *c ^= k);
        if check == sealed[32..64] {
            self.keys.passcode = Some(passcode.to_owned());
            found.push(passcode_key(sha256, &self.content_id, passcode, 1));
        }
        // Bảy mã băm 32 byte, rồi bảy khoá 256 byte.
        self.keys.shared = rsa_open(0, &sealed[32 * 8 + 256 * SHARED_KEY as usize..][..256]);
        if let (Some(shared), Ok(entry)) = (&self.keys.shared, self.find(IMAGE_KEY)) {
            let mut key = self.stored(entry)?;
            decrypt_entry(sha256, &entry.row, shared, &mut key);
            if let Some(key) = rsa_open(1, &key).and_then(|k| k.try_into().ok()).filter(|k| !found.contains(k)) {
                found.push(key);
            }
        }
        Ok(found)
    }

    fn find(&self, id: u32) -> Result<&Entry> {
        self.entries.iter().find(|e| e.id == id).ok_or_else(|| bad(format!("thiếu mục {}", entry_name(id))))
    }

    fn stored(&self, entry: &Entry) -> Result<Vec<u8>> {
        let size = if entry.encrypted() { entry.size().next_multiple_of(16) } else { entry.size() };
        let mut data = vec![0u8; size as usize];
        read_exact_at(&self.file, &mut data, entry.at()).map_err(bad)?;
        Ok(data)
    }

    fn entry_key(&self, entry: &Entry) -> Option<Vec<u8>> {
        let index = key_index(&entry.row);
        let passcode = self.keys.passcode.as_deref().map(|p| passcode_key(sha256, &self.content_id, p, index).to_vec());
        passcode.or_else(|| self.keys.shared.clone().filter(|_| index == SHARED_KEY))
    }

    fn list(&mut self) -> Result<()> {
        // Mục mã hoá bằng khoá riêng của Sony thì không đọc được và cũng không cần khi đóng lại.
        let entries = self.entries.iter().filter(|e| e.id >= FIRST_FILE && (!e.encrypted() || self.entry_key(e).is_some()));
        self.files = entries.map(|e| PackageFile { path: format!("sce_sys/{}", entry_name(e.id)), size: u64::from(e.size()), place: Place::Entry(e.id) }).collect();
        let known: HashSet<String> = self.files.iter().map(|f| f.path.clone()).collect();
        if let Some(image) = &self.image {
            let mut inner = Pfs::open(Image::new(&self.file, image), 0)?;
            for node in inner.tree()? {
                if node.dir {
                    self.dirs.push(node.path);
                } else if !known.contains(&node.path) {
                    self.files.push(PackageFile { size: node.size, place: Place::Image(inner.start(&node)?), path: node.path });
                }
            }
        }
        self.files.sort_by(|a, b| a.path.cmp(&b.path));
        Ok(())
    }

    #[must_use]
    pub fn content_id(&self) -> &str {
        &self.content_id
    }

    #[must_use]
    pub fn content(&self) -> Content {
        match be32_at(&self.header, 0x74) {
            0x1A | 0x1E => Content::Game,
            0x1B => Content::Dlc,
            0x1C => Content::LicenseOnly,
            other => Content::Other(other),
        }
    }

    #[must_use]
    pub fn size(&self) -> u64 {
        self.len
    }

    #[must_use]
    pub fn unpacked_size(&self) -> u64 {
        self.files.iter().map(|f| f.size).sum()
    }

    /// Passcode đã cho đúng là của gói này (không phải mở nhờ khoá chung).
    #[must_use]
    pub fn passcode_matches(&self) -> bool {
        self.keys.passcode.is_some()
    }

    #[must_use]
    pub fn find_file(&self, path: &str) -> Option<&PackageFile> {
        self.files.iter().find(|f| f.path.eq_ignore_ascii_case(path))
    }

    /// Đọc trọn một tệp nhỏ vào bộ nhớ.
    ///
    /// # Errors
    /// Dữ liệu trong gói hỏng.
    pub fn read(&self, file: &PackageFile) -> Result<Vec<u8>> {
        unpack::read(self, file)
    }

    /// Phần đầu của một tệp, nhiều nhất `limit` byte, để xem trước.
    ///
    /// # Errors
    /// Dữ liệu trong gói hỏng.
    pub fn read_start(&self, file: &PackageFile, limit: usize) -> Result<Vec<u8>> {
        unpack::read_start(self, file, limit)
    }

    /// Mã băm nội dung và mã băm game: bản update chép lại của base.
    pub(super) fn origin_digests(&self) -> Result<(Hash, Hash)> {
        let table = self.stored(self.find(GENERAL_DIGESTS)?)?;
        let at = |i: usize| table.get(32 * i..).and_then(|d| d.first_chunk()).copied().ok_or_else(|| bad("bảng mã băm bị cụt"));
        Ok((at(1)?, at(2)?))
    }

    pub(super) fn origin(&self) -> Result<Origin<'_>> {
        let image = self.image.as_ref().ok_or_else(|| bad("gói không có dữ liệu"))?;
        let [(start, _)] = image.extents[..] else { return Err(bad("pfs_image.dat không nằm liền nhau")) };
        let mut seed = [0; 16];
        read_exact_at(&self.file, &mut seed, image.outer.0 + 0x370).map_err(bad)?;
        Ok(Origin { file: &self.file, image, seed, start })
    }

    /// Khoá quyền của DLC, dạng 32 ký tự hex: cần để đóng lại đúng DLC này.
    #[must_use]
    pub fn entitlement_key(&self) -> Option<String> {
        self.find_file("sce_sys/license.dat").and_then(|f| self.read(f).ok()).and_then(|raw| license_key(&raw, &self.content_id))
    }

    /// Xả các tệp mà `wanted` chọn vào `out`, giữ cấu trúc thư mục. Trả về số tệp và số byte.
    ///
    /// # Errors
    /// Dữ liệu hỏng, hết chỗ, không ghi được, hoặc bị huỷ. Tệp đang ghi dở bị xoá.
    pub fn extract(&self, out: &Path, threads: usize, wanted: impl Fn(&str) -> bool, ctx: JobCtx) -> Result<(usize, u64)> {
        unpack::extract(self, &self.files, &self.dirs, out, threads, wanted, ctx)
    }

    /// Kiểm tra gói. `full`: đọc cả tệp, đối chiếu mã băm từng khối 64 KiB và giải nén thử mọi khối.
    ///
    /// # Errors
    /// Lỗi đọc đĩa hoặc bị huỷ; nội dung sai thì nằm trong [`Report::failed`].
    pub fn verify(&self, full: bool, threads: usize, ctx: JobCtx) -> Result<Report> {
        let mut report = Report::default();
        report.passed.push(format!("Cấu trúc gói và danh sách {} tệp đọc được.", self.files.len()));
        let range = |at: u64, size: u64| -> Result<Vec<u8>> {
            let mut data = vec![0u8; usize::try_from(size.min(self.len)).unwrap_or(0)];
            read_exact_at(&self.file, &mut data, at).map_err(bad)?;
            Ok(data)
        };
        let table = self.stored(self.find(DIGESTS)?)?;
        let mut wrong = Vec::new();
        for (i, entry) in self.entries.iter().enumerate().filter(|(_, e)| e.id != DIGESTS) {
            if table.get(i * 32..i * 32 + 32) != Some(&sha256(&self.stored(entry)?)) {
                wrong.push(format!("Sai mã băm mục {}.", entry_name(entry.id)));
            }
        }
        report.add(format!("Mã băm của {} mục đúng.", self.entries.len()), &wrong);

        let h = &self.header;
        let mut wrong = Vec::new();
        if sha256(&table) != h[0x140..0x160] {
            wrong.push("Sai mã băm của bảng mã băm.");
        }
        if sha256(&range(be64_at(h, 0x20), be64_at(h, 0x28))?) != h[0x160..0x180] {
            wrong.push("Sai mã băm phần thân.");
        }
        let (start, size) = (be64_at(h, 0x410), be64_at(h, 0x418));
        if size > 0 && sha256(&range(start, BLOCK)?) != h[0x460..0x480] {
            wrong.push("Sai mã băm superblock PFS.");
        }
        report.add("Mã băm trong header đúng.".to_owned(), &wrong);
        let (true, Some(image)) = (full, &self.image) else { return Ok(report) };

        let threads = thread_count(threads);
        let meter = Meter::new(ctx, size + image.size);
        let wrong = Problems::default();
        if let Ok(entry) = self.find(CHUNK_SHA) {
            // Bốn byte đầu của SHA-256, một mục cho mỗi khối tính từ đầu tệp gói.
            let table = self.stored(entry)?;
            each_piece(size, threads, ctx.cancel, Vec::new, |buf: &mut Vec<u8>, at, len| {
                buf.resize(usize::try_from(len).unwrap_or(0), 0);
                read_exact_at(&self.file, buf, start + at).map_err(bad)?;
                for (i, block) in ((start + at) / BLOCK..).zip(buf.chunks(1 << 16)) {
                    let slot = usize::try_from(i).unwrap_or(0) * 4;
                    if table.get(slot..slot + 4) != Some(&sha256(block)[..4]) {
                        wrong.note(|| format!("Khối {i} sai mã băm."));
                    }
                }
                meter.add(len, || "Đối chiếu mã băm từng khối".to_owned());
                Ok(())
            })?;
            report.add(format!("{} khối 64 KiB khớp playgo-chunk.sha.", size.div_ceil(BLOCK)), &wrong.take());
        }
        each_piece(
            image.size,
            threads,
            ctx.cancel,
            || (Image::new(&self.file, image), Vec::new()),
            |(source, buf), at, len| {
                buf.resize(usize::try_from(len).unwrap_or(0), 0);
                if let Err(e) = source.read_at(at, buf) {
                    wrong.note(|| e.to_string());
                }
                meter.add(len, || "Giải nén thử".to_owned());
                Ok(())
            },
        )?;
        report.add(format!("{} khối nén giải ra được.", image.blocks.len() - 1), &wrong.take());
        meter.finish();
        Ok(report)
    }
}

impl Contents for Package {
    type Image<'a> = Option<Image<'a>>;

    fn image(&self) -> Self::Image<'_> {
        self.image.as_ref().map(|image| Image::new(&self.file, image))
    }

    fn entry(&self, id: u32) -> Result<Vec<u8>> {
        let entry = self.find(id)?;
        let mut data = self.stored(entry)?;
        if entry.encrypted() {
            let key = self.entry_key(entry).ok_or_else(|| Error::invalid(format!("Không có khoá mở {}.", entry_name(id))))?;
            decrypt_entry(sha256, &entry.row, &key, &mut data);
            data.truncate(entry.size() as usize);
        }
        Ok(data)
    }

    fn boundary(&self, at: u64) -> u64 {
        at - at % BLOCK
    }
}

impl<R: ReadAt> ReadAt for Option<R> {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        self.as_mut().ok_or_else(|| bad("gói không có dữ liệu"))?.read_at(at, out)
    }
}

fn open_image(file: &File, outer: (u64, u64), flags: u64, keys: &[Hash]) -> Result<Compressed> {
    let mut head = [0u8; 0x400];
    read_exact_at(file, &mut head, outer.0).map_err(bad)?;
    if u64_at(&head, 8) != pfs::MAGIC {
        return Err(bad("không thấy lớp PFS"));
    }
    if u16_at(&head, 0x1C) & MODE_ENCRYPTED == 0 {
        return try_image(file, outer, None);
    }
    if keys.is_empty() {
        return Err(Error::invalid("Không có khoá mở gói này: nhập đúng passcode. Gói bán lẻ của Sony thì không mở được."));
    }
    let seed = &head[0x370..0x380];
    let mut last = None;
    // Vài công cụ cũ ghi cờ một đằng, sinh khoá một nẻo.
    for new in [flags & FLAG_NEW_KEYS != 0, flags & FLAG_NEW_KEYS == 0] {
        for key in keys {
            match try_image(file, outer, Some(pfs_cipher(key, seed, new))) {
                Ok(image) => return Ok(image),
                Err(e) => last = last.or(Some(e)),
            }
        }
    }
    Err(last.unwrap_or(Error::Internal("không có khoá")))
}

fn try_image(file: &File, range: (u64, u64), xts: Option<Xts>) -> Result<Compressed> {
    let mut outer = Pfs::open(Outer { file, range, xts: xts.as_ref(), buf: Vec::new() }, 0)?;
    let node = outer.tree()?.into_iter().find(|n| n.path == "pfs_image.dat").ok_or_else(|| bad("thiếu pfs_image.dat"))?;
    let extents = outer.extents(&node)?;
    let mut head = [0u8; 0x30];
    read_extents(&mut outer.source, &extents, 0, &mut head)?;
    let (block, table, size) = (u64_at(&head, 0x10), u64_at(&head, 0x18), u64_at(&head, 0x28));
    if !head.starts_with(b"PFSC") || block != BLOCK || u64::from(u32_at(&head, 0xC)) != BLOCK || !size.is_multiple_of(BLOCK) || size / BLOCK * 8 > node.size {
        return Err(bad("pfs_image.dat không phải dạng nén PFSC đã biết"));
    }
    let mut raw = vec![0u8; usize::try_from((size / BLOCK + 1) * 8).unwrap_or(0)];
    read_extents(&mut outer.source, &extents, table, &mut raw)?;
    let blocks: Vec<_> = raw.as_chunks::<8>().0.iter().map(|b| u64::from_le_bytes(*b)).collect();
    if blocks.windows(2).any(|p| p[1] < p[0]) || blocks.last().is_none_or(|end| *end > node.size) {
        return Err(bad("bảng khối nén sai"));
    }
    drop(outer);
    Ok(Compressed { xts, outer: range, extents, blocks, size })
}

/// Khoá quyền trong `license.dat` debug; `None` khi là license khác hoặc của gói khác.
pub(crate) fn license_key(raw: &[u8], content_id: &str) -> Option<String> {
    const DEBUG: [[u8; 2]; 2] = [[2, 0], [2, 1]];
    let own = raw.get(0x20..0x50)?.starts_with(content_id.as_bytes());
    if !raw.starts_with(b"RIF\0") || !own || !DEBUG.iter().any(|t| raw[0x50..0x52] == *t) {
        return None;
    }
    let mut secret = raw.get(0x270..0x300)?.to_vec();
    cbc_decrypt(&FAKE_KEYS[1024..], &raw[0x260..0x270], &mut secret);
    Some(crate::text::hex_lower(&secret[0x70..0x80]))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbered_entries_have_names() {
        for (id, name) in
            [(0x1201, "icon0_00.png"), (0x1463, "trophy/trophy99.trp"), (0x1609, "keymap_rp/010.png"), (0x1623, "keymap_rp/01/004.png"), (0x161A, "_unknown/meta_0000161A.bin")]
        {
            assert_eq!(entry_name(id), name);
        }
    }

    #[test]
    fn shared_key_opens_what_it_sealed() {
        let modulus = BigUint::from_bytes_be(&FAKE_KEYS[..256]);
        let mut padded = vec![0xAAu8; 256];
        (padded[0], padded[1], padded[223]) = (0, 2, 0);
        padded[224..].fill(7);
        let sealed = BigUint::from_bytes_be(&padded).modpow(&65537u32.into(), &modulus).to_bytes_be();
        assert_eq!(rsa_open(0, &sealed).expect("mở"), [7; 32]);
        assert!(rsa_open(1, &sealed).is_none());
    }
}
