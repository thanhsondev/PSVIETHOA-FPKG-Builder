//! Duyệt thư mục game theo đúng thứ tự của script Python, loại tệp không được đóng gói.

use std::{
    collections::HashSet,
    fs::{self, Metadata},
    os::windows::fs::MetadataExt as _,
    path::{Path, PathBuf},
};

use super::{casefold::fold, rules};
use crate::{Error, Result, error::IoContext as _, job::CancelToken, text::fold_case};

const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Input {
    /// Đường dẫn trong gói, dấu `/`.
    pub rel: String,
    /// Tệp thật sự đưa cho SDK: tệp nguồn, hoặc bản đã sửa trong thư mục tạm.
    pub path: PathBuf,
    pub size: u64,
}

#[derive(Debug, Default)]
pub(super) struct Tree {
    pub files: Vec<Input>,
    /// Mỗi mục kèm lý do trong ngoặc.
    pub excluded: Vec<String>,
    pub empty_dirs: Vec<String>,
}

impl Tree {
    /// Thêm một tệp không nằm trong thư mục nguồn, đúng chỗ theo thứ tự duyệt.
    pub(super) fn add(&mut self, rel: &str, path: &Path) -> Result<()> {
        let key = |rel: &str| rel.split('/').map(fold).collect::<Vec<_>>();
        let (new, size) = (key(rel), fs::metadata(path).at(path)?.len());
        let at = self.files.partition_point(|f| key(&f.rel) < new);
        self.files.insert(at, Input { rel: rel.to_owned(), path: path.to_owned(), size });
        self.empty_dirs.retain(|dir| !new.starts_with(&key(dir)));
        Ok(())
    }
}

pub(super) struct Walk<'a> {
    pub root: &'a Path,
    /// Tệp / thư mục người dùng chọn bỏ, đã qua `fold_case`.
    pub skip: &'a HashSet<String>,
    pub keep_keystone: bool,
    /// Giữ tệp của bộ giả lập AMPR.
    pub keep_ampr: bool,
    pub cancel: &'a CancelToken,
}

struct Item {
    name: String,
    meta: Metadata,
    path: PathBuf,
}

impl Walk<'_> {
    pub(super) fn run(&self) -> Result<Tree> {
        let mut tree = Tree::default();
        self.dir(self.root, "", &mut tree)?;
        Ok(tree)
    }

    fn dir(&self, dir: &Path, prefix: &str, tree: &mut Tree) -> Result<()> {
        self.cancel.check()?;
        let mut items = list(dir)?;
        items.sort_by_cached_key(|i| fold(&i.name));
        // Thư mục chỉ có tệp rác cũng là thư mục rỗng: script chỉ liệt kê tệp nên nó sẽ mất khỏi gói.
        let junk = |i: &Item| if i.meta.is_dir() { rules::is_junk_dir(&i.name) } else { rules::is_junk_file(&i.name) };
        if !prefix.is_empty() && items.iter().all(junk) {
            tree.empty_dirs.push(prefix.to_owned());
        }
        for item in items {
            let rel = if prefix.is_empty() { item.name.clone() } else { format!("{prefix}/{}", item.name) };
            if item.meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                return Err(Error::invalid(format!("SDK không nhận liên kết (junction / symlink): {}", item.path.display())));
            }
            let is_dir = item.meta.is_dir();
            let reason = if is_dir && prefix.is_empty() { rules::skip_root_dir(&item.name) } else { None }
                .or_else(|| junk(&item).then_some("tệp rác của hệ điều hành"))
                .or_else(|| if is_dir { None } else { rules::skip_reason(&rel, self.keep_keystone).filter(|_| !(self.keep_ampr && rules::is_ampr(&rel))) })
                .or_else(|| self.skip.contains(&fold_case(&rel)).then_some("tàn dư máy dump"));
            if let Some(reason) = reason {
                tree.excluded.push(format!("{rel}{} ({reason})", if is_dir { "/" } else { "" }));
            } else if is_dir {
                self.dir(&item.path, &rel, tree)?;
            } else {
                tree.files.push(Input { rel, path: item.path, size: item.meta.len() });
            }
        }
        Ok(())
    }
}

fn list(dir: &Path) -> Result<Vec<Item>> {
    fs::read_dir(dir)
        .at(dir)?
        .map(|entry| {
            let entry = entry.at(dir)?;
            let (path, meta) = (entry.path(), entry.metadata().at(&entry.path())?);
            let name = entry.file_name().into_string().map_err(|_| Error::invalid(format!("Tên file có ký tự hỏng: {}", path.display())))?;
            Ok(Item { name, meta, path })
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn put(root: &Path, rel: &str, data: &str) {
        let p = root.join(rel);
        fs::create_dir_all(p.parent().expect("có cha")).expect("mkdir");
        fs::write(p, data).expect("ghi");
    }

    fn walk(root: &Path, skip: &[&str]) -> Tree {
        let skip = skip.iter().map(|s| fold_case(s)).collect();
        Walk { root, skip: &skip, keep_keystone: true, keep_ampr: false, cancel: &CancelToken::new() }.run().expect("duyệt")
    }

    #[test]
    fn order_is_casefold_per_directory() {
        let t = tempfile::tempdir().expect("tạm");
        for f in ["b.txt", "A/z", "a_b", "a/Y", "_x", "sce_sys/keystone", "decrypted/x", "e/._x", ".DS_Store", "Drop/me"] {
            put(t.path(), f, "1");
        }
        let tree = walk(t.path(), &["DROP"]);
        assert_eq!(tree.files.iter().map(|f| f.rel.as_str()).collect::<Vec<_>>(), ["_x", "A/Y", "A/z", "a_b", "b.txt", "sce_sys/keystone"]);
        assert_eq!(tree.empty_dirs, ["e"]);
        assert_eq!(tree.excluded.len(), 4);
    }

    #[test]
    fn added_file_takes_its_place_in_the_order() {
        let t = tempfile::tempdir().expect("tạm");
        for f in ["a", "sce_sys/icon0.png", "sce_sys/trophy2/x", "z", "e/.DS_Store"] {
            put(t.path(), f, "1");
        }
        let mut tree = walk(t.path(), &[]);
        tree.add("sce_sys/param.json", &t.path().join("a")).expect("thêm");
        assert_eq!(tree.files.iter().map(|f| f.rel.as_str()).collect::<Vec<_>>(), ["a", "sce_sys/icon0.png", "sce_sys/param.json", "sce_sys/trophy2/x", "z"]);
        tree.add("e/f", &t.path().join("a")).expect("thêm");
        assert!(tree.empty_dirs.is_empty());
    }
}
