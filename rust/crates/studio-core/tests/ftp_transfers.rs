//! Hàng chờ truyền và xoá cây thư mục, với một máy chủ FTP giả có ổ đĩa, có thể từ chối kết nối hoặc đứt giữa chừng.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

mod support;

use std::{
    fs,
    io::{Read as _, Seek as _, SeekFrom},
    path::Path,
    sync::{Mutex, atomic::Ordering::SeqCst},
    thread,
    time::{Duration, Instant},
};

use studio_core::{
    Error,
    job::CancelToken,
    net::{
        eta::EtaModel,
        ftp::{Entry, EntryKind, Limits},
        queue::{Hooks, OnExists, Options, Queue, State},
        remote_file::RemoteFile,
        wipe::{self, Root, Wiper},
    },
    ps5::installed,
};
use support::{Ps5, noise};

fn run(queue: &Queue, options: &Options) {
    let hooks = Hooks { ask: &|_, _| OnExists::Skip, on_finished: &|_| (), on_log: &|_| () };
    queue.run(options, hooks, &CancelToken::new());
}

fn with(exists: OnExists) -> Options {
    Options { exists, ..Options::default() }
}

fn states(queue: &Queue) -> Vec<State> {
    queue.items().iter().map(|i| i.live().state).collect()
}

fn entry(path: &str, kind: EntryKind, size: u64) -> Entry {
    let name = path.rsplit('/').next().unwrap().to_owned();
    Entry { name, path: path.to_owned(), kind, size, modified: "2025-01-02T03:04:05Z".parse().ok(), permissions: String::new(), link_target: None }
}

/// Cho file một giờ sửa cũ, để "mới hơn" có nghĩa.
fn write_old(path: &Path, data: &[u8]) {
    fs::write(path, data).unwrap();
    let when = "2024-06-01T00:00:00Z".parse::<jiff::Timestamp>().unwrap();
    fs::OpenOptions::new().write(true).open(path).unwrap().set_modified(when.into()).unwrap();
}

#[test]
fn a_folder_goes_up_and_comes_back_identical() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let game = dir.path().join("Trò chơi");
    fs::create_dir_all(game.join("sce_sys/rỗng")).unwrap();
    write_old(&game.join("eboot.bin"), &noise(3_000_000));
    fs::write(game.join("sce_sys/rỗng.txt"), b"").unwrap();
    for i in 0..40 {
        fs::write(game.join(format!("sce_sys/{i}.dat")), noise(i * 1000)).unwrap();
    }
    let queue = ps5.queue(4);
    assert_eq!(queue.add_upload(&game, "/data/homebrew").unwrap(), 42);
    run(&queue, &Options::default());
    assert!(states(&queue).iter().all(|s| *s == State::Done), "{:?}", queue.items());
    assert!(ps5.get("/data/homebrew/Trò chơi/eboot.bin").unwrap() == noise(3_000_000));
    assert!(ps5.paths().contains(&"/data/homebrew/Trò chơi/sce_sys/rỗng".to_owned()));
    assert_eq!(ps5.disk.nodes.lock().unwrap()["/data/homebrew/Trò chơi/eboot.bin"].1, "20240601000000");
    assert!(ps5.disk.peak.load(SeqCst) <= 4);

    let back = dir.path().join("về");
    let queue = ps5.queue(4);
    let count = queue.add_download(&mut ps5.client(), &entry("/data/homebrew/Trò chơi", EntryKind::Directory, 0), &back, &CancelToken::new()).unwrap();
    assert_eq!(count, 42);
    run(&queue, &Options::default());
    let summary = queue.summary(&EtaModel::default());
    assert_eq!((summary.total.files, summary.total.done, summary.jobs.len()), (42, 42, 1));
    assert_eq!(summary.total.bytes, summary.total.bytes_done);
    for f in studio_core::fsutil::walk(&game).unwrap().files {
        let copy = back.join("Trò chơi").join(&f.rel);
        assert!(fs::read(&copy).unwrap() == fs::read(&f.full).unwrap(), "{}", f.rel);
    }
    let modified: jiff::Timestamp = fs::metadata(back.join("Trò chơi/eboot.bin")).unwrap().modified().unwrap().try_into().unwrap();
    assert_eq!(modified.to_string(), "2024-06-01T00:00:00Z");
}

