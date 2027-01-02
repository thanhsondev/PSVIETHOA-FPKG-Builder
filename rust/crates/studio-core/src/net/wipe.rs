//! Xoá cả cây thư mục trên PS5, chịu được ftpsrv chậm hoặc hay rớt.
//!
//! Một nhóm kết nối mở một lần rồi dùng cho mọi bước: liệt kê cây, xoá file song song, xoá thư mục từ sâu nhất lên.
//! Kết nối nào mất thì trả việc cho kết nối khác; mất hết thì chờ rồi nối lại, khoảng nửa phút mới chịu thua.

use std::{
    collections::VecDeque,
    sync::{
        Condvar, Mutex, MutexGuard, PoisonError,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::Relaxed},
    },
    thread,
    time::Duration,
};

use super::ftp::{Client, EntryKind, Server, file_name, normalize_dir};
use crate::{Error, Result, job::CancelToken};

/// Chặn gõ nhầm số luồng, không phải mức nên dùng.
pub const MAX_WORKERS: usize = 256;
const HANDSHAKES: usize = 8;

/// Gốc của firmware, điểm gắn ổ và thư mục người dùng: xoá nhầm là PS5 không khởi động được hoặc mất hết game.
const PROTECTED: &[&str] = &[
    "/user",
    "/mnt/sandbox",
    "/mnt/disc",
    "/user/app",
    "/user/home",
    "/user/download",
    "/user/system",
    "/user/data",
    "/user/av_contents",
    "/user/appmeta",
    "/user/patch",
    "/user/license",
    "/user/temp",
    "/user/settings",
];

/// Lý do không cho xoá `path`; `None` = được xoá.
#[must_use]
pub fn protection(path: &str) -> Option<&'static str> {
    let path = normalize_dir(path).to_ascii_lowercase();
    let parts: Vec<&str> = path.split('/').filter(|p| !p.is_empty()).collect();
    if parts.iter().any(|p| matches!(*p, "." | "..")) {
        return Some("đường dẫn có . hoặc .. nên không chắc trỏ vào đâu.");
    }
    match parts.as_slice() {
        ["mnt", drive] if drive.starts_with("ext") || drive.starts_with("usb") => Some("đây là điểm gắn ổ đĩa. Muốn xoá hết thì mở nó ra rồi chọn các mục bên trong."),
        ["data"] => None,
        [] | [_] => Some("các mục nằm ngay dưới / thuộc firmware PS5 (trừ /data)."),
        _ => PROTECTED.contains(&format!("/{}", parts.join("/")).as_str()).then_some("đây là thư mục gốc của hệ thống / người dùng PS5."),
    }
}

#[derive(Debug, Clone)]
pub struct Options {
    pub workers: usize,
    /// Số lần thử mỗi lệnh khi hết giờ, rớt mạng hoặc bị trả 4xx.
    pub attempts: u32,
    /// Chờ giữa các vòng không tiến thêm được gì.
    pub backoff: Vec<Duration>,
}

impl Options {
    #[must_use]
    pub fn new(workers: usize) -> Self {
        Self { workers, attempts: 4, backoff: [1, 2, 4, 8, 8, 8].map(Duration::from_secs).to_vec() }
    }
}

#[derive(Debug, Clone)]
pub struct Root {
    pub path: String,
    pub is_dir: bool,
    pub size: u64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Failure {
    pub path: String,
    pub is_dir: bool,
    pub error: String,
}

#[derive(Debug, Default)]
struct Counters {
    listed: AtomicUsize,
    files: AtomicUsize,
    dirs: AtomicUsize,
    bytes: AtomicU64,
    files_gone: AtomicUsize,
    dirs_gone: AtomicUsize,
    bytes_gone: AtomicU64,
    failed: AtomicUsize,
    retries: AtomicUsize,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Stats {
    pub dirs_listed: usize,
    pub files_found: usize,
    pub dirs_found: usize,
    pub bytes_found: u64,
    pub files_deleted: usize,
    pub dirs_deleted: usize,
    pub bytes_deleted: u64,
    pub failed: usize,
    pub retries: usize,
    pub connections: usize,
    pub current: String,
}

pub struct Wiper<'a> {
    server: Server,
    options: Options,
    cancel: CancelToken,
    log: &'a (dyn Fn(&str) + Sync),
    files: Mutex<Vec<(String, u64)>>,
    dirs: Mutex<Vec<String>>,
    failures: Mutex<Vec<Failure>>,
    pool: Mutex<Vec<Client>>,
    in_use: AtomicUsize,
    /// Số kết nối PS5 chịu nhận, biết được sau lần đầu nó từ chối.
    ceiling: AtomicUsize,
    counters: Counters,
    current: Mutex<String>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

/// Kết nối của một luồng. Rỗng = đang mất.
struct Slot<'a> {
    owner: &'a Wiper<'a>,
    client: Option<Client>,
}

enum Fail {
    /// Không nối lại được: việc này để kết nối khác làm.
    Lost,
    Op(Error),
}

/// Thư mục chờ liệt kê; `open` = số thư mục chưa liệt kê xong, tính cả cái đang làm.
#[derive(Default)]
struct ToList {
    queue: VecDeque<String>,
    open: usize,
}

impl<'a> Wiper<'a> {
    #[must_use]
    pub fn new(server: Server, options: Options, cancel: CancelToken, log: &'a (dyn Fn(&str) + Sync)) -> Self {
        Self {
            server,
            options,
            cancel,
            log,
            files: Mutex::default(),
            dirs: Mutex::default(),
            failures: Mutex::default(),
            pool: Mutex::default(),
            in_use: AtomicUsize::new(0),
            ceiling: AtomicUsize::new(usize::MAX),
            counters: Counters::default(),
            current: Mutex::default(),
        }
    }

