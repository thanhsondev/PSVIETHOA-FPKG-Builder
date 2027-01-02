//! Đọc tệp trên PS5 để đưa cho Explorer.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

mod support;

use std::{sync::atomic::Ordering::SeqCst, thread, time::Duration};

use studio_core::{
    job::CancelToken,
    net::{
        ftp::Limits,
        pull::{Pull, tree},
    },
};
use support::{Ps5, noise};

fn pull(ps5: &Ps5, path: &str, size: usize) -> Pull {
    Pull::new(ps5.server(), Limits::default(), path.to_owned(), size as u64)
}

#[test]
fn a_broken_link_is_picked_up_where_it_stopped() {
    let ps5 = Ps5::start();
    let data = noise(3_000_000);
    ps5.put("/data/a.bin", &data);
    ps5.cut("/data/a.bin", &[700_000, 0, 1_000_000]);
    let mut file = pull(&ps5, "/data/a.bin", data.len());
    let (mut got, mut buf) = (Vec::new(), vec![0; 77_777]);
    loop {
        match file.read(&mut buf).unwrap() {
            0 => break,
            n => got.extend_from_slice(&buf[..n]),
        }
    }
    assert!(got == data);
    file.seek(1_234_567);
    assert_eq!(file.read(&mut buf).unwrap(), buf.len());
    assert!(buf == data[1_234_567..][..buf.len()]);
}

#[test]
fn an_abandoned_file_closes_its_connection_and_a_missing_one_is_an_error() {
    let ps5 = Ps5::start();
    ps5.put("/data/a.bin", &noise(30_000_000));
    let mut file = pull(&ps5, "/data/a.bin", 30_000_000);
    assert_eq!(ps5.disk.live.load(SeqCst), 0, "chưa đọc thì chưa nối");
    file.read(&mut [0; 10]).unwrap();
    assert_eq!(ps5.disk.live.load(SeqCst), 1);
    drop(file);
    for _ in 0..100 {
        thread::sleep(Duration::from_millis(20));
        if ps5.disk.live.load(SeqCst) == 0 {
            break;
        }
    }
    assert_eq!(ps5.disk.live.load(SeqCst), 0);
    assert!(pull(&ps5, "/data/khong-co", 10).read(&mut [0; 10]).is_err());
    assert_eq!(pull(&ps5, "/data/rong", 0).read(&mut [0; 10]).unwrap(), 0);
}

#[test]
fn folders_come_before_what_is_inside_them() {
    let ps5 = Ps5::start();
    for dir in ["/data/g", "/data/g/s", "/data/g/rỗng"] {
        ps5.mkdir(dir);
    }
    ps5.put("/data/g/s/x:y.bin", b"123");
    ps5.put("/data/le.txt", b"1");
    let nodes = tree(&mut ps5.client(), &["/data/g".to_owned(), "/data/le.txt".to_owned()], &CancelToken::new()).unwrap();
    let seen: Vec<_> = nodes.iter().map(|n| (n.name.as_str(), n.is_dir, n.size)).collect();
    assert_eq!(seen, [("g", true, 0), (r"g\rỗng", true, 0), (r"g\s", true, 0), (r"g\s\x_y.bin", false, 3), ("le.txt", false, 1)]);
}
