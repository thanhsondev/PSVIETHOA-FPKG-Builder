//! Nhận dạng save trên ổ, và nội dung một save dưới dạng danh sách tệp trong bộ nhớ.

use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{Cursor, Read as _, Seek, Write as _},
    path::{Path, PathBuf},
};

use zip::{CompressionMethod, ZipArchive, ZipWriter, write::SimpleFileOptions};

use super::sfo::SaveSfo;
use crate::{
    Error, Result,
    bytes::u64_at,
    error::IoContext as _,
    fsutil::{create_parent, read_exact_at, safe_join, walk},
    text::fold_case,
};

const KEY_MAGIC: &[u8; 8] = b"pfsSKKey";
const KEY_AT: usize = 0x800;
const PS4_KEY_SIZE: u64 = 0x60;
const PARAM: &str = "sce_sys/param.sfo";

/// Nội dung một save đã giải mã: đường dẫn (dấu `/`) → dữ liệu.
pub(super) type Files = BTreeMap<String, Vec<u8>>;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Folder,
    Zip,
    /// Ảnh save PS5 còn mã hoá (`sdimg_…`).
    Ps5Image,
    /// Ảnh save PS4 còn mã hoá, cần tệp khoá `.bin` đi kèm.
    Ps4Image,
    /// Tệp khoá của một ảnh PS4.
    Ps4Key,
    Param,
    Other,
}

fn head(path: &Path, at: u64, size: usize) -> Option<Vec<u8>> {
    let mut buf = vec![0; size];
    File::open(path).ok().and_then(|f| read_exact_at(&f, &mut buf, at).ok()).map(|()| buf)
}

fn name(path: &Path) -> String {
    path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
}

pub(super) fn is_param(path: &Path) -> bool {
    name(path).eq_ignore_ascii_case("param.sfo")
}

#[must_use]
pub fn classify(path: &Path) -> Kind {
    if path.is_dir() {
        return Kind::Folder;
    }
    let (file, size) = (name(path).to_lowercase(), fs::metadata(path).map_or(0, |m| m.len()));
    if file.ends_with(".zip") {
        Kind::Zip
    } else if head(path, KEY_AT as u64, 8).is_some_and(|b| b == KEY_MAGIC) {
        Kind::Ps5Image
    } else if size == PS4_KEY_SIZE && head(path, 0, 8).is_some_and(|b| b == KEY_MAGIC) {
        Kind::Ps4Key
    } else if !file.ends_with(".bin") && size >= 0x1000 && head(path, 0, 1).is_some_and(|b| b == [1]) {
        Kind::Ps4Image
    } else if file == "param.sfo" {
        Kind::Param
    } else {
        Kind::Other
    }
}

/// Tệp khoá của một ảnh PS4: `tên.bin`, hoặc bỏ `sdimg_` ở đầu.
#[must_use]
pub fn key_of(image: &Path) -> Option<PathBuf> {
    let file = name(image);
    let mut names = vec![format!("{file}.bin")];
    names.extend(file.strip_prefix("sdimg_").map(|n| format!("{n}.bin")));
    names.into_iter().map(|n| image.with_file_name(n)).find(|p| classify(p) == Kind::Ps4Key)
}

/// Bản dự phòng `sdimg_sce_bu_X` khi `sdimg_X` nằm ngay bên cạnh: chỉ làm bản chính.
pub(super) fn has_primary(path: &Path) -> bool {
    let file = name(path);
    let rest = file.get(..13).filter(|p| p.eq_ignore_ascii_case("sdimg_sce_bu_")).map(|_| &file[13..]);
    rest.is_some_and(|rest| classify(&path.with_file_name(format!("sdimg_{rest}"))) == Kind::Ps5Image)
}

/// Mọi save dưới một thư mục. Bỏ qua thư mục ẩn và thư mục `_dec` do chính công cụ này tạo.
pub(super) fn discover(root: &Path) -> Result<Vec<(Kind, PathBuf)>> {
    let files = if root.is_dir() { walk(root)?.files.into_iter().map(|f| (f.rel, f.full)).collect() } else { vec![(name(root), root.to_owned())] };
    let ours = |rel: &str| rel.rsplit_once('/').is_some_and(|(dirs, _)| dirs.split('/').any(|d| d.starts_with('.') || d.ends_with("_dec")));
    Ok(files
        .into_iter()
        .filter(|(rel, _)| !ours(rel))
        .map(|(_, path)| (classify(&path), path))
        .filter(|(kind, _)| matches!(kind, Kind::Ps5Image | Kind::Ps4Image | Kind::Param))
        .collect())
}

