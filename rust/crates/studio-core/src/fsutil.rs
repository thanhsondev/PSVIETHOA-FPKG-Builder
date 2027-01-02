//! Đọc / ghi file kiểu Windows: duyệt cây, đọc theo vị trí, chép giữ ngày sửa.

use std::{
    fs::{self, File, OpenOptions},
    io::{self, Read as _, Write as _},
    os::windows::fs::{FileExt as _, MetadataExt as _, OpenOptionsExt as _},
    path::{Component, Path, PathBuf},
};

use crate::{
    Error, Result,
    error::IoContext as _,
    job::CancelToken,
    text::{cmp_ordinal, format_size},
};

const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
const FILE_FLAG_SEQUENTIAL_SCAN: u32 = 0x0800_0000;
const FILE_SHARE_READ: u32 = 1;
const MIB: u64 = 1 << 20;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FoundFile {
    /// Đường dẫn tương đối, dấu `/`.
    pub rel: String,
    pub full: PathBuf,
    pub size: u64,
}

#[derive(Debug, Default)]
pub struct Tree {
    pub files: Vec<FoundFile>,
    pub empty_dirs: Vec<String>,
}

impl Tree {
    #[must_use]
    pub fn bytes(&self) -> u64 {
        self.files.iter().map(|f| f.size).sum()
    }
}

/// Đường dẫn tuyệt đối, bỏ `.`/`..` và dấu gạch cuối (như `Path.GetFullPath`).
pub fn full_path(path: &Path) -> Result<PathBuf> {
    let abs = std::path::absolute(path).at(path)?;
    // `components` bỏ dấu gạch cuối nhưng vẫn giữ nguyên gốc ổ "D:\".
    Ok(abs.components().collect())
}

/// Mọi file dưới `root`, xếp theo thứ tự ordinal. Bỏ qua junction / symlink để không đi vòng hay ra ngoài.
pub fn walk(root: &Path) -> Result<Tree> {
    let mut tree = Tree::default();
    let mut stack = vec![(root.to_path_buf(), String::new())];
    while let Some((dir, prefix)) = stack.pop() {
        let mut any = false;
        for entry in fs::read_dir(&dir).at(&dir)? {
            let entry = entry.at(&dir)?;
            any = true;
            let meta = entry.metadata().at(&entry.path())?;
            if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                continue;
            }
            let full = entry.path();
            let name = entry.file_name().into_string().map_err(|_| Error::invalid(format!("Tên file có ký tự hỏng: {}", full.display())))?;
            let rel = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
            if meta.is_dir() {
                stack.push((full, rel));
            } else {
                tree.files.push(FoundFile { rel, full, size: meta.len() });
            }
        }
        if !any && !prefix.is_empty() {
            tree.empty_dirs.push(prefix);
        }
    }
    tree.files.sort_by(|a, b| cmp_ordinal(&a.rel, &b.rel));
    Ok(tree)
}

/// Ghép đường dẫn lấy từ trong gói vào thư mục xuất; từ chối mọi đường thoát ra ngoài (`..`, `C:x`, `\\máy\…`).
pub fn safe_join(root: &Path, rel: &str) -> Result<PathBuf> {
    let native = PathBuf::from(rel.replace('/', "\\"));
    let ok = !rel.is_empty() && !rel.contains(':') && native.components().all(|c| matches!(c, Component::Normal(_)));
    if ok { Ok(root.join(native)) } else { Err(Error::corrupt(format!("Đường dẫn trong gói không an toàn: {rel}"))) }
}

/// Tên file lấy từ PS5 hoặc trong ổ → tên Windows chấp nhận. `:` sẽ thành luồng ẩn, `\` sẽ thoát ra thư mục khác.
#[must_use]
pub fn windows_name(name: &str) -> String {
    let mut out: String = name.chars().map(|c| if c.is_control() || "<>:\"/\\|?*".contains(c) { '_' } else { c }).collect();
    if out.ends_with(['.', ' ']) {
        out.pop();
        out.push('_');
    }
    let stem = out.split('.').next().unwrap_or_default().trim_end().to_ascii_uppercase();
    let numbered = |prefix: &str| stem.strip_prefix(prefix).is_some_and(|n| matches!(n.as_bytes(), [b'1'..=b'9']));
    if matches!(stem.as_str(), "" | "CON" | "PRN" | "AUX" | "NUL") && !out.starts_with('.') || numbered("COM") || numbered("LPT") {
        out.insert(0, '_');
    }
    out
}

#[must_use]
pub fn is_inside(child: &Path, parent: &Path) -> bool {
    let fold = |p: &Path| crate::text::fold_case(&p.to_string_lossy());
    let (child, parent) = (fold(child), fold(parent));
    child == parent || child.strip_prefix(&parent).is_some_and(|r| r.starts_with('\\') || parent.ends_with('\\'))
}

pub fn dir_has_entries(dir: &Path) -> Result<bool> {
    match fs::read_dir(dir) {
        Ok(mut it) => Ok(it.next().is_some()),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e).at(dir),
    }
}

