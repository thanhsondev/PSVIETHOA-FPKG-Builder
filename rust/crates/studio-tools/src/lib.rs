//! Các bộ công cụ ngoài: SDK Sony, chương trình đóng PKG PS4, payload garlic.
//!
//! Chúng nằm sẵn trong exe và được bung ra ở lần đầu cần tới. Thứ tự tìm: biến môi trường, bản nhúng, rồi thư mục
//! `tools` cạnh tệp exe (khi exe được dựng mà không có `dist/tools`).

use std::{
    env, fs,
    io::{self, Read as _},
    path::{Path, PathBuf},
    sync::{Mutex, PoisonError},
};

use studio_core::{Error, Result, ps4::build::Engine, ps5::fpkg::Toolkit};

include!(concat!(env!("OUT_DIR"), "/list.rs"));
static PACKED: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/tools.zst"));

/// Đã đối chiếu nội dung trong lần chạy này; sau đó chỉ cần xem tệp có còn đủ không.
static CHECKED: Mutex<bool> = Mutex::new(false);

/// # Errors
/// Không bung được bộ công cụ, hoặc thiếu Publishing Tools.
pub fn sony_sdk() -> Result<Toolkit> {
    Toolkit::open(&locate("PSVIETHOA_SONY_SDK", "sony-sdk")?)
}

/// # Errors
/// Không bung được bộ công cụ, hoặc `orbis-pub-cmd` không đúng bản đi kèm.
pub fn ps4_engine() -> Result<Engine> {
    Engine::open(&locate("PSVIETHOA_PS4_ENGINE", "ps4")?)
}

/// # Errors
/// Không bung được bộ công cụ, hoặc không đọc được tệp.
pub fn garlic() -> Result<Vec<u8>> {
    let path = locate("PSVIETHOA_GARLIC_ELF", "garlic-savemgr.elf")?;
    fs::read(&path).map_err(|e| io_error(&path, e))
}

fn locate(variable: &str, name: &str) -> Result<PathBuf> {
    if let Some(given) = env::var_os(variable) {
        return Ok(given.into());
    }
    if FILES.is_empty() {
        return Ok(env::current_exe().unwrap_or_default().with_file_name("tools").join(name));
    }
    let dir = home().join(format!("tools-{ID}"));
    let mut checked = CHECKED.lock().unwrap_or_else(PoisonError::into_inner);
    if !*checked || !complete(&dir) {
        unpack(&dir)?;
        *checked = true;
    }
    Ok(dir.join(name))
}

/// Chương trình của Sony không chịu đường dẫn có dấu, nên tên user có dấu thì dùng `ProgramData`.
fn home() -> PathBuf {
    let base = |name: &str| env::var_os(name).map(PathBuf::from).filter(|p| p.to_str().is_some_and(str::is_ascii));
    match (base("LOCALAPPDATA"), base("ProgramData")) {
        (Some(local), _) => local.join(r"PSVIETHOA\Studio3"),
        (None, Some(shared)) => shared.join("PSVIETHOA"),
        (None, None) => env::temp_dir().join("PSVIETHOA"),
    }
}

fn complete(dir: &Path) -> bool {
    FILES.iter().all(|(name, size)| fs::metadata(dir.join(name)).is_ok_and(|m| m.len() == *size as u64))
}

/// Ghi những tệp còn thiếu hoặc sai nội dung; tệp đúng rồi thì để yên, vì có thể đang chạy.
fn unpack(dir: &Path) -> Result<()> {
    let mut packed = zstd::Decoder::new(PACKED).map_err(|e| io_error(dir, e))?;
    for (name, size) in FILES {
        let path = dir.join(name);
        let mut data = vec![0; *size];
        packed.read_exact(&mut data).map_err(|e| io_error(&path, e))?;
        let same = || fs::read(&path).is_ok_and(|old| old == data);
        if same() {
            continue;
        }
        // Studio và bản dòng lệnh có thể cùng bung một lúc: bên kia ghi xong trước cũng được.
        match write(&path, &data) {
            Err(_) if same() => {}
            result => result.map_err(|e| io_error(&path, e))?,
        }
    }
    Ok(())
}

fn write(path: &Path, data: &[u8]) -> io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let mut temp = path.as_os_str().to_owned();
    temp.push(format!(".{:x}.vhnew", std::process::id()));
    let temp = PathBuf::from(temp);
    fs::write(&temp, data).and_then(|()| fs::rename(&temp, path)).inspect_err(|_| {
        let _ = fs::remove_file(&temp);
    })
}

fn io_error(path: &Path, source: io::Error) -> Error {
    Error::Io { what: path.display().to_string(), source }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn times(dir: &Path) -> Vec<std::time::SystemTime> {
        FILES.iter().map(|(n, _)| fs::metadata(dir.join(n)).and_then(|m| m.modified()).expect("đủ tệp")).collect()
    }

    #[test]
    fn unpacked_tools_match_the_originals_and_open() {
        if FILES.is_empty() {
            return;
        }
        let dir = tempfile::tempdir().expect("tạm");
        assert!(!complete(dir.path()));
        unpack(dir.path()).expect("bung");
        assert!(complete(dir.path()));
        let source = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../dist/tools");
        for (name, _) in FILES {
            assert!(fs::read(dir.path().join(name)).expect("bản bung") == fs::read(source.join(name)).expect("bản gốc"), "{name}");
        }
        Toolkit::open(&dir.path().join("sony-sdk")).expect("SDK Sony");
        Engine::open(&dir.path().join("ps4")).expect("bộ PS4");
        assert!(fs::read(dir.path().join("garlic-savemgr.elf")).expect("garlic").starts_with(b"\x7FELF"));
    }

    #[test]
    fn only_missing_or_damaged_files_are_written_again() {
        let [first, second, ..] = FILES else { return };
        let dir = tempfile::tempdir().expect("tạm");
        unpack(dir.path()).expect("bung");
        let before = times(dir.path());
        unpack(dir.path()).expect("bung lại");
        assert_eq!(before, times(dir.path()), "tệp đúng thì không ghi lại");

        fs::remove_file(dir.path().join(first.0)).expect("xoá");
        fs::write(dir.path().join(second.0), vec![0; second.1]).expect("làm hỏng");
        assert!(!complete(dir.path()));
        unpack(dir.path()).expect("sửa");
        let source = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../dist/tools");
        for (name, _) in [first, second] {
            assert_eq!(fs::read(dir.path().join(name)).expect("bản sửa"), fs::read(source.join(name)).expect("bản gốc"));
        }
        assert_eq!(before[2..], times(dir.path())[2..]);
    }

    #[test]
    fn a_file_in_use_is_left_alone() {
        let [first, ..] = FILES else { return };
        let dir = tempfile::tempdir().expect("tạm");
        unpack(dir.path()).expect("bung");
        let _open = fs::File::open(dir.path().join(first.0)).expect("mở");
        unpack(dir.path()).expect("không đụng tệp đang dùng");
    }
}
