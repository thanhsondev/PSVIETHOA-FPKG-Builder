//! Resign save trên một garlic-savemgr giả: máy có save thật của user, mở / mã hoá lại / chép, và các kiểu trả lời sai.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

use std::{
    collections::BTreeMap,
    env, fs,
    io::{BufRead as _, BufReader, Cursor, Read as _, Write as _},
    net::{TcpListener, TcpStream},
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    thread,
};

use serde_json::{Value, json};
use studio_core::{
    Error,
    job::{CancelToken, JobCtx},
    save::{self, Count, Options, SaveSfo},
};

const ACCOUNT: u64 = 0x1122_3344_5566_7788;
const USER: u32 = 0x1000_0001;
const OTHER_USER: u32 = 0x1000_0002;
const TITLE: &str = "PPSA01234";
/// Bản game khác vùng dùng chung kho save với `TITLE`.
const RUNNING: &str = "PPSA01233";
const BLOCKS: u64 = 4;

type Files = BTreeMap<String, Vec<u8>>;

#[derive(Default, Clone, Copy, PartialEq, Eq, Debug)]
enum Fault {
    #[default]
    None,
    OldBackend,
    WrongOwner,
    NoNative,
    ShortUpload,
    CorruptReopen,
    ImportWarning,
}

#[derive(Default)]
struct Console {
    /// Ảnh mã hoá → nội dung khi mở.
    known: Vec<(Vec<u8>, Files)>,
    /// (user, mã game, tên, ảnh)
    saves: Vec<(u32, String, String, Vec<u8>)>,
    mounted: Option<(Vec<u8>, Files)>,
    fault: Fault,
    serial: u8,
    installs: usize,
    /// Lần mở kế tiếp trả nội dung hỏng.
    requests: Vec<String>,
    key: Vec<u8>,
}

/// `param.sfo` PS5 đúng bố cục mà máy tạo ra.
fn ps5_sfo(account: u64, user: u32, slot: &str) -> Vec<u8> {
    let mut params = vec![0u8; 1024];
    params[4..8].copy_from_slice(&user.to_le_bytes());
    params[8..40].fill(0xA5);
    params[0x2C..0x35].copy_from_slice(RUNNING.as_bytes());
    params[0x3C..0x45].copy_from_slice(RUNNING.as_bytes());
    params[1000] = 0x77;
    let slot_z = [slot.as_bytes(), b"\0"].concat();
    let fields: [(&str, u16, usize, usize, Vec<u8>); 7] = [
        ("ACCOUNT_ID", 4, 0x1B8, 8, account.to_le_bytes().to_vec()),
        ("FORMAT", 0x204, 0x1C0, 4, b"ppr\0".to_vec()),
        ("PARAMS", 4, 0x65C, 1024, params),
        ("SAVEDATA_BLOCKS", 4, 0x1D0, 8, 1u64.to_le_bytes().to_vec()),
        ("SAVEDATA_DIRECTORY", 0x204, 0x1E0, 32, slot_z),
        ("SAVEDATA_REVISION", 4, 0x200, 16, vec![9; 16]),
        ("TITLE_ID", 0x204, 0x210, 12, [TITLE.as_bytes(), b"\0"].concat()),
    ];
    let mut out = vec![0u8; 0x65C + 1024];
    out[..8].copy_from_slice(b"\0PSF\x01\x01\0\0");
    let keys = 20 + 16 * fields.len();
    let mut key_at = 0;
    for (n, at) in [(keys, 8), (0x1B8, 12), (fields.len(), 16)] {
        out[at..at + 4].copy_from_slice(&u32::try_from(n).unwrap().to_le_bytes());
    }
    for (i, (key, format, at, room, data)) in fields.iter().enumerate() {
        let row = 20 + 16 * i;
        out[row..row + 2].copy_from_slice(&u16::try_from(key_at).unwrap().to_le_bytes());
        out[row + 2..row + 4].copy_from_slice(&format.to_le_bytes());
        for (n, off) in [(data.len(), 4), (*room, 8), (at - 0x1B8, 12)] {
            out[row + off..row + off + 4].copy_from_slice(&u32::try_from(n).unwrap().to_le_bytes());
        }
        out[keys + key_at..keys + key_at + key.len()].copy_from_slice(key.as_bytes());
        key_at += key.len() + 1;
        out[*at..at + data.len()].copy_from_slice(data);
    }
    assert!(keys + key_at <= 0x1B8);
    out
}

