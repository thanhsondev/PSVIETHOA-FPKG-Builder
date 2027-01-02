//! Nguồn game không phải thư mục: ảnh đĩa `.exfat`, container `.ffpfsc` / `.ffpfs`, ảnh UFS2 `.ffpkg`, dự án `.gp5`.
//!
//! [`Opened::open`] đọc danh sách tệp và vài tệp nhỏ mà không giải cả ảnh. [`Opened::prepare`] biến nguồn thành một thư mục
//! thật (ổ ảo Dokan, thư mục giải ra, hoặc cây liên kết cứng) để phần đóng gói đọc như thư mục game bình thường. Ảnh và dự án
//! chỉ được đọc, không bao giờ bị sửa.

mod dokan;
mod exfat;
mod extract;
mod gp5;
mod pfs;
mod source;
mod ufs;

use std::{
    collections::HashSet,
    path::{Path, PathBuf},
    sync::{
        Arc,
        atomic::{AtomicU32, Ordering},
    },
    time::SystemTime,
};

pub use self::{
    dokan::{Driver, Mount, driver},
    gp5::{Project, ProjectFile},
};
use self::{
    pfs::Packed,
    source::{Disk, Extents, Slice, Source},
};
use crate::{
    Error, Result,
    fsutil::{full_path, windows_name},
    job::{CancelToken, JobCtx},
    package::work::WorkDir,
    ps5::fpkg::rules::{is_junk_dir, is_junk_file},
    text::{fold_case, format_size},
};

/// Đuôi tệp nguồn, cho hộp chọn tệp và kéo thả.
pub const EXTENSIONS: [&str; 5] = ["exfat", "ffpfsc", "ffpfs", "ffpkg", "gp5"];
const MAX_DEPTH: usize = 128;
/// Thư mục game nằm sâu nhất chừng này cấp trong ảnh.
const MAX_ROOT_DEPTH: usize = 3;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Kind {
    Folder,
    /// Ảnh đĩa exFAT trần hoặc có bảng phân vùng.
    ExFat,
    /// PFS: chứa một tệp ảnh nén, hoặc thẳng các tệp của game.
    Pfs,
    /// UFS2 của FreeBSD.
    Ufs,
    Gp5,
}

/// Loại nguồn, theo đuôi trước rồi tới nội dung. `None`: không có, hoặc không phải thứ dùng được.
#[must_use]
pub fn detect(path: &Path) -> Option<Kind> {
    if path.is_dir() {
        return Some(Kind::Folder);
    }
    let disk = Disk::open(path).ok();
    match () {
        () if !path.is_file() => None,
        () if has_ext(path, "gp5") => Some(Kind::Gp5),
        () if has_ext(path, "ffpkg") => Some(Kind::Ufs),
        () if has_ext(path, "exfat") => Some(Kind::ExFat),
        () if has_ext(path, "ffpfsc") || has_ext(path, "ffpfs") => Some(Kind::Pfs),
        () => sniff(&disk?, false, &CancelToken::new()).ok()?.map(|f| f.kind()),
    }
}

fn has_ext(path: &Path, ext: &str) -> bool {
    path.extension().is_some_and(|e| e.eq_ignore_ascii_case(ext))
}

/// Định dạng tìm thấy, kèm vị trí bắt đầu.
enum Format {
    Pfs(u64),
    Ufs,
    ExFat(u64),
}

impl Format {
    fn kind(&self) -> Kind {
        match self {
            Self::Pfs(_) => Kind::Pfs,
            Self::Ufs => Kind::Ufs,
            Self::ExFat(_) => Kind::ExFat,
        }
    }
}

fn sniff(source: &dyn Source, scan: bool, cancel: &CancelToken) -> Result<Option<Format>> {
    const UFS_MAGIC_AT: u64 = 65536 + 0x55C;
    if let Some(at) = pfs::locate(source, scan, cancel)? {
        return Ok(Some(Format::Pfs(at)));
    }
    if source::try_read(source, UFS_MAGIC_AT)?.is_some_and(|m| m == 0x1954_0119_u32.to_le_bytes()) {
        return Ok(Some(Format::Ufs));
    }
    Ok(exfat::locate(source)?.map(Format::ExFat))
}

/// Một mục trong cả ảnh, trước khi chọn thư mục game.
struct Item<H> {
    path: String,
    size: u64,
    modified: Option<SystemTime>,
    what: What<H>,
}

