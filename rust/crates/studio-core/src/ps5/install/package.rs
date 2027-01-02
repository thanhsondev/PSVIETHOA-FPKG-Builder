//! Đọc vài trường ở đầu file .pkg (PS5 `FIH`, PS4 `CNT`).

use std::{
    fs::File,
    io::{self, Read as _, Seek as _, SeekFrom},
    path::{Path, PathBuf},
};

use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::read_exact_at,
    job::CancelToken,
    net::{ftp::Server, remote_file::RemoteFile},
    text::hex_upper,
};

const HEADER: usize = 0x80;
const CONTENT_ID_AT: usize = 0x40;
const CONTENT_ID_LEN: usize = 36;
const EMBEDDED_CNT_AT: usize = 0x58;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PackageInfo {
    pub path: PathBuf,
    /// `FIH` = gói PS5, `CNT` = gói PS4.
    pub kind: &'static str,
    pub content_id: String,
    pub title_id: String,
    pub size: u64,
}

impl PackageInfo {
    pub fn read(path: &Path) -> Result<Self> {
        let file = File::open(path).at(path)?;
        let size = file.metadata().at(path)?.len();
        Self::parse(path, size, |out, at| read_exact_at(&file, out, at))
    }

    /// Gói nằm trên PS5: chỉ kéo về phần đầu.
    pub(super) fn read_remote(server: Server, path: &str, cancel: &CancelToken) -> Result<Self> {
        let mut file = RemoteFile::open(server, path, cancel)?;
        let size = file.length();
        Self::parse(Path::new(path), size, |out, at| {
            file.seek(SeekFrom::Start(at))?;
            file.read_exact(out)
        })
    }

    fn parse(path: &Path, size: u64, mut read_at: impl FnMut(&mut [u8], u64) -> io::Result<()>) -> Result<Self> {
        let name = path.file_name().unwrap_or_default().to_string_lossy();
        let mut header = |at: u64| {
            let mut h = [0; HEADER];
            read_at(&mut h, at).map(|()| h).map_err(|_| Error::corrupt(format!("{name}: quá nhỏ hoặc bị cụt, không phải gói PKG.")))
        };
        let outer = header(0)?;
        let (kind, cnt) = match &outer[..4] {
            b"\x7FCNT" => ("CNT", outer),
            b"\x7FFIH" => {
                let mut at = [0; 8];
                at.copy_from_slice(&outer[EMBEDDED_CNT_AT..EMBEDDED_CNT_AT + 8]);
                ("FIH", header(u64::from_le_bytes(at))?)
            }
            other => return Err(Error::corrupt(format!("{name}: không phải gói PS5/PS4 (magic {}).", hex_upper(other)))),
        };
        if !cnt.starts_with(b"\x7FCNT") {
            return Err(Error::corrupt(format!("{name}: không tìm thấy CNT nhúng.")));
        }
        let raw = &cnt[CONTENT_ID_AT..CONTENT_ID_AT + CONTENT_ID_LEN];
        let content_id: String = raw.iter().take_while(|b| **b != 0).map(|b| if b.is_ascii_graphic() { char::from(*b) } else { '_' }).collect();
        // UP0001-PPSA01234_00-…: mã game là 9 ký tự sau dấu gạch đầu.
        let title_id = content_id.get(7..16).unwrap_or_default().to_owned();
        Ok(Self { path: path.to_path_buf(), kind, content_id, title_id, size })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &[u8; CONTENT_ID_LEN] = b"EP0001-PPSA01234_00-0000000000000001";

    fn read(data: &[u8]) -> Result<PackageInfo> {
        let dir = tempfile::tempdir().expect("tạm");
        let path = dir.path().join("x.pkg");
        std::fs::write(&path, data).expect("ghi");
        PackageInfo::read(&path)
    }

    fn cnt() -> Vec<u8> {
        let mut b = vec![0; 0x100];
        b[..4].copy_from_slice(b"\x7FCNT");
        b[0x40..0x64].copy_from_slice(ID);
        b
    }

    #[test]
    fn ps4_and_ps5_packages_are_recognised() {
        let ps4 = read(&cnt()).expect("đọc");
        assert_eq!((ps4.kind, ps4.title_id.as_str(), ps4.size), ("CNT", "PPSA01234", 0x100));

        let mut fih = vec![0; 0x200];
        fih[..4].copy_from_slice(b"\x7FFIH");
        fih[0x58] = 0;
        fih[0x59] = 2; // 0x200
        fih.extend(cnt());
        let ps5 = read(&fih).expect("đọc");
        assert_eq!((ps5.kind, ps5.content_id.as_bytes()), ("FIH", &ID[..]));
    }

    #[test]
    fn other_files_are_refused() {
        assert!(read(b"nho").is_err());
        assert!(read(&[0; 0x200]).is_err());
        let mut lost = vec![0; 0x200];
        lost[..4].copy_from_slice(b"\x7FFIH");
        lost[0x58..0x60].fill(0xFF);
        assert!(read(&lost).is_err());
    }
}