/// Mở để đọc tuần tự; không cho chương trình khác ghi vào file trong lúc đang đọc.
pub fn open_read(path: &Path) -> Result<File> {
    OpenOptions::new().read(true).share_mode(FILE_SHARE_READ).custom_flags(FILE_FLAG_SEQUENTIAL_SCAN).open(path).at(path)
}

pub fn create_new(path: &Path) -> Result<File> {
    OpenOptions::new().read(true).write(true).create_new(true).open(path).at(path)
}

pub fn create_parent(path: &Path) -> Result<()> {
    path.parent().map_or(Ok(()), |p| fs::create_dir_all(p).at(p))
}

/// Đọc đủ `buf` tại `offset`, nhiều luồng gọi chung một `File` được.
pub fn read_exact_at(file: &File, mut buf: &mut [u8], mut offset: u64) -> io::Result<()> {
    while !buf.is_empty() {
        match file.seek_read(buf, offset) {
            Ok(0) => return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "file bị cụt")),
            Ok(n) => {
                buf = &mut buf[n..];
                offset += n as u64;
            }
            Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
            Err(e) => return Err(e),
        }
    }
    Ok(())
}

pub fn write_all_at(file: &File, mut buf: &[u8], mut offset: u64) -> io::Result<()> {
    while !buf.is_empty() {
        match file.seek_write(buf, offset) {
            Ok(0) => return Err(io::ErrorKind::WriteZero.into()),
            Ok(n) => {
                buf = &buf[n..];
                offset += n as u64;
            }
            Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
            Err(e) => return Err(e),
        }
    }
    Ok(())
}

/// Chép một file mới, giữ ngày sửa; huỷ được giữa chừng.
pub fn copy_file(from: &Path, to: &Path, buf: &mut [u8], cancel: &CancelToken, mut advanced: impl FnMut(u64)) -> Result<()> {
    let mut src = open_read(from)?;
    let meta = src.metadata().at(from)?;
    let mut dst = create_new(to)?;
    if meta.len() > 8 * MIB {
        dst.set_len(meta.len()).at(to)?;
    }
    loop {
        cancel.check()?;
        let n = src.read(buf).at(from)?;
        if n == 0 {
            break;
        }
        dst.write_all(&buf[..n]).at(to)?;
        advanced(n as u64);
    }
    dst.set_modified(meta.modified().at(from)?).at(to)
}

/// Ghi ra file tạm rồi đổi tên: không bao giờ để lại file nửa vời dưới tên thật.
/// SHA-256 của cả tệp, chữ thường.
pub fn sha256_file(path: &Path, ctx: crate::job::JobCtx) -> Result<String> {
    use sha2::Digest as _;

    let mut file = open_read(path)?;
    let meter = crate::job::Meter::new(ctx, file.metadata().at(path)?.len());
    let mut hash = sha2::Sha256::new();
    let mut buf = vec![0; 4 << 20];
    loop {
        ctx.cancel.check()?;
        let n = io::Read::read(&mut file, &mut buf).at(path)?;
        if n == 0 {
            break;
        }
        hash.update(&buf[..n]);
        meter.add(n as u64, || "Tính SHA-256".to_owned());
    }
    meter.finish();
    Ok(crate::text::hex_lower(&hash.finalize()))
}

pub fn write_atomic(path: &Path, data: &[u8]) -> Result<()> {
    let mut tmp = path.as_os_str().to_owned();
    tmp.push(".vhnew");
    let tmp = PathBuf::from(tmp);
    fs::write(&tmp, data).at(&tmp)?;
    fs::rename(&tmp, path).at(path)
}

/// Dung lượng còn trống cho người dùng hiện tại ở ổ chứa `dir` (thư mục phải có sẵn).
pub fn free_space(dir: &Path) -> Result<u64> {
    use std::os::windows::ffi::OsStrExt as _;
    use windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;

    let wide: Vec<u16> = dir.as_os_str().encode_wide().chain(Some(0)).collect();
    let mut free = 0u64;
    #[expect(unsafe_code, reason = "thư viện chuẩn không có hàm hỏi dung lượng trống")]
    // SAFETY: `wide` kết thúc bằng NUL và sống suốt lời gọi; `free` là biến hợp lệ để ghi; hai con trỏ còn lại được phép NULL.
    let ok = unsafe { GetDiskFreeSpaceExW(wide.as_ptr(), &raw mut free, std::ptr::null_mut(), std::ptr::null_mut()) };
    if ok == 0 { Err(io::Error::last_os_error()).at(dir) } else { Ok(free) }
}

/// Một ổ đĩa của máy.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Volume {
    /// `D:\\`.
    pub root: String,
    /// Tên người dùng đặt, không có thì là loại hệ thống tệp.
    pub label: String,
    /// NTFS, exFAT, FAT32…
    pub format: String,
    pub free: u64,
    pub total: u64,
}

impl Volume {
    /// `D:`.
    #[must_use]
    pub fn letter(&self) -> &str {
        self.root.trim_end_matches('\\')
    }
}

