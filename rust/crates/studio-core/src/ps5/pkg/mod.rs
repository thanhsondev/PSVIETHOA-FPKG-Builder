//! Đọc gói FPKG PS5: xem danh sách, xả tệp, kiểm tra. Lớp ngoài để nguyên (PLAINTEXT_NOAUTH, kiểu SDK đóng ra) hoặc mã hoá
//! AES-XTS bằng passcode (kiểu Native). Gói bán lẻ và gói chỉ có metadata thì chỉ đọc được phần `sce_sys`.

mod container;
mod kraken;
mod layers;
mod naps;

use std::{collections::HashSet, path::Path, sync::Mutex};

use sha3::{Digest as _, Sha3_256};

pub use self::layers::Areas;
use self::layers::OuterFile;
use self::{
    container::{BLOCK, Container, Disk, IMAGE_DIGESTS, PARAM_JSON},
    naps::{Decoder, Layout},
};
pub use crate::package::unpack::{PackageFile, Report};
use crate::{
    Error, Result,
    bytes::u32_at,
    fsutil::open_read,
    job::{CancelToken, JobCtx, Meter},
    net::{ftp::Server, remote_file::RemoteFile},
    package::{
        ReadAt, bad,
        pfs::{self, Node, Pfs},
        unpack::{self, Contents, Place, Problems, each_piece},
    },
    pipeline::thread_count,
};

pub const DEFAULT_PASSCODE: &str = "00000000000000000000000000000000";
const INNER_SUPERBLOCK: u64 = 0x40_0000;

pub(super) fn game_digest(superblock: &[u8]) -> [u8; 32] {
    Sha3_256::digest(superblock).into()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Content {
    Game,
    Dlc,
    Other(u32),
}

#[derive(Debug)]
pub struct Package {
    container: Container,
    layout: Layout,
    outer: Vec<OuterFile>,
    blocked: Option<&'static str>,
    pub files: Vec<PackageFile>,
    pub dirs: Vec<String>,
    passcode: String,
}

/// Lớp PFS ngoài, đọc thẳng từ tệp gói.
struct Outer<'a>(&'a Container);

impl ReadAt for Outer<'_> {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        if at.checked_add(out.len() as u64).is_none_or(|end| end > self.0.outer_size) {
            return Err(bad("lớp ngoài trỏ ra ngoài gói"));
        }
        self.0.read_outer(out, self.0.outer + at)
    }
}

/// Ảnh trong, giải nén từng đoạn khi cần.
pub(crate) struct Image<'a> {
    from: &'a Container,
    extents: &'a [(u64, u64)],
    layout: &'a Layout,
    decoder: Decoder,
    packed: Vec<u8>,
    plain: Vec<u8>,
}

impl<'a> Image<'a> {
    fn new(from: &'a Container, extents: &'a [(u64, u64)], layout: &'a Layout) -> Self {
        Self { from, extents, layout, decoder: Decoder::default(), packed: Vec::new(), plain: Vec::new() }
    }

    fn load(&mut self, mut at: u64, len: usize) -> Result<()> {
        self.packed.resize(len, 0);
        let mut rest = &mut self.packed[..];
        for (start, size) in self.extents {
            if at < *size {
                let (now, later) = rest.split_at_mut(rest.len().min(usize::try_from(size - at).unwrap_or(usize::MAX)));
                self.from.read_outer(now, start + at)?;
                (rest, at) = (later, 0);
                if rest.is_empty() {
                    return Ok(());
                }
            } else {
                at -= size;
            }
        }
        Err(bad("khối nén nằm ngoài pfs_image.dat"))
    }
}

impl ReadAt for Image<'_> {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        let end = at.checked_add(out.len() as u64).filter(|end| *end <= self.layout.size).ok_or_else(|| bad("đọc quá cuối ảnh trong"))?;
        let layout = self.layout;
        let mut spans = &layout.spans[layout.covering(at, end - at)];
        let mut filled = at;
        while !spans.is_empty() {
            // Các khối nằm sát nhau thì đọc một lần.
            let run = 1 + spans.windows(2).take_while(|p| p[1].packed == p[0].packed + u64::from(p[0].packed_len)).count();
            let (now, later) = spans.split_at(run);
            spans = later;
            self.load(now[0].packed, now.iter().map(|s| s.packed_len as usize).sum())?;
            let mut from = 0;
            for span in now {
                let packed = &self.packed[from..from + span.packed_len as usize];
                from += packed.len();
                let (start, stop) = (span.plain, span.plain + u64::from(span.plain_len));
                let place = |v: u64| usize::try_from(v - at).unwrap_or(0);
                if start > filled {
                    out[place(filled)..place(start.min(end))].fill(0);
                }
                if start >= at && stop <= end {
                    self.decoder.decode(layout, span, packed, &mut out[place(start)..place(stop)])?;
                } else {
                    self.plain.resize(span.plain_len as usize, 0);
                    self.decoder.decode(layout, span, packed, &mut self.plain)?;
                    let (low, high) = (start.max(at), stop.min(end));
                    let inner = |v: u64| usize::try_from(v - start).unwrap_or(0);
                    out[place(low)..place(high)].copy_from_slice(&self.plain[inner(low)..inner(high)]);
                }
                filled = stop.min(end);
            }
        }
        out[usize::try_from(filled - at).unwrap_or(0)..].fill(0);
        Ok(())
    }
}