enum What<H> {
    Dir,
    File(H),
    Link,
}

#[derive(Clone)]
enum Data {
    Dir,
    Plain(Extents),
    Packed(Arc<Packed>),
}

/// Tệp hoặc thư mục trong thư mục game của ảnh.
#[derive(Clone)]
pub struct Entry {
    /// Tính từ thư mục game, dấu `/`.
    pub path: String,
    pub size: u64,
    pub modified: Option<SystemTime>,
    data: Data,
}

impl Entry {
    #[must_use]
    pub fn is_dir(&self) -> bool {
        matches!(self.data, Data::Dir)
    }
}

/// Tệp ảnh nằm trong container `.ffpfsc`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Inner {
    pub name: String,
    /// Cỡ đang nén trong container.
    pub stored: u64,
    pub size: u64,
    /// Định dạng bên trong.
    pub kind: Kind,
}

/// Ảnh đã mở: danh sách tệp của thư mục game nằm sẵn trong bộ nhớ, dữ liệu đọc khi cần. Nhiều luồng dùng chung được.
pub struct Image {
    pub kind: Kind,
    pub path: PathBuf,
    /// Thư mục game trong ảnh; rỗng = ngay gốc.
    pub root: String,
    pub label: Option<String>,
    pub inner: Option<Inner>,
    /// Không gồm [`Image::skipped`]. Thư mục đứng trước thứ nằm trong nó.
    pub entries: Vec<Entry>,
    /// Tệp rác của hệ điều hành và liên kết tượng trưng: không giải ra, không hiện trên ổ ảo.
    pub skipped: Vec<String>,
    source: Arc<dyn Source>,
}

impl Image {
    /// Mở ảnh, tìm thư mục chứa `sce_sys` và đọc danh sách tệp.
    ///
    /// # Errors
    /// Không phải ảnh dùng được, ảnh hỏng hoặc bị cụt, không có thư mục game, hoặc người dùng huỷ.
    pub fn open(path: &Path, cancel: &CancelToken) -> Result<Self> {
        let path = full_path(path)?;
        let disk: Arc<dyn Source> = Arc::new(Disk::open(&path)?);
        let scan = has_ext(&path, "ffpfsc") || has_ext(&path, "ffpfs");
        Self::read(disk, &path, scan, cancel).map_err(|e| match e {
            Error::Corrupt(why) => Error::corrupt(format!("Ảnh {} không đọc được: {}.", path.display(), why.trim_end_matches('.'))),
            other => other,
        })
    }

    fn read(disk: Arc<dyn Source>, path: &Path, scan: bool, cancel: &CancelToken) -> Result<Self> {
        let unknown = || Error::corrupt("không phải ảnh exFAT, PFS hay UFS2");
        let format = sniff(&*disk, scan, cancel)?.ok_or_else(unknown)?;
        let mut image = Self { kind: format.kind(), path: path.to_owned(), root: String::new(), label: None, inner: None, entries: Vec::new(), skipped: Vec::new(), source: disk };
        let Format::Pfs(at) = format else {
            image.load(&format, cancel)?;
            return Ok(image);
        };
        let mut outer = pfs::Image::open(image.source.clone(), at)?;
        if outer.is_empty() {
            return Err(Error::corrupt("container không chứa tệp nào"));
        }
        let Some(index) = outer.wrapped() else {
            image.take(&outer.items(), |_, i| outer.data(*i))?;
            return Ok(image);
        };
        let stored = outer.items()[index].size;
        let (size, data) = outer.data(index)?;
        let inner: Arc<dyn Source> = match data {
            Data::Packed(packed) => packed,
            Data::Plain(extents) => Arc::new(Slice { source: image.source.clone(), extents }),
            Data::Dir => return Err(unknown()),
        };
        let format = sniff(&*inner, false, cancel)?.ok_or_else(|| Error::corrupt(format!("{} trong container không phải ảnh exFAT, PFS hay UFS2", outer.name(index))))?;
        image.inner = Some(Inner { name: outer.name(index).to_owned(), stored, size, kind: format.kind() });
        image.source = inner;
        image.load(&format, cancel)?;
        Ok(image)
    }

