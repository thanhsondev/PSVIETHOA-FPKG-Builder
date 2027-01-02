//! Bí danh ASCII cho Publishing Tools: chương trình này không mở được đường dẫn có dấu tiếng Việt, nên thư mục đó
//! được nối (junction) vào một chỗ tên ASCII trong lúc đóng gói.

use std::{
    fs,
    os::windows::{
        ffi::OsStrExt as _,
        fs::{MetadataExt as _, OpenOptionsExt as _},
        io::AsRawHandle as _,
    },
    path::{Path, PathBuf},
    sync::atomic::{AtomicU32, Ordering},
};

use crate::{Error, Result, error::IoContext as _, fsutil::full_path, text::fold_case};

const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
const PREFIX: &str = "psviethoa-sdk-";
/// Hàng chờ đóng nhiều gói cùng lúc: mỗi lượt một thư mục riêng.
static NEXT: AtomicU32 = AtomicU32::new(0);

pub(crate) fn is_ascii(path: &Path) -> bool {
    path.to_str().is_some_and(str::is_ascii)
}

/// Gỡ mọi junction khi bị huỷ.
pub(crate) struct Aliases {
    bases: Vec<PathBuf>,
    folder: Option<PathBuf>,
    map: Vec<(PathBuf, PathBuf)>,
}

impl Aliases {
    /// `bases`: nơi có thể đặt junction, thử lần lượt (ổ exFAT không làm được).
    pub(crate) fn new(bases: impl IntoIterator<Item = PathBuf>) -> Self {
        let bases: Vec<_> = bases.into_iter().filter(|b| is_ascii(b)).collect();
        bases.iter().for_each(|b| remove_stale(b));
        Self { bases, folder: None, map: Vec::new() }
    }

