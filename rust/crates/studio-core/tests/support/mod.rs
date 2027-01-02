//! Máy chủ FTP giả có ổ đĩa, có thể từ chối kết nối hoặc đứt giữa chừng. Dùng chung cho kiểm thử lõi và dòng lệnh.
#![allow(dead_code, clippy::unwrap_used, reason = "mã kiểm thử, mỗi nơi dùng một phần")]

use std::{
    collections::{BTreeMap, HashMap},
    io::{BufRead as _, BufReader, Read as _, Write as _},
    net::{Shutdown, TcpListener, TcpStream},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::SeqCst},
    },
    thread,
    time::Duration,
};

use studio_core::{
    job::CancelToken,
    net::{
        ftp::{Client, Limits, Server},
        queue::Queue,
    },
};

/// `None` = thư mục. Kèm giờ sửa dạng FTP.
pub type Node = (Option<Vec<u8>>, String);

#[derive(Default)]
pub struct Disk {
    pub nodes: Mutex<BTreeMap<String, Node>>,
    /// Đường dẫn → những lần truyền kế tiếp bị cắt sau chừng này byte.
    pub cuts: Mutex<HashMap<String, Vec<usize>>>,
    /// Xoá xong thì đứt trước khi kịp trả lời.
    pub drop_after_delete: Mutex<Vec<String>>,
    /// Lệnh bắt đầu bằng một trong các chữ này thì đứt trước khi làm, mỗi dòng dùng một lần.
    pub drop_before: Mutex<Vec<String>>,
    /// Không cho đổi tên đè lên tệp có sẵn.
    pub strict_rename: AtomicBool,
    pub commands: Mutex<Vec<String>>,
    pub live: AtomicUsize,
    pub peak: AtomicUsize,
    pub max_connections: AtomicUsize,
    /// Mili giây nghỉ sau mỗi 64 KB dữ liệu.
    pub slow: AtomicU64,
}

pub struct Ps5 {
    pub disk: Arc<Disk>,
    pub port: u16,
}

impl Ps5 {
    pub fn start() -> Self {
        let disk = Arc::new(Disk { max_connections: AtomicUsize::new(100), ..Disk::default() });
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let shared = Arc::clone(&disk);
        thread::spawn(move || {
            for mut stream in listener.incoming().flatten() {
                let disk = Arc::clone(&shared);
                if disk.live.load(SeqCst) >= disk.max_connections.load(SeqCst) {
                    let _ = stream.write_all("421 đông quá\r\n".as_bytes());
                    continue;
                }
                disk.peak.fetch_max(disk.live.fetch_add(1, SeqCst) + 1, SeqCst);
                thread::spawn(move || {
                    session(&stream, &disk);
                    let _ = stream.shutdown(Shutdown::Both);
                    disk.live.fetch_sub(1, SeqCst);
                });
            }
        });
        let ps5 = Self { disk, port };
        ps5.mkdir("/data");
        ps5
    }

    pub fn server(&self) -> Server {
        Server { timeout: Duration::from_secs(5), ..Server::anonymous("127.0.0.1", self.port) }
    }

    pub fn client(&self) -> Client {
        Client::connect(self.server(), &CancelToken::new(), None).unwrap()
    }

    pub fn queue(&self, workers: usize) -> Queue {
        Queue::new(self.server(), workers, Limits::default())
    }

    pub fn mkdir(&self, path: &str) {
        self.disk.nodes.lock().unwrap().insert(path.to_owned(), (None, String::new()));
    }

    pub fn put(&self, path: &str, data: &[u8]) {
        self.disk.nodes.lock().unwrap().insert(path.to_owned(), (Some(data.to_vec()), "20250102030405".to_owned()));
    }

    pub fn get(&self, path: &str) -> Option<Vec<u8>> {
        self.disk.nodes.lock().unwrap().get(path)?.0.clone()
    }

    pub fn paths(&self) -> Vec<String> {
        self.disk.nodes.lock().unwrap().keys().cloned().collect()
    }