/// Bản C# coi phần đang chép dở của chính nó là "file đã có" rồi bỏ qua, báo xong với file cụt.
#[test]
fn a_cut_transfer_is_never_mistaken_for_an_existing_file() {
    let data = noise(2_000_000);
    for exists in [OnExists::Skip, OnExists::IfNewer, OnExists::Overwrite, OnExists::Resume, OnExists::IfSizeDiffers, OnExists::Ask] {
        let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
        write_old(&dir.path().join("lên.bin"), &data);
        ps5.put("/data/xuống.bin", &data);
        ps5.cut("/data/lên.bin", &[700_000, 300_000]);
        ps5.cut("/data/xuống.bin", &[900_000, 0]);
        let queue = ps5.queue(2);
        queue.add_upload(&dir.path().join("lên.bin"), "/data").unwrap();
        queue.add_download(&mut ps5.client(), &entry("/data/xuống.bin", EntryKind::File, 2_000_000), dir.path(), &CancelToken::new()).unwrap();
        run(&queue, &with(exists));
        assert_eq!(states(&queue), [State::Done, State::Done], "{exists:?} {:?}", queue.items());
        assert!(ps5.get("/data/lên.bin").unwrap() == data, "{exists:?}");
        assert!(fs::read(dir.path().join("xuống.bin")).unwrap() == data, "{exists:?}");
        assert!(ps5.count("REST") >= 2, "{exists:?}: phải chép tiếp, không chép lại");
    }
}

#[test]
fn a_source_edited_between_attempts_is_sent_from_the_start() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let path = dir.path().join("a.bin");
    write_old(&path, &noise(2_000_000));
    ps5.cut("/data/a.bin", &[700_000]);
    let queue = ps5.queue(1);
    queue.add_upload(&path, "/data").unwrap();
    run(&queue, &Options { max_attempts: 1, ..Options::default() });
    assert_eq!(states(&queue), [State::Failed]);
    let edited: Vec<u8> = noise(2_000_000).into_iter().rev().collect();
    fs::write(&path, &edited).unwrap();
    queue.retry_failed();
    run(&queue, &Options::default());
    assert!(ps5.get("/data/a.bin").unwrap() == edited);
}

#[test]
fn existing_files_follow_the_chosen_policy() {
    let new = noise(10_000);
    // (lựa chọn, nội dung đang có, giờ sửa đang có, có ghi không)
    let cases: &[(OnExists, &[u8], &str, bool)] = &[
        (OnExists::Skip, b"cu", "20200101000000", false),
        (OnExists::Ask, b"cu", "20200101000000", false),
        (OnExists::Overwrite, &noise(10_000), "20200101000000", true),
        (OnExists::Resume, &new[..4000], "20200101000000", true),
        (OnExists::Resume, &noise(10_000), "20200101000000", false),
        (OnExists::Resume, &noise(12_000), "20200101000000", true),
        (OnExists::IfSizeDiffers, &noise(10_000), "20200101000000", false),
        (OnExists::IfSizeDiffers, b"cu", "20300101000000", true),
        (OnExists::IfNewer, b"cu", "20240601000000", false),
        (OnExists::IfNewer, b"cu", "20240531000000", true),
    ];
    for (exists, old, time, writes) in cases {
        let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
        write_old(&dir.path().join("a.bin"), &new);
        ps5.disk.nodes.lock().unwrap().insert("/data/a.bin".to_owned(), (Some(old.to_vec()), (*time).to_owned()));
        let queue = ps5.queue(1);
        queue.add_upload(&dir.path().join("a.bin"), "/data").unwrap();
        run(&queue, &with(*exists));
        assert_eq!(states(&queue), [if *writes { State::Done } else { State::Skipped }], "{exists:?} {}", old.len());
        assert!(ps5.get("/data/a.bin").unwrap() == if *writes { new.as_slice() } else { *old }, "{exists:?} {}", old.len());
        let forced = ps5.queue(1);
        forced.add_replacement(&dir.path().join("a.bin"), "/data/a.bin").unwrap();
        run(&forced, &with(OnExists::Skip));
        assert!(ps5.get("/data/a.bin").unwrap() == new);
    }
}

