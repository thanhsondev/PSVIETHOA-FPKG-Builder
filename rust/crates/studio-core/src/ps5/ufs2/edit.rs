//! Áp một danh sách thay đổi: chép file nguồn ra file mới, sửa trên bản chép, đọc lại để kiểm, đúng hết mới đặt tên thật.

use std::{
    collections::{HashMap, HashSet},
    fs::{self, File, OpenOptions},
    io::{Read, Seek},
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

use super::{
    check::Report,
    editor::{Editor, indirect_blocks},
    image::{Image, split_path},
    layout::{DIR_CHUNK, DT_FILE, Inode, ROOT, SECTOR, TYPE_DIR, dir_entry_len, put_u32},
};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{self, create_parent, full_path, open_read},
    job::{JobCtx, Progress},
    text::{cmp_ordinal, fold_case, format_size},
};

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Edit {
    Delete {
        path: String,
    },
    MakeDir {
        path: String,
    },
    PutFile {
        path: String,
        source: PathBuf,
    },
    /// Cả cây thư mục trên PC, thành thư mục `path` trong ổ.
    PutFolder {
        path: String,
        source: PathBuf,
    },
}

#[derive(Debug, Clone, Copy)]
pub struct Options {
    /// Hạ chữ thường tên mới: game PS5 hạ chữ thường mọi đường dẫn khi mở file.
    pub lower_case: bool,
    /// Ghi 0 lên khối của file bị xoá hoặc thay.
    pub zero_freed: bool,
    /// Ghi 0 lên toàn bộ chỗ trống: bản share nén nhỏ nhất.
    pub zero_all_free: bool,
}

impl Default for Options {
    fn default() -> Self {
        Self { lower_case: true, zero_freed: true, zero_all_free: false }
    }
}

#[derive(Debug, Clone, Default)]
pub struct Estimate {
    pub need_blocks: u64,
    pub freed_blocks: u64,
    pub free_blocks: u64,
    pub block: u64,
    /// Vì sao không ghi được ổ này.
    pub blocker: Option<String>,
    pub warnings: Vec<String>,
}

impl Estimate {
    #[must_use]
    pub fn fits(&self) -> bool {
        self.need_blocks <= self.free_blocks + self.freed_blocks
    }

