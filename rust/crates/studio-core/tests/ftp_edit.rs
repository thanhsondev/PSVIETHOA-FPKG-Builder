//! Lưu tệp đã sửa lên PS5: đứt ở bước nào thì trên máy cũng phải còn nguyên bản cũ hoặc đủ bản mới.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

mod support;

use std::sync::atomic::Ordering::SeqCst;

use studio_core::{
    Result,
    job::CancelToken,
    net::{
        edit::{self, LIMIT, Saving},
        ftp::Client,
    },
};
use support::{Ps5, noise};

const PATH: &str = "/data/cfg.ini";

fn save(ps5: &Ps5, data: &[u8], opened: Option<edit::Stamp>) -> Result<Saving> {
    edit::save(&|| Client::connect(ps5.server(), &CancelToken::new(), None), PATH, data, opened)
}

#[test]
fn edits_are_saved_and_leave_nothing_behind() {
    for strict in [false, true] {
        let ps5 = Ps5::start();
        ps5.disk.strict_rename.store(strict, SeqCst);
        ps5.put(PATH, b"cu");
        let loaded = edit::load(&mut ps5.client(), PATH).unwrap();
        assert_eq!((loaded.data.as_slice(), loaded.size), (&b"cu"[..], 2));
        let Saving::Done(stamp) = save(&ps5, b"ban moi", Some(loaded.stamp)).unwrap() else { panic!("chưa ai đổi tệp") };
        assert_eq!(ps5.get(PATH).unwrap(), b"ban moi");
        assert_eq!(ps5.paths(), ["/data", PATH], "không để lại tệp tạm");
        assert!(matches!(save(&ps5, b"lan hai", Some(stamp)).unwrap(), Saving::Done(_)));
        assert_eq!(ps5.get(PATH).unwrap(), b"lan hai");
    }
}

#[test]
fn a_file_changed_by_someone_else_is_not_overwritten_silently() {
    let ps5 = Ps5::start();
    ps5.put(PATH, b"cu");
    let opened = edit::load(&mut ps5.client(), PATH).unwrap().stamp;
    ps5.put(PATH, b"nguoi khac sua");
    assert_eq!(save(&ps5, b"moi", Some(opened)).unwrap(), Saving::Changed);
    assert_eq!(ps5.get(PATH).unwrap(), b"nguoi khac sua");
    assert!(matches!(save(&ps5, b"moi", None).unwrap(), Saving::Done(_)));
    assert_eq!(ps5.get(PATH).unwrap(), b"moi");
}

/// Cắt mạng ở từng bước một, với cả máy chủ cho đè lẫn máy chủ không cho đè.
#[test]
fn a_broken_link_never_loses_the_old_file() {
    let steps = ["CWD", "PASV", "STOR", "SIZE", "SITE", "RNFR", "RNTO /data/cfg.ini.vhold", "RNTO /data/cfg.ini", "DELE"];
    let (old, new) = (b"ban cu dang dung".to_vec(), noise(400_000));
    for strict in [false, true] {
        for step in steps {
            let ps5 = Ps5::start();
            ps5.disk.strict_rename.store(strict, SeqCst);
            ps5.put(PATH, &old);
            let opened = edit::load(&mut ps5.client(), PATH).unwrap().stamp;
            ps5.disk.drop_before.lock().unwrap().push(step.to_owned());
            let result = save(&ps5, &new, Some(opened));
            let left = ps5.get(PATH);
            assert!(left.as_ref() == Some(&old) || left.as_ref() == Some(&new), "{step}: tệp mất hoặc cụt ({:?})", left.map(|l| l.len()));
            assert!(result.is_err() || left.as_ref() == Some(&new), "{step}: báo đã lưu mà chưa lưu");
        }
        // Đứt giữa lúc gửi: tệp tạm cụt không được thay vào.
        let ps5 = Ps5::start();
        ps5.put(PATH, &old);
        ps5.cut(&format!("{PATH}.vhnew"), &[100_000]);
        assert!(save(&ps5, &new, None).unwrap_err().to_string().contains("tệp cũ trên PS5 vẫn nguyên"));
        assert_eq!(ps5.paths(), ["/data", PATH]);
        assert_eq!(ps5.get(PATH).unwrap(), old);
    }
}

#[test]
fn a_big_file_is_only_read_from_the_start() {
    let ps5 = Ps5::start();
    let data = noise(3 << 20);
    ps5.put(PATH, &data);
    let mut client = ps5.client();
    let loaded = edit::load(&mut client, PATH).unwrap();
    assert_eq!(loaded.size, 3 << 20);
    assert!(loaded.data == data[..usize::try_from(LIMIT).unwrap()]);
    assert!(edit::load(&mut client, "/data/khong-co").is_err());
}