impl Package {
    /// # Errors
    /// Không phải gói PS5, gói bán lẻ, gói mã hoá, hoặc tệp hỏng.
    pub fn open(path: &Path) -> Result<Self> {
        Self::open_with(path, DEFAULT_PASSCODE)
    }

    /// # Errors
    /// Như [`Self::open`].
    pub fn open_with(path: &Path, passcode: &str) -> Result<Self> {
        Self::from_disk(Disk::Local(open_read(path)?), passcode)
    }

    /// Gói đang nằm trên PS5. Chỉ tải những phần cần đọc, không ghi gì lên máy.
    ///
    /// # Errors
    /// Như [`Self::open`], hoặc mất kết nối.
    pub fn open_remote(server: Server, path: &str, passcode: &str, cancel: &CancelToken) -> Result<Self> {
        Self::from_disk(Disk::Console(Box::new(Mutex::new(RemoteFile::open(server, path, cancel)?))), passcode)
    }

    fn from_disk(disk: Disk, passcode: &str) -> Result<Self> {
        let container = Container::open(disk, passcode)?;
        let blocked = container.blocked;
        let mut package = Self { container, layout: Layout::default(), outer: Vec::new(), blocked, files: Vec::new(), dirs: Vec::new(), passcode: passcode.to_owned() };
        if blocked.is_none() {
            match package.load() {
                Ok(()) => return Ok(package),
                // Khoá sai chỉ giải ra rác, nên gói mã hoá mà đọc hỏng gần như luôn là do passcode.
                Err(Error::Corrupt(_)) if package.container.cipher.is_some() => {}
                Err(e) => return Err(e),
            }
            package.outer.clear();
            package.blocked = Some("Gói này mã hoá lớp ngoài và passcode chưa đúng: nhập đúng passcode ở bước 2 để giải nén. Hiện chỉ xem được thông tin và các tệp sce_sys.");
        }
        package.files = metadata_files(&package.container);
        Ok(package)
    }

    /// Đọc lớp ngoài, bảng nén, rồi cây thư mục của ảnh trong.
    fn load(&mut self) -> Result<()> {
        let c = &self.container;
        let mut outer = Pfs::open(Outer(c), c.superblock_at - c.outer)?;
        for node in outer.tree()?.iter().filter(|n| !n.dir) {
            let mut left = node.size;
            let mut extents = outer.extents(node)?;
            for (start, len) in &mut extents {
                *start += c.outer;
                *len = left.min(*len);
                left -= *len;
            }
            self.outer.push(OuterFile { path: node.path.clone(), size: node.size, extents });
        }
        let mut table = Vec::new();
        for (start, len) in &self.outer_file("naps_pkg_layout.dat")?.extents {
            let from = table.len();
            table.resize(from + usize::try_from(*len).unwrap_or(0), 0);
            self.container.read_outer(&mut table[from..], *start)?;
        }
        self.layout = Layout::parse(&table)?;
        let image = self.outer_file("pfs_image.dat")?.extents.clone();
        if let Some(cipher) = &mut self.container.cipher {
            cipher.sectors = sectors(&self.layout, &image, self.container.outer, self.container.outer_size / BLOCK)?;
        }
        let mut source = self.image();
        let superblock = inner_superblock(&mut source)?;
        let mut inner = Pfs::open(source, superblock)?;
        let nodes = inner.tree()?;
        (self.files, self.dirs) = list(&self.container, &nodes, &inner)?;
        Ok(())
    }

    #[must_use]
    pub fn content_id(&self) -> &str {
        &self.container.content_id
    }

    #[must_use]
    pub fn content(&self) -> Content {
        match crate::bytes::be32_at(&self.container.header, 0x74) {
            0x20 => Content::Game,
            0x21 => Content::Dlc,
            other => Content::Other(other),
        }
    }

    #[must_use]
    pub fn size(&self) -> u64 {
        self.container.len
    }

    #[must_use]
    pub fn unpacked_size(&self) -> u64 {
        self.files.iter().map(|f| f.size).sum()
    }