    #[must_use]
    pub fn free_after_bytes(&self) -> u64 {
        (self.free_blocks + self.freed_blocks).saturating_sub(self.need_blocks) * self.block
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Added {
    pub path: String,
    pub source: PathBuf,
    pub size: u64,
    pub sha256: String,
}

#[derive(Debug)]
pub struct Outcome {
    pub deleted: usize,
    pub directories: usize,
    pub added: Vec<Added>,
    pub free_before: u64,
    pub free_after: u64,
    pub report: Report,
    pub warnings: Vec<String>,
    pub elapsed: Duration,
}

enum Step {
    Delete(String),
    MakeDir(String),
    Put(String, PathBuf, u64),
}

/// `/a/b`, không có `/` ở cuối.
#[must_use]
pub fn normalize(path: &str, lower: bool) -> String {
    let path = format!("/{}", split_path(path).join("/"));
    if lower { path.to_lowercase() } else { path }
}

fn split_last(path: &str) -> (&str, &str) {
    path.rsplit_once('/').unwrap_or(("", path))
}

/// Mỗi thay đổi thành các bước đơn; thư mục trên PC thành từng thư mục rồi từng file, theo thứ tự tên như Windows.
fn expand(edits: &[Edit], lower: bool) -> Result<Vec<Step>> {
    let mut steps = Vec::new();
    let inside = |path: &str, lower: bool| match normalize(path, lower) {
        p if p == "/" => Err(Error::invalid("Không thao tác được trên thư mục gốc của ổ.")),
        p => Ok(p),
    };
    for edit in edits {
        match edit {
            Edit::Delete { path } => steps.push(Step::Delete(inside(path, false)?)),
            Edit::MakeDir { path } => steps.push(Step::MakeDir(inside(path, lower)?)),
            Edit::PutFile { path, source } => {
                let meta = fs::metadata(source).at(source)?;
                if !meta.is_file() {
                    return Err(Error::invalid(format!("{} không phải file.", source.display())));
                }
                steps.push(Step::Put(inside(path, lower)?, source.clone(), meta.len()));
            }
            Edit::PutFolder { path, source } => {
                let base = normalize(path, lower);
                if base != "/" {
                    steps.push(Step::MakeDir(base.clone()));
                }
                let tree = fsutil::walk(source)?;
                let mut dirs = HashSet::new();
                for mut dir in tree.empty_dirs.iter().map(String::as_str).chain(tree.files.iter().map(|f| split_last(&f.rel).0)) {
                    while !dir.is_empty() && dirs.insert(dir.to_owned()) {
                        dir = split_last(dir).0;
                    }
                }
                let key = |rel: &str| fold_case(&rel.replace('/', "\\"));
                let mut dirs: Vec<_> = dirs.into_iter().collect();
                dirs.sort_by(|a, b| cmp_ordinal(&key(a), &key(b)));
                let mut files = tree.files;
                files.sort_by(|a, b| cmp_ordinal(&key(&a.rel), &key(&b.rel)));
                steps.extend(dirs.into_iter().map(|d| Step::MakeDir(normalize(&format!("{base}/{d}"), lower))));
                steps.extend(files.into_iter().map(|f| Step::Put(normalize(&format!("{base}/{}", f.rel), lower), f.full, f.size)));
            }
        }
    }
    Ok(steps)
}

/// Tính trước chỗ cần và chỗ được trả. Không ghi gì.
pub fn estimate<F: Read + Seek>(image: &mut Image<F>, edits: &[Edit], options: Options) -> Result<Estimate> {
    let steps = expand(edits, options.lower_case)?;
    let geo = image.geometry;
    let mut out = Estimate { free_blocks: image.free_blocks(), block: geo.block, blocker: image.write_blocker(), ..Estimate::default() };
    let mut guess = Guess { image, freed: 0, gone: HashSet::new(), made: HashSet::new(), new_entries: HashMap::new() };
    for step in &steps {
        match step {
            Step::Delete(path) => match guess.present(path)? {
                Some(inode) => guess.free_tree(&inode)?,
                None => out.warnings.push(format!("Không có để xoá: {path}")),
            },
            Step::MakeDir(path) => out.need_blocks += guess.make_dirs(path)?,
            Step::Put(path, _, size) => {
                out.need_blocks += guess.make_dirs(split_last(path).0)?;
                if let Some(old) = guess.present(path)? {
                    if old.is_dir() {
                        out.warnings.push(format!("{path} đang là thư mục, không thay bằng file được."));
                    } else {
                        guess.free_tree(&old)?;
                    }
                }
                let blocks = size.div_ceil(geo.block);
                out.need_blocks += blocks + indirect_blocks(blocks, geo.pointers_per_block());
                guess.entry(path);
            }
        }
    }
    out.freed_blocks = guess.freed;
    // Thư mục cha có thể phải nới thêm: coi như thư mục cũ không còn chỗ thừa, nên con số này hơi dư.
    for sizes in guess.new_entries.values() {
        let (mut chunks, mut used) = (1, 0);
        for size in sizes {
            if used + size > DIR_CHUNK {
                chunks += 1;
                used = 0;
            }
            used += size;
        }
        out.need_blocks += (chunks * DIR_CHUNK as u64).div_ceil(geo.block);
    }
    let reserve = geo.reserve_bytes();
    if out.fits() && out.free_after_bytes() < reserve {
        out.warnings.push(format!(
            "Sau khi ghi chỉ còn {} trống, dưới mức dự trữ {}% ({}): game có thể không ghi được cài đặt / log.",
            format_size(out.free_after_bytes()),
            geo.min_free_percent,
            format_size(reserve)
        ));
    }
    Ok(out)
}

struct Guess<'a, F> {
    image: &'a mut Image<F>,
    freed: u64,
    gone: HashSet<u32>,
    /// Khoá không phân biệt hoa thường.
    made: HashSet<String>,
    new_entries: HashMap<String, Vec<usize>>,
}

impl<F: Read + Seek> Guess<'_, F> {
    fn present(&mut self, path: &str) -> Result<Option<Inode>> {
        Ok(self.image.lookup(path)?.filter(|i| !self.gone.contains(&i.number)))
    }

    fn free_tree(&mut self, inode: &Inode) -> Result<()> {
        if self.gone.insert(inode.number) {
            self.freed += inode.sectors() * SECTOR / self.image.geometry.block;
            if inode.is_dir() {
                for e in self.image.entries(inode)? {
                    let child = self.image.inode(e.inode)?;
                    self.free_tree(&child)?;
                }
            }
        }
        Ok(())
    }

    /// Trả về số khối cho các thư mục phải tạo mới.
    fn make_dirs(&mut self, path: &str) -> Result<u64> {
        let (mut current, mut blocks) = (String::new(), 0);
        for part in split_path(path) {
            current = format!("{current}/{part}");
            if !self.made.contains(&fold_case(&current)) && self.present(&current)?.is_none() {
                self.made.insert(fold_case(&current));
                self.entry(&current);
                blocks += 1;
            }
        }
        Ok(blocks)
    }

