//! Chỗ làm việc của một lượt đóng gói: thư mục tạm, tệp gói đang ghi, mở trước tệp nguồn.

use std::{
    fs,
    io::Read as _,
    path::{Path, PathBuf},
    time::Duration,
};

use crate::{Error, Result, error::IoContext as _, job::CancelToken};

/// Gói vừa đóng xong.
#[derive(Debug, Clone)]
pub struct Built {
    pub package: PathBuf,
    pub size: u64,
    pub content_id: String,
    pub version: String,
    pub elapsed: Duration,
}

/// Xoá thư mục tạm của mình khi xong, kể cả khi lỗi.
pub(crate) struct WorkDir {
    pub path: PathBuf,
    keep: bool,
}

impl WorkDir {
    pub(crate) fn create(path: PathBuf, keep: bool) -> Result<Self> {
        if path.exists() {
            return Err(Error::invalid(format!("Đang có lượt đóng gói khác, hoặc lần trước bị tắt ngang: xoá {} rồi thử lại.", path.display())));
        }
        fs::create_dir_all(&path).at(&path)?;
        Ok(Self { path, keep })
    }
}

impl Drop for WorkDir {
    fn drop(&mut self) {
        if !self.keep {
            let _ = fs::remove_dir_all(&self.path);
        }
    }
}

/// Tệp gói đang ghi dở: tự xoá nếu chưa đổi được sang tên thật.
pub(crate) struct Partial(pub PathBuf);

impl Partial {
    pub(crate) fn new(path: PathBuf) -> Self {
        Self(path)
    }
}

impl Drop for Partial {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
        let _ = fs::remove_file(append(&self.0, ".naps_metric.json"));
    }
}

fn append(path: &Path, suffix: &str) -> PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(suffix);
    name.into()
}

/// Mở trước mỗi tệp một lần trên nhiều luồng: trình diệt virus quét tệp ở lần mở đầu, SDK thì mở lần lượt từng tệp.
pub(crate) fn warm_up(files: &[&Path], cancel: &CancelToken) -> Result<()> {
    let threads = (crate::pipeline::thread_count(0) * 2).clamp(8, 32);
    crate::pipeline::for_each(
        files,
        threads,
        cancel,
        || Ok(()),
        |(), path| {
            // Lỗi ở đây không quan trọng: SDK sẽ tự báo khi mở tệp.
            let _ = fs::File::open(path).and_then(|mut f| f.read(&mut [0u8; 1]));
            Ok(())
        },
    )
}
