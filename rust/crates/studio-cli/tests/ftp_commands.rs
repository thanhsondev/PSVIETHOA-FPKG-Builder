//! Chạy exe thật với máy chủ FTP giả.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

#[path = "../../studio-core/tests/support/mod.rs"]
mod support;

use std::{fs, process::Command};

use support::{Ps5, noise};

/// (thành công, những gì in ra)
fn cli(ps5: &Ps5, args: &[&str]) -> (bool, String) {
    let out = Command::new(env!("CARGO_BIN_EXE_studio-cli")).args(args).args(["--host", "127.0.0.1", "--ftp-port", &ps5.port.to_string()]).output().unwrap();
    (out.status.success(), String::from_utf8_lossy(&out.stdout).into_owned() + &String::from_utf8_lossy(&out.stderr))
}

#[test]
fn put_list_get_delete() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let game = dir.path().join("PPSA00001");
    fs::create_dir_all(game.join("sce_sys")).unwrap();
    fs::write(game.join("eboot.bin"), noise(2_000_000)).unwrap();
    fs::write(game.join("sce_sys/param.json"), b"{}").unwrap();

    let (ok, said) = cli(&ps5, &["ftp-put", game.to_str().unwrap(), "--to", "/data/etaHEN/games"]);
    assert!(ok && said.contains("XONG 2 file (0 có sẵn), 0 lỗi"), "{said}");
    let (ok, said) = cli(&ps5, &["ftp-put", game.to_str().unwrap(), "--to", "/data/etaHEN/games"]);
    assert!(ok && said.contains("XONG 2 file (2 có sẵn), 0 lỗi"), "{said}");
    let (ok, said) = cli(&ps5, &["ftp-list", "/data/etaHEN/games/PPSA00001"]);
    assert!(ok && said.contains("\t2000000\t") && said.starts_with("D\t"), "{said}");

    let back = dir.path().join("ve");
    let (ok, said) = cli(&ps5, &["ftp-get", "/data/etaHEN/games/PPSA00001", "--to", back.to_str().unwrap(), "--workers", "4"]);
    assert!(ok, "{said}");
    assert!(fs::read(back.join("PPSA00001/eboot.bin")).unwrap() == noise(2_000_000));

    let before = ps5.paths();
    let (ok, said) = cli(&ps5, &["ftp-delete", "/data/etaHEN"]);
    assert!(ok && said.contains("CÓ 2 file, 4 thư mục") && said.contains("Chưa xoá gì"), "{said}");
    assert_eq!(ps5.paths(), before);
    let (ok, said) = cli(&ps5, &["ftp-delete", "/data/etaHEN", "--yes"]);
    assert!(ok && said.contains("ĐÃ XOÁ 2 file, 4 thư mục"), "{said}");
    assert_eq!(ps5.paths(), ["/data"]);
}

#[test]
fn mistakes_end_with_an_error_code() {
    let ps5 = Ps5::start();
    for (args, why) in [
        (["ftp-get", "/data/không có"], "không có /data/không có"),
        (["ftp-delete", "/data/không có"], "không có /data/không có"),
        (["ftp-delete", "/user/app"], "Không xoá /user/app"),
    ] {
        let (ok, said) = cli(&ps5, &args);
        assert!(!ok && said.contains(why), "{said}");
    }
}

/// Ổ mẫu dựng sẵn không có ở đây: chỉ thử những gì không cần nó. Phần còn lại ở `tests/dl0_remote.rs` của lõi.
#[test]
fn pushing_a_dat_needs_consent() {
    let ps5 = Ps5::start();
    let (ok, said) = cli(&ps5, &["dl0-push", "khong-co.dat", "/user/download/PPSA00001/download0.dat"]);
    assert!(!ok && said.contains("--yes"), "{said}");
    assert_eq!(ps5.count("STOR"), 0);
}
