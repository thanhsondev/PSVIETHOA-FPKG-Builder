//! Dự án `.gp5` của Publishing Tools / fpkg-gui: gói phải chứa đúng những tệp dự án liệt kê.
//!
//! Hai bố cục. Flat: `<files>` / `<folders>` liệt kê từng mục. Normal: lấy cả thư mục `<rootdir>`, trừ các mặt nạ
//! `*_exclude`, cộng thêm mục liệt kê riêng. Đường dẫn tương đối tính từ thư mục chứa tệp `.gp5`.

use std::{
    collections::HashSet,
    fs,
    path::{Path, PathBuf},
};

use roxmltree::{Document, Node};

use super::{MAX_DEPTH, Stats, check_names, has_ext};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{copy_file, create_parent, full_path, require_space, safe_join},
    job::{JobCtx, Meter},
    text::{cmp_ordinal, fold_case, format_size},
};

/// Một tệp dự án đưa vào gói.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProjectFile {
    /// Đường dẫn trong gói, dấu `/`.
    pub path: String,
    /// Tệp thật trên ổ.
    pub source: PathBuf,
    pub size: u64,
}

/// Dự án đã đọc và đối chiếu với các tệp trên ổ.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Project {
    pub path: PathBuf,
    /// `true`: liệt kê từng tệp; `false`: lấy cả thư mục gốc.
    pub flat: bool,
    /// Thư mục game. Bố cục Flat thì suy từ chỗ của `sce_sys/param.json`.
    pub root: Option<PathBuf>,
    /// `prospero_app`, `prospero_ac`…
    pub volume_type: String,
    pub content_id: Option<String>,
    /// Chỉ khi đủ 32 ký tự.
    pub passcode: Option<String>,
    /// Khoá quyền của DLC, 32 ký tự hex.
    pub entitlement_key: Option<String>,
    pub files: Vec<ProjectFile>,
    pub empty_dirs: Vec<String>,
    /// Mục có trong dự án nhưng không có trên ổ.
    pub missing: Vec<String>,
}

impl Project {
    /// # Errors
    /// Không phải dự án GP5, hoặc không đọc được thư mục mà dự án trỏ tới.
    pub fn open(path: &Path) -> Result<Self> {
        let path = full_path(path)?;
        let bad = |why: String| Error::corrupt(format!("{} không phải dự án GP5 hợp lệ: {why}.", path.display()));
        let text = decode(&fs::read(&path).at(&path)?).ok_or_else(|| bad("không phải văn bản XML".into()))?;
        let doc = Document::parse(&text).map_err(|e| bad(e.to_string()))?;
        let top = doc.root_element();
        if !top.has_tag_name("psproject") {
            return Err(bad(format!("thẻ gốc là <{}>", top.tag_name().name())));
        }
        let folder = path.parent().unwrap_or(&path).to_owned();
        let volume = child(top, "volume");
        let package = volume.and_then(|v| child(v, "package"));
        let of_package = |name| package.and_then(|p| attribute(p, name)).map(str::to_owned);
        let mut reader = Reader {
            folder: &folder,
            exclude: Masks::parse(child(top, "global_exclude").and_then(|n| n.text())),
            seen: HashSet::new(),
            files: Vec::new(),
            empty_dirs: Vec::new(),
            missing: Vec::new(),
        };
        let (files, folders) = (child(top, "files"), child(top, "folders"));
        let flat = files.or(folders).is_some();
        let mut root = None;
        if flat {
            if let Some(list) = files {
                reader.listed(list, "")?;
            }
            if let Some(list) = folders {
                reader.listed(list, "")?;
            }
        } else {
            let node = child(top, "rootdir");
            let dir = node.and_then(|n| attribute(n, "src_path")).map_or_else(|| Ok(folder.clone()), |p| reader.resolve(p))?;
            if let Some(node) = node {
                reader.listed(node, "")?;
            }
            let masks = |name| Masks::parse(node.and_then(|n| attribute(n, name)));
            if dir.is_dir() {
                reader.walk(&dir, "", &masks("dir_exclude"), &masks("file_exclude"), &Masks::default(), 0)?;
            } else {
                reader.missing.push(dir.display().to_string());
            }
            root = Some(dir);
        }
        let Reader { mut files, empty_dirs, missing, .. } = reader;
        // Tệp giữ chỗ 1 MB của lượt đóng trước: lượt mới tự tạo lại đúng số chunk cần.
        files.retain(|f| !(f.size == 1 << 20 && f.path.starts_with("playgo-chunks/") && has_ext(Path::new(&f.path), "bin")));
        let mut project = Self {
            flat,
            root,
            volume_type: volume.and_then(|v| child(v, "volume_type")).and_then(|n| n.text()).unwrap_or("prospero_app").trim().to_owned(),
            content_id: of_package("content_id"),
            passcode: of_package("passcode").filter(|p| p.len() == 32),
            entitlement_key: of_package("entitlement_key").filter(|k| k.len() == 32 && k.bytes().all(|b| b.is_ascii_hexdigit())),
            files,
            empty_dirs,
            missing,
            path,
        };
        if project.root.is_none() {
            project.root = project.find("sce_sys/param.json").and_then(|f| Some(f.source.parent()?.parent()?.to_owned()));
        }
        Ok(project)
    }

