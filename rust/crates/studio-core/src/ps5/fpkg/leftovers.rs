//! Những gì máy dump và bộ giả lập để lại trong thư mục game: bỏ thứ thừa, giữ chỗ gắn DLC.

use std::{
    fs,
    path::{Path, PathBuf},
};

use memchr::memmem;

use crate::{Result, error::IoContext as _, fsutil::open_read};

/// Thư mục con trực tiếp, xếp theo tên. Đọc lỗi thì coi như không có: chỉ là bước dọn thêm.
fn dirs(path: &Path) -> Vec<String> {
    let mut names: Vec<_> =
        fs::read_dir(path).into_iter().flatten().flatten().filter(|e| e.file_type().is_ok_and(|t| t.is_dir())).filter_map(|e| e.file_name().into_string().ok()).collect();
    names.sort_by_key(|n| n.to_ascii_lowercase());
    names
}

fn child(parent: &Path, name: &str) -> Option<String> {
    dirs(parent).into_iter().find(|d| d.eq_ignore_ascii_case(name))
}

/// Bản gốc mà công cụ hạ firmware cất lại trước khi thay tệp.
const FIRMWARE_BACKUP: &str = "_fw900_backup_";

/// `_DUBLEX_`, bản sao lưu của công cụ hạ firmware, và `Saved` mà Unreal ghi ra lúc chạy (cạnh `Content/Paks`, hoặc trong `Engine`).
pub(super) fn find(app: &Path) -> Vec<String> {
    let mut out = Vec::new();
    for name in dirs(app) {
        let dir = app.join(&name);
        let is_backup = name.get(..FIRMWARE_BACKUP.len()).is_some_and(|p| p.eq_ignore_ascii_case(FIRMWARE_BACKUP));
        if is_backup || name.eq_ignore_ascii_case("_DUBLEX_") {
            out.push(name);
            continue;
        }
        let Some(saved) = child(&dir, "Saved") else { continue };
        if name.eq_ignore_ascii_case("Engine") {
            let only_saved = fs::read_dir(&dir).is_ok_and(|d| d.count() == 1);
            out.push(if only_saved { name } else { format!("{name}/{saved}") });
        } else if child(&dir, "Content").is_some_and(|c| child(&dir.join(c), "Paks").is_some()) {
            out.push(format!("{name}/{saved}"));
        }
    }
    out
}

/// Tệp của bộ giả lập DLC có trong thư mục.
pub(super) fn dlc_emulator(app: &Path) -> Vec<String> {
    let modules = ["libSceAppContent", "libSceNpEntitlementAccess", "libSceGameUpdate"];
    let paths = ["fakelib", "fakelib2"].iter().flat_map(|dir| modules.iter().flat_map(move |m| [".sprx", ".prx"].map(|ext| format!("{dir}/{m}{ext}"))));
    std::iter::once("dlc_emu.ini".to_owned()).chain(paths).filter(|rel| app.join(rel).is_file()).collect()
}

/// Một mục DLC trong dlc_emu.ini.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DlcEntry {
    pub content_id: String,
    pub status: String,
    pub mount: Option<String>,
    pub section: String,
}

impl DlcEntry {
    /// Mục có gói riêng; ini đời đầu không ghi tên khối. PSAL và các loại khác chỉ là quyền.
    #[must_use]
    pub fn is_addcont(&self) -> bool {
        self.section.is_empty() || self.section.eq_ignore_ascii_case("PSAC")
    }

    /// Đường dẫn trong thư mục game của `/app0/…`.
    #[must_use]
    pub fn mount_rel(&self) -> Option<String> {
        let mount = self.mount.as_deref()?.replace('\\', "/");
        let rest = mount.get(..6).filter(|p| p.eq_ignore_ascii_case("/app0/")).map(|_| &mount[6..])?;
        let parts: Vec<_> = rest.split('/').filter(|p| !p.is_empty()).collect();
        let ok = !parts.is_empty() && parts.iter().all(|p| *p != "." && *p != ".." && !p.contains(['<', '>', ':', '"', '|', '?', '*']));
        ok.then(|| parts.join("/"))
    }
}

/// `dlc_emu.ini`; không có tệp thì danh sách rỗng.
pub fn read_dlc_ini(app: &Path) -> Vec<DlcEntry> {
    fs::read(app.join("dlc_emu.ini")).map(|b| parse_dlc_ini(&String::from_utf8_lossy(&b))).unwrap_or_default()
}

