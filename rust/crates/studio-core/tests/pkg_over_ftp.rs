//! Đọc gói thật qua FTP giả: phải ra đúng như đọc từ ổ đĩa mà không tải cả gói.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

mod support;

use std::{fs, path::Path};

use studio_core::{
    job::{CancelToken, JobCtx},
    ps5::pkg::{DEFAULT_PASSCODE, Package},
};
use support::Ps5;

/// Đặt `STUDIO_TEST_PKG` là một gói PS5 cỡ dưới 2 GB.
#[test]
#[ignore = "cần gói thật"]
fn a_package_on_the_console_reads_like_a_local_one() {
    const AT: &str = "/user/app/PPSA00000/app.pkg";
    let path = std::env::var("STUDIO_TEST_PKG").unwrap();
    let console = Ps5::start();
    console.mkdir("/user/app/PPSA00000");
    console.put(AT, &fs::read(&path).unwrap());
    let cancel = CancelToken::new();
    let local = Package::open(Path::new(&path)).unwrap();
    let remote = Package::open_remote(console.server(), AT, DEFAULT_PASSCODE, &cancel).unwrap();
    assert_eq!(remote.param().unwrap(), local.param().unwrap());
    let list = |p: &Package| p.files.iter().map(|f| (f.path.clone(), f.size)).collect::<Vec<_>>();
    assert_eq!(list(&remote), list(&local));

    let small: Vec<_> = local.files.iter().filter(|f| f.size < 1 << 20).step_by(97).take(12).collect();
    let out = tempfile::tempdir().unwrap();
    let ctx = JobCtx { cancel: &cancel, on_progress: &|_| {}, on_log: &|_| {} };
    let (files, _) = remote.extract(out.path(), 0, |p| small.iter().any(|f| f.path == p), ctx).unwrap();
    assert_eq!(files, small.len());
    for file in small {
        assert_eq!(fs::read(out.path().join(&file.path)).unwrap(), local.read(file).unwrap(), "{}", file.path);
    }
}