    fn entry(&mut self, path: &str) {
        let (parent, name) = split_last(path);
        self.new_entries.entry(fold_case(parent)).or_default().push(dir_entry_len(name.len()));
    }
}

/// Xoá file dở nếu không đi tới cùng.
struct Partial(Option<PathBuf>);

impl Drop for Partial {
    fn drop(&mut self) {
        if let Some(path) = &self.0 {
            let _ = fs::remove_file(path);
        }
    }
}

/// `source` không bao giờ bị sửa; `output` phải chưa có.
pub fn write(source: &Path, output: &Path, edits: &[Edit], options: Options, ctx: JobCtx<'_>) -> Result<Outcome> {
    let started = Instant::now();
    let (source, output) = (full_path(source)?, full_path(output)?);
    if output.exists() {
        return Err(Error::invalid(format!("File đích đã có: {}", output.display())));
    }
    let plan = estimate(&mut Image::open(&source)?, edits, options)?;
    if let Some(why) = plan.blocker {
        return Err(Error::invalid(format!("Không ghi được download0.dat này: {why}.")));
    }
    if !plan.fits() {
        return Err(Error::invalid(format!(
            "Không đủ chỗ trong download0.dat: cần {}, trống {} (đã tính phần được xoá).",
            format_size(plan.need_blocks * plan.block),
            format_size((plan.free_blocks + plan.freed_blocks) * plan.block)
        )));
    }
    let report = |detail: String, percent: f64| {
        (ctx.on_progress)(Progress { percent, bytes_per_second: 0.0, detail, done: 0, total: 0, packed_in: 0, packed_out: 0 });
    };
    create_parent(&output)?;
    let length = fs::metadata(&source).at(&source)?.len();
    if let Some(dir) = output.parent() {
        fsutil::require_space(dir, length)?;
    }
    let mut name = output.clone().into_os_string();
    name.push(".partial");
    let partial = PathBuf::from(name);
    if partial.exists() {
        fs::remove_file(&partial).at(&partial)?;
    }
    let mut guard = Partial(Some(partial.clone()));
    let mut copied = 0;
    fsutil::copy_file(&source, &partial, &mut vec![0; 8 << 20], ctx.cancel, |n| {
        copied += n;
        report(format!("Chép {} / {}", format_size(copied), format_size(length)), 40.0 * ratio(copied, length));
    })?;

    let file = OpenOptions::new().read(true).write(true).open(&partial).at(&partial)?;
    let image = Image::new(file, length, &partial.display().to_string())?;
    let free_before = image.free_bytes();
    let mut apply = Apply { editor: Editor::new(image, options.zero_freed)?, like: None, deleted: 0, directories: 0, added: Vec::new(), warnings: plan.warnings };
    let steps = expand(edits, options.lower_case)?;
    let total = steps.iter().map(|s| if let Step::Put(_, _, size) = s { *size } else { 0 }).sum();
    let mut put = 0;
    for step in steps {
        ctx.cancel.check()?;
        apply.step(step, ctx, &mut |path, bytes| {
            put += bytes;
            report(format!("Ghi {path}"), 40.0 + 40.0 * ratio(put, total));
        })?;
    }
    if options.zero_all_free {
        apply.editor.zero_all_free(ctx.cancel, |done, all| {
            if done % 256 == 0 {
                report("Xoá trắng vùng trống".to_owned(), 80.0 + 8.0 * ratio(done, all));
            }
        })?;
    }
    let free_after = apply.editor.finish()?.free_bytes();

    report("Kiểm tra ổ".to_owned(), 88.0);
    let checked = verify(&partial, &apply.added, ctx, &report)?;
    fs::rename(&partial, &output).at(&output)?;
    guard.0 = None;
    report("Xong".to_owned(), 100.0);
    Ok(Outcome {
        deleted: apply.deleted,
        directories: apply.directories,
        added: apply.added,
        free_before,
        free_after,
        report: checked,
        warnings: apply.warnings,
        elapsed: started.elapsed(),
    })
}