fn image(tag: u8, blocks: u64) -> Vec<u8> {
    let mut b = vec![0u8; usize::try_from(blocks * 65536).unwrap()];
    b[0] = 2;
    b[32..36].copy_from_slice(&0x10000u32.to_le_bytes());
    b[56..64].copy_from_slice(&blocks.to_le_bytes());
    b[0x800..0x808].copy_from_slice(b"pfsSKKey");
    b[0x900] = tag;
    b
}

fn content(sfo: Vec<u8>, data: &[u8]) -> Files {
    [("sce_sys/param.sfo", sfo), ("sce_sys/keystone", vec![0x5A; 96]), ("data/game.sav", data.to_vec())].map(|(k, v)| (k.to_owned(), v)).into()
}

fn zip(files: &Files, prefix: &str) -> Vec<u8> {
    let mut z = zip::ZipWriter::new(Cursor::new(Vec::new()));
    for (name, data) in files {
        z.start_file(format!("{prefix}{name}"), zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap().into_inner()
}

fn unzip(raw: &[u8]) -> Files {
    let mut z = zip::ZipArchive::new(Cursor::new(raw)).unwrap();
    (0..z.len())
        .map(|i| {
            let mut e = z.by_index(i).unwrap();
            let mut data = Vec::new();
            e.read_to_end(&mut data).unwrap();
            (e.name().to_owned(), data)
        })
        .collect()
}

enum Reply {
    Json(Value),
    Raw(Vec<u8>),
}

impl Console {
    fn answer(&mut self, target: &str, body: Vec<u8>) -> Reply {
        let (path, query) = target.split_once('?').unwrap_or((target, ""));
        self.requests.push(path.to_owned());
        let arg = |name: &str| query.split('&').find_map(|p| p.strip_prefix(&format!("{name}="))).map(|v| v.replace("%2F", "/").replace("%20", " ")).unwrap_or_default();
        let ok = Reply::Json(json!({ "ok": true }));
        match path {
            "/api/status" => Reply::Json(json!({ "mounted": self.mounted.is_some(), "ps5param_version": u8::from(self.fault != Fault::OldBackend) })),
            "/api/users" => Reply::Json(json!({ "users": [{ "id": USER, "name": "Chính" }, { "uid": format!("{OTHER_USER:08x}"), "username": " Phụ " }] })),
            "/api/saves" => {
                let hide = self.fault == Fault::NoNative;
                let rows: Vec<_> = self
                    .saves
                    .iter()
                    .filter(|_| !hide)
                    .map(|(u, t, n, _)| json!({ "uid": format!("{u:08X}"), "title_id": t, "save_name": n, "type": "ps5", "backup": false }))
                    .collect();
                Reply::Json(json!({ "saves": rows }))
            }
            "/api/download_raw" => Reply::Raw(self.saves[arg("idx").parse::<usize>().unwrap()].3.clone()),
            "/api/mount" => {
                let image = self.saves[arg("idx").parse::<usize>().unwrap()].3.clone();
                self.mount(image)
            }
            "/api/decrypt_upload" => self.mount(body),
            "/api/unmount" => {
                self.mounted = None;
                ok
            }
            "/api/download" => Reply::Raw(zip(&self.mounted.as_ref().unwrap().1, "")),
            "/api/download_file" => Reply::Raw(self.mounted.as_ref().unwrap().1[&arg("name")].clone()),
            "/api/delete_file" => {
                self.mounted.as_mut().unwrap().1.remove(&arg("name"));
                ok
            }
            "/api/upload_file" => {
                let size = body.len() - usize::from(self.fault == Fault::ShortUpload);
                self.mounted.as_mut().unwrap().1.insert(arg("name"), body);
                Reply::Json(json!({ "ok": true, "size": size }))
            }
            "/api/download_new" => {
                let (mut image, mut files) = self.mounted.take().unwrap();
                self.serial += 1;
                image[0x901] = self.serial;
                if self.fault == Fault::CorruptReopen {
                    files.insert("data/game.sav".to_owned(), b"HONG".to_vec());
                }
                self.known.push((image.clone(), files));
                Reply::Raw(image)
            }
            "/api/ps5param_check" => Reply::Json(json!({ "ok": self.fault != Fault::WrongOwner })),
            "/api/import_check" => ok,
            "/api/import_finish" => {
                let (image, files) = self.mounted.take().unwrap();
                let slot = SaveSfo::parse(files["sce_sys/param.sfo"].clone()).unwrap().text("SAVEDATA_DIRECTORY").unwrap();
                let (user, name) = (save::parse_user(&arg("uid")).unwrap(), format!("sdimg_{slot}"));
                self.saves.retain(|(u, _, n, _)| (*u, n) != (user, &name));
                self.saves.push((user, TITLE.to_owned(), name, image));
                self.installs += 1;
                Reply::Json(json!({ "ok": true, "warning": if self.fault == Fault::ImportWarning { "db" } else { "" } }))
            }
            "/api/upload_key" => {
                self.key = body;
                ok
            }
            "/api/resign" => {
                assert_eq!((self.key.len(), arg("aid").as_str()), (0x60, "1122334455667788"));
                ok
            }
            "/api/resign_download" => Reply::Raw(b"PK-ps4".to_vec()),
            other => panic!("địa chỉ lạ {other}"),
        }
    }

    fn mount(&mut self, image: Vec<u8>) -> Reply {
        assert!(self.mounted.is_none(), "đang mở save khác");
        match self.known.iter().find(|(i, _)| *i == image) {
            Some((_, files)) => {
                self.mounted = Some((image, files.clone()));
                Reply::Json(json!({ "ok": true }))
            }
            None => Reply::Json(json!({ "error": "khong mo duoc" })),
        }
    }
}

fn serve(port: u16, console: &Arc<Mutex<Console>>) -> u16 {
    let listener = TcpListener::bind(("127.0.0.1", port)).unwrap();
    let port = listener.local_addr().unwrap().port();
    let console = Arc::clone(console);
    thread::spawn(move || listener.incoming().flatten().for_each(|stream| session(&stream, &console)));
    port
}

fn session(stream: &TcpStream, console: &Mutex<Console>) {
    let mut input = BufReader::new(stream);
    let (mut target, mut length) = (String::new(), 0usize);
    loop {
        let mut line = String::new();
        if input.read_line(&mut line).unwrap_or(0) == 0 || line == "\r\n" {
            break;
        }
        if target.is_empty() {
            line.split(' ').nth(1).unwrap().clone_into(&mut target);
        } else if let Some((name, value)) = line.split_once(':').filter(|(n, _)| n.eq_ignore_ascii_case("content-length")) {
            length = value.trim().parse().unwrap_or_else(|_| panic!("{name}"));
        }
    }
    if target.is_empty() {
        return;
    }
    let mut body = vec![0; length];
    input.read_exact(&mut body).unwrap();
    let reply = match console.lock().unwrap().answer(&target, body) {
        Reply::Json(v) => v.to_string().into_bytes(),
        Reply::Raw(b) => b,
    };
    let mut out = stream;
    let _ = write!(out, "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", reply.len());
    let _ = out.write_all(&reply);
}

struct Bench {
    dir: tempfile::TempDir,
    console: Arc<Mutex<Console>>,
    options: Options,
    source: PathBuf,
}

impl Bench {
    /// Máy có save "Slot1" của user đích; trên PC là ảnh mã hoá "Slot1" của người khác.
    fn new() -> Self {
        let dir = tempfile::tempdir().unwrap();
        let game = dir.path().join(TITLE);
        fs::create_dir(&game).unwrap();
        let source = game.join("sdimg_Slot1");
        fs::write(&source, image(1, BLOCKS)).unwrap();
        let console = Arc::new(Mutex::new(Console {
            known: vec![
                (image(1, BLOCKS), content(ps5_sfo(5, 6, "Slot1"), b"cua nguoi khac")),
                (image(2, 2), content(ps5_sfo(ACCOUNT, USER, "Slot1"), b"dang choi")),
                (image(3, 3), content(ps5_sfo(99, OTHER_USER, "Slot7"), b"cua user phu")),
            ],
            saves: vec![(USER, TITLE.to_owned(), "sdimg_Slot1".to_owned(), image(2, 2)), (OTHER_USER, TITLE.to_owned(), "sdimg_Slot7".to_owned(), image(3, 3))],
            ..Console::default()
        }));
        let port = serve(0, &console);
        let options = Options { user: USER, port, garlic_port: port, backups: dir.path().join("sao-luu"), ..Options::new(ACCOUNT, "127.0.0.1") };
        Self { dir, console, options, source }
    }

    fn process(&self, path: &Path) -> (Count, String) {
        let cancel = CancelToken::new();
        let log = Mutex::new(String::new());
        let on_log = |m: &str| log.lock().unwrap().push_str(&format!("{m}\n"));
        let count = save::process(path, &self.options, JobCtx { cancel: &cancel, on_progress: &|_| {}, on_log: &on_log }).unwrap();
        assert!(self.console.lock().unwrap().mounted.is_none(), "còn save đang mở");
        (count, log.into_inner().unwrap())
    }

    fn with<T>(&self, run: impl FnOnce(JobCtx) -> T) -> T {
        run(JobCtx { cancel: &CancelToken::new(), on_progress: &|_| {}, on_log: &|_| {} })
    }

    fn on_console(&self, user: u32, name: &str) -> (Vec<u8>, Files) {
        let console = self.console.lock().unwrap();
        let image = &console.saves.iter().find(|s| s.0 == user && s.2 == name).unwrap().3;
        console.known.iter().find(|(i, _)| i == image).unwrap().clone()
    }
}

const OK: Count = Count { ok: 1, failed: 0 };
const FAILED: Count = Count { ok: 0, failed: 1 };

/// Save cho user đích: thông tin thật của máy, dung lượng của ảnh nguồn, dữ liệu game không đổi.
fn assert_signed(files: &Files, data: &[u8], slot: &str, blocks: u64) {
    let native = ps5_sfo(ACCOUNT, USER, "Slot1");
    let sfo = &files["sce_sys/param.sfo"];
    let parsed = SaveSfo::parse(sfo.clone()).unwrap();
    assert_eq!((parsed.account(), parsed.text("SAVEDATA_DIRECTORY").as_deref()), (Some(ACCOUNT), Some(slot)));
    assert_eq!(sfo[0x1D0..0x1D8], blocks.to_le_bytes());
    assert_eq!(sfo[0x65C..], native[0x65C..], "PARAMS phải giữ nguyên");
    assert_eq!(files["data/game.sav"], data);
}

#[test]
fn encrypted_save_is_decrypted_beside_the_source() {
    let b = Bench::new();
    let before = fs::read(&b.source).unwrap();
    let (count, log) = b.process(&b.source);
    assert_eq!(count, OK, "{log}");
    let zip = b.source.with_file_name("sdimg_Slot1_dec_resigned.zip");
    let files: Files = unzip(&fs::read(&zip).unwrap()).into_iter().map(|(k, v)| (k.strip_prefix("save/").unwrap().to_owned(), v)).collect();
    assert_signed(&files, b"cua nguoi khac", "Slot1", BLOCKS);
    let folder = b.source.with_file_name("sdimg_Slot1_dec").join("sdimg_Slot1");
    assert_eq!(fs::read(folder.join("data/game.sav")).unwrap(), b"cua nguoi khac");
    assert_eq!(fs::read(&b.source).unwrap(), before);
    assert_eq!(b.console.lock().unwrap().installs, 0);

    // Người dùng sửa bản đã giải mã rồi làm lại: không được đè lên bản đang sửa.
    fs::write(folder.join("data/game.sav"), b"dang sua").unwrap();
    assert_eq!(b.process(&b.source).0, OK);
    assert_eq!(fs::read(folder.join("data/game.sav")).unwrap(), b"dang sua");
    assert!(b.source.with_file_name("sdimg_Slot1_2_dec").is_dir());
}

#[test]
fn installing_backs_up_then_replaces_and_reads_back() {
    let mut b = Bench::new();
    b.options.install = true;
    let (count, log) = b.process(&b.source);
    assert_eq!(count, OK, "{log}");
    let (image, files) = b.on_console(USER, "sdimg_Slot1");
    assert_eq!(image.len() as u64, BLOCKS * 65536);
    assert_signed(&files, b"cua nguoi khac", "Slot1", BLOCKS);
    let backups: Vec<_> = walk(&b.options.backups);
    let saved = backups.iter().find(|p| p.ends_with("sdimg_Slot1")).unwrap();
    assert_eq!(fs::read(saved).unwrap(), self::image(2, 2), "bản sao lưu là save cũ trên máy");
    assert!(backups.iter().any(|p| p.ends_with("metadata.json")));
}

fn walk(dir: &Path) -> Vec<PathBuf> {
    let entries = fs::read_dir(dir).unwrap().map(|e| e.unwrap().path());
    entries.flat_map(|p| if p.is_dir() { walk(&p) } else { vec![p] }).collect()
}

#[test]
fn edited_folder_goes_back_into_the_console() {
    let mut b = Bench::new();
    b.options.install = true;
    let root = b.dir.path().join("da-sua");
    for (rel, data) in content(ps5_sfo(5, 6, "Slot1"), b"da sua") {
        fs::create_dir_all(root.join(&rel).parent().unwrap()).unwrap();
        fs::write(root.join(rel), data).unwrap();
    }
    let (count, log) = b.process(&root);
    assert_eq!(count, OK, "{log}");
    let (_, files) = b.on_console(USER, "sdimg_Slot1");
    // Không có ảnh nguồn: dùng ảnh của save thật trên máy nên dung lượng theo máy.
    assert_signed(&files, b"da sua", "Slot1", 2);
    assert!(!files.contains_key("sce_sys/param.sfo.bak"));
    assert!(root.join("sce_sys/param.sfo.bak").is_file());
}

#[test]
fn nothing_is_written_when_the_console_answers_wrongly() {
    let mut b = Bench::new();
    b.options.install = true;
    for fault in [Fault::OldBackend, Fault::WrongOwner, Fault::NoNative, Fault::ShortUpload, Fault::CorruptReopen] {
        b.console.lock().unwrap().fault = fault;
        assert_eq!(b.process(&b.source).0, FAILED, "{fault:?}");
        assert_eq!(b.console.lock().unwrap().installs, 0, "{fault:?}");
        assert_eq!(b.on_console(USER, "sdimg_Slot1").1["data/game.sav"], b"dang choi");
    }
    b.console.lock().unwrap().fault = Fault::ImportWarning;
    assert_eq!(b.process(&b.source).0, FAILED);
    b.console.lock().unwrap().fault = Fault::None;
    b.options.account = 123;
    let installs = b.console.lock().unwrap().installs;
    assert_eq!(b.process(&b.source).0, FAILED);
    assert_eq!(b.console.lock().unwrap().installs, installs);
}

#[test]
fn folder_uses_the_primary_and_skips_its_backup() {
    let b = Bench::new();
    let backup = b.source.with_file_name("sdimg_sce_bu_Slot1");
    fs::copy(&b.source, &backup).unwrap();
    assert_eq!(b.process(b.source.parent().unwrap()).0, OK);
    assert!(!b.source.with_file_name("sdimg_sce_bu_Slot1_dec_resigned.zip").exists());
    // Chọn đích danh bản dự phòng thì vẫn làm.
    assert_eq!(b.process(&backup).0, OK);
}

#[test]
fn zip_with_an_encrypted_save_comes_back_decrypted() {
    let b = Bench::new();
    let source = b.dir.path().join("PPSA01234.zip");
    let inside: Files = [("x/PPSA01234/sdimg_Slot1", image(1, BLOCKS)), ("x/PPSA01234/sdimg_sce_bu_Slot1", image(1, BLOCKS)), ("x/ghi chu.txt", b"abc".to_vec())]
        .map(|(k, v)| (k.to_owned(), v))
        .into();
    fs::write(&source, zip(&inside, "")).unwrap();
    let (count, log) = b.process(&source);
    assert_eq!(count, OK, "{log}");
    let out = unzip(&fs::read(b.dir.path().join("PPSA01234_dec_resigned.zip")).unwrap());
    let names: Vec<_> = out.keys().map(String::as_str).collect();
    assert_eq!(names, ["x/PPSA01234/sdimg_Slot1/data/game.sav", "x/PPSA01234/sdimg_Slot1/sce_sys/keystone", "x/PPSA01234/sdimg_Slot1/sce_sys/param.sfo", "x/ghi chu.txt"]);
    let left: Vec<_> = fs::read_dir(b.dir.path()).unwrap().map(|e| e.unwrap().file_name().into_string().unwrap()).filter(|n| n.starts_with('.')).collect();
    assert!(left.is_empty(), "còn rác: {left:?}");
}

#[test]
fn ps4_image_and_plain_save_in_one_zip_are_both_kept() {
    let b = Bench::new();
    let mut key = b"pfsSKKey".to_vec();
    key.resize(0x60, 1);
    let mut ps4 = vec![0u8; 0x2000];
    ps4[0] = 1;
    let inside: Files = [("a/sdimg_P4", ps4), ("a/P4.bin", key), ("b/sce_sys/param.sfo", ps5_sfo(5, 6, "Slot1"))].map(|(k, v)| (k.to_owned(), v)).into();
    let source = b.dir.path().join("lan.zip");
    fs::write(&source, zip(&inside, "")).unwrap();
    let (count, log) = b.process(&source);
    assert_eq!(count, Count { ok: 2, failed: 0 }, "{log}");
    assert_eq!(fs::read(b.dir.path().join("sdimg_P4_resigned.zip")).unwrap(), b"PK-ps4");
    let out = unzip(&fs::read(b.dir.path().join("lan_resigned.zip")).unwrap());
    assert_eq!(out.keys().collect::<Vec<_>>(), ["b/sce_sys/param.sfo"]);
    assert_eq!(SaveSfo::parse(out["b/sce_sys/param.sfo"].clone()).unwrap().account(), Some(ACCOUNT));
}

#[test]
fn save_moves_between_users_of_one_console() {
    let b = Bench::new();
    let users = b.with(|ctx| save::users(&b.options, ctx)).unwrap();
    assert_eq!(users.iter().map(|u| (u.id, u.name.as_str())).collect::<Vec<_>>(), [(USER, "Chính"), (OTHER_USER, "Phụ")]);
    let list = b.with(|ctx| save::remote_saves(&b.options, ctx)).unwrap();
    let source = list.iter().find(|s| s.name == "sdimg_Slot7").unwrap();
    b.with(|ctx| save::transfer(source, &b.options, ctx)).unwrap();
    let (_, files) = b.on_console(USER, "sdimg_Slot7");
    assert_signed(&files, b"cua user phu", "Slot7", 3);
    assert!(!b.console.lock().unwrap().requests.iter().any(|r| r.contains("/api/mount")), "không mở thẳng save gốc");
    assert_eq!(b.on_console(OTHER_USER, "sdimg_Slot7").0, image(3, 3), "save nguồn không đổi");
}

#[test]
fn old_daemon_still_works_on_its_own_port() {
    let mut b = Bench::new();
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    b.options.port = listener.local_addr().unwrap().port();
    b.options.install = true;
    let worker = thread::spawn(move || {
        let take = |op: u8| {
            let (mut s, _) = listener.accept().unwrap();
            let mut head = [0; 21];
            s.read_exact(&mut head).unwrap();
            assert_eq!((head[0], &head[1..9], &head[9..13]), (op, &ACCOUNT.to_le_bytes()[..], &USER.to_le_bytes()[..]));
            let mut data = vec![0; usize::try_from(u64::from_le_bytes(head[13..21].try_into().unwrap())).unwrap()];
            s.read_exact(&mut data).unwrap();
            (s, data)
        };
        let (mut s, data) = take(1);
        assert_eq!(data, image(1, BLOCKS));
        let reply = zip(&content(ps5_sfo(ACCOUNT, USER, "Slot1"), b"giai ma"), "save/");
        s.write_all(&[&[1], &(reply.len() as u64).to_le_bytes()[..], &reply].concat()).unwrap();
        drop(s);
        let (mut s, data) = take(3);
        assert_eq!(unzip(&data)["data/game.sav"], b"giai ma");
        s.write_all(b"\x01\x02\0\0\0OK").unwrap();
    });
    let (count, log) = b.process(&b.source);
    assert_eq!(count, OK, "{log}");
    assert!(log.contains("[OK] OK"));
    worker.join().unwrap();
}

#[test]
fn cancelling_stops_and_reports_cancelled() {
    let b = Bench::new();
    let cancel = CancelToken::new();
    cancel.cancel();
    let result = save::process(&b.source, &b.options, JobCtx { cancel: &cancel, on_progress: &|_| {}, on_log: &|_| {} });
    assert!(matches!(result, Err(Error::Cancelled)));
}

/// Không phải bài kiểm thử: garlic giả để so với bản C#. Chạy tới khi bị tắt.
#[test]
#[ignore = "chỉ chạy khi so với bản C#"]
fn fake_console_for_the_comparison_script() {
    let seconds = env::var("FAKE_SECONDS").ok().and_then(|s| s.parse().ok()).unwrap_or(60);
    let b = Bench::new();
    serve(8082, &b.console);
    fs::write(env::var("FAKE_IMAGE").unwrap(), image(1, BLOCKS)).unwrap();
    thread::sleep(std::time::Duration::from_secs(seconds));
}
