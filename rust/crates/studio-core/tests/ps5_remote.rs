//! Cài gói lên một "PS5" giả chạy ngay trong bài kiểm thử: elfldr, daemon JSON và FTP.
//! (Tên file không được có chữ "install": Windows sẽ đòi quyền quản trị để chạy.)
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

use std::{
    collections::HashMap,
    fs,
    io::{BufRead as _, BufReader, Read as _, Write as _},
    net::{TcpListener, TcpStream},
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    thread,
    time::Duration,
};

use serde_json::{Value, json};
use studio_core::{
    Error,
    job::CancelToken,
    net::ftp,
    ps5::install::{self, Ctx, Mode, Options, Outcome, Timing},
};

const APP: &str = "/user/app/PPSA01234/app.pkg";

type Files = Arc<Mutex<HashMap<String, (Vec<u8>, u32)>>>;

/// Máy PS5 giả. `files`: ổ của nó, mỗi file kèm số giây làm giờ sửa.
#[derive(Clone)]
struct Fake {
    files: Files,
    running: Arc<AtomicBool>,
    refuse: Arc<Mutex<Option<Value>>>,
    ftp_port: u16,
    daemon_port: u16,
    loader_port: u16,
}

fn listen(handler: impl Fn(TcpStream) + Send + Clone + 'static) -> u16 {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    thread::spawn(move || {
        for stream in listener.incoming().flatten() {
            let handler = handler.clone();
            thread::spawn(move || handler(stream));
        }
    });
    port
}

impl Fake {
    fn start(running: bool) -> Self {
        let files: Files = Arc::default();
        let running = Arc::new(AtomicBool::new(running));
        let refuse = Arc::<Mutex<Option<Value>>>::default();
        let ftp_files = Arc::clone(&files);
        let ftp_port = listen(move |s| ftp_session(&s, &ftp_files));
        let (up, disk, no) = (Arc::clone(&running), Arc::clone(&files), Arc::clone(&refuse));
        let daemon_port = listen(move |s| daemon_session(&s, &up, &disk, &no));
        let up = Arc::clone(&running);
        let loader_port = listen(move |mut s| {
            let mut elf = Vec::new();
            s.read_to_end(&mut elf).unwrap();
            assert!(elf.starts_with(b"\x7FELF") && elf.len() > 100_000);
            up.store(true, Ordering::SeqCst);
        });
        Self { files, running, refuse, ftp_port, daemon_port, loader_port }
    }

    fn options(&self, mode: Mode, http_port: u16) -> Options {
        let ms = Duration::from_millis;
        let timing = Timing { tick: ms(20), verify_every: ms(20), verify_limit: Duration::from_secs(5), stall_limit: Duration::from_secs(5), boot_limit: Duration::from_secs(5) };
        Options {
            mode,
            http_port,
            ftp_port: self.ftp_port,
            daemon_port: self.daemon_port,
            loader_port: self.loader_port,
            pc_ip: Some("127.0.0.1".to_owned()),
            timing,
            ..Options::new("127.0.0.1")
        }
    }

    fn put(&self, path: &str, data: &[u8], time: u32) {
        self.files.lock().unwrap().insert(path.to_owned(), (data.to_vec(), time));
    }

    fn get(&self, path: &str) -> Option<Vec<u8>> {
        self.files.lock().unwrap().get(path).map(|f| f.0.clone())
    }
}

/// Hỏi HTTP một đoạn, như PS5 làm.
fn fetch(url: &str, range: &str) -> (String, Vec<u8>) {
    let (host, path) = url.strip_prefix("http://").unwrap().split_once('/').unwrap();
    let mut s = TcpStream::connect(host).unwrap();
    write!(s, "GET /{path}?product=0228&serverIpAddr=1.2.3.4 HTTP/1.1\r\nHost: x\r\nrange: {range}\r\n\r\n").unwrap();
    let mut input = BufReader::new(s);
    let mut head = String::new();
    while !head.ends_with("\r\n\r\n") {
        assert_ne!(input.read_line(&mut head).unwrap(), 0);
    }
    let len = head.lines().find_map(|l| l.strip_prefix("Content-Length: ")).unwrap().parse().unwrap();
    let mut body = vec![0; len];
    input.read_exact(&mut body).unwrap();
    (head, body)
}

/// Kéo gói bằng nhiều đoạn lộn xộn, có đọc lại, rồi "cài" vào ổ.
fn pull(url: &str, disk: &Files) {
    let (head, tail) = fetch(url, "bytes=-10");
    assert!(head.starts_with("HTTP/1.1 206"));
    let size: usize = head.split("Content-Range: bytes ").nth(1).unwrap().split(['/', '\r']).nth(1).unwrap().parse().unwrap();
    let mut data = vec![0; size];
    for third in [2, 0, 1, 0] {
        let (a, b) = (size * third / 3, size * (third + 1) / 3);
        data[a..b].copy_from_slice(&fetch(url, &format!("bytes={a}-{}", b - 1)).1);
    }
    assert_eq!(data[size - 10..], tail);
    assert!(fetch(&format!("{url}x"), "bytes=0-").0.starts_with("HTTP/1.1 404"));
    let mut disk = disk.lock().unwrap();
    disk.insert(APP.to_owned(), (data, 59));
    disk.insert("/user/app/PPSA01234/app.json".to_owned(), (b"{}".to_vec(), 59));
}