    /// `param.json` của gói.
    ///
    /// # Errors
    /// Gói không có tệp này.
    pub fn param(&self) -> Result<Vec<u8>> {
        self.container.read(self.container.find(PARAM_JSON).ok_or_else(|| bad("thiếu param.json"))?, &self.passcode)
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

    /// Xả các tệp mà `wanted` chọn vào `out`, giữ cấu trúc thư mục. Trả về số tệp và số byte.
    ///
    /// # Errors
    /// Dữ liệu hỏng, hết chỗ, không ghi được, hoặc bị huỷ. Tệp đang ghi dở bị xoá.
    pub fn extract(&self, out: &Path, threads: usize, wanted: impl Fn(&str) -> bool, ctx: JobCtx) -> Result<(usize, u64)> {
        // Qua mạng chỉ có một kết nối: nhiều luồng chỉ làm nó nhảy qua nhảy lại.
        let threads = if self.container.file.is_remote() { 1 } else { threads };
        unpack::extract(self, &self.files, &self.dirs, out, threads, wanted, ctx)
    }

    /// Kiểm tra gói. `full`: đọc cả tệp, đối chiếu mã băm từng khối 64 KiB và giải nén thử mọi khối.
    ///
    /// # Errors
    /// Lỗi đọc đĩa hoặc bị huỷ; nội dung sai thì nằm trong [`Report::failed`].
    pub fn verify(&self, full: bool, threads: usize, ctx: JobCtx) -> Result<Report> {
        self.readable()?;
        let c = &self.container;
        let mut report = Report::default();
        report.passed.push(format!("Cấu trúc gói và danh sách {} tệp đọc được.", self.files.len()));
        report.add("Mã băm chéo giữa FIH, CNT và PFS đúng.".to_owned(), &c.bad_cross_digests()?.iter().map(|n| format!("Sai {n}.")).collect::<Vec<_>>());
        report.add(format!("Mã băm của {} mục CNT đúng.", c.entries.len()), &c.bad_entries(&self.passcode)?.iter().map(|n| format!("Sai mã băm mục {n}.")).collect::<Vec<_>>());
        let si = c.supplement()?;
        report.passed.push(match &si {
            Some(si) => format!("Vùng bổ sung SI đọc được ({} tệp).", si.len()),
            None => "Gói lấy từ máy đã cài: PS5 bỏ vùng SI lúc cài, nên không có CRC32C để đối chiếu.".to_owned(),
        });
        if !full {
            return Ok(report);
        }

        let threads = thread_count(threads);
        let digests = c.read(c.find(IMAGE_DIGESTS).ok_or_else(|| bad("thiếu imagedigs.dat"))?, &self.passcode)?;
        let crcs = si.as_ref().map(|si| si.read("/playgo-chunk.crc")).transpose()?.flatten();
        let mounted = c.mounted_size();
        let meter = Meter::new(ctx, mounted + self.layout.size);
        let wrong = Problems::default();
        let blocks = mounted.div_ceil(BLOCK);
        if digests.len() as u64 != c.outer_size / BLOCK * 32 {
            wrong.note(|| "imagedigs.dat sai cỡ".to_owned());
        } else if crcs.as_ref().is_some_and(|t| t.len() as u64 != blocks * 4) {
            wrong.note(|| "playgo-chunk.crc sai cỡ".to_owned());
        } else {
            let check = |i: u64, block: &[u8]| {
                let index = usize::try_from(i).unwrap_or(0);
                if let Some(table) = &crcs
                    && u32_at(table, index * 4) != crc32c::crc32c(block)
                {
                    wrong.note(|| format!("Khối {i} sai CRC32C."));
                }
                if let Some(outer) = (i * BLOCK).checked_sub(c.outer).filter(|at| *at < c.outer_size) {
                    let at = usize::try_from(outer / BLOCK).unwrap_or(0) * 32;
                    // Gói mã hoá băm bản rõ, còn CRC32C ở trên tính trên byte trong tệp.
                    let mut digest: [u8; 32] = Sha3_256::digest(c.plain_block(outer / BLOCK, block)).into();
                    digest.reverse();
                    if digest[..] != digests[at..at + 32] {
                        wrong.note(|| format!("Khối {i} sai mã băm SHA3."));
                    }
                }
            };
            each_piece(mounted, threads, ctx.cancel, Vec::new, |buf: &mut Vec<u8>, at, len| {
                buf.resize(usize::try_from(len).unwrap_or(0), 0);
                c.file.read_at(buf, at)?;
                for (i, block) in (at / BLOCK..).zip(buf.chunks(usize::try_from(BLOCK).unwrap_or(1))) {
                    check(i, block);
                }
                meter.add(len, || "Đối chiếu mã băm từng khối".to_owned());
                Ok(())
            })?;
        }
        let hashes = if crcs.is_some() { "SHA3 và CRC32C" } else { "SHA3" };
        report.add(format!("{blocks} khối 64 KiB khớp {hashes}."), &wrong.take());

        each_piece(
            self.layout.size,
            threads,
            ctx.cancel,
            || (self.image(), Vec::new()),
            |(image, buf), at, len| {
                buf.resize(usize::try_from(len).unwrap_or(0), 0);
                if let Err(e) = image.read_at(at, buf) {
                    wrong.note(|| e.to_string());
                }
                meter.add(len, || "Giải nén thử".to_owned());
                Ok(())
            },
        )?;
        report.add(format!("{} khối nén giải ra được.", self.layout.spans.len()), &wrong.take());
        meter.finish();
        Ok(report)
    }
}

impl Contents for Package {
    type Image<'a> = Image<'a>;