#[test]
fn refused_connections_lower_the_worker_count_without_losing_files() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    ps5.disk.max_connections.store(2, SeqCst);
    ps5.disk.slow.store(5, SeqCst);
    for i in 0..30 {
        fs::write(dir.path().join(format!("{i}.bin")), noise(50_000 + i)).unwrap();
    }
    let queue = ps5.queue(8);
    for i in 0..30 {
        queue.add_upload(&dir.path().join(format!("{i}.bin")), "/data").unwrap();
    }
    run(&queue, &Options::default());
    assert!(states(&queue).iter().all(|s| *s == State::Done), "{:?}", queue.items());
    assert_eq!(queue.finished_count(), 30);
    assert!(queue.target_workers() <= 2, "{}", queue.target_workers());
    assert_eq!(queue.active_workers(), 0);
}

#[test]
fn stopping_keeps_the_partial_file_and_retry_finishes_it() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let data = noise(4_000_000);
    ps5.put("/data/to.bin", &data);
    ps5.disk.slow.store(20, SeqCst);
    let queue = ps5.queue(1);
    queue.add_download(&mut ps5.client(), &entry("/data/to.bin", EntryKind::File, 4_000_000), dir.path(), &CancelToken::new()).unwrap();
    let cancel = CancelToken::new();
    let started = Instant::now();
    thread::scope(|scope| {
        scope.spawn(|| {
            while queue.bytes_moved() < 1_000_000 {
                thread::sleep(Duration::from_millis(5));
            }
            cancel.cancel();
        });
        queue.run(&with(OnExists::Skip), Hooks { ask: &|_, _| OnExists::Skip, on_finished: &|_| (), on_log: &|_| () }, &cancel);
    });
    assert!(started.elapsed() < Duration::from_secs(3));
    assert_eq!(states(&queue), [State::Cancelled]);
    let partial = fs::metadata(dir.path().join("to.bin")).unwrap().len();
    assert!((1_000_000..4_000_000).contains(&partial), "{partial}");
    ps5.disk.slow.store(0, SeqCst);
    assert_eq!(queue.retry_failed(), 1);
    run(&queue, &with(OnExists::Skip));
    assert_eq!(states(&queue), [State::Done]);
    assert!(fs::read(dir.path().join("to.bin")).unwrap() == data);
}

#[test]
fn split_downloads_join_up_and_a_broken_one_leaves_only_solid_data() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let data = noise(5_000_003);
    ps5.put("/data/to.bin", &data);
    let options = || Options { segments: 4, segment_threshold: 1 << 20, ..Options::default() };
    let download = |queue: &Queue| queue.add_download(&mut ps5.client(), &entry("/data/to.bin", EntryKind::File, 5_000_003), dir.path(), &CancelToken::new()).unwrap();
    ps5.cut("/data/to.bin", &[600_000]);
    let queue = ps5.queue(1);
    download(&queue);
    run(&queue, &options());
    assert_eq!(states(&queue), [State::Done], "{:?}", queue.items());
    assert!(ps5.count("REST") >= 4 && fs::read(dir.path().join("to.bin")).unwrap() == data);

    // Mọi lần đều đứt: thứ còn lại phải là phần đầu liền mạch của file, và lần sau chép tiếp từ đó.
    fs::remove_file(dir.path().join("to.bin")).unwrap();
    ps5.cut("/data/to.bin", &[300_000; 12]);
    let queue = ps5.queue(1);
    download(&queue);
    run(&queue, &Options { max_attempts: 1, ..options() });
    assert_eq!(states(&queue), [State::Failed]);
    let left = fs::read(dir.path().join("to.bin")).unwrap();
    assert!(left.len() < data.len() && left == data[..left.len()], "{}", left.len());
    assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 1, "không để lại file tạm");
    ps5.disk.cuts.lock().unwrap().clear();
    queue.retry_failed();
    run(&queue, &options());
    assert!(fs::read(dir.path().join("to.bin")).unwrap() == data);
}

