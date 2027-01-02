//! Chạy với PS5 thật: `PS5_HOST=192.168.1.x cargo test -p studio-core --test real_console -- --ignored --nocapture`.
//! Chỉ ghi trong thư mục riêng dưới `/data`, và xoá thư mục đó khi xong.
#![allow(clippy::unwrap_used, clippy::print_stdout, reason = "mã kiểm thử")]

use std::{env, io::Cursor};

use studio_core::{
    job::CancelToken,
    net::ftp::{Client, EntryKind, Server},
};

const HOME: &str = "/data/psvh_studio_thu2";

fn connect() -> Client {
    let host = env::var("PS5_HOST").expect("đặt PS5_HOST");
    Client::connect(Server::anonymous(host, 2121), &CancelToken::new(), None).unwrap()
}

#[test]
#[ignore = "cần PS5 thật"]
fn every_client_call_works_on_the_console() {
    let mut c = connect();
    println!("thư mục hiện tại {}", c.working_dir().unwrap());
    println!("HELP: {:?}", c.raw("HELP").unwrap());
    println!("FEAT: {:?}", c.raw("FEAT").unwrap());
    for path in ["/data", "/mnt/ext0", "/mnt/ext1"] {
        println!("trống {path}: {:?}", c.free_space(path));
    }
    assert!(!c.dir_exists(HOME).unwrap(), "{HOME} đã có sẵn, không đụng vào");
    c.make_dir(HOME).unwrap();
    assert!(c.dir_exists(HOME).unwrap());

    let data: Vec<u8> = (0..3_000_000_u32).map(|i| i.wrapping_mul(2_654_435_761).to_le_bytes()[3]).collect();
    let (old, new) = (format!("{HOME}/cũ.bin"), format!("{HOME}/tên mới có dấu.bin"));
    assert_eq!(c.upload(&mut Cursor::new(&data), &old, 0, |_| ()).unwrap(), data.len() as u64);
    assert_eq!(c.size(&old).unwrap(), Some(data.len() as u64));
    c.rename(&old, &new).unwrap();
    assert_eq!(c.size(&old).unwrap(), None);

    println!("chmod 777: {:?}", c.chmod(&new, 0o777));
    println!("chmod thư mục: {:?}", c.chmod(HOME, 0o777));
    let when = "2024-02-03T04:05:06Z".parse().unwrap();
    println!("đặt giờ: {:?} → {:?}", c.set_modified(&new, when), c.modified(&new));
    println!("stat: {:?}", c.stat(&new).unwrap());
    let entries = c.list(HOME).unwrap();
    assert_eq!(entries.iter().filter(|e| e.kind == EntryKind::File).count(), 1, "{entries:?}");

    let mut back = Cursor::new(Vec::new());
    c.download(&new, &mut back, 0, |_| ()).unwrap();
    assert!(back.into_inner() == data);
    for (at, len) in [(0, 10), (1_234_567, 65_536), (2_999_990, 10)] {
        let mut part = Vec::new();
        c.download_range(&new, at, len, |b| {
            part.extend_from_slice(b);
            Ok(())
        })
        .unwrap();
        let from = usize::try_from(at).unwrap();
        assert!(part == data[from..from + usize::try_from(len).unwrap()], "đoạn {at}+{len}");
    }
    // Sau mọi lần cắt ngang, phiên vẫn phải dùng được.
    assert_eq!(c.size(&new).unwrap(), Some(data.len() as u64));

    println!("xoá thư mục còn file: {:?}", c.remove_dir(HOME).map_err(|e| e.to_string()));
    if c.dir_exists(HOME).unwrap() {
        c.delete(&new).unwrap();
        c.remove_dir(HOME).unwrap();
    }
    assert!(!c.dir_exists(HOME).unwrap());
}