    fn image(&self) -> Image<'_> {
        let extents = self.outer_file("pfs_image.dat").map_or(&[][..], |f| &f.extents);
        Image::new(&self.container, extents, &self.layout)
    }

    fn entry(&self, id: u32) -> Result<Vec<u8>> {
        self.container.read(self.container.find(id).ok_or_else(|| bad("mục CNT biến mất"))?, &self.passcode)
    }

    fn boundary(&self, at: u64) -> u64 {
        let spans = &self.layout.spans;
        spans[..self.layout.covering(at, 1).start.min(spans.len())].last().map_or(at, |s| (s.plain + u64::from(s.plain_len)).min(at))
    }
}

/// Số sector AES-XTS của từng khối 64 KiB trong lớp ngoài mà bảng NAPS nhắc tới; `u64::MAX` là không nhắc.
fn sectors(layout: &Layout, image: &[(u64, u64)], outer: u64, blocks: u64) -> Result<Vec<u64>> {
    let physical: Vec<u64> = image.iter().flat_map(|(start, len)| (0..len.div_ceil(BLOCK)).map(move |i| (start - outer) / BLOCK + i)).collect();
    let mut out = vec![u64::MAX; usize::try_from(blocks).unwrap_or(0)];
    for span in &layout.spans {
        let first = span.packed / BLOCK;
        for (i, logical) in (first..(span.packed + u64::from(span.packed_len)).div_ceil(BLOCK)).enumerate() {
            let block = usize::try_from(logical).ok().and_then(|l| physical.get(l)).and_then(|b| out.get_mut(usize::try_from(*b).unwrap_or(usize::MAX)));
            *block.ok_or_else(|| bad("bảng NAPS trỏ ra ngoài pfs_image.dat"))? = u64::from(span.sector) + i as u64;
        }
    }
    Ok(out)
}

/// SDK đặt superblock của ảnh trong ở 4 MiB; công cụ khác để ở đầu một trong các vùng của bảng NAPS.
fn inner_superblock(source: &mut Image) -> Result<u64> {
    let layout = source.layout;
    for at in std::iter::once(INNER_SUPERBLOCK).chain(layout.files.iter().rev().copied()).filter(|at| at.is_multiple_of(BLOCK) && at + 0x400 <= layout.size) {
        let mut head = [0u8; 16];
        source.read_at(at, &mut head)?;
        if crate::bytes::u64_at(&head, 0) == 2 && crate::bytes::u64_at(&head, 8) == pfs::MAGIC {
            return Ok(at);
        }
    }
    Err(bad("không thấy superblock của ảnh trong"))
}

/// Các tệp `sce_sys` nằm trong CNT.
fn metadata_files(container: &Container) -> Vec<PackageFile> {
    container.entries.iter().filter_map(|e| Some(PackageFile { path: e.source_path()?, size: u64::from(e.size()), place: Place::Entry(e.id) })).collect()
}

fn list(container: &Container, nodes: &[Node], inner: &Pfs<Image>) -> Result<(Vec<PackageFile>, Vec<String>)> {
    let mut files = metadata_files(container);
    let known: HashSet<String> = files.iter().map(|f| f.path.clone()).collect();
    for node in nodes.iter().filter(|n| !n.dir && !known.contains(&n.path)) {
        let start = inner.start(node)?;
        let place = if node.unpacked.is_some() { Place::Packed(start, node.size) } else { Place::Image(start) };
        files.push(PackageFile { path: node.path.clone(), size: node.unpacked.unwrap_or(node.size), place });
    }
    files.sort_by(|a, b| a.path.cmp(&b.path));
    Ok((files, nodes.iter().filter(|n| n.dir).map(|n| n.path.clone()).collect()))
}