#[test]
fn missing_and_shrunken_files_are_reported() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    ps5.put("/data/ngắn.bin", &noise(1000));
    let queue = ps5.queue(2);
    for path in ["/data/không có.bin", "/data/ngắn.bin"] {
        queue.add_download(&mut ps5.client(), &entry(path, EntryKind::File, 5000), dir.path(), &CancelToken::new()).unwrap();
    }
    run(&queue, &Options::default());
    assert_eq!(states(&queue), [State::Failed, State::Done]);
    let items = queue.items();
    assert_eq!((items[0].live().attempts, items[1].live().size), (1, 1000));
    assert!(items[0].live().error.contains("550"));
}

#[test]
fn speed_limit_is_shared_by_all_files() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let limits = Limits::default();
    limits.upload.set(1_000_000);
    let queue = Queue::new(ps5.server(), 4, limits);
    for i in 0..4 {
        fs::write(dir.path().join(format!("{i}.bin")), noise(300_000)).unwrap();
        queue.add_upload(&dir.path().join(format!("{i}.bin")), "/data").unwrap();
    }
    let start = Instant::now();
    run(&queue, &Options::default());
    let took = start.elapsed().as_secs_f64();
    assert!((0.8..3.0).contains(&took), "1,2 MB với 1 MB/giây mất {took}");
}

fn big_tree(ps5: &Ps5) -> Root {
    for d in 0..6 {
        ps5.mkdir(&format!("/data/game{}", if d == 0 { String::new() } else { format!("/{d}") }));
        for sub in 0..4 {
            if d > 0 {
                ps5.mkdir(&format!("/data/game/{d}/{sub}"));
                for f in 0..10 {
                    ps5.put(&format!("/data/game/{d}/{sub}/{f}.bin"), &[7; 10]);
                }
            }
        }
    }
    ps5.put("/data/giữ lại.bin", b"x");
    Root { path: "/data/game".to_owned(), is_dir: true, size: 0 }
}

fn quick(workers: usize) -> wipe::Options {
    wipe::Options { backoff: vec![Duration::from_millis(50); 3], ..wipe::Options::new(workers) }
}

#[test]
fn a_tree_is_counted_then_deleted_even_when_the_link_is_bad() {
    let ps5 = Ps5::start();
    let root = big_tree(&ps5);
    ps5.disk.max_connections.store(3, SeqCst);
    ps5.disk.slow.store(1, SeqCst);
    ps5.disk.drop_after_delete.lock().unwrap().extend(["/data/game/1/0/3.bin".to_owned(), "/data/game/5/3/9.bin".to_owned()]);
    let log = |_: &str| ();
    let wiper = Wiper::new(ps5.server(), quick(12), CancelToken::new(), &log);
    wiper.count(&[root]).unwrap();
    let s = wiper.stats();
    assert_eq!((s.files_found, s.dirs_found, s.bytes_found, s.dirs_listed), (200, 26, 2000, 26));
    assert_eq!(ps5.paths().len(), 228, "đếm thì chưa được xoá gì");
    wiper.delete().unwrap();
    let s = wiper.stats();
    assert_eq!((s.files_deleted, s.dirs_deleted, s.failed, s.connections), (200, 26, 0, 0), "{:?}", wiper.failures());
    assert!(s.retries >= 2);
    assert_eq!(ps5.paths(), ["/data", "/data/giữ lại.bin"]);
}

#[test]
fn deletion_refuses_system_folders_and_stops_on_cancel() {
    let ps5 = Ps5::start();
    let root = big_tree(&ps5);
    let log = |_: &str| ();
    let cancel = CancelToken::new();
    let wiper = Wiper::new(ps5.server(), quick(2), cancel.clone(), &log);
    let system = Root { path: "/user/app".to_owned(), is_dir: true, size: 0 };
    assert!(matches!(wiper.count(&[root.clone(), system]), Err(Error::Invalid(_))));
    assert_eq!(wiper.stats().dirs_found, 0);
    wiper.count(&[root]).unwrap();
    cancel.cancel();
    assert!(matches!(wiper.delete(), Err(Error::Cancelled)));
    assert!(ps5.paths().len() > 200);
}

#[test]
fn deletion_gives_up_when_the_console_never_answers() {
    let ps5 = Ps5::start();
    let root = big_tree(&ps5);
    ps5.disk.max_connections.store(0, SeqCst);
    let said = Mutex::new(0);
    let log = |_: &str| *said.lock().unwrap() += 1;
    let wiper = Wiper::new(ps5.server(), quick(4), CancelToken::new(), &log);
    assert!(matches!(wiper.count(&[root]), Err(Error::Ftp { code: 0, .. })));
    assert_eq!(*said.lock().unwrap(), 3);
}

