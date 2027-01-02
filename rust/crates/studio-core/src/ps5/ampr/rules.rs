//! Tên file và luật để rời.

use std::{io::Read as _, path::Path};

use super::{EMU_INDEX_NAME, INDEX_NAME, JOURNAL_NAME, LOG_NAMES, RUNTIME_PATH};

const LZ4_INDEX: &str = "ampr_assets.index";
const LOOSE_EXTENSIONS: [&str; 5] = ["elf", "self", "prx", "sprx", "ini"];
/// ELF, SELF PS4, SELF PS5.
const EXECUTABLE_MAGIC: [[u8; 4]; 3] = [[0x7F, 0x45, 0x4C, 0x46], [0x4F, 0x15, 0x3D, 0x1D], [0x54, 0x14, 0xF5, 0xEE]];

#[must_use]
pub fn volume_name(id: usize) -> String {
    format!("ampr_zstd-{id:03}.pak")
}

pub(super) fn is(path: &str, name: &str) -> bool {
    path.eq_ignore_ascii_case(name)
}

pub(super) fn is_lz4_index(path: &str) -> bool {
    is(path, LZ4_INDEX)
}

/// Nhật ký runtime ghi lúc chơi: không thuộc về game.
pub(super) fn is_runtime_log(path: &str) -> bool {
    is(path, JOURNAL_NAME) || LOG_NAMES.iter().any(|n| is(path, n))
}

/// File của gói zstd ở gốc game (`ampr_zstd.index`, `ampr_zstd-*.pak`).
#[must_use]
pub fn is_pack_name(rel: &str) -> bool {
    if rel.contains('/') {
        return false;
    }
    let p = rel.to_ascii_lowercase();
    p == INDEX_NAME || (p.starts_with("ampr_zstd-") && p.ends_with(".pak"))
}

/// File luôn để rời: máy / runtime nạp trước (hoặc ngoài) lớp gói.
#[must_use]
pub fn always_loose(path: &str) -> bool {
    let name = path.rsplit('/').next().unwrap_or(path);
    let extension = name.rsplit_once('.').map(|(_, e)| e);
    let system_dir = path.split_once('/').is_some_and(|(first, _)| {
        let first = first.to_ascii_lowercase();
        first == "sce_sys" || first == "sce_module" || first.starts_with("fakelib")
    });
    is(name, "eboot.bin")
        || extension.is_some_and(|e| LOOSE_EXTENSIONS.iter().any(|x| is(e, x)))
        || system_dir
        || is_runtime_log(path)
        || [LZ4_INDEX, "ampr_assets.index.crc", "ampr_assets.index.runtime", EMU_INDEX_NAME, RUNTIME_PATH].iter().any(|a| is(path, a))
}

/// File chạy thứ hai ở gốc game (vd `tllr-boot.bin` của Uncharted): máy khởi động thẳng từ đĩa nên không được vào gói.
#[must_use]
pub fn is_root_launcher(rel: &str, full: &Path) -> bool {
    if rel.contains('/') || !rel.to_ascii_lowercase().ends_with(".bin") {
        return false;
    }
    let mut magic = [0; 4];
    // Không đọc được thì coi như file thường; bước đóng gói sẽ báo lỗi rõ ràng khi mở lại.
    std::fs::File::open(full).and_then(|mut f| f.read_exact(&mut magic)).is_ok() && EXECUTABLE_MAGIC.contains(&magic)
}

pub(super) fn valid_path(path: &str) -> bool {
    !path.is_empty() && !path.contains(['\\', '\0']) && path.split('/').all(|p| !matches!(p, "" | "." | ".."))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn system_files_stay_loose() {
        for p in ["eboot.bin", "sub/EBOOT.BIN", "a/x.PRX", "sce_sys/param.json", "Fakelib_b/x.dat", "dlc_emu.ini", "ampr_emu.index", "apr_emu.log"] {
            assert!(always_loose(p), "{p}");
        }
        for p in ["data/x.pak", "sce_sys", "sce_sysx/a", "prx", "data/ampr_emu.index", "movie.bin"] {
            assert!(!always_loose(p), "{p}");
        }
    }

    #[test]
    fn pack_names_only_match_at_the_root() {
        assert!(is_pack_name("AMPR_ZSTD-000.PAK"));
        assert!(is_pack_name("ampr_zstd.index"));
        assert!(!is_pack_name("data/ampr_zstd-000.pak"));
        assert!(!is_pack_name("ampr_zstd-000.pak.vhnew"));
    }

    #[test]
    fn paths_with_dot_segments_are_rejected() {
        for p in ["", "/a", "a//b", "a/../b", "./a", "a\\b", "a\0b", "a/"] {
            assert!(!valid_path(p), "{p:?}");
        }
        assert!(valid_path("a/.b/c..d"));
    }
}