    #[must_use]
    pub fn stats(&self) -> Stats {
        let c = &self.counters;
        Stats {
            dirs_listed: c.listed.load(Relaxed),
            files_found: c.files.load(Relaxed),
            dirs_found: c.dirs.load(Relaxed),
            bytes_found: c.bytes.load(Relaxed),
            files_deleted: c.files_gone.load(Relaxed),
            dirs_deleted: c.dirs_gone.load(Relaxed),
            bytes_deleted: c.bytes_gone.load(Relaxed),
            failed: c.failed.load(Relaxed),
            retries: c.retries.load(Relaxed),
            connections: lock(&self.pool).len() + self.in_use.load(Relaxed),
            current: lock(&self.current).clone(),
        }
    }

    #[must_use]
    pub fn failures(&self) -> Vec<Failure> {
        lock(&self.failures).clone()
    }

    // ── nhóm kết nối ──

    fn fill_pool(&self) -> Result<()> {
        let have = lock(&self.pool).len();
        let wanted = self.options.workers.clamp(1, MAX_WORKERS);
        // Đã biết PS5 nhận bao nhiêu thì không gõ cửa lại những chỗ bị từ chối, trừ khi mất sạch.
        let goal = if have == 0 { wanted } else { wanted.min(self.ceiling.load(Relaxed)) };
        let missing = goal.saturating_sub(have);
        let (next, refused) = (AtomicUsize::new(0), AtomicBool::new(false));
        thread::scope(|scope| {
            for _ in 0..missing.min(HANDSHAKES) {
                scope.spawn(|| {
                    while !refused.load(Relaxed) && next.fetch_add(1, Relaxed) < missing {
                        let mut slot = Slot { owner: self, client: None };
                        match slot.client() {
                            Ok(_) => lock(&self.pool).extend(slot.client),
                            Err(_) => refused.store(true, Relaxed),
                        }
                    }
                });
            }
        });
        self.cancel.check()?;
        if missing > 0 {
            let now = lock(&self.pool).len().max(1);
            self.ceiling.store(if refused.load(Relaxed) { now } else { usize::MAX }, Relaxed);
        }
        Ok(())
    }