#[test]
fn a_remote_file_reads_like_a_local_one() {
    let ps5 = Ps5::start();
    let data = noise(70 << 20);
    ps5.put("/data/app.pkg", &data);
    let mut file = RemoteFile::open(ps5.server(), "/data/app.pkg", &CancelToken::new()).unwrap();
    let mut buf = vec![0; 100_000];
    for at in [0, (1 << 20) - 50_000, 69 << 20, 12_345_678, 1000] {
        file.seek(SeekFrom::Start(at as u64)).unwrap();
        file.read_exact(&mut buf).unwrap();
        assert!(buf == data[at..at + buf.len()], "{at}");
    }
    assert_eq!(file.downloaded(), 4 << 20, "5 lần đọc chạm 4 khối, khối đã có thì không tải lại");
    ps5.cut("/data/app.pkg", &[1000]);
    file.seek(SeekFrom::End(-(2 << 20))).unwrap();
    file.read_exact(&mut buf).unwrap();
    assert!(buf == data[68 << 20..][..100_000], "đứt thì tự nối lại");
    assert_eq!(file.seek(SeekFrom::End(0)).unwrap(), file.length());
    assert_eq!(file.read(&mut buf).unwrap(), 0);
    assert!(file.seek(SeekFrom::Current(-(100 << 20))).is_err());
    assert!(RemoteFile::open(ps5.server(), "/data/không có", &CancelToken::new()).is_err());
}

#[test]
fn installed_games_are_found_on_every_drive() {
    let ps5 = Ps5::start();
    for dir in ["/user", "/user/app", "/user/appmeta", "/user/appmeta/PPSA00001", "/mnt", "/mnt/ext1", "/mnt/ext1/user", "/mnt/ext1/user/app", "/mnt/usb0", "/mnt/sandbox"] {
        ps5.mkdir(dir);
    }
    let install = |root: &str, id: &str, magic: &[u8]| {
        ps5.mkdir(&format!("{root}/{id}"));
        ps5.put(&format!("{root}/{id}/app.pkg"), &[magic, &noise(200_000)].concat());
    };
    install("/user/app", "PPSA00001", b"\x7FFIH");
    install("/mnt/ext1/user/app", "PPSA00002", b"\x7FFIH");
    install("/user/app", "CUSA00003", b"\x7FCNT");
    install("/user/app", "NPXS00004", b"\x7FFIH");
    ps5.mkdir("/user/app/PPSA00005"); // bản dump, không có gói
    ps5.put("/user/appmeta/PPSA00001/param.json", br#"{"contentVersion":"01.002.003","localizedParameters":{"en-US":{"titleName":"Zelda"}}}"#);
    ps5.put("/user/appmeta/PPSA00001/icon0.png", b"png");
    ps5.put("/mnt/ext1/user/app/PPSA00002/app.json", br#"{"fake":false,"pieces":[{"url":"http://1.2.3.4/a/Bananza.pkg"}]}"#);
    let games = installed::scan(&ps5.server(), 4, &CancelToken::new(), &|_| ()).unwrap();
    let seen: Vec<_> = games.iter().map(|g| (g.title_id.as_str(), g.display_title(), g.version.as_str(), g.location.as_str(), g.is_fake, g.icon.is_some())).collect();
    assert_eq!(seen, [("PPSA00002", "Bananza.pkg", "", "ext1", false, false), ("PPSA00001", "Zelda", "01.002", "Bộ nhớ trong", true, true)]);
    assert_eq!(games[0].package_size, 200_004);
}

/// Mở máy chủ giả cho bộ thử `FtpQueueChecks` của bản C#; cổng ghi vào file `FAKE_PS5_PORT_FILE`.
#[test]
#[ignore = "chỉ chạy tay"]
fn serve_other_programs() {
    let ps5 = Ps5::start();
    fs::write(std::env::var_os("FAKE_PS5_PORT_FILE").unwrap(), ps5.port.to_string()).unwrap();
    thread::sleep(Duration::from_secs(90));
}