    /// Dự án tạo gói DLC, không phải game.
    #[must_use]
    pub fn is_dlc(&self) -> bool {
        matches!(self.volume_type.as_str(), "prospero_ac" | "prospero_al")
    }

    #[must_use]
    pub fn find(&self, path: &str) -> Option<&ProjectFile> {
        self.files.iter().find(|f| f.path.eq_ignore_ascii_case(path))
    }

    pub(super) fn read_file(&self, path: &str) -> Result<Option<Vec<u8>>> {
        self.find(path).map(|f| fs::read(&f.source).at(&f.source)).transpose()
    }

    #[must_use]
    pub fn stats(&self) -> Stats {
        let mut stats = Stats::default();
        let mut dirs = HashSet::new();
        for file in &self.files {
            stats.add(file.size);
            let mut path = file.path.as_str();
            while let Some((dir, _)) = path.rsplit_once('/') {
                if !dirs.insert(dir) {
                    break;
                }
                path = dir;
            }
        }
        stats.dirs = dirs.len();
        stats
    }

    pub(super) fn facts(&self) -> Vec<(&'static str, String)> {
        let mut facts = vec![("Nguồn", format!("Dự án GP5, {}", if self.flat { "liệt kê từng tệp" } else { "lấy cả thư mục gốc" }))];
        if let Some(root) = &self.root {
            facts.push(("Thư mục gốc", root.display().to_string()));
        }
        if !self.missing.is_empty() {
            facts.push(("Thiếu", format!("{} mục trong dự án không có trên ổ", self.missing.len())));
        }
        facts
    }

    /// Dựng cây thư mục đúng như gói sẽ có: liên kết cứng tới tệp thật, tệp ở ổ khác thì chép. Xoá cây này không đụng tới
    /// tệp gốc, nhưng ghi vào một tệp trong cây là ghi vào tệp gốc.
    pub(super) fn link_into(&self, dest: &Path, ctx: JobCtx) -> Result<()> {
        check_names(self.files.iter().map(|f| f.path.as_str()))?;
        if !self.missing.is_empty() {
            let shown: Vec<_> = self.missing.iter().take(12).map(String::as_str).collect();
            ctx.log(format!(
                "! Dự án có {} mục không có trên ổ, gói sẽ thiếu: {}{}",
                self.missing.len(),
                shown.join(", "),
                if self.missing.len() > shown.len() { ", …" } else { "." }
            ));
        }
        for dir in &self.empty_dirs {
            let dir = safe_join(dest, dir)?;
            fs::create_dir_all(&dir).at(&dir)?;
        }
        let mut copies = Vec::new();
        for file in &self.files {
            ctx.cancel.check()?;
            let target = safe_join(dest, &file.path)?;
            create_parent(&target)?;
            // Liên kết cứng tới một symlink chỉ ra thêm một symlink, mà SDK không nhận symlink.
            let source = if file.source.is_symlink() { fs::canonicalize(&file.source).at(&file.source)? } else { file.source.clone() };
            if fs::hard_link(&source, &target).is_err() {
                copies.push((source, target, file.size));
            }
        }
        let bytes = copies.iter().map(|c| c.2).sum();
        ctx.log(format!("Dự án GP5 {}: {} tệp, {}.", self.path.display(), self.files.len(), format_size(self.stats().bytes)));
        if copies.is_empty() {
            return Ok(());
        }
        require_space(dest, bytes)?;
        ctx.log(format!("{} tệp ở ổ khác với thư mục tạm, phải chép {}.", copies.len(), format_size(bytes)));
        let meter = Meter::new(ctx, bytes);
        let mut buf = vec![0; 4 << 20];
        for (source, target, _) in &copies {
            copy_file(source, target, &mut buf, ctx.cancel, |n| meter.add(n, || source.display().to_string()))?;
        }
        meter.finish();
        Ok(())
    }
}