    pub fn cut(&self, path: &str, after: &[usize]) {
        self.disk.cuts.lock().unwrap().insert(path.to_owned(), after.to_vec());
    }

    pub fn count(&self, command: &str) -> usize {
        self.disk.commands.lock().unwrap().iter().filter(|c| c.starts_with(command)).count()
    }
}

fn session(s: &TcpStream, disk: &Disk) {
    let mut out = s;
    let mut say = |text: &str| {
        let _ = out.write_all(format!("{text}\r\n").as_bytes());
    };
    say("220 Service is ready (ftpsrv)");
    let mut listener: Option<TcpListener> = None;
    let (mut rest, mut cwd, mut from) = (0, "/".to_owned(), String::new());
    for line in BufReader::new(s).lines().map_while(Result::ok) {
        disk.commands.lock().unwrap().push(line.clone());
        let mut drops = disk.drop_before.lock().unwrap();
        if let Some(at) = drops.iter().position(|p| line.starts_with(p.as_str())) {
            drops.remove(at);
            return;
        }
        drop(drops);
        let (verb, arg) = line.split_once(' ').unwrap_or((&line, ""));
        let node = if arg == "/" { Some((None, String::new())) } else { disk.nodes.lock().unwrap().get(arg).cloned() };
        let parent_ok = arg.rsplit_once('/').is_some_and(|(p, _)| p.is_empty() || matches!(disk.nodes.lock().unwrap().get(p), Some((None, _))));
        let cut = |path: &str| disk.cuts.lock().unwrap().get_mut(path).filter(|c| !c.is_empty()).map(|c| c.remove(0));
        let pause = || thread::sleep(Duration::from_millis(disk.slow.load(SeqCst)));
        match (verb, node) {
            ("USER", _) => say("230 vào rồi"),
            ("FEAT", _) => say("211-Features:\r\n MLSD\r\n MFMT\r\n AVBL\r\n211 End"),
            ("TYPE", _) => say("200 được"),
            ("PWD", _) => say(&format!("257 \"{cwd}\"")),
            ("CWD", Some((None, _))) => {
                arg.clone_into(&mut cwd);
                say("250 được");
            }
            ("SIZE", Some((Some(d), _))) => say(&format!("213 {}", d.len())),
            ("MDTM", Some((Some(_), t))) => say(&format!("213 {t}")),
            ("MFMT", _) => {
                let (time, path) = arg.split_once(' ').unwrap();
                time.clone_into(&mut disk.nodes.lock().unwrap().get_mut(path).unwrap().1);
                say("213 được");
            }
            ("MKD", None) if parent_ok => {
                disk.nodes.lock().unwrap().insert(arg.to_owned(), (None, String::new()));
                say("257 được");
            }
            ("PASV", _) => {
                let l = TcpListener::bind("127.0.0.1:0").unwrap();
                let [a, b] = l.local_addr().unwrap().port().to_be_bytes();
                listener = Some(l);
                say(&format!("227 Entering Passive Mode (127,0,0,1,{a},{b})"));
            }
            ("REST", _) => {
                rest = arg.parse().unwrap();
                say("350 tiếp");
            }
            ("STOR", old) if parent_ok => {
                say("150 gửi đi");
                let mut content = old.and_then(|n| n.0).unwrap_or_default();
                content.truncate(std::mem::take(&mut rest));
                let mut data = listener.take().unwrap().accept().unwrap().0;
                let (limit, mut got, mut buf) = (cut(arg), 0, vec![0; 64 << 10]);
                let whole = loop {
                    let n = data.read(&mut buf).unwrap_or(0);
                    if n == 0 {
                        break true;
                    }
                    content.extend_from_slice(&buf[..n.min(limit.map_or(n, |l| l - got))]);
                    got += n;
                    pause();
                    if limit.is_some_and(|l| got >= l) {
                        break false;
                    }
                };
                // Giờ sửa của file dở là "bây giờ": mới hơn mọi file nguồn.
                disk.nodes.lock().unwrap().insert(arg.to_owned(), (Some(content), "20991231000000".to_owned()));
                if !whole {
                    return;
                }
                say("226 xong");
            }
            ("RETR", Some((Some(content), _))) => {
                say("150 đây");
                let mut data = listener.take().unwrap().accept().unwrap().0;
                let body = &content[std::mem::take(&mut rest).min(content.len())..];
                let limit = cut(arg);
                let mut sent = true;
                for block in body[..limit.unwrap_or(body.len()).min(body.len())].chunks(64 << 10) {
                    sent &= data.write_all(block).is_ok();
                    pause();
                }
                if limit.is_some() {
                    return;
                }
                say(if sent { "226 xong" } else { "426 bị cắt" });
            }
            ("MLSD", _) => {
                say("150 đây");
                let prefix = format!("{}/", cwd.trim_end_matches('/'));
                let mut rows = String::from("type=cdir; .\r\n");
                for (path, (content, time)) in disk.nodes.lock().unwrap().iter() {
                    if let Some(name) = path.strip_prefix(&prefix).filter(|n| !n.contains('/')) {
                        rows += &content.as_ref().map_or_else(|| format!("type=dir; {name}\r\n"), |c| format!("type=file;size={};modify={time}; {name}\r\n", c.len()));
                    }
                }
                let _ = listener.take().unwrap().accept().unwrap().0.write_all(rows.as_bytes());
                say("226 xong");
            }
            ("DELE", Some((Some(_), _))) => {
                disk.nodes.lock().unwrap().remove(arg);
                pause();
                let mut drops = disk.drop_after_delete.lock().unwrap();
                if let Some(at) = drops.iter().position(|p| p == arg) {
                    drops.remove(at);
                    return;
                }
                say("250 xoá rồi");
            }
            ("AVBL", Some(_)) => say("213 123456789012"),
            ("RNFR", Some(_)) => {
                arg.clone_into(&mut from);
                say("350 tên mới?");
            }
            ("RNTO", Some(_)) if disk.strict_rename.load(SeqCst) => say("550 đã có"),
            // Như ftpsrv: đè im lặng.
            ("RNTO", _) if parent_ok => {
                let mut nodes = disk.nodes.lock().unwrap();
                let inside = format!("{from}/");
                let moved: Vec<String> = nodes.keys().filter(|k| **k == from || k.starts_with(&inside)).cloned().collect();
                for old in moved {
                    let node = nodes.remove(&old).unwrap();
                    nodes.insert(format!("{arg}{}", &old[from.len()..]), node);
                }
                drop(nodes);
                say("250 đổi rồi");
            }
            ("RMD", Some((None, _))) => {
                let inside = format!("{arg}/");
                let mut nodes = disk.nodes.lock().unwrap();
                if nodes.keys().any(|k| k.starts_with(&inside)) {
                    say("550 chưa rỗng");
                } else {
                    nodes.remove(arg);
                    say("250 xoá rồi");
                }
            }
            // Chương trình khác (bộ thử của bản C#) hẹn trước chỗ đứt: SITE CUT 700000,300000 /data/a.bin · SITE SLOW 20
            ("SITE", _) => {
                let mut words = arg.splitn(3, ' ');
                match (words.next(), words.next(), words.next()) {
                    (Some("CUT"), Some(after), Some(path)) => {
                        disk.cuts.lock().unwrap().insert(path.to_owned(), after.split(',').map(|n| n.parse().unwrap()).collect());
                    }
                    (Some("SLOW"), Some(ms), None) => disk.slow.store(ms.parse().unwrap(), SeqCst),
                    _ => {}
                }
                say("200 được");
            }
            ("QUIT", _) => return,
            _ => say("550 không được"),
        }
    }
}

pub fn noise(len: usize) -> Vec<u8> {
    (0..u32::try_from(len).unwrap()).map(|i| (i.wrapping_mul(2_654_435_761) >> 24).to_le_bytes()[0]).collect()
}
