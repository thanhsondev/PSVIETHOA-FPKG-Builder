//! download0.dat trên một PS5 giả: tìm, đọc thẳng, tải về, đẩy lên rồi kiểm lại.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

#[path = "support/disk.rs"]
mod disk;
mod support;

use std::fs;

use studio_core::{
    job::{CancelToken, JobCtx},
    ps5::{
        dl0,
        ufs2::edit::{self, Edit, Options},
    },
};
use support::{Ps5, noise};

const REMOTE: &str = "/user/download/PPSA12345/download0.dat";

#[test]
fn a_disk_on_the_console_is_found_edited_and_put_back() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    for d in ["/user", "/user/download", "/user/download/PPSA12345", "/user/download/PPSA00009", "/user/appmeta", "/user/appmeta/PPSA12345"] {
        ps5.mkdir(d);
    }
    ps5.put(REMOTE, &disk::format(2, 400));
    ps5.put("/user/download/PPSA00009/khac.txt", b"x");
    ps5.put("/user/appmeta/PPSA12345/param.json", br#"{"localizedParameters":{"en-US":{"titleName":"Phantom"}}}"#);
    let (server, cancel) = (ps5.server(), CancelToken::new());
    let ctx = JobCtx { cancel: &cancel, on_progress: &|_| (), on_log: &|_| () };

    let found = dl0::scan(&server, &cancel).unwrap();
    assert_eq!(found.iter().map(|f| (f.title_id.as_str(), f.title.as_str(), f.path.as_str())).collect::<Vec<_>>(), [("PPSA12345", "Phantom", REMOTE)]);
    assert!(dl0::open(&server, REMOTE, &cancel).unwrap().check(&cancel).unwrap().is_ok());

    let (old, new) = (dir.path().join("cũ/download0.dat"), dir.path().join("mới.dat"));
    dl0::download(&server, REMOTE, &old, ctx).unwrap();
    assert!(fs::read(&old).unwrap() == ps5.get(REMOTE).unwrap());
    assert!(dl0::download(&server, REMOTE, &old, ctx).is_err(), "không đè bản đã tải");
    let pak = dir.path().join("a.pak");
    fs::write(&pak, noise(100_000)).unwrap();
    let done = edit::write(&old, &new, &[Edit::PutFile { path: "/mods/a.pak".to_owned(), source: pak }], Options::default(), ctx).unwrap();

    let checked = dl0::upload(&server, &new, REMOTE, &done.added, ctx).unwrap();
    assert!(checked.is_ok(), "{checked:?}");
    assert!(ps5.get(REMOTE).unwrap() == fs::read(&new).unwrap());
    let mut remote = dl0::open(&server, REMOTE, &cancel).unwrap();
    assert_eq!(remote.sha256("/mods/a.pak").unwrap(), done.added[0].sha256);

    // File .dat hỏng thì không được đẩy lên đè bản đang tốt.
    let mut broken = fs::read(&new).unwrap();
    broken[disk::CG_AT * disk::BLOCK + 0x18] ^= 1;
    fs::write(&new, broken).unwrap();
    let before = ps5.count("STOR");
    assert!(dl0::upload(&server, &new, REMOTE, &[], ctx).is_err());
    assert_eq!(ps5.count("STOR"), before);
}

#[test]
fn a_cut_download_leaves_nothing_behind() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    ps5.put("/data/x.dat", &noise(500_000));
    ps5.cut("/data/x.dat", &[200_000]);
    let cancel = CancelToken::new();
    let ctx = JobCtx { cancel: &cancel, on_progress: &|_| (), on_log: &|_| () };
    assert!(dl0::download(&ps5.server(), "/data/x.dat", &dir.path().join("x.dat"), ctx).is_err());
    assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 0);
}