fn verify(path: &Path, added: &[Added], ctx: JobCtx<'_>, report: &dyn Fn(String, f64)) -> Result<Report> {
    let mut image = Image::open(path)?;
    let checked = image.check(ctx.cancel)?;
    if !checked.is_ok() {
        return Err(Error::corrupt(format!("Đọc lại không khớp, đã huỷ file đích:\n{checked}")));
    }
    let total = added.iter().map(|a| a.size).sum();
    let mut done = 0;
    for file in added {
        ctx.cancel.check()?;
        report(format!("SHA-256 {}", file.path), 90.0 + 10.0 * ratio(done, total));
        if image.sha256(&file.path)? != file.sha256 {
            return Err(Error::corrupt(format!("Đọc lại không khớp, đã huỷ file đích: SHA-256 sai ở {}", file.path)));
        }
        done += file.size;
    }
    Ok(checked)
}

#[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm")]
fn ratio(done: u64, total: u64) -> f64 {
    done as f64 / total.max(1) as f64
}

struct Apply {
    editor: Editor,
    /// Mẫu quyền và chủ sở hữu cho thứ nằm ngay dưới gốc.
    like: Option<Inode>,
    deleted: usize,
    directories: usize,
    added: Vec<Added>,
    warnings: Vec<String>,
}

impl Apply {
    fn step(&mut self, step: Step, ctx: JobCtx<'_>, wrote: &mut dyn FnMut(&str, u64)) -> Result<()> {
        match step {
            Step::MakeDir(path) => self.dir(&path, true).map(drop),
            Step::Delete(path) => {
                let (parent, name) = split_last(&path);
                let Some(mut parent) = self.dir(parent, false)? else { return Ok(()) };
                if let Some(entry) = self.editor.image.find(&parent, name)? {
                    self.deleted += self.editor.remove_tree(&mut parent, &entry.name, 0)?;
                }
                Ok(())
            }
            Step::Put(path, source, _) => self.put(&path, source, ctx, wrote),
        }
    }

    fn put(&mut self, path: &str, source: PathBuf, ctx: JobCtx<'_>, wrote: &mut dyn FnMut(&str, u64)) -> Result<()> {
        let (parent_path, name) = split_last(path);
        let mut parent = self.dir(parent_path, true)?.ok_or(Error::Internal("vừa tạo thư mục mà không thấy"))?;
        if let Some(old) = self.editor.image.find(&parent, name)? {
            if self.editor.image.inode(old.inode)?.is_dir() {
                return Err(Error::invalid(format!("{path} đang là thư mục, không thay bằng file được.")));
            }
            self.editor.remove_tree(&mut parent, &old.name, 0)?;
            if old.name != name {
                self.warnings.push(format!("Thay {parent_path}/{} bằng tên {name}.", old.name));
            }
        }
        let like = self.like(&parent)?;
        let group = parent.number / self.editor.image.geometry.inodes_per_group;
        let mut file: File = open_read(&source)?;
        let size = file.metadata().at(&source)?.len();
        let (inode, sha256) = self.editor.create_file(&mut file, size, &like, group, ctx.cancel, |n| wrote(path, n))?;
        self.editor.add_entry(&mut parent, name, inode.number, DT_FILE)?;
        self.added.push(Added { path: path.to_owned(), source, size, sha256 });
        Ok(())
    }

    fn dir(&mut self, path: &str, create: bool) -> Result<Option<Inode>> {
        let mut dir = self.editor.image.inode(ROOT)?;
        for part in split_path(path) {
            if let Some(entry) = self.editor.image.find(&dir, part)? {
                dir = self.editor.image.inode(entry.inode)?;
                if !dir.is_dir() {
                    return Err(Error::invalid(format!("\"{part}\" trong {path} là file, không phải thư mục.")));
                }
            } else if create {
                let like = self.like(&dir)?;
                dir = self.editor.make_dir(&mut dir, part, &like)?;
                self.directories += 1;
            } else {
                return Ok(None);
            }
        }
        Ok(Some(dir))
    }

    /// Theo thư mục cha; gốc của ổ có quyền riêng nên ngay dưới gốc thì theo một thư mục có sẵn.
    fn like(&mut self, parent: &Inode) -> Result<Inode> {
        if parent.number != ROOT {
            return Ok(parent.clone());
        }
        if self.like.is_none() {
            for entry in self.editor.image.entries(parent)? {
                let inode = self.editor.image.inode(entry.inode)?;
                if inode.is_dir() {
                    self.like = Some(inode);
                    break;
                }
            }
        }
        Ok(self.like.get_or_insert_with(open_to_all).clone())
    }
}

/// Mặc định của PS5 cho ổ còn trống: ai cũng đọc ghi được, uid 1.
fn open_to_all() -> Inode {
    let mut inode = Inode::blank(0);
    inode.set_mode(TYPE_DIR | 0o777);
    put_u32(&mut *inode.raw, 4, 1);
    inode
}