/// Có phải nhờ tới máy PS5 không: save còn mã hoá, hoặc save PS5 đã giải mã mà muốn chép vào máy.
#[must_use]
pub fn needs_console(path: &Path, install: bool) -> bool {
    if classify(path) == Kind::Zip {
        return zip_needs_console(path, install).unwrap_or(false);
    }
    let ps5 = |p: &Path| fs::read(p).ok().and_then(|raw| SaveSfo::parse(raw).ok()).is_some_and(|s| s.is_ps5());
    discover(path).is_ok_and(|jobs| jobs.iter().any(|(kind, p)| matches!(kind, Kind::Ps5Image | Kind::Ps4Image) || install && *kind == Kind::Param && ps5(p)))
}

fn zip_needs_console(path: &Path, install: bool) -> Option<bool> {
    let mut zip = ZipArchive::new(File::open(path).ok()?).ok()?;
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i).ok()?;
        let file = entry.name().rsplit('/').next().unwrap_or_default().to_lowercase();
        let size = entry.size();
        let mut start = Vec::new();
        let limit = if file == "param.sfo" { 1 << 20 } else { KEY_AT + 8 };
        entry.by_ref().take(limit as u64).read_to_end(&mut start).ok()?;
        let encrypted = start.get(KEY_AT..).is_some_and(|b| b.starts_with(KEY_MAGIC)) || start.first() == Some(&1) && size >= 0x1000 && !file.ends_with(".bin");
        if encrypted || install && file == "param.sfo" && SaveSfo::parse(start).is_ok_and(|s| s.is_ps5()) {
            return Some(true);
        }
    }
    Some(false)
}

/// Thư mục save chứa `sce_sys/param.sfo`.
pub(super) fn save_root(param: &Path) -> Result<&Path> {
    let dir = param.parent().filter(|d| name(d).eq_ignore_ascii_case("sce_sys"));
    dir.and_then(Path::parent).ok_or_else(|| Error::invalid(format!("{} không nằm trong thư mục sce_sys của một save.", param.display())))
}

/// Đọc cả thư mục save. `param.sfo.bak` là bản sao lưu của mình, không thuộc về save.
pub(super) fn read_folder(root: &Path) -> Result<Files> {
    let mut files = Files::new();
    for f in walk(root)?.files {
        if !f.rel.eq_ignore_ascii_case("sce_sys/param.sfo.bak") {
            files.insert(f.rel, fs::read(&f.full).at(&f.full)?);
        }
    }
    Ok(files)
}

pub(super) fn write_folder(root: &Path, files: &Files) -> Result<()> {
    for (rel, data) in files {
        let path = safe_join(root, rel)?;
        create_parent(&path)?;
        fs::write(&path, data).at(&path)?;
    }
    Ok(())
}

pub(super) fn param_of(files: &Files) -> Result<SaveSfo> {
    SaveSfo::parse(files.get(PARAM).ok_or_else(|| Error::invalid("Save thiếu sce_sys/param.sfo."))?.clone())
}

pub(super) fn set_param(files: &mut Files, sfo: &SaveSfo) {
    files.insert(PARAM.to_owned(), sfo.bytes().to_vec());
}

/// Đọc zip do payload trả về. Đường dẫn lạ hoặc trùng tên thì từ chối cả gói: dữ liệu này sẽ được ghi vào máy.
pub(super) fn unzip(raw: &[u8]) -> Result<Files> {
    let bad = |e: &dyn std::fmt::Display| Error::corrupt(format!("PS5 trả về ZIP lỗi: {e}"));
    let mut zip = ZipArchive::new(Cursor::new(raw)).map_err(|e| bad(&e))?;
    let mut files = Files::new();
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i).map_err(|e| bad(&e))?;
        let rel = entry.name().replace('\\', "/");
        if rel.ends_with('/') {
            continue;
        }
        safe_join(Path::new("save"), &rel)?;
        let mut data = Vec::new();
        entry.read_to_end(&mut data).map_err(|e| bad(&e))?;
        if files.insert(rel.clone(), data).is_some() {
            return Err(bad(&format!("trùng tên {rel}")));
        }
    }
    Ok(files)
}