/// Các ổ đang đọc được: ổ trong, ổ rời, ổ mạng. Ổ đĩa quang và khe thẻ trống thì bỏ qua.
#[must_use]
pub fn volumes() -> Vec<Volume> {
    use windows_sys::Win32::Storage::FileSystem::{GetDiskFreeSpaceExW, GetDriveTypeW, GetLogicalDrives, GetVolumeInformationW};
    const WANTED: [u32; 3] = [2, 3, 4]; // DRIVE_REMOVABLE, DRIVE_FIXED, DRIVE_REMOTE

    let text = |raw: &[u16]| String::from_utf16_lossy(&raw[..raw.iter().position(|c| *c == 0).unwrap_or(raw.len())]);
    let read = |root: String| {
        let wide: Vec<u16> = root.encode_utf16().chain(Some(0)).collect();
        let (mut label, mut format) = ([0u16; 261], [0u16; 261]);
        let (mut free, mut total) = (0u64, 0u64);
        #[expect(unsafe_code, reason = "thư viện chuẩn không có hàm hỏi danh sách ổ")]
        // SAFETY: `wide` kết thúc bằng NUL; hai bộ đệm dài đúng 261 như đã báo; các con trỏ còn lại là biến hợp lệ hoặc được phép NULL.
        let ok = unsafe {
            WANTED.contains(&GetDriveTypeW(wide.as_ptr()))
                && GetVolumeInformationW(wide.as_ptr(), label.as_mut_ptr(), 261, std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut(), format.as_mut_ptr(), 261) != 0
                && GetDiskFreeSpaceExW(wide.as_ptr(), &raw mut free, &raw mut total, std::ptr::null_mut()) != 0
        };
        let (label, format) = (text(&label), text(&format));
        ok.then(|| Volume { root, label: if label.is_empty() { format.clone() } else { label }, format, free, total })
    };
    #[expect(unsafe_code, reason = "thư viện chuẩn không có hàm hỏi danh sách ổ")]
    // SAFETY: hàm không nhận tham số nào.
    let mask = unsafe { GetLogicalDrives() };
    ('A'..='Z').enumerate().filter(|(i, _)| mask & (1 << i) != 0).filter_map(|(_, c)| read(format!("{c}:\\"))).collect()
}

pub fn require_space(dir: &Path, need: u64) -> Result<()> {
    let free = free_space(dir)?;
    if free < need {
        return Err(Error::invalid(format!("Ổ chứa {} còn {}, cần tối đa {}.", dir.display(), format_size(free), format_size(need))));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn safe_join_rejects_every_way_out() {
        let root = Path::new(r"D:\ra");
        for bad in ["../x", "a/../../x", "C:x", "C:/x", "/x", "//may/chia/x", "", "a/b:stream"] {
            assert!(safe_join(root, bad).is_err(), "{bad}");
        }
        assert_eq!(safe_join(root, "a/b.bin").expect("hợp lệ"), Path::new(r"D:\ra\a\b.bin"));
    }

    #[test]
    fn foreign_names_become_safe_windows_names() {
        for (remote, local) in [
            ("eboot.bin", "eboot.bin"),
            (".hidden", ".hidden"),
            (r"..\..\x", ".._.._x"),
            ("a:b?.txt", "a_b_.txt"),
            ("..", "._"),
            ("cuối. ", "cuối._"),
            ("nul.txt", "_nul.txt"),
            ("COM1", "_COM1"),
            ("COMMON", "COMMON"),
        ] {
            assert_eq!(windows_name(remote), local);
        }
    }

    #[test]
    fn inside_check_ignores_case_and_similar_names() {
        assert!(is_inside(Path::new(r"D:\GAME\sub"), Path::new(r"d:\game")));
        assert!(is_inside(Path::new(r"D:\game"), Path::new(r"D:\")));
        assert!(!is_inside(Path::new(r"D:\game_zstd"), Path::new(r"D:\game")));
    }

    #[test]
    fn walk_lists_files_and_empty_dirs() {
        let t = tempfile::tempdir().expect("tạm");
        fs::create_dir_all(t.path().join("b/rỗng")).expect("mkdir");
        fs::write(t.path().join("b/x.bin"), b"123").expect("ghi");
        fs::write(t.path().join("a.txt"), b"").expect("ghi");
        let tree = walk(t.path()).expect("duyệt");
        assert_eq!(tree.files.iter().map(|f| (f.rel.as_str(), f.size)).collect::<Vec<_>>(), [("a.txt", 0), ("b/x.bin", 3)]);
        assert_eq!(tree.empty_dirs, ["b/rỗng"]);
    }

    #[test]
    fn drive_of_the_program_is_listed() {
        let here = std::env::current_dir().expect("đang ở đâu").display().to_string();
        let list = volumes();
        let own = list.iter().find(|v| here.starts_with(v.letter())).expect("có ổ này");
        assert!(own.root.ends_with(":\\") && own.total >= own.free && own.free > 0 && !own.format.is_empty(), "{own:?}");
    }

    #[test]
    fn free_space_is_reported_for_temp_dir() {
        assert!(free_space(&std::env::temp_dir()).expect("hỏi ổ") > 0);
    }
}
