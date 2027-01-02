//! Nguồn để đóng gói PS4: thư mục đã xả (`image0` cạnh `Sc0`), thư mục dump, hoặc một gói `.pkg`.

use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
};

use super::sfo::Sfo;
use crate::{Error, Result, error::IoContext as _, fsutil::walk, ps5::fpkg::rules, text::fold_case};

pub(super) const KEYSTONE: &str = "sce_sys/keystone";
pub(super) const PARAM_SFO: &str = "sce_sys/param.sfo";

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct SourceFile {
    /// Đường dẫn trong gói, dấu `/`.
    pub target: String,
    pub path: PathBuf,
    pub size: u64,
}

/// Danh sách tệp của gói, không phân biệt hoa thường, theo thứ tự tên.
#[derive(Debug, Clone, Default)]
pub(super) struct Files(BTreeMap<String, SourceFile>);

impl Files {
    pub(super) fn put(&mut self, target: &str, path: &Path) -> Result<()> {
        let size = fs::metadata(path).at(path)?.len();
        self.insert(SourceFile { target: target.to_owned(), path: path.to_owned(), size });
        Ok(())
    }

    fn insert(&mut self, file: SourceFile) {
        self.0.insert(fold_case(&file.target), file);
    }

    pub(super) fn get(&self, target: &str) -> Option<&SourceFile> {
        self.0.get(&fold_case(target))
    }

    pub(super) fn has(&self, target: &str) -> bool {
        self.get(target).is_some()
    }

    pub(super) fn iter(&self) -> impl Iterator<Item = &SourceFile> {
        self.0.values()
    }

    pub(super) fn len(&self) -> usize {
        self.0.len()
    }

    pub(super) fn bytes(&self) -> u64 {
        self.iter().map(|f| f.size).sum()
    }

    pub(super) fn retain(&mut self, keep: impl Fn(&str) -> bool) {
        self.0.retain(|key, _| keep(key));
    }

    /// Chồng `over` lên: tệp trùng tên lấy bản của `over`.
    pub(super) fn overlay(&mut self, over: Self) {
        self.0.extend(over.0);
    }
}

#[derive(Debug, Clone)]
pub(super) struct Folder {
    pub image: PathBuf,
    /// Metadata lớp ngoài, do các công cụ xả gói để cạnh `image0`.
    sc0: Option<PathBuf>,
}

fn child(dir: &Path, name: &str) -> Option<PathBuf> {
    fs::read_dir(dir).ok()?.flatten().map(|e| e.path()).find(|p| p.is_dir() && p.file_name().is_some_and(|n| n.eq_ignore_ascii_case(name)))
}

impl Folder {
    /// Nhận thư mục game, `image0`, hoặc thư mục cha của `image0`.
    pub(super) fn open(path: &Path) -> Result<Self> {
        let usable = |dir: &Path| dir.join("eboot.bin").is_file() || dir.join(PARAM_SFO).is_file();
        let sc0 = |image: &Path| image.parent().and_then(|p| child(p, "Sc0")).filter(|s| s.join("param.sfo").is_file());
        let inner = child(path, "image0");
        let image = if usable(path) { Some(path.to_owned()) } else { inner.filter(|i| usable(i) || sc0(i).is_some()) };
        let image = image.or_else(|| Some(path.to_owned()).filter(|p| p.file_name().is_some_and(|n| n.eq_ignore_ascii_case("image0")) && sc0(p).is_some()));
        let image = image.ok_or_else(|| Error::invalid(format!("{} không phải thư mục game PS4: cần eboot.bin, sce_sys\\param.sfo, hoặc image0 bên trong.", path.display())))?;
        Ok(Self { sc0: sc0(&image), image })
    }

    /// Thư mục vừa xả từ một gói; có thể thiếu tệp vì chỉ xả phần cần.
    pub(super) fn extracted(dir: &Path) -> Self {
        Self { image: dir.to_owned(), sc0: None }
    }

    /// Tệp metadata: trong `sce_sys`, không có thì trong `Sc0`.
    pub(super) fn metadata(&self, name: &str) -> Option<PathBuf> {
        [Some(self.image.join("sce_sys")), self.sc0.clone()].into_iter().flatten().map(|d| d.join(name)).find(|p| p.is_file())
    }

    /// `update`: bản xả của update có thể mang param.sfo của base trong `image0`, bản đúng nằm ở `Sc0`.
    pub(super) fn sfo(&self, update: bool) -> Result<Sfo> {
        let read = |path: PathBuf| -> Result<Sfo> { Sfo::parse(&fs::read(&path).at(&path)?) };
        let first = read(self.metadata("param.sfo").ok_or_else(|| Error::invalid("Thiếu sce_sys\\param.sfo."))?)?;
        if update
            && first.text("CATEGORY") != "gp"
            && let Some(outer) = &self.sc0
        {
            let outer = read(outer.join("param.sfo"))?;
            if outer.text("CATEGORY") == "gp" && outer.text("CONTENT_ID") == first.text("CONTENT_ID") {
                return Ok(outer);
            }
        }
        Ok(first)
    }