fn child<'a>(node: Node<'a, 'a>, name: &str) -> Option<Node<'a, 'a>> {
    node.children().find(|n| n.has_tag_name(name))
}

/// Thuộc tính có nội dung; chuỗi trắng coi như không ghi.
fn attribute<'a>(node: Node<'a, 'a>, name: &str) -> Option<&'a str> {
    node.attribute(name).filter(|v| !v.trim().is_empty())
}

/// UTF-8 hoặc UTF-16, có hay không có BOM.
fn decode(raw: &[u8]) -> Option<String> {
    let wide = |bytes: &[u8], read: fn([u8; 2]) -> u16| String::from_utf16(&bytes.as_chunks::<2>().0.iter().map(|b| read(*b)).collect::<Vec<_>>()).ok();
    match raw {
        [0xFF, 0xFE, rest @ ..] => wide(rest, u16::from_le_bytes),
        [0xFE, 0xFF, rest @ ..] => wide(rest, u16::from_be_bytes),
        [0xEF, 0xBB, 0xBF, rest @ ..] => String::from_utf8(rest.to_vec()).ok(),
        _ => String::from_utf8(raw.to_vec()).ok(),
    }
}

/// `\` thành `/`, bỏ `./`, dấu gạch thừa ở hai đầu và ở giữa.
fn normalize(path: &str) -> String {
    let path = path.trim().replace('\\', "/");
    let parts: Vec<_> = path.split('/').filter(|p| !p.is_empty()).skip_while(|p| *p == ".").collect();
    parts.join("/")
}

/// Mục con có thể ghi cả đường dẫn đầy đủ thay vì chỉ phần đuôi.
fn join(prefix: &str, path: &str) -> String {
    let path = normalize(path);
    if prefix.is_empty() {
        return path;
    }
    let inside = path.get(..prefix.len()).is_some_and(|head| fold_case(head) == fold_case(prefix)) && path[prefix.len()..].starts_with('/');
    match path.as_str() {
        "" => prefix.to_owned(),
        _ if inside => path,
        _ => format!("{prefix}/{path}"),
    }
}

/// Danh sách mẫu tên cách nhau bằng `;` (`*`, `?`), không phân biệt hoa thường.
#[derive(Debug, Default)]
struct Masks(Vec<Vec<char>>);

impl Masks {
    fn parse(text: Option<&str>) -> Self {
        Self(text.unwrap_or_default().split(';').map(str::trim).filter(|m| !m.is_empty()).map(|m| fold_case(m).chars().collect()).collect())
    }

    fn matches(&self, name: &str) -> bool {
        if self.0.is_empty() {
            return false;
        }
        let name: Vec<char> = fold_case(name).chars().collect();
        self.0.iter().any(|mask| wildcard(mask, &name))
    }
}

fn wildcard(mask: &[char], name: &[char]) -> bool {
    let (mut m, mut n) = (0, 0);
    let mut star = None;
    while n < name.len() {
        match mask.get(m) {
            Some('*') => {
                star = Some((m, n));
                m += 1;
            }
            Some(c) if *c == '?' || *c == name[n] => {
                m += 1;
                n += 1;
            }
            // Không khớp: cho dấu * gần nhất ăn thêm một chữ rồi thử lại.
            _ => {
                let Some((at, eaten)) = star else { return false };
                star = Some((at, eaten + 1));
                m = at + 1;
                n = eaten + 1;
            }
        }
    }
    mask[m..].iter().all(|c| *c == '*')
}

struct Reader<'a> {
    folder: &'a Path,
    exclude: Masks,
    /// Đường dẫn đích đã có, qua `fold_case`: mục liệt kê riêng đứng trước nên thắng thư mục.
    seen: HashSet<String>,
    files: Vec<ProjectFile>,
    empty_dirs: Vec<String>,
    missing: Vec<String>,
}

