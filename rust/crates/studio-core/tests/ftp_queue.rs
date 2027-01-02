//! Danh sách tệp của hàng chờ: đếm, lọc, bỏ, thử lại, và giữ qua lần tắt chương trình.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

mod support;

use std::{
    fs,
    path::Path,
    sync::{Arc, atomic::Ordering::SeqCst},
    thread,
    time::{Duration, Instant},
};

use studio_core::{
    job::CancelToken,
    net::{
        ftp::{Limits, Server},
        queue::{Hooks, OnExists, Options, Queue, Saved, State},
    },
};
use support::{Ps5, noise};

const ALL: [State; 6] = [State::Queued, State::Running, State::Done, State::Failed, State::Skipped, State::Cancelled];

fn run(queue: &Queue, options: &Options, cancel: &CancelToken) {
    let hooks = Hooks { ask: &|_, _| OnExists::Skip, on_finished: &|_| (), on_log: &|_| () };
    queue.run(options, hooks, cancel);
}

/// Bộ đếm nhanh phải luôn khớp với đếm tay.
fn counts(queue: &Queue) -> [usize; 6] {
    let counted = ALL.map(|s| queue.count(s));
    let by_hand = ALL.map(|s| queue.items().iter().filter(|i| i.live().state == s).count());
    assert_eq!(counted, by_hand);
    counted
}

fn files(dir: &Path, count: usize, size: usize) {
    fs::create_dir_all(dir).unwrap();
    for i in 0..count {
        fs::write(dir.join(format!("{i:03}.bin")), noise(size)).unwrap();
    }
}

#[test]
fn counts_follow_every_change() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let game = dir.path().join("game");
    files(&game, 20, 1000);
    let queue = ps5.queue(3);
    queue.add_upload(&game, "/data").unwrap();
    assert_eq!(counts(&queue), [21, 0, 0, 0, 0, 0]);
    let before = queue.version();
    fs::remove_file(game.join("003.bin")).unwrap();
    fs::remove_file(game.join("004.bin")).unwrap();
    assert_eq!(queue.remove(|i, _| i.remote.ends_with("019.bin")), 1);
    assert!(queue.version() > before);
    run(&queue, &Options::default(), &CancelToken::new());
    assert_eq!(counts(&queue), [0, 0, 18, 2, 0, 0]);
    assert!(ps5.get("/data/game/019.bin").is_none(), "tệp đã bỏ khỏi hàng không được chép");

    fs::write(game.join("003.bin"), b"moi").unwrap();
    assert_eq!(queue.retry(|i, _| i.remote.ends_with("003.bin")), 1);
    run(&queue, &Options::default(), &CancelToken::new());
    assert_eq!(counts(&queue), [0, 0, 19, 1, 0, 0]);
    assert_eq!(queue.matching(|s| s == State::Failed)[0].remote, "/data/game/004.bin");
    queue.clear_finished();
    assert_eq!(counts(&queue), [0, 0, 0, 1, 0, 0]);
}

#[test]
fn removing_files_while_copying_never_touches_the_running_ones() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let game = dir.path().join("game");
    files(&game, 60, 200_000);
    ps5.disk.slow.store(5, SeqCst);
    let queue = ps5.queue(4);
    queue.add_upload(&game, "/data").unwrap();
    let removed = thread::scope(|scope| {
        scope.spawn(|| run(&queue, &Options::default(), &CancelToken::new()));
        while queue.count(State::Done) < 5 {
            thread::sleep(Duration::from_millis(5));
        }
        queue.remove(|_, _| true)
    });
    let [waiting, running, done, failed, ..] = counts(&queue);
    assert_eq!((waiting, running, failed), (0, 0, 0));
    assert!(removed > 10 && done > 0 && done + removed == 61, "bỏ {removed}, xong {done}");
}

/// Đọc danh sách tệp chậm hơn chép: hàng chờ phải đợi, không được dừng giữa chừng.
#[test]
fn a_running_queue_waits_for_files_still_being_added() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    files(dir.path(), 3, 100);
    let queue = Arc::new(ps5.queue(2));
    let adding = queue.adding();
    thread::scope(|scope| {
        let runner = scope.spawn(|| run(&queue, &Options::default(), &CancelToken::new()));
        for i in 0..3 {
            thread::sleep(Duration::from_millis(400));
            assert!(!runner.is_finished());
            queue.add_upload(&dir.path().join(format!("{i:03}.bin")), "/data").unwrap();
        }
        drop(adding);
    });
    assert_eq!(counts(&queue), [0, 0, 3, 0, 0, 0]);
}