/// Nội dung của `dlc_emu.ini`.
pub fn parse_dlc_ini(text: &str) -> Vec<DlcEntry> {
    let mut out: Vec<DlcEntry> = Vec::new();
    let blank = |section: &str| DlcEntry { content_id: String::new(), status: String::new(), mount: None, section: section.to_owned() };
    let mut current = blank("");
    let mut flush = |entry: DlcEntry| {
        if !entry.content_id.is_empty() && !out.iter().any(|e| e.content_id.eq_ignore_ascii_case(&entry.content_id)) {
            out.push(entry);
        }
    };
    for line in text.trim_start_matches('\u{feff}').lines().map(str::trim) {
        if line.starts_with('[') {
            let next = blank(line.trim_matches(['[', ']', ' ']));
            flush(std::mem::replace(&mut current, next));
        } else if let Some((key, value)) = line.split_once('=').filter(|_| !line.starts_with([';', '#'])) {
            let value = value.trim().to_owned();
            match key.trim().to_ascii_lowercase().as_str() {
                "content_id" => current.content_id = value,
                "download_status" => current.status = value,
                "mount_point" => current.mount = Some(value).filter(|v| !v.is_empty()),
                _ => {}
            }
        }
    }
    flush(current);
    out
}

/// Thư mục gắn DLC: có thật trên ổ (giữ kể cả khi rỗng) và bị thiếu.
pub(super) fn dlc_mounts(roots: &[&Path]) -> (Vec<String>, Vec<String>) {
    let ini = roots.iter().rev().find(|r| r.join("dlc_emu.ini").is_file()).map(|r| read_dlc_ini(r)).unwrap_or_default();
    let resolve = |rel: &str| {
        roots.iter().find_map(|root| {
            rel.split('/').try_fold((PathBuf::from(root), Vec::new()), |(dir, mut names), part| {
                let name = child(&dir, part)?;
                names.push(name.clone());
                Some((dir.join(name), names))
            })
        })
    };
    let (mut existing, mut missing) = (Vec::<String>::new(), Vec::<String>::new());
    let add = |list: &mut Vec<String>, path: String| {
        if !list.iter().any(|p| p.eq_ignore_ascii_case(&path)) {
            list.push(path);
        }
    };
    for rel in ini.iter().filter_map(DlcEntry::mount_rel) {
        match resolve(&rel) {
            Some((_, names)) => add(&mut existing, names.join("/")),
            None => add(&mut missing, rel),
        }
    }
    // Mục không ghi mount_point thì bộ giả lập gắn ở /app0/addcontN.
    for name in roots.iter().flat_map(|r| dirs(r)) {
        if name.get(..7).is_some_and(|p| p.eq_ignore_ascii_case("addcont")) && name.len() > 7 && name[7..].bytes().all(|b| b.is_ascii_digit()) {
            add(&mut existing, name);
        }
    }
    (existing, missing)
}

/// Game gọi thư viện AMPR của PS5.
pub(super) fn uses_ampr(app: &Path) -> Result<bool> {
    use std::io::Read as _;
    const SCAN: u64 = 64 << 20;
    let eboot = app.join("eboot.bin");
    if !eboot.is_file() {
        return Ok(false);
    }
    let mut data = Vec::new();
    open_read(&eboot)?.take(SCAN).read_to_end(&mut data).at(&eboot)?;
    Ok(memmem::find(&data, b"libSceAmpr").is_some())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tree(dirs: &[&str]) -> tempfile::TempDir {
        let t = tempfile::tempdir().expect("tạm");
        for d in dirs {
            fs::create_dir_all(t.path().join(d)).expect("mkdir");
        }
        t
    }

    #[test]
    fn only_runtime_leftovers_are_dropped() {
        let t = tree(&["_dublex_", "Engine/Saved", "Game/Saved", "Game/Content/Paks", "Other/Saved"]);
        assert_eq!(find(t.path()), ["_dublex_", "Engine", "Game/Saved"]);
        fs::create_dir(t.path().join("Engine/Content")).expect("mkdir");
        assert_eq!(find(t.path())[1], "Engine/Saved");
    }

    #[test]
    fn firmware_backups_are_dropped_only_at_the_top() {
        let t = tree(&["_FW900_backup_20261124-175152", "_fw900_alt_normal_9.00", "data/_fw900_backup_1", "fw900_backup_x"]);
        assert_eq!(find(t.path()), ["_FW900_backup_20261124-175152"]);
    }

    #[test]
    fn dlc_mount_folders_are_found_or_reported_missing() {
        let t = tree(&["DLC/One", "addcont3", "addcontX"]);
        let ini = "; chú thích\r\n[PSAC]\r\ncontent_id = A\r\nmount_point=/app0/dlc/one/\r\n[PSAC]\ncontent_id=B\nmount_point=/app0/two\n[PSAC]\ncontent_id=C\nmount_point=/app0/../x\n[x]\ncontent_id=a\n";
        fs::write(t.path().join("dlc_emu.ini"), ini).expect("ghi");
        assert_eq!(read_dlc_ini(t.path()).len(), 3);
        assert_eq!(dlc_mounts(&[t.path()]), (vec!["DLC/One".to_owned(), "addcont3".to_owned()], vec!["two".to_owned()]));
        assert_eq!(dlc_emulator(t.path()), ["dlc_emu.ini"]);
    }
}