pub(super) fn zip_files(files: &Files, prefix: &str, compress: bool) -> Result<Vec<u8>> {
    let mut out = Cursor::new(Vec::new());
    write_zip(&mut out, files.iter().map(|(rel, data)| Ok((format!("{prefix}{rel}"), data.as_slice()))), compress)?;
    Ok(out.into_inner())
}

/// Nén cả thư mục thành một tệp zip.
pub(super) fn zip_folder(root: &Path, to: &Path) -> Result<()> {
    let tree = walk(root)?;
    let entries = tree.files.into_iter().map(|f| fs::read(&f.full).at(&f.full).map(|data| (f.rel, data)));
    write_zip(File::create(to).at(to)?, entries, true)
}

fn write_zip<D: AsRef<[u8]>>(out: impl std::io::Write + Seek, entries: impl Iterator<Item = Result<(String, D)>>, compress: bool) -> Result<()> {
    let failed = |e: zip::result::ZipError| Error::Io { what: "Không tạo được ZIP".to_owned(), source: e.into() };
    let mut zip = ZipWriter::new(out);
    for entry in entries {
        let (rel, data) = entry?;
        let data = data.as_ref();
        let method = if compress { CompressionMethod::Deflated } else { CompressionMethod::Stored };
        zip.start_file(rel, SimpleFileOptions::default().compression_method(method).large_file(data.len() as u64 > u64::from(u32::MAX))).map_err(failed)?;
        zip.write_all(data).map_err(|e| failed(e.into()))?;
    }
    zip.finish().map(drop).map_err(failed)
}

/// Giải nén zip của người dùng, bỏ qua mục có đường dẫn thoát ra ngoài. Trả về các mục bị bỏ.
pub(super) fn unpack_user_zip(zip: &Path, to: &Path) -> Result<Vec<String>> {
    let bad = |e: zip::result::ZipError| Error::corrupt(format!("{} không đọc được: {e}", zip.display()));
    let mut archive = ZipArchive::new(File::open(zip).at(zip)?).map_err(bad)?;
    let mut skipped = Vec::new();
    for i in 0..archive.len() {
        let mut entry = archive.by_index(i).map_err(bad)?;
        let rel = entry.name().replace('\\', "/");
        if rel.ends_with('/') {
            continue;
        }
        let Ok(path) = safe_join(to, &rel) else {
            skipped.push(rel);
            continue;
        };
        create_parent(&path)?;
        let mut out = File::create(&path).at(&path)?;
        std::io::copy(&mut entry, &mut out).at(&path)?;
    }
    Ok(skipped)
}

/// `PPSAxxxxx` trong tên một thư mục cha.
pub(super) fn title_from_path(path: &Path) -> Option<String> {
    path.ancestors().skip(1).map(|dir| name(dir).to_ascii_uppercase()).find(|n| is_ps5_title(n))
}

pub(super) fn is_ps5_title(id: &str) -> bool {
    id.strip_prefix("PPSA").is_some_and(|n| n.len() == 5 && n.bytes().all(|b| b.is_ascii_digit()))
}

/// Tên ô save lấy từ tên ảnh: bỏ `sdimg_` và dấu bản dự phòng.
pub(super) fn slot_of(image: &Path) -> String {
    let file = name(image);
    let slot = file.strip_prefix("sdimg_").unwrap_or(&file);
    slot.strip_prefix("sce_bu_").unwrap_or(slot).to_owned()
}

/// Cờ kiểu ảnh và số khối ghi trong header PFS.
pub(super) fn geometry(image: &[u8]) -> Option<(u32, u64)> {
    image.get(..64).map(|h| (crate::bytes::u32_at(h, 32), u64_at(h, 56)))
}

pub(super) fn is_ps5_image(image: &[u8]) -> bool {
    image.get(KEY_AT..).is_some_and(|b| b.starts_with(KEY_MAGIC))
}

/// Đường dẫn chưa có gì, thử thêm số cho tới khi trống: không bao giờ đè lên bản người dùng đang sửa.
pub(super) fn free_path(make: impl Fn(&str) -> PathBuf) -> PathBuf {
    let numbered = (2u32..).map(|n| format!("_{n}"));
    std::iter::once(String::new()).chain(numbered).map(|n| make(&n)).find(|p| !p.exists()).unwrap_or_else(|| make(""))
}