    fn load(&mut self, format: &Format, cancel: &CancelToken) -> Result<()> {
        let source = self.source.clone();
        match *format {
            Format::Pfs(at) => {
                let mut pfs = pfs::Image::open(source, at)?;
                self.take(&pfs.items(), |_, i| pfs.data(*i))
            }
            Format::Ufs => {
                let mut ufs = ufs::Ufs::open(source)?;
                self.take(&ufs.items()?, |item, ()| Ok((item.size, ufs.data(&item.path, item.size)?)))
            }
            Format::ExFat(at) => {
                let volume = exfat::ExFat::open(&*source, at)?;
                let (items, label) = volume.items(cancel)?;
                self.label = label;
                let (mut runs, most) = (0, volume.max_runs());
                self.take(&items, |item, place| {
                    let extents = volume.extents(place).map_err(|e| Error::corrupt(format!("{}: {e}", item.path)))?;
                    runs += extents.runs();
                    // Mỗi tệp thêm nhiều nhất một đoạn "chưa ghi", không chiếm cụm nào.
                    if runs > most.saturating_mul(2) { Err(Error::corrupt("nhiều tệp dùng chung cụm")) } else { Ok((item.size, Data::Plain(extents))) }
                })
            }
        }
    }

    /// Giữ lại phần nằm trong thư mục game và hỏi chỗ nằm của từng tệp ở đó.
    fn take<H>(&mut self, items: &[Item<H>], mut data: impl FnMut(&Item<H>, &H) -> Result<(u64, Data)>) -> Result<()> {
        self.root = find_root(items).ok_or_else(|| Error::corrupt("không có thư mục game (thư mục chứa sce_sys) bên trong"))?;
        let prefix = if self.root.is_empty() { String::new() } else { format!("{}/", self.root) };
        let mut kept: Vec<_> = items.iter().filter(|i| i.path.starts_with(&prefix)).collect();
        // Gom tệp cùng thư mục: bộ đọc UFS2 chỉ phải mở mỗi thư mục một lần. Cha luôn xếp trước con.
        kept.sort_by_cached_key(|i| i.path.rsplit_once('/').map(|(dir, name)| (dir.to_owned(), name.to_owned())).unwrap_or_else(|| (String::new(), i.path.clone())));
        for item in kept {
            let path = item.path[prefix.len()..].to_owned();
            if path.split('/').any(|part| part.is_empty() || part == "." || part == ".." || part.contains(['\\', '\0'])) {
                return Err(Error::corrupt(format!("tên tệp nguy hiểm: {path:?}")));
            }
            let mut parts = path.rsplit('/');
            let name = parts.next().unwrap_or_default();
            if parts.any(is_junk_dir) {
                continue;
            }
            let (size, data) = match &item.what {
                What::Dir if is_junk_dir(name) => (0, None),
                What::Dir => (0, Some(Data::Dir)),
                What::File(_) if is_junk_file(name) => (0, None),
                What::Link => (0, None),
                What::File(handle) => data(item, handle).map(|(size, data)| (size, Some(data)))?,
            };
            match data {
                Some(data) => self.entries.push(Entry { path, size, modified: item.modified, data }),
                None => self.skipped.push(path),
            }
        }
        Ok(())
    }

    /// Tìm một mục, không phân biệt hoa thường (chữ ASCII).
    #[must_use]
    pub fn find(&self, path: &str) -> Option<&Entry> {
        self.entries.iter().find(|e| e.path.eq_ignore_ascii_case(path))
    }

    /// Đọc trọn một tệp nhỏ. `None`: không có tệp này.
    ///
    /// # Errors
    /// Tệp lớn hơn 64 MB, hoặc ảnh hỏng ở chỗ đó.
    pub fn read_file(&self, path: &str) -> Result<Option<Vec<u8>>> {
        const MOST: u64 = 64 << 20;
        let Some(entry) = self.find(path).filter(|e| !e.is_dir()) else { return Ok(None) };
        if entry.size > MOST {
            return Err(Error::invalid(format!("{path} dài {}, quá lớn để đọc cả tệp.", format_size(entry.size))));
        }
        let mut out = vec![0; usize::try_from(entry.size).unwrap_or(0)];
        self.read_at(entry, 0, &mut out)?;
        Ok(Some(out))
    }