fn daemon_session(s: &TcpStream, running: &AtomicBool, disk: &Files, refuse: &Mutex<Option<Value>>) {
    if !running.load(Ordering::SeqCst) {
        return; // chưa nạp: đóng ngay
    }
    let mut line = String::new();
    BufReader::new(s).read_line(&mut line).unwrap();
    let request: Value = serde_json::from_str(&line).unwrap();
    let reply = match request["op"].as_str().unwrap() {
        "hello" => json!({"ok": true, "version": "1.6.5", "fw": "10.01", "state": "ready", "init_rc": 0, "escalated": true}),
        "install" => {
            if let Some(no) = refuse.lock().unwrap().clone() {
                no
            } else {
                assert!(request["card_name"].as_str().unwrap().len() <= 120);
                match request["url"].as_str() {
                    Some(url) => {
                        let (url, disk) = (url.to_owned(), Arc::clone(disk));
                        thread::spawn(move || pull(&url, &disk));
                    }
                    None => {
                        let mut disk = disk.lock().unwrap();
                        let data = disk[request["path"].as_str().unwrap()].0.clone();
                        disk.insert(APP.to_owned(), (data, 58));
                        disk.insert("/user/app/PPSA01234/app.json".to_owned(), (b"{}".to_vec(), 58));
                    }
                }
                json!({"ok": true, "job": 7, "via": "appinst"})
            }
        }
        "job" => json!({"ok": true, "phase": "done", "bytes_served": 5, "total": 5}),
        other => panic!("{other}"),
    };
    writeln!(&mut &*s, "{reply}").unwrap();
}

fn ftp_session(s: &TcpStream, disk: &Files) {
    let mut out = s;
    let mut say = |text: &str| out.write_all(format!("{text}\r\n").as_bytes()).unwrap();
    say("220 Service is ready (ftpsrv)");
    let mut data: Option<TcpListener> = None;
    let mut rest = 0;
    for line in BufReader::new(s).lines().map_while(Result::ok) {
        let (verb, arg) = line.split_once(' ').unwrap_or((&line, ""));
        let found = disk.lock().unwrap().get(arg).cloned();
        match (verb, found) {
            ("USER", _) => say("331 cần mật khẩu"),
            ("PASS", _) => say("230 vào rồi"),
            ("FEAT", _) => say("211-Features:\r\n MLSD\r\n211 End"),
            ("TYPE" | "MKD" | "CWD", _) => say("200 được"),
            ("SIZE", Some((d, _))) => say(&format!("213 {}", d.len())),
            ("MDTM", Some((_, t))) => say(&format!("213 202612310930{t:02}")),
            ("PASV", _) => {
                let l = TcpListener::bind("127.0.0.1:0").unwrap();
                let [a, b] = l.local_addr().unwrap().port().to_be_bytes();
                data = Some(l);
                say(&format!("227 Entering Passive Mode (127,0,0,1,{a},{b})"));
            }
            ("REST", _) => {
                rest = arg.parse().unwrap();
                say("350 tiếp");
            }
            ("STOR", old) => {
                say("150 gửi đi");
                let mut content = old.map(|f| f.0).unwrap_or_default();
                content.truncate(std::mem::take(&mut rest));
                data.take().unwrap().accept().unwrap().0.read_to_end(&mut content).unwrap();
                disk.lock().unwrap().insert(arg.to_owned(), (content, 1));
                say("226 xong");
            }
            ("RETR", Some((content, _))) => {
                say("150 đây");
                data.take().unwrap().accept().unwrap().0.write_all(&content[std::mem::take(&mut rest)..]).unwrap();
                say("226 xong");
            }
            ("MLSD", _) => {
                say("150 đây");
                let rows: String = disk.lock().unwrap().iter().map(|(p, f)| format!("type=file;size={}; {}\r\n", f.0.len(), p.rsplit('/').next().unwrap())).collect();
                data.take().unwrap().accept().unwrap().0.write_all(rows.as_bytes()).unwrap();
                say("226 xong");
            }
            ("QUIT", _) => return,
            _ => say("550 không có"),
        }
    }
}

struct Lab {
    _dir: tempfile::TempDir,
    pkg: PathBuf,
    data: Vec<u8>,
    ps5: Fake,
    log: Mutex<Vec<String>>,
    cancel: CancelToken,
}

impl Lab {
    fn new(daemon_running: bool) -> Self {
        let dir = tempfile::tempdir().unwrap();
        let mut data: Vec<u8> = (0..3_500_001u32).map(|i| (i.wrapping_mul(2_654_435_761) >> 24).to_le_bytes()[0]).collect();
        data[..4].copy_from_slice(b"\x7FCNT");
        data[0x40..0x64].copy_from_slice(b"EP0001-PPSA01234_00-0000000000000001");
        let pkg = dir.path().join("Trò chơi Việt hoá.pkg");
        fs::write(&pkg, &data).unwrap();
        Self { _dir: dir, pkg, data, ps5: Fake::start(daemon_running), log: Mutex::default(), cancel: CancelToken::new() }
    }