pub(super) fn same_name(a: &str, b: &str) -> bool {
    fold_case(a) == fold_case(b)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn image(first: u8) -> Vec<u8> {
        let mut b = vec![0; 0x2000];
        b[0] = first;
        b
    }

    fn ps5_image() -> Vec<u8> {
        let mut b = image(2);
        b[KEY_AT..KEY_AT + 8].copy_from_slice(KEY_MAGIC);
        b
    }

    fn key() -> Vec<u8> {
        let mut k = KEY_MAGIC.to_vec();
        k.resize(0x60, 0);
        k
    }

    #[test]
    fn saves_are_recognised_by_content() {
        let t = tempfile::tempdir().expect("tạm");
        let put = |n: &str, d: &[u8]| {
            let p = t.path().join(n);
            fs::write(&p, d).expect("ghi");
            p
        };
        let ps4 = put("sdimg_A", &image(1));
        assert_eq!(classify(&ps4), Kind::Ps4Image);
        assert_eq!(key_of(&ps4), None);
        let bin = put("A.bin", &key());
        assert_eq!((classify(&bin), key_of(&ps4)), (Kind::Ps4Key, Some(bin)));
        assert_eq!(classify(&put("sdimg_B", &ps5_image())), Kind::Ps5Image);
        assert_eq!(classify(&put("PARAM.SFO", b"x")), Kind::Param);
        assert_eq!(classify(&put("a.zip", b"")), Kind::Zip);
        assert_eq!(classify(&put("khac", b"x")), Kind::Other);
        assert_eq!(classify(t.path()), Kind::Folder);
        assert!(!has_primary(&put("sdimg_sce_bu_C", &ps5_image())));
        assert!(has_primary(&put("sdimg_sce_bu_B", &ps5_image())));
    }

    #[test]
    fn own_output_folders_are_not_scanned() {
        let t = tempfile::tempdir().expect("tạm");
        for rel in ["a/sce_sys/param.sfo", "sdimg_A_dec/x/sce_sys/param.sfo", ".cu/param.sfo"] {
            let p = t.path().join(rel);
            fs::create_dir_all(p.parent().expect("cha")).expect("mkdir");
            fs::write(p, b"x").expect("ghi");
        }
        let found = discover(t.path()).expect("quét");
        assert_eq!(found, [(Kind::Param, t.path().join(r"a\sce_sys\param.sfo"))]);
    }

    #[test]
    fn encrypted_save_inside_a_zip_needs_the_console() {
        let t = tempfile::tempdir().expect("tạm");
        let zip = |n: &str, files: Files| {
            let p = t.path().join(n);
            fs::write(&p, zip_files(&files, "", true).expect("zip")).expect("ghi");
            p
        };
        assert!(needs_console(&zip("a.zip", [("x/sdimg_A".to_owned(), ps5_image())].into()), false));
        assert!(needs_console(&zip("b.zip", [("sdimg_A".to_owned(), image(1)), ("A.bin".to_owned(), key())].into()), false));
        assert!(!needs_console(&zip("c.zip", [("sce_sys/param.sfo".to_owned(), super::super::sfo::tests::ps4())].into()), true));
    }

    #[test]
    fn hostile_zip_entries_stay_inside() {
        let t = tempfile::tempdir().expect("tạm");
        let raw = zip_files(&[("../ngoai".to_owned(), b"x".to_vec()), ("trong/a".to_owned(), b"y".to_vec())].into(), "", true).expect("zip");
        assert!(unzip(&raw).is_err());
        let zip = t.path().join("a.zip");
        fs::write(&zip, raw).expect("ghi");
        assert_eq!(unpack_user_zip(&zip, &t.path().join("ra")).expect("xả"), ["../ngoai"]);
        assert!(t.path().join("ra/trong/a").is_file() && !t.path().join("ngoai").exists());
    }

    #[test]
    fn slot_and_title_come_from_the_path() {
        let p = Path::new(r"D:\ppsa28183\sdimg_sce_bu_Save.01");
        assert_eq!((slot_of(p).as_str(), title_from_path(p).as_deref()), ("Save.01", Some("PPSA28183")));
        assert_eq!(title_from_path(Path::new(r"D:\CUSA00001\x")), None);
    }
}
