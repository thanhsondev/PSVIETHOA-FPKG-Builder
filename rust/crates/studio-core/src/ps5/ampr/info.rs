//! Đọc một thư mục game: đã đóng ZSTD chưa, có gì bên trong, có hỏng không.

use std::{
    collections::HashSet,
    fs::{self, File},
    io::Read as _,
    path::{Path, PathBuf},
};

use serde_json::Value;

use super::{EmuReport, INDEX_NAME, Index, RuntimeKind, VOLUME_HEADER, emu_index, is_pack_name, rules::is_lz4_index, runtime, volume_name};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{full_path, walk},
    text::{cmp_ordinal, fold_case, group_digits},
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EntryKind {
    Loose,
    Packed,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub path: String,
    pub size: u64,
    pub kind: EntryKind,
}

#[derive(Debug, Clone)]
pub struct Info {
    pub folder: PathBuf,
    pub title: String,
    pub title_id: String,
    pub content_version: String,
    pub index: Option<Index>,
    /// Mọi file thật trên ổ, gồm cả index và volume.
    pub loose: Vec<Entry>,
    pub empty_dirs: Vec<String>,
    pub runtime: RuntimeKind,
    pub runtime_note: String,
    /// Lý do gói không dùng được; `None` = lành.
    pub problem: Option<String>,
    pub emu: EmuReport,
}

/// Thư mục có dấu hiệu của game PS5.
#[must_use]
pub fn looks_like_game(dir: &Path) -> bool {
    ["eboot.bin", "sce_sys/param.json", INDEX_NAME].iter().any(|n| dir.join(n).is_file())
}

impl Info {
    pub fn read(folder: &Path) -> Result<Self> {
        let folder = full_path(folder)?;
        if !folder.is_dir() {
            return Err(Error::invalid(format!("Không thấy thư mục {}", folder.display())));
        }
        let tree = walk(&folder)?;
        let loose: Vec<Entry> = tree.files.into_iter().map(|f| Entry { path: f.rel, size: f.size, kind: EntryKind::Loose }).collect();
        let index_path = folder.join(INDEX_NAME);
        let index = if index_path.is_file() { Some(Index::decode(&fs::read(&index_path).at(&index_path)?)?) } else { None };
        let problem = match &index {
            Some(ix) => find_problem(&folder, ix, &loose)?,
            None => loose.iter().any(|e| is_lz4_index(&e.path)).then(|| "game đóng gói LZ4 (ampr_assets.index) — chỉ đọc được gói ZSTD".to_owned()),
        };
        let (runtime, runtime_note) = runtime::classify(&folder)?;
        let param = Param::read(&folder);
        let mut info = Self {
            folder,
            title: param.title,
            title_id: param.title_id,
            content_version: param.version,
            index,
            loose,
            empty_dirs: tree.empty_dirs,
            runtime,
            runtime_note,
            problem,
            emu: EmuReport::default(),
        };
        if info.packed() {
            info.emu = emu_index::check(&info);
        }
        Ok(info)
    }

    #[must_use]
    pub fn packed(&self) -> bool {
        self.index.is_some()
    }

    /// Index để giải / vá; lỗi rõ ràng nếu game chưa đóng hoặc gói hỏng.
    pub fn usable_index(&self) -> Result<&Index> {
        if let Some(problem) = &self.problem {
            return Err(Error::corrupt(problem.clone()));
        }
        self.index.as_ref().ok_or_else(|| Error::invalid(format!("Thư mục chưa đóng ZSTD (không có {INDEX_NAME}).")))
    }

    /// File rời thật, không tính index và volume.
    pub fn loose_files(&self) -> impl Iterator<Item = &Entry> {
        self.loose.iter().filter(|e| !is_pack_name(&e.path))
    }

    #[must_use]
    pub fn disk_bytes(&self) -> u64 {
        self.loose.iter().map(|e| e.size).sum()
    }

    /// Mọi file của game như khi chưa đóng gói.
    #[must_use]
    pub fn entries(&self) -> Vec<Entry> {
        let packed = self.index.iter().flat_map(|ix| &ix.files).map(|f| Entry { path: f.path.clone(), size: f.size, kind: EntryKind::Packed });
        let mut all: Vec<Entry> = self.loose_files().cloned().chain(packed).collect();
        all.sort_by(|a, b| cmp_ordinal(&a.path, &b.path));
        all
    }
}

fn find_problem(folder: &Path, index: &Index, loose: &[Entry]) -> Result<Option<String>> {
    for (id, &expected) in index.volume_sizes.iter().enumerate() {
        let name = volume_name(id);
        let path = folder.join(&name);
        if !path.is_file() {
            return Ok(Some(format!("thiếu {name}")));
        }
        let mut file = File::open(&path).at(&path)?;
        let len = file.metadata().at(&path)?.len();
        if len != expected {
            return Ok(Some(format!("{name} dài {} byte, index ghi {}", group_digits(len), group_digits(expected))));
        }
        let mut header = [0; VOLUME_HEADER];
        file.read_exact(&mut header).at(&path)?;
        if let Err(e) = index.check_volume_header(id, &header) {
            return Ok(Some(e.to_string()));
        }
    }
    let packed: HashSet<String> = index.files.iter().map(|f| fold_case(&f.path)).collect();
    Ok(loose.iter().find(|e| packed.contains(&fold_case(&e.path))).map(|e| format!("file vừa rời vừa nằm trong gói: {}", e.path)))
}

#[derive(Default)]
struct Param {
    title: String,
    title_id: String,
    version: String,
}

impl Param {
    /// Tên game chỉ để hiện: param.json thiếu hay hỏng thì để trống, không chặn việc.
    fn read(folder: &Path) -> Self {
        let Ok(data) = fs::read(folder.join("sce_sys").join("param.json")) else { return Self::default() };
        let data = data.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&data);
        let Ok(root) = serde_json::from_slice::<Value>(data) else { return Self::default() };
        let text = |v: &Value| v.as_str().unwrap_or_default().to_owned();
        let localized = &root["localizedParameters"];
        let default = localized["defaultLanguage"].as_str().unwrap_or("en-US");
        let title = [default, "en-US", "en-GB"].iter().map(|l| text(&localized[*l]["titleName"])).find(|t| !t.is_empty());
        Self { title: title.unwrap_or_default(), title_id: text(&root["titleId"]), version: text(&root["contentVersion"]) }
    }
}
