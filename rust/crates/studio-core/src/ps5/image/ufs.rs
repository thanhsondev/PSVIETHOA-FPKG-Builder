//! Ảnh UFS2 (`.ffpkg`): mượn bộ đọc của `download0.dat`, thêm vị trí từng tệp để nhiều luồng đọc cùng lúc.

use std::{
    collections::HashMap,
    sync::Arc,
    time::{Duration, SystemTime},
};

use super::{
    Data, Item, What,
    source::{Cursor, Extents, Source},
};
use crate::{
    Error, Result,
    ps5::ufs2::{self, NodeKind},
};

pub(super) struct Ufs {
    image: ufs2::Image<Cursor>,
    len: u64,
    /// Thư mục vừa đọc: các tệp trong đó được hỏi lần lượt.
    dir: Option<String>,
    files: HashMap<String, Vec<(Option<u64>, u64)>>,
}

impl Ufs {
    pub(super) fn open(source: Arc<dyn Source>) -> Result<Self> {
        let len = source.len();
        Ok(Self { image: ufs2::Image::new(Cursor::new(source), len, "ảnh UFS2")?, len, dir: None, files: HashMap::new() })
    }

    pub(super) fn items(&mut self) -> Result<Vec<Item<()>>> {
        let tree = self.image.tree()?;
        let mut out = Vec::new();
        tree.visit(&mut |node| {
            let path = node.path.trim_start_matches('/');
            if path.is_empty() {
                return;
            }
            let what = match node.kind {
                NodeKind::Directory => What::Dir,
                NodeKind::File => What::File(()),
                NodeKind::Link => What::Link,
            };
            let modified = u64::try_from(node.modified).ok().and_then(|s| SystemTime::UNIX_EPOCH.checked_add(Duration::from_secs(s)));
            out.push(Item { path: path.to_owned(), size: node.size, modified, what });
        });
        Ok(out)
    }

    pub(super) fn data(&mut self, path: &str, size: u64) -> Result<Data> {
        let (dir, name) = path.rsplit_once('/').unwrap_or(("", path));
        if self.dir.as_deref() != Some(dir) {
            self.files = self.image.runs(dir)?.into_iter().collect();
            self.dir = Some(dir.to_owned());
        }
        let runs = self.files.get(name).ok_or_else(|| Error::corrupt(format!("không đọc được chỗ nằm của {path}")))?;
        Ok(Data::Plain(Extents::new(runs.iter().copied(), size, size, self.len)?))
    }
}