    /// Đọc đủ `out` từ vị trí `at` của một tệp trong [`Image::entries`].
    ///
    /// # Errors
    /// Đọc quá cuối tệp, lỗi ổ, hoặc dữ liệu nén hỏng.
    pub fn read_at(&self, entry: &Entry, at: u64, out: &mut [u8]) -> Result<()> {
        match &entry.data {
            Data::Dir => Err(Error::invalid(format!("{} là thư mục.", entry.path))),
            Data::Plain(extents) => extents.read_at(&*self.source, at, out),
            Data::Packed(packed) => packed.read_at(at, out),
        }
    }

    #[must_use]
    pub fn stats(&self) -> Stats {
        let mut stats = Stats::default();
        for e in &self.entries {
            if e.is_dir() { stats.dirs += 1 } else { stats.add(e.size) }
        }
        stats
    }

    /// Windows phải tạo được đúng từng tên: đổi tên hay đè nhau thì game trong gói sẽ thiếu tệp.
    fn check_names(&self) -> Result<()> {
        check_names(self.entries.iter().map(|e| e.path.as_str()))
    }
}

fn check_names<'a>(paths: impl Iterator<Item = &'a str>) -> Result<()> {
    let mut seen = HashSet::new();
    for path in paths {
        if path.split('/').any(|part| windows_name(part) != part) {
            return Err(Error::invalid(format!("Windows không tạo được tên này: {path}")));
        }
        if !seen.insert(fold_case(path)) {
            return Err(Error::invalid(format!("Có hai mục cùng tên, chỉ khác chữ hoa chữ thường: {path}")));
        }
    }
    Ok(())
}

/// Thư mục cha của `sce_sys`: nông nhất trước, cùng cấp thì theo tên.
fn find_root<H>(items: &[Item<H>]) -> Option<String> {
    let parents = items.iter().filter(|i| matches!(i.what, What::Dir)).filter_map(|i| {
        let (parent, name) = i.path.rsplit_once('/').unwrap_or(("", &i.path));
        let parts: Vec<_> = parent.split('/').filter(|p| !p.is_empty()).collect();
        (name.eq_ignore_ascii_case("sce_sys") && parts.len() <= MAX_ROOT_DEPTH && !parts.iter().any(|p| is_junk_dir(p)))
            .then(|| ((parts.len(), parts.iter().map(|p| fold_case(p)).collect::<Vec<_>>()), parent))
    });
    parents.min_by(|a, b| a.0.cmp(&b.0)).map(|(_, parent)| parent.to_owned())
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Stats {
    pub files: usize,
    pub dirs: usize,
    pub bytes: u64,
    pub largest: u64,
}

impl Stats {
    fn add(&mut self, size: u64) {
        self.files += 1;
        self.bytes += size;
        self.largest = self.largest.max(size);
    }
}

/// Cách đọc ảnh khi đóng gói.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum Strategy {
    /// Gắn ổ ảo nếu máy có Dokan, không được thì giải ra thư mục tạm.
    #[default]
    Auto,
    /// Chỉ gắn ổ ảo; không gắn được là lỗi.
    Mount,
    Extract,
}

/// Nguồn đã mở. Dùng cho cả thẻ thông tin lẫn lúc đóng gói.
pub enum Opened {
    Image(Image),
    Project(Project),
}

impl Opened {
    /// `None`: đường dẫn là thư mục, dùng thẳng như trước.
    ///
    /// # Errors
    /// Không có đường dẫn này, không phải loại dùng được, tệp hỏng, hoặc người dùng huỷ.
    pub fn open(path: &Path, cancel: &CancelToken) -> Result<Option<Self>> {
        match detect(path) {
            Some(Kind::Folder) => Ok(None),
            Some(Kind::Gp5) => Ok(Some(Self::Project(Project::open(path)?))),
            Some(_) => Ok(Some(Self::Image(Image::open(path, cancel)?))),
            None if path.is_file() => Err(Error::invalid(format!("{} không phải ảnh .exfat, .ffpfsc, .ffpkg hay dự án .gp5.", path.display()))),
            None => Err(Error::invalid(format!("Không thấy nguồn {}.", path.display()))),
        }
    }

    /// Đọc một tệp nhỏ của game, ví dụ `sce_sys/param.json`. `None`: nguồn không có tệp này.
    ///
    /// # Errors
    /// Lỗi đọc, hoặc tệp quá lớn.
    pub fn read_file(&self, path: &str) -> Result<Option<Vec<u8>>> {
        match self {
            Self::Image(image) => image.read_file(path),
            Self::Project(project) => project.read_file(path),
        }
    }