impl Reader<'_> {
    fn resolve(&self, path: &str) -> Result<PathBuf> {
        // `join` với đường dẫn tuyệt đối thì thay luôn phần đầu.
        full_path(&self.folder.join(path.trim().replace('/', "\\")))
    }

    fn add(&mut self, path: String, source: PathBuf, size: u64) {
        if self.seen.insert(fold_case(&path)) {
            self.files.push(ProjectFile { path, source, size });
        }
    }

    /// Các mục `<file>`, `<empty_dir>`, `<dir>` ngay trong `node`.
    fn listed(&mut self, node: Node, prefix: &str) -> Result<()> {
        for file in node.children().filter(|n| n.has_tag_name("file")) {
            let (to, from) = (attribute(file, "dst_path"), attribute(file, "src_path"));
            let mut path = join(prefix, to.unwrap_or_default());
            // Thiếu nguồn thì lấy theo đường dẫn đích, thiếu đích thì lấy tên tệp nguồn.
            let source = self.resolve(from.unwrap_or(&path))?;
            if to.is_none() {
                path = join(prefix, &source.file_name().unwrap_or_default().to_string_lossy());
            }
            match fs::metadata(&source) {
                Ok(meta) if meta.is_file() => self.add(path, source, meta.len()),
                _ => self.missing.push(source.display().to_string()),
            }
        }
        for dir in node.children().filter(|n| n.has_tag_name("empty_dir")) {
            self.empty_dirs.extend(attribute(dir, "dst_path").map(|d| join(prefix, d)));
        }
        for dir in node.children().filter(|n| n.has_tag_name("dir")) {
            let prefix = join(prefix, attribute(dir, "dst_path").unwrap_or_default());
            self.listed(dir, &prefix)?;
            let is_virtual = matches!(dir.attribute("virtual").map(str::trim), Some("true" | "1"));
            if let Some(source) = attribute(dir, "src_path").filter(|_| !is_virtual) {
                let source = self.resolve(source)?;
                let masks = |name| Masks::parse(attribute(dir, name));
                if source.is_dir() {
                    self.walk(&source, &prefix, &masks("dir_exclude"), &masks("file_exclude"), &masks("file_include"), 0)?;
                } else {
                    self.missing.push(source.display().to_string());
                }
            }
        }
        Ok(())
    }

    fn walk(&mut self, dir: &Path, prefix: &str, dirs: &Masks, files: &Masks, only: &Masks, depth: usize) -> Result<()> {
        if depth > MAX_DEPTH {
            return Err(Error::invalid(format!("Thư mục lồng nhau quá sâu, có thể do liên kết vòng: {}", dir.display())));
        }
        let mut items = fs::read_dir(dir).at(dir)?.map(|e| e.at(dir)).collect::<Result<Vec<_>>>()?;
        items.sort_by(|a, b| cmp_ordinal(&a.file_name().to_string_lossy(), &b.file_name().to_string_lossy()));
        let mut empty = true;
        for item in items {
            empty = false;
            let (path, name) = (item.path(), item.file_name());
            let name = name.to_str().ok_or_else(|| Error::invalid(format!("Tên file có ký tự hỏng: {}", path.display())))?;
            // Đi qua liên kết: dự án hay trỏ tới thư mục nối từ chỗ khác.
            let meta = fs::metadata(&path).at(&path)?;
            let to = if prefix.is_empty() { name.to_owned() } else { format!("{prefix}/{name}") };
            if self.exclude.matches(name) {
                continue;
            }
            if meta.is_dir() {
                if !dirs.matches(name) {
                    self.walk(&path, &to, dirs, files, only, depth + 1)?;
                }
            } else if !files.matches(name) && (only.0.is_empty() || only.matches(name)) {
                self.add(to, path, meta.len());
            }
        }
        if empty && !prefix.is_empty() {
            self.empty_dirs.push(prefix.to_owned());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn masks_use_wildcards_and_ignore_case() {
        let masks = Masks::parse(Some("*.LOG; ;th?mbs.db;a*b*c"));
        for name in ["x.log", ".log", "Thumbs.db", "abc", "aXbXXc", "abbc"] {
            assert!(masks.matches(name), "{name}");
        }
        for name in ["x.logs", "thmbs.db", "ab", "abcd"] {
            assert!(!masks.matches(name), "{name}");
        }
        assert!(!Masks::parse(None).matches("x"));
    }

    #[test]
    fn destinations_are_normalized() {
        assert_eq!(normalize(r".\sce_sys\\param.json/"), "sce_sys/param.json");
        assert_eq!(join("Data", "a.bin"), "Data/a.bin");
        assert_eq!(join("Data", "data/a.bin"), "data/a.bin");
        assert_eq!(join("Data", "Database/a"), "Data/Database/a");
        assert_eq!(join("Data", ""), "Data");
    }
}