    /// Cho mọi kết nối cùng làm `pass` tới khi `done`; `pass` trả `false` khi kết nối của nó đã mất.
    fn rounds(&self, what: &str, done: &dyn Fn() -> bool, progress: &dyn Fn() -> usize, pass: &(dyn Fn(&mut Slot<'_>) -> bool + Sync)) -> Result<()> {
        let mut stalls = self.options.backoff.iter();
        while !done() {
            self.fill_pool()?;
            let before = progress();
            let clients = std::mem::take(&mut *lock(&self.pool));
            self.in_use.store(clients.len(), Relaxed);
            thread::scope(|scope| {
                for client in clients {
                    scope.spawn(|| {
                        let mut slot = Slot { owner: self, client: Some(client) };
                        if pass(&mut slot) {
                            lock(&self.pool).extend(slot.client);
                        }
                        self.in_use.fetch_sub(1, Relaxed);
                    });
                }
            });
            self.cancel.check()?;
            if done() {
                break;
            }
            if progress() > before {
                stalls = self.options.backoff.iter();
                continue;
            }
            let Some(pause) = stalls.next() else {
                return Err(Error::Ftp { code: 0, message: format!("PS5 không nhận kết nối nào khi {what}. Thử lại sau khi PS5 ổn định.") });
            };
            (self.log)(&format!("PS5 chưa nhận kết nối khi {what}, chờ {} giây rồi thử lại", pause.as_secs()));
            self.cancel.sleep(*pause)?;
        }
        Ok(())
    }

    // ── bước 1: đếm ──

    /// Tìm mọi file và thư mục nằm dưới các mục đã chọn. Chưa xoá gì.
    pub fn count(&self, roots: &[Root]) -> Result<()> {
        for root in roots {
            if let Some(reason) = protection(&root.path) {
                return Err(Error::invalid(format!("Không xoá {}: {reason}", root.path)));
            }
        }
        let work = (Mutex::new(ToList::default()), Condvar::new());
        for root in roots {
            let path = normalize_dir(&root.path);
            if root.is_dir { self.found_dir(path, &mut lock(&work.0)) } else { self.found_file(path, root.size) }
        }
        let progress = || self.counters.listed.load(Relaxed) + self.counters.failed.load(Relaxed);
        self.rounds("đếm file", &|| lock(&work.0).open == 0, &progress, &|slot| self.list_all(slot, &work))
    }

    fn list_all(&self, slot: &mut Slot<'_>, (work, wake): &(Mutex<ToList>, Condvar)) -> bool {
        loop {
            let dir = {
                let mut w = lock(work);
                loop {
                    if self.cancel.is_cancelled() {
                        return false;
                    }
                    if w.open == 0 {
                        return true;
                    }
                    if let Some(dir) = w.queue.pop_front() {
                        break dir;
                    }
                    w = wake.wait_timeout(w, Duration::from_millis(100)).unwrap_or_else(PoisonError::into_inner).0;
                }
            };
            lock(&self.current).clone_from(&dir);
            let entries = match slot.run(|c, _| c.list(&dir)) {
                Ok(entries) => {
                    self.counters.listed.fetch_add(1, Relaxed);
                    entries
                }
                Err(Fail::Lost) | Err(Fail::Op(Error::Cancelled)) => {
                    lock(work).queue.push_front(dir);
                    wake.notify_all();
                    return false;
                }
                Err(Fail::Op(e)) => {
                    self.fail(&dir, true, format!("Không đọc được thư mục: {e}"));
                    Vec::new()
                }
            };
            let mut w = lock(work);
            for e in entries {
                // Liên kết tính là file: DELE chỉ bỏ liên kết, không đụng thứ nó trỏ tới.
                if e.kind == EntryKind::Directory { self.found_dir(e.path, &mut w) } else { self.found_file(e.path, e.size) }
            }
            w.open -= 1;
            wake.notify_all();
        }
    }

    fn found_dir(&self, path: String, work: &mut ToList) {
        work.queue.push_back(path.clone());
        work.open += 1;
        lock(&self.dirs).push(path);
        self.counters.dirs.fetch_add(1, Relaxed);
    }

    fn found_file(&self, path: String, size: u64) {
        lock(&self.files).push((path, size));
        self.counters.files.fetch_add(1, Relaxed);
        self.counters.bytes.fetch_add(size, Relaxed);
    }

    // ── bước 2: xoá ──

    /// Xoá mọi thứ [`count`](Self::count) đã tìm thấy: file trước, rồi thư mục từ sâu nhất lên.
    pub fn delete(&self) -> Result<()> {
        let files = std::mem::take(&mut *lock(&self.files));
        self.drain("xoá file", files, |slot, (path, size)| {
            let gone = self.delete_one(slot, path, false)?;
            if gone {
                self.counters.files_gone.fetch_add(1, Relaxed);
                self.counters.bytes_gone.fetch_add(*size, Relaxed);
            }
            Ok(())
        })?;
        let mut dirs = std::mem::take(&mut *lock(&self.dirs));
        let depth = |path: &String| path.matches('/').count();
        dirs.sort_by_key(|d| std::cmp::Reverse(depth(d)));
        for level in dirs.chunk_by(|a, b| depth(a) == depth(b)) {
            self.drain("xoá thư mục", level.to_vec(), |slot, path| {
                let gone = self.delete_one(slot, path, true)?;
                self.counters.dirs_gone.fetch_add(usize::from(gone), Relaxed);
                Ok(())
            })?;
        }
        lock(&self.pool).clear();
        Ok(())
    }

    fn drain<T: Send>(&self, what: &str, items: Vec<T>, work: impl Fn(&mut Slot<'_>, &T) -> Result<(), Fail> + Sync) -> Result<()> {
        let queue = Mutex::new(VecDeque::from(items));
        let taken = AtomicUsize::new(0);
        self.rounds(what, &|| lock(&queue).is_empty(), &|| taken.load(Relaxed), &|slot| {
            loop {
                if self.cancel.is_cancelled() {
                    return false;
                }
                let Some(item) = lock(&queue).pop_front() else { return true };
                if work(slot, &item).is_err() {
                    lock(&queue).push_back(item);
                    return false;
                }
                taken.fetch_add(1, Relaxed);
            }
        })
    }

    /// `Ok(false)` = không xoá được, đã ghi vào danh sách lỗi.
    fn delete_one(&self, slot: &mut Slot<'_>, path: &str, is_dir: bool) -> Result<bool, Fail> {
        file_name(path).clone_into(&mut lock(&self.current));
        let outcome = slot.run(|c, retried| {
            let reply = c.raw(&format!("{} {path}", if is_dir { "RMD" } else { "DELE" }))?;
            if reply.ok() {
                return Ok(());
            }
            // Lần trước có thể đã xoá được rồi mới đứt: không còn nữa thì coi là xong.
            if (reply.code >= 500 || retried) && (is_dir || c.size(path)?.is_none()) && !c.dir_exists(path)? {
                return Ok(());
            }
            Err(Error::Ftp { code: reply.code, message: reply.text.trim().to_owned() })
        });
        match outcome {
            Ok(()) => Ok(true),
            Err(Fail::Op(e)) if !e.is_cancelled() => {
                let locked = is_dir && matches!(e, Error::Ftp { code: 550, .. });
                self.fail(path, is_dir, format!("{}{e}", if locked { "Thư mục chưa rỗng hoặc đang bị khoá: " } else { "" }));
                Ok(false)
            }
            Err(lost) => Err(lost),
        }
    }

    fn fail(&self, path: &str, is_dir: bool, error: String) {
        (self.log)(&format!("Không xoá được {path}: {error}"));
        lock(&self.failures).push(Failure { path: path.to_owned(), is_dir, error });
        self.counters.failed.fetch_add(1, Relaxed);
    }
}

impl Slot<'_> {
    fn client(&mut self) -> Result<&mut Client, Fail> {
        if self.client.is_none() {
            for pause in [300, 0] {
                match Client::connect(self.owner.server.clone(), &self.owner.cancel, None) {
                    Ok(c) => {
                        self.client = Some(c);
                        break;
                    }
                    Err(Error::Cancelled) => return Err(Fail::Op(Error::Cancelled)),
                    Err(_) => self.owner.cancel.sleep(Duration::from_millis(pause)).map_err(Fail::Op)?,
                }
            }
        }
        self.client.as_mut().ok_or(Fail::Lost)
    }

    /// `op` được biết đây có phải lần thử lại không.
    fn run<T>(&mut self, mut op: impl FnMut(&mut Client, bool) -> Result<T>) -> Result<T, Fail> {
        let mut attempt = 1;
        loop {
            match op(self.client()?, attempt > 1) {
                Err(e) if attempt < self.owner.options.attempts && is_transient(&e) => {
                    self.client = None; // kênh điều khiển không còn đáng tin
                    self.owner.counters.retries.fetch_add(1, Relaxed);
                    self.owner.cancel.sleep(Duration::from_millis(250) * attempt).map_err(Fail::Op)?;
                    attempt += 1;
                }
                Err(e) => {
                    if !matches!(e, Error::Ftp { code: 500.., .. }) {
                        self.client = None;
                    }
                    return Err(Fail::Op(e));
                }
                Ok(value) => return Ok(value),
            }
        }
    }
}

fn is_transient(e: &Error) -> bool {
    match e {
        Error::Ftp { code, .. } => *code == 0 || (400..500).contains(code),
        Error::Io { .. } => true,
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn system_roots_are_never_deletable() {
        for bad in ["/", "", "/system", "/user", "/user/app/", "//user//app", "/USER/APP", "/mnt/usb0", "/mnt/ext1/", "/mnt", "/data/../system/x", "/user/app/."] {
            assert!(protection(bad).is_some(), "{bad}");
        }
        for good in ["/data", "/data/homebrew", "/user/app/PPSA01234", "/mnt/usb0/PPSA01234", "/data/a..b"] {
            assert!(protection(good).is_none(), "{good}");
        }
    }
}