    #[must_use]
    pub fn has_file(&self, path: &str) -> bool {
        match self {
            Self::Image(image) => image.find(path).is_some_and(|e| !e.is_dir()),
            Self::Project(project) => project.find(path).is_some(),
        }
    }

    #[must_use]
    pub fn stats(&self) -> Stats {
        match self {
            Self::Image(image) => image.stats(),
            Self::Project(project) => project.stats(),
        }
    }

    /// Các dòng mô tả nguồn cho thẻ thông tin.
    #[must_use]
    pub fn facts(&self) -> Vec<(&'static str, String)> {
        let image = match self {
            Self::Project(project) => return project.facts(),
            Self::Image(image) => image,
        };
        let name = |kind| match kind {
            Kind::ExFat => "exFAT",
            Kind::Ufs => "UFS2",
            _ => "PFS",
        };
        let label = image.label.as_ref().map(|l| format!(" · {l}")).unwrap_or_default();
        let mut facts =
            vec![("Nguồn", image.inner.as_ref().map_or_else(|| format!("Ảnh {}{label}", name(image.kind)), |i| format!("Container PFS chứa ảnh {}{label}", name(i.kind))))];
        if let Some(inner) = &image.inner {
            facts.push(("Ảnh bên trong", format!("{} · {}, đang nén {}", inner.name, format_size(inner.size), format_size(inner.stored))));
        }
        facts.push(("Thư mục game", if image.root.is_empty() { "ngay gốc ảnh".to_owned() } else { format!("/{}", image.root) }));
        if !image.skipped.is_empty() {
            facts.push(("Bỏ qua", format!("{} tệp rác hoặc liên kết trong ảnh", image.skipped.len())));
        }
        facts
    }

    /// Biến nguồn thành một thư mục thật để đóng gói. Thư mục tạm (nếu cần) nằm trong `temp`.
    ///
    /// # Errors
    /// Không gắn được mà `strategy` chỉ cho gắn, thiếu chỗ trống, ảnh hỏng, hoặc người dùng huỷ. Lỗi thì không để lại gì.
    pub fn prepare(self, strategy: Strategy, temp: &Path, ctx: JobCtx) -> Result<Prepared> {
        let image = match self {
            Self::Image(image) => image,
            Self::Project(project) => {
                let work = scratch(temp, "gp5")?;
                project.link_into(&work.path, ctx)?;
                return Ok(Prepared { folder: work.path.clone(), _guard: Guard::Folder(work) });
            }
        };
        let image = Arc::new(image);
        if strategy != Strategy::Extract {
            match mount(&image, ctx) {
                Ok(mount) => {
                    ctx.log(format!("Gắn ảnh thành ổ ảo {}, đọc thẳng từ ảnh.", mount.folder().display()));
                    return Ok(Prepared { folder: mount.folder().to_owned(), _guard: Guard::Mount(mount) });
                }
                Err(e) if e.is_cancelled() || strategy == Strategy::Mount => return Err(e),
                Err(e) => ctx.log(format!("Không gắn ảnh thành ổ ảo ({e}): giải ra thư mục tạm.")),
            }
        }
        let work = scratch(temp, "anh")?;
        image.extract_into(&work.path, ctx)?;
        Ok(Prepared { folder: work.path.clone(), _guard: Guard::Folder(work) })
    }
}

fn mount(image: &Arc<Image>, ctx: JobCtx) -> Result<Mount> {
    match driver() {
        Driver::Ready(_) => Mount::new(image.clone(), None, ctx.cancel),
        other => Err(Error::invalid(other.to_string())),
    }
}

/// Thư mục tạm riêng của một lượt; tự xoá.
fn scratch(temp: &Path, name: &str) -> Result<WorkDir> {
    static NEXT: AtomicU32 = AtomicU32::new(0);
    WorkDir::create(temp.join(format!("nguon-{name}-{:x}-{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed))), false)
}

/// Nguồn đã sẵn sàng. Khi bị huỷ thì gỡ ổ ảo hoặc xoá thư mục tạm, nên phải giữ tới khi đóng gói xong.
pub struct Prepared {
    folder: PathBuf,
    _guard: Guard,
}

#[expect(dead_code, reason = "giữ để Drop dọn dẹp")]
enum Guard {
    Folder(WorkDir),
    Mount(Mount),
}

impl Prepared {
    #[must_use]
    pub fn folder(&self) -> &Path {
        &self.folder
    }
}