#[test]
fn an_unfinished_queue_survives_a_restart() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    let game = dir.path().join("Trò chơi");
    files(&game, 6, 300_000);
    fs::create_dir(game.join("rỗng")).unwrap();
    ps5.disk.slow.store(20, SeqCst);
    ps5.cut("/data/Trò chơi/001.bin", &[100_000]);
    let queue = ps5.queue(1);
    queue.add_upload(&game, "/data").unwrap();
    let cancel = CancelToken::new();
    thread::scope(|scope| {
        scope.spawn(|| run(&queue, &Options { max_attempts: 1, ..Options::default() }, &cancel));
        while queue.count(State::Done) < 5 {
            thread::sleep(Duration::from_millis(2));
        }
        thread::sleep(Duration::from_millis(40));
        cancel.cancel();
    });
    let left = 8 - queue.count(State::Done);
    assert!(left >= 2 && queue.count(State::Failed) == 1, "{:?}", counts(&queue));
    let raw = serde_json::to_vec(&queue.save()).unwrap();
    ps5.disk.slow.store(0, SeqCst);

    // "Lần mở sau": hàng chờ mới, chỉ biết những gì trong tệp. Chọn Bỏ qua mà tệp dở vẫn phải được chép nốt.
    let again = ps5.queue(2);
    assert_eq!(again.restore(serde_json::from_slice::<Saved>(&raw).unwrap()), left);
    assert_eq!(counts(&again), [left - 1, 0, 0, 1, 0, 0]);
    again.retry_failed();
    run(&again, &Options { exists: OnExists::Skip, ..Options::default() }, &CancelToken::new());
    assert_eq!(counts(&again), [0, 0, left, 0, 0, 0]);
    for i in 0..6 {
        assert!(ps5.get(&format!("/data/Trò chơi/{i:03}.bin")).unwrap() == noise(300_000), "{i}");
    }
    assert!(ps5.paths().contains(&"/data/Trò chơi/rỗng".to_owned()));
    assert!(again.save().is_empty());
}

#[test]
fn failed_files_are_saved_with_their_reason() {
    let (ps5, dir) = (Ps5::start(), tempfile::tempdir().unwrap());
    files(dir.path(), 1, 10);
    let queue = ps5.queue(1);
    queue.add_upload(&dir.path().join("000.bin"), "/data").unwrap();
    fs::remove_file(dir.path().join("000.bin")).unwrap();
    run(&queue, &Options::default(), &CancelToken::new());
    let error = queue.items()[0].live().error;
    let again = ps5.queue(1);
    again.restore(queue.save());
    assert_eq!(counts(&again), [0, 0, 0, 1, 0, 0]);
    assert_eq!(again.items()[0].live().error, error);
    run(&again, &Options::default(), &CancelToken::new());
    assert_eq!(counts(&again), [0, 0, 0, 1, 0, 0], "tệp lỗi chỉ chạy lại khi người dùng bấm");
}

#[test]
fn fifty_thousand_files_stay_quick_to_list_and_save() {
    let queue = Queue::new(Server::anonymous("127.0.0.1", 1), 2, Limits::default());
    let items: Vec<String> = (0..50_000).map(|i| format!(r#"{{"local":"D:\\game\\{i}.bin","remote":"/data/game/{i}.bin","size":{i}}}"#)).collect();
    let raw = format!(r#"{{"jobs":[{{"direction":"Upload","name":"game","source":"D:\\game","target":"/data/game","items":[{}]}}]}}"#, items.join(","));
    assert_eq!(queue.restore(serde_json::from_str(&raw).unwrap()), 50_000);
    let time = |what: &str, most: u64, work: &dyn Fn()| {
        let start = Instant::now();
        work();
        let took = start.elapsed();
        println!("{what}: {took:?}");
        assert!(took < Duration::from_millis(most), "{what}: {took:?}");
    };
    time("đếm và xem có đổi không, 1000 lần", 50, &|| {
        for _ in 0..1000 {
            assert_eq!((queue.count(State::Queued), queue.version()), (50_000, 50_000));
        }
    });
    time("lọc lại cả danh sách", 200, &|| assert_eq!(queue.matching(|s| s == State::Queued).len(), 50_000));
    time("ghi thành JSON", 1000, &|| assert!(serde_json::to_vec(&queue.save()).unwrap().len() > 3_000_000));
    time("bỏ nửa hàng", 500, &|| assert_eq!(queue.remove(|_, live| live.size % 2 == 0), 25_000));
}