    fn install(&self, options: &Options) -> studio_core::Result<Outcome> {
        let on_log = |s: &str| self.log.lock().unwrap().push(s.to_owned());
        install::install(&self.pkg, options, Ctx { cancel: &self.cancel, on_progress: &|_| (), on_log: &on_log })
    }

    fn logged(&self, part: &str) -> bool {
        self.log.lock().unwrap().iter().any(|l| l.contains(part))
    }
}

#[test]
fn console_pulls_the_package_and_install_is_confirmed() {
    let lab = Lab::new(false);
    lab.ps5.put(APP, b"ban cu", 1);
    let r = lab.install(&lab.ps5.options(Mode::Http, 39_095)).unwrap();
    assert_eq!(r.installed_path.as_deref(), Some(APP), "{}", r.note);
    assert!(lab.ps5.get(APP).unwrap() == lab.data);
    assert!(lab.ps5.running.load(Ordering::SeqCst));
    assert!(lab.logged("CÀI ĐÈ") && lab.logged("Daemon sẵn sàng"));
}

#[test]
fn ftp_mode_resumes_a_partial_upload() {
    let lab = Lab::new(true);
    let remote = "/data/pkg_inbox/Tr__ch_i_Vi_t_ho_.pkg";
    lab.ps5.put(remote, &lab.data[..1_000_000], 1);
    let r = lab.install(&lab.ps5.options(Mode::Ftp, 39_096)).unwrap();
    assert_eq!(r.installed_path.as_deref(), Some(APP), "{}", r.note);
    assert!(lab.ps5.get(remote).unwrap() == lab.data);
    assert!(lab.logged("Tiếp tục từ 976.6 KB"));
}

#[test]
fn package_already_on_the_console_is_confirmed_too() {
    let lab = Lab::new(true);
    let at = "/data/pkg_inbox/sẵn có.pkg";
    lab.ps5.put(at, &lab.data, 1);
    let options = lab.ps5.options(Mode::Ftp, 39_104);
    let ctx = Ctx { cancel: &lab.cancel, on_progress: &|_| (), on_log: &|_| () };
    let outcome = install::install_remote(at, &options, ctx).unwrap();
    assert_eq!(outcome.installed_path.as_deref(), Some(APP));
    assert_eq!(outcome.package.unwrap().title_id, "PPSA01234");
    assert!(install::install_remote("/data/không có.pkg", &options, ctx).is_err());
}

#[test]
fn refusal_explains_the_code_and_the_firewall() {
    let lab = Lab::new(true);
    *lab.ps5.refuse.lock().unwrap() = Some(json!({"ok": false, "code": 0x80B2_2404_u32}));
    let message = lab.install(&lab.ps5.options(Mode::Http, 39_097)).unwrap_err().to_string();
    for part in ["0x80B22404", "tường lửa", "New-NetFirewallRule", "39097"] {
        assert!(message.contains(part), "{message}");
    }
}

#[test]
fn mounted_image_blocks_install_unless_forced() {
    let lab = Lab::new(true);
    lab.ps5.put("/user/app/PPSA01234/mount.lnk", b"", 1);
    let mut options = lab.ps5.options(Mode::Http, 39_098);
    assert!(lab.install(&options).unwrap_err().to_string().contains("ShadowMount"));
    options.force = true;
    assert!(lab.install(&options).unwrap().installed_path.is_some());
}

#[test]
fn cancelling_stops_the_wait() {
    let lab = Lab::new(true);
    lab.cancel.cancel();
    assert!(matches!(lab.install(&lab.ps5.options(Mode::Http, 39_099)), Err(Error::Cancelled)));
}

#[test]
fn ftp_client_downloads_resumes_and_lists() {
    let ps5 = Fake::start(true);
    let data: Vec<u8> = (0..2_500_000u32).map(|i| i.to_le_bytes()[1]).collect();
    ps5.put("/data/Tên có cách.bin", &data, 1);
    let mut client = ftp::Client::connect(ftp::Server::anonymous("127.0.0.1", ps5.ftp_port), &CancelToken::new(), None).unwrap();
    let mut out = std::io::Cursor::new(data[..700_000].to_vec());
    assert_eq!(client.download("/data/Tên có cách.bin", &mut out, 700_000, |_| ()).unwrap(), 2_500_000);
    assert!(out.into_inner() == data);
    let names: Vec<_> = client.list("/data").unwrap().into_iter().map(|e| (e.path, e.size)).collect();
    assert_eq!(names, [("/data/Tên có cách.bin".to_owned(), 2_500_000)]);
    assert!(matches!(client.delete("/khong/co"), Err(Error::Ftp { code: 550, .. })));
    assert!(client.delete("/a\r\nDELE /b").is_err());
}