    pub(super) fn files(&self, update: bool) -> Result<Files> {
        let mut files = Files::default();
        if let Some(sc0) = &self.sc0 {
            for f in walk(sc0)?.files {
                let target = format!("sce_sys/{}", f.rel);
                if !excluded(&target, update) {
                    files.insert(SourceFile { target, path: f.full, size: f.size });
                }
            }
        }
        for f in walk(&self.image)?.files {
            if !excluded(&f.rel, update) {
                files.insert(SourceFile { target: f.rel, path: f.full, size: f.size });
            }
        }
        Ok(files)
    }
}

/// Tệp mà chương trình đóng gói tự tạo (nó từ chối nếu thấy trong dự án), hoặc rác không thuộc về game.
fn excluded(target: &str, update: bool) -> bool {
    const GENERATED: [&str; 13] = [
        "playgo-chunk.dat",
        "playgo-chunk.sha",
        "playgo-manifest.xml",
        "psreserved.dat",
        "license.dat",
        "license.info",
        "origin-deltainfo.dat",
        "target-deltainfo.dat",
        "pubtoolinfo.dat",
        "selfinfo.dat",
        "imageinfo.dat",
        "app",
        "about",
    ];
    let lower = target.to_lowercase();
    let mut parts: Vec<_> = target.split('/').collect();
    let name = parts.pop().unwrap_or_default();
    if lower.ends_with(".gp4") || rules::is_junk_file(name) || parts.iter().any(|d| rules::is_junk_dir(d)) {
        return true;
    }
    if ["sce_discmap.plt", "sce_discmap_patch.plt", "extraction_manifest.json", "extraction_manifest.tsv"].contains(&lower.as_str()) {
        return true;
    }
    let Some(rest) = lower.strip_prefix("sce_sys/") else {
        return [".pkgstudio/", "metadata_inner_original/"].iter().any(|d| lower.starts_with(d));
    };
    let first = rest.split('/').next().unwrap_or_default();
    GENERATED.contains(&first)
        || first.starts_with('.')
        || first == "_unknown"
        || rest.ends_with(".encrypted")
        || rest.ends_with(".dds")
        // Keystone thuộc về base; update kèm theo thì máy từ chối save cũ.
        || (update && rest == "keystone")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        fs::create_dir_all(p.parent().expect("có cha")).expect("mkdir");
        fs::write(p, data).expect("ghi");
    }

    fn sfo(category: &str) -> Vec<u8> {
        use super::super::sfo::Format;
        let mut s = Sfo { entries: Vec::new() };
        s.add("CATEGORY", Format::Text, category).expect("thêm");
        s.add("CONTENT_ID", Format::Text, "X").expect("thêm");
        s.to_bytes()
    }

    #[test]
    fn extracted_layout_uses_both_folders() {
        let t = tempfile::tempdir().expect("tạm");
        for (rel, data) in [
            ("image0/eboot.bin", &b"1"[..]),
            ("image0/sce_sys/icon0.png", b"trong"),
            ("Sc0/icon0.png", b"ngoai"),
            ("Sc0/pic1.png", b"p"),
            ("Sc0/license.dat", b"l"),
            ("image0/a/Thumbs.db", b""),
        ] {
            put(t.path(), rel, data);
        }
        put(t.path(), "image0/sce_sys/param.sfo", &sfo("gd"));
        put(t.path(), "Sc0/param.sfo", &sfo("gp"));
        put(t.path(), "image0/sce_sys/keystone", b"k");
        for start in ["", "image0"] {
            let folder = Folder::open(&t.path().join(start)).expect("mở");
            let targets = |update| folder.files(update).expect("duyệt").iter().map(|f| f.target.clone()).collect::<Vec<_>>();
            assert_eq!(targets(false), ["eboot.bin", "sce_sys/icon0.png", "sce_sys/keystone", "sce_sys/param.sfo", "sce_sys/pic1.png"]);
            assert_eq!(targets(true).len(), 4);
            assert_eq!(folder.files(false).expect("duyệt").get("SCE_SYS/ICON0.PNG").expect("có").size, 5);
            assert_eq!(folder.sfo(false).expect("đọc").text("CATEGORY"), "gd");
            assert_eq!(folder.sfo(true).expect("đọc").text("CATEGORY"), "gp");
        }
        assert!(Folder::open(&t.path().join("Sc0")).is_err());
    }

    #[test]
    fn generated_files_are_left_out() {
        for name in ["sce_sys/playgo-chunk.dat", "sce_sys/About/right.sprx", "sce_sys/icon0.dds", "x.gp4", "sce_sys/_unknown/a", "a/._b", "sce_sys/.metas"] {
            assert!(excluded(name, false), "{name}");
        }
        for name in ["sce_sys/trophy/trophy00.trp", "sce_sys/keystone", "about/a", "data/license.dat"] {
            assert!(!excluded(name, false), "{name}");
        }
        assert!(excluded("sce_sys/keystone", true));
    }
}