    pub(crate) fn add(&mut self, real: &Path, name: &str) -> Result<()> {
        let real = full_path(real)?;
        if is_ascii(&real) || self.map.iter().any(|(r, _)| same(r, &real)) {
            return Ok(());
        }
        let mut failures = Vec::new();
        let candidates = self.folder.clone().map_or_else(
            || {
                let own = format!("{PREFIX}{:x}-{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed));
                self.bases.iter().map(|b| b.join(&own)).collect()
            },
            |f| vec![f],
        );
        for folder in candidates {
            let alias = folder.join(name);
            match fs::create_dir_all(&folder).at(&folder).and_then(|()| create_junction(&alias, &real)) {
                Ok(()) => {
                    self.folder = Some(folder);
                    self.map.push((real, alias));
                    return Ok(());
                }
                Err(e) => {
                    failures.push(e.to_string());
                    let _ = fs::remove_dir(&folder);
                }
            }
        }
        Err(Error::invalid(format!(
            "SDK Sony không mở được đường dẫn có dấu {} và không tạo được bí danh ({}). Đổi sang thư mục tên không dấu.",
            real.display(),
            failures.join("; ")
        )))
    }

    /// Đường dẫn đưa cho SDK.
    pub(crate) fn map(&self, path: &Path) -> PathBuf {
        for (real, alias) in &self.map {
            // So theo từng phần nên "D:\Trò" không khớp nhầm "D:\Trò 2".
            let mut rest = path.components();
            if real.components().all(|r| rest.next().is_some_and(|p| same(p.as_ref(), r.as_ref()))) {
                return alias.join(rest.as_path());
            }
        }
        path.to_owned()
    }
}

impl Drop for Aliases {
    fn drop(&mut self) {
        // Với junction, remove_dir chỉ gỡ điểm nối, không đụng thư mục thật.
        for (_, alias) in &self.map {
            let _ = fs::remove_dir(alias);
        }
        if let Some(folder) = &self.folder {
            let _ = fs::remove_dir(folder);
        }
    }
}

fn same(a: &Path, b: &Path) -> bool {
    a == b || fold_case(&a.to_string_lossy()) == fold_case(&b.to_string_lossy())
}

/// Junction còn sót của lần chạy bị tắt ngang. Chỉ gỡ điểm nối và thư mục rỗng mang tên của mình.
fn remove_stale(base: &Path) {
    let own = format!("{PREFIX}{:x}-", std::process::id());
    for folder in fs::read_dir(base).into_iter().flatten().flatten() {
        let name = folder.file_name().to_string_lossy().into_owned();
        let old = folder.metadata().and_then(|m| m.modified()).is_ok_and(|t| t.elapsed().is_ok_and(|e| e.as_secs() > 3 * 24 * 3600));
        if !name.starts_with(PREFIX) || name.starts_with(&own) || !old {
            continue;
        }
        for entry in fs::read_dir(folder.path()).into_iter().flatten().flatten() {
            if entry.metadata().is_ok_and(|m| m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0) {
                let _ = fs::remove_dir(entry.path());
            }
        }
        let _ = fs::remove_dir(folder.path());
    }
}

fn create_junction(at: &Path, target: &Path) -> Result<()> {
    fs::create_dir(at).at(at)?;
    let made = set_mount_point(at, target).and_then(|()| fs::read_dir(at)).map(drop);
    made.inspect_err(|_| {
        let _ = fs::remove_dir(at);
    })
    .at(at)
}

fn set_mount_point(at: &Path, target: &Path) -> std::io::Result<()> {
    use windows_sys::Win32::{
        Storage::FileSystem::{FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT},
        System::{IO::DeviceIoControl, Ioctl::FSCTL_SET_REPARSE_POINT},
    };
    const IO_REPARSE_TAG_MOUNT_POINT: u32 = 0xA000_0003;

    let wide = |s: &Path| s.as_os_str().encode_wide().flat_map(u16::to_le_bytes).collect::<Vec<_>>();
    let print = wide(target);
    if target.to_string_lossy().starts_with(r"\\") {
        return Err(std::io::Error::other("junction không trỏ được vào ổ mạng"));
    }
    let mut substitute: Vec<u8> = r"\??\".encode_utf16().flat_map(u16::to_le_bytes).collect();
    substitute.extend(&print);
    let field = |n: usize| u16::try_from(n).map(u16::to_le_bytes).map_err(|_| std::io::Error::other("đường dẫn quá dài"));
    let mut data = IO_REPARSE_TAG_MOUNT_POINT.to_le_bytes().to_vec();
    data.extend(field(8 + substitute.len() + 2 + print.len() + 2)?);
    data.extend([0, 0]);
    for n in [0, substitute.len(), substitute.len() + 2, print.len()] {
        data.extend(field(n)?);
    }
    for text in [&substitute, &print] {
        data.extend(text);
        data.extend([0, 0]);
    }
    let dir = fs::OpenOptions::new().write(true).custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT).open(at)?;
    let length = u32::try_from(data.len()).map_err(|_| std::io::Error::other("đường dẫn quá dài"))?;
    let mut returned = 0;
    #[expect(unsafe_code, reason = "thư viện chuẩn chưa có hàm tạo junction")]
    // SAFETY: `dir` còn mở suốt lời gọi, `data` dài đúng `length` byte, `returned` ghi được; không dùng vùng đệm ra lẫn OVERLAPPED.
    let ok =
        unsafe { DeviceIoControl(dir.as_raw_handle(), FSCTL_SET_REPARSE_POINT, data.as_ptr().cast(), length, std::ptr::null_mut(), 0, &raw mut returned, std::ptr::null_mut()) };
    if ok == 0 { Err(std::io::Error::last_os_error()) } else { Ok(()) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accented_folder_is_reachable_through_the_alias_until_dropped() {
        let t = tempfile::tempdir().expect("tạm");
        let real = t.path().join("Trò chơi");
        fs::create_dir(&real).expect("mkdir");
        fs::write(real.join("a.txt"), "x").expect("ghi");
        let mut aliases = Aliases::new([t.path().to_owned()]);
        aliases.add(&real, "src").expect("nối");
        aliases.add(&real, "src").expect("lần hai không làm gì");
        let through = aliases.map(&real.join("a.txt"));
        assert!(is_ascii(&through) && through.ends_with("src/a.txt"));
        assert_eq!(fs::read(&through).expect("đọc qua bí danh"), b"x");
        let other = t.path().join("Trò chơi 2/x");
        assert_eq!(aliases.map(&other), other);
        drop(aliases);
        assert!(fs::read(&through).is_err());
        assert_eq!(fs::read(real.join("a.txt")).expect("thư mục thật còn nguyên"), b"x");
        assert_eq!(fs::read_dir(t.path()).expect("liệt kê").count(), 1);
    }

    #[test]
    fn ascii_folder_needs_no_alias() {
        let mut aliases = Aliases::new([]);
        aliases.add(Path::new(r"D:\game"), "src").expect("không cần nối");
        assert_eq!(aliases.map(Path::new(r"D:\game\x")), Path::new(r"D:\game\x"));
        assert!(aliases.add(Path::new(r"D:\trò"), "src").is_err());
    }
}
