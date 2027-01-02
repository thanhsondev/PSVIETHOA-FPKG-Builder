//! Hàng chờ truyền file kiểu `FileZilla`: một số file cố định chạy cùng lúc, mỗi file một kết nối.
//!
//! [`Queue::run`] chiếm luồng gọi nó cho tới khi hết việc hoặc bị huỷ; mọi hàm khác gọi được từ luồng khác trong lúc đó.

use std::{
    collections::{HashMap, HashSet, VecDeque},
    fs::{self, File, OpenOptions},
    io,
    path::{Path, PathBuf},
    sync::{
        Arc, Condvar, Mutex, MutexGuard, PoisonError,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
    },
    thread,
    time::{Duration, Instant, SystemTime},
};

use jiff::Timestamp;
use serde::{Deserialize, Serialize};

use super::{
    eta::EtaModel,
    ftp::{self, Client, EntryKind, Limits, Server},
};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{self, create_parent, windows_name, write_all_at},
    job::CancelToken,
};

/// `FileZilla` cũng cho tối đa 10. Nhiều hơn thì ổ USB của PS5 đứng hình.
pub const MAX_WORKERS: usize = 10;
const MAX_SEGMENTS: u64 = 4;
/// exFAT ghi giờ theo bước 2 giây, FTP chỉ có tới giây.
const CLOCK_SLACK: i64 = 2;
const RETRY_PAUSE: Duration = Duration::from_millis(500);
const SEGMENT_SUFFIX: &str = ".vhpart";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Direction {
    Upload,
    Download,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum State {
    Queued,
    Running,
    Done,
    Failed,
    Skipped,
    Cancelled,
}

const STATES: usize = State::Cancelled as usize + 1;

/// Làm gì khi file đích đã có.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum OnExists {
    /// Hỏi qua [`Hooks::ask`].
    Ask,
    Overwrite,
    /// Chép tiếp phần còn thiếu; đủ cỡ thì bỏ qua; đích lớn hơn thì chép lại.
    #[default]
    Resume,
    Skip,
    IfNewer,
    IfSizeDiffers,
}

/// Một lần kéo thả: một thư mục, hoặc một nhóm file rời.
#[derive(Debug)]
pub struct Job {
    pub direction: Direction,
    pub name: String,
    pub source: String,
    pub target: String,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Live {
    pub state: State,
    pub size: u64,
    pub transferred: u64,
    pub bytes_per_second: f64,
    pub segments: u64,
    pub attempts: u32,
    pub error: String,
    claim: Claim,
    /// Giờ sửa của file nguồn lúc bắt đầu đẩy: nguồn đổi rồi thì không được chép nối vào bản dở cũ.
    claimed_source: Option<Timestamp>,
}

/// File đích đã là của ta tới đâu. Nhờ nó mà lần thử lại không nhầm phần đang chép dở với "file đã có sẵn".
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
enum Claim {
    #[default]
    None,
    Overwrite,
    Resume,
}

#[derive(Debug)]
pub struct Item {
    pub direction: Direction,
    pub local: PathBuf,
    pub remote: String,
    /// Chỉ tạo thư mục trên PS5, để thư mục rỗng cũng được chép.
    pub is_dir: bool,
    /// Luôn ghi đè, bất kể lựa chọn chung.
    pub force: bool,
    pub remote_modified: Option<Timestamp>,
    pub job: Arc<Job>,
    live: Mutex<Live>,
}

impl Item {
    fn new(job: &Arc<Job>, local: PathBuf, remote: String, size: u64) -> Self {
        let live =
            Live { state: State::Queued, size, transferred: 0, bytes_per_second: 0.0, segments: 1, attempts: 0, error: String::new(), claim: Claim::None, claimed_source: None };
        Self { direction: job.direction, local, remote, is_dir: false, force: false, remote_modified: None, job: Arc::clone(job), live: Mutex::new(live) }
    }

    #[must_use]
    pub fn live(&self) -> Live {
        self.lock().clone()
    }

    fn lock(&self) -> MutexGuard<'_, Live> {
        lock(&self.live)
    }

    /// Giữ chỗ: từ đây file đích là của ta.
    fn claim(&self, from: u64) {
        self.lock().claim = if from > 0 { Claim::Resume } else { Claim::Overwrite };
    }
}

#[derive(Debug, Clone)]
pub struct Options {
    pub exists: OnExists,
    pub max_attempts: u32,
    pub keep_times: bool,
    /// Số đoạn tải song song của một file lớn; 1 = một luồng mỗi file.
    pub segments: u64,
    pub segment_threshold: u64,
}

impl Default for Options {
    fn default() -> Self {
        Self { exists: OnExists::Resume, max_attempts: 3, keep_times: true, segments: 1, segment_threshold: 256 << 20 }
    }
}

/// Gọi từ các luồng truyền.
#[derive(Clone, Copy)]
pub struct Hooks<'a> {
    /// Nhận file và cỡ của file đang có ở đích.
    pub ask: &'a (dyn Fn(&Item, u64) -> OnExists + Sync),
    pub on_finished: &'a (dyn Fn(&Item) + Sync),
    pub on_log: &'a (dyn Fn(&str) + Sync),
}

#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct Totals {
    pub files: usize,
    pub done: usize,
    pub failed: usize,
    pub running: usize,
    pub waiting: usize,
    pub bytes: u64,
    pub bytes_done: u64,
    pub bytes_per_second: f64,
    /// Số giây còn lại; `None` khi chưa đủ số liệu hoặc không còn gì chạy.
    pub eta: Option<f64>,
}

#[derive(Debug, Default)]
pub struct Summary {
    pub total: Totals,
    /// Theo thứ tự được thêm vào.
    pub jobs: Vec<(Arc<Job>, Totals)>,
}

struct Run<'a> {
    options: &'a Options,
    hooks: Hooks<'a>,
    cancel: &'a CancelToken,
}

enum Plan {
    Write(u64),
    Skip,
}

pub struct Queue {
    server: Server,
    limits: Limits,
    workers: AtomicUsize,
    /// Số kết nối PS5 chịu nhận, hạ xuống khi nó từ chối.
    ceiling: AtomicUsize,
    active: Mutex<usize>,
    wake: Condvar,
    all: Mutex<Vec<Arc<Item>>>,
    pending: Mutex<VecDeque<Arc<Item>>>,
    made_dirs: Mutex<HashSet<String>>,
    moved: AtomicU64,
    finished: AtomicU64,
    /// Số mục ở từng trạng thái, theo thứ tự của [`State`].
    counts: [AtomicUsize; STATES],
    version: AtomicU64,
    /// Số nơi đang thêm tệp dở, xem [`Queue::adding`].
    adding: AtomicUsize,
}

/// Đang thêm tệp vào hàng chờ. Còn giữ thì [`Queue::run`] không dừng dù đã hết việc.
pub struct Adding(Arc<Queue>);

impl Drop for Adding {
    fn drop(&mut self) {
        self.0.adding.fetch_sub(1, Ordering::SeqCst);
        self.0.wake.notify_all();
    }
}

/// Phần chưa xong của hàng chờ, để ghi ra tệp và nạp lại ở lần mở sau.
#[derive(Debug, Default, Serialize, Deserialize)]
pub struct Saved {
    jobs: Vec<SavedJob>,
}

#[derive(Debug, Serialize, Deserialize)]
struct SavedJob {
    direction: Direction,
    name: String,
    source: String,
    target: String,
    items: Vec<SavedItem>,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(default)]
struct SavedItem {
    local: PathBuf,
    remote: String,
    size: u64,
    transferred: u64,
    is_dir: bool,
    force: bool,
    failed: bool,
    error: String,
    modified: Option<String>,
    claim: Claim,
    claimed_source: Option<String>,
}

impl Saved {
    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.jobs.is_empty()
    }
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

impl Queue {
    #[must_use]
    pub fn new(server: Server, workers: usize, limits: Limits) -> Self {
        let queue = Self {
            server,
            limits,
            workers: AtomicUsize::new(1),
            ceiling: AtomicUsize::new(MAX_WORKERS),
            active: Mutex::new(0),
            wake: Condvar::new(),
            all: Mutex::default(),
            pending: Mutex::default(),
            made_dirs: Mutex::default(),
            moved: AtomicU64::new(0),
            finished: AtomicU64::new(0),
            counts: Default::default(),
            version: AtomicU64::new(0),
            adding: AtomicUsize::new(0),
        };
        queue.set_workers(workers);
        queue
    }

    pub fn set_workers(&self, workers: usize) {
        self.workers.store(workers.clamp(1, MAX_WORKERS), Ordering::Relaxed);
    }

    /// Số file thật sự chạy cùng lúc: số đã đặt, trừ khi PS5 không nhận đủ kết nối.
    #[must_use]
    pub fn target_workers(&self) -> usize {
        self.workers.load(Ordering::Relaxed).min(self.ceiling.load(Ordering::Relaxed)).max(1)
    }

    #[must_use]
    pub fn active_workers(&self) -> usize {
        *lock(&self.active)
    }

    /// Tổng byte đã truyền từ lúc tạo hàng chờ, để đo tốc độ chung.
    #[must_use]
    pub fn bytes_moved(&self) -> u64 {
        self.moved.load(Ordering::Relaxed)
    }

    #[must_use]
    pub fn finished_count(&self) -> u64 {
        self.finished.load(Ordering::Relaxed)
    }

    #[must_use]
    pub fn items(&self) -> Vec<Arc<Item>> {
        lock(&self.all).clone()
    }

    /// Số mục đang ở trạng thái `state`, tính cả thư mục. Không phải duyệt hàng chờ.
    #[must_use]
    pub fn count(&self, state: State) -> usize {
        self.counts[state as usize].load(Ordering::Relaxed)
    }

    /// Đổi mỗi khi có mục thêm, bớt hoặc chuyển trạng thái: chưa đổi thì danh sách đang hiện còn đúng.
    #[must_use]
    pub fn version(&self) -> u64 {
        self.version.load(Ordering::Acquire)
    }

    #[must_use]
    pub fn matching(&self, want: impl Fn(State) -> bool) -> Vec<Arc<Item>> {
        lock(&self.all).iter().filter(|i| want(i.lock().state)).cloned().collect()
    }

    fn shift(&self, live: &mut Live, to: State) {
        self.counts[live.state as usize].fetch_sub(1, Ordering::Relaxed);
        self.counts[to as usize].fetch_add(1, Ordering::Relaxed);
        live.state = to;
        self.version.fetch_add(1, Ordering::Release);
    }

    // ── giữ qua lần tắt chương trình ──

    #[must_use]
    pub fn save(&self) -> Saved {
        let text = |t: Option<Timestamp>| t.map(|t| t.to_string());
        let mut saved = Saved::default();
        let mut last = None;
        for item in self.matching(|s| !matches!(s, State::Done | State::Skipped)) {
            if last != Some(Arc::as_ptr(&item.job)) {
                last = Some(Arc::as_ptr(&item.job));
                let j = &item.job;
                saved.jobs.push(SavedJob { direction: j.direction, name: j.name.clone(), source: j.source.clone(), target: j.target.clone(), items: Vec::new() });
            }
            let live = item.live();
            if let Some(job) = saved.jobs.last_mut() {
                job.items.push(SavedItem {
                    local: item.local.clone(),
                    remote: item.remote.clone(),
                    size: live.size,
                    transferred: live.transferred,
                    is_dir: item.is_dir,
                    force: item.force,
                    failed: live.state == State::Failed,
                    error: live.error,
                    modified: text(item.remote_modified),
                    claim: live.claim,
                    claimed_source: text(live.claimed_source),
                });
            }
        }
        saved
    }

    /// Đưa phần chưa xong của lần trước vào hàng. Trả về số mục.
    pub fn restore(&self, saved: Saved) -> usize {
        let time = |t: Option<String>| t.and_then(|t| t.parse().ok());
        let mut count = 0;
        for j in saved.jobs {
            let job = Arc::new(Job { direction: j.direction, name: j.name, source: j.source, target: j.target });
            for i in j.items {
                let item = Item { is_dir: i.is_dir, force: i.force, remote_modified: time(i.modified), ..Item::new(&job, i.local, i.remote, i.size) };
                {
                    let mut live = item.lock();
                    (live.transferred, live.error, live.claim, live.claimed_source) = (i.transferred, i.error, i.claim, time(i.claimed_source));
                    if i.failed {
                        live.state = State::Failed;
                    }
                }
                self.push(item);
                count += 1;
            }
        }
        count
    }

    // ── thêm việc ──

    fn push(&self, item: Item) {
        let state = item.lock().state;
        let item = Arc::new(item);
        self.counts[state as usize].fetch_add(1, Ordering::Relaxed);
        lock(&self.all).push(Arc::clone(&item));
        if state == State::Queued {
            lock(&self.pending).push_back(item);
        }
        self.version.fetch_add(1, Ordering::Release);
        self.wake.notify_all();
    }

    /// Báo là sắp thêm tệp từ một luồng khác: hàng chờ hết việc vẫn đợi cho tới khi giá trị trả về bị bỏ.
    #[must_use]
    pub fn adding(self: &Arc<Self>) -> Adding {
        self.adding.fetch_add(1, Ordering::SeqCst);
        Adding(Arc::clone(self))
    }

    /// Đẩy một file hoặc cả thư mục vào `remote_dir`. Trả về số file.
    pub fn add_upload(&self, local: &Path, remote_dir: &str) -> Result<usize> {
        let local = fsutil::full_path(local)?;
        let meta = fs::metadata(&local).at(&local)?;
        let name = local.file_name().and_then(|n| n.to_str()).ok_or_else(|| Error::invalid(format!("Không lấy được tên từ {}", local.display())))?;
        let remote = ftp::join(remote_dir, name);
        let job = Arc::new(Job { direction: Direction::Upload, name: name.to_owned(), source: local.display().to_string(), target: remote.clone() });
        if !meta.is_dir() {
            self.push(Item::new(&job, local, remote, meta.len()));
            return Ok(1);
        }
        let tree = fsutil::walk(&local)?;
        let dir = |full: PathBuf, remote: String| Item { is_dir: true, ..Item::new(&job, full, remote, 0) };
        self.push(dir(local.clone(), remote.clone()));
        for rel in &tree.empty_dirs {
            self.push(dir(local.join(rel), ftp::join(&remote, rel)));
        }
        let count = tree.files.len();
        for f in tree.files {
            self.push(Item::new(&job, f.full, ftp::join(&remote, &f.rel), f.size));
        }
        Ok(count)
    }

    /// Ghi đè một file trên PS5 bằng bản vừa sửa.
    pub fn add_replacement(&self, local: &Path, remote: &str) -> Result<()> {
        let size = fs::metadata(local).at(local)?.len();
        let job = Arc::new(Job { direction: Direction::Upload, name: ftp::file_name(remote).to_owned(), source: local.display().to_string(), target: remote.to_owned() });
        self.push(Item { force: true, ..Item::new(&job, local.to_path_buf(), remote.to_owned(), size) });
        Ok(())
    }

    /// Tải một file hoặc cả thư mục về `local_dir`, duyệt cây bằng `browser`. Trả về số file.
    pub fn add_download(&self, browser: &mut Client, entry: &ftp::Entry, local_dir: &Path, cancel: &CancelToken) -> Result<usize> {
        let target = local_dir.join(windows_name(&entry.name));
        let job = Arc::new(Job { direction: Direction::Download, name: entry.name.clone(), source: entry.path.clone(), target: target.display().to_string() });
        let file = |e: &ftp::Entry, local: PathBuf| Item { remote_modified: e.modified, ..Item::new(&job, local, e.path.clone(), e.size) };
        if entry.kind != EntryKind::Directory {
            self.push(file(entry, target));
            return Ok(1);
        }
        let mut count = 0;
        let mut stack = vec![(entry.path.clone(), target)];
        while let Some((remote, local)) = stack.pop() {
            cancel.check()?;
            fs::create_dir_all(&local).at(&local)?;
            for e in browser.list(&remote)? {
                let path = local.join(windows_name(&e.name));
                if e.kind == EntryKind::Directory {
                    stack.push((e.path, path));
                } else {
                    self.push(file(&e, path));
                    count += 1;
                }
            }
        }
        Ok(count)
    }

    /// Đưa các file lỗi / đã dừng vào lại hàng chờ. Phần đã chép dở được chép tiếp.
    pub fn retry_failed(&self) -> usize {
        self.retry(|_, _| true)
    }

    /// Như [`Self::retry_failed`] nhưng chỉ với những file `want` chọn. File đang bị khoá lúc hỏi: đừng gọi [`Item::live`] trong đó.
    pub fn retry(&self, want: impl Fn(&Item, &Live) -> bool) -> usize {
        let mut count = 0;
        for item in self.matching(|s| matches!(s, State::Failed | State::Cancelled)) {
            {
                let mut live = item.lock();
                if !matches!(live.state, State::Failed | State::Cancelled) || !want(&item, &live) {
                    continue;
                }
                self.shift(&mut live, State::Queued);
                live.attempts = 0;
                live.error.clear();
            }
            lock(&self.pending).push_back(item);
            count += 1;
        }
        self.wake.notify_all();
        count
    }

    pub fn clear_finished(&self) {
        self.remove(|_, live| matches!(live.state, State::Done | State::Skipped));
    }

    /// Bỏ khỏi hàng chờ những file `want` chọn; file đang chạy thì không bỏ được. Trả về số file đã bỏ.
    /// File đang bị khoá lúc hỏi: đừng gọi [`Item::live`] trong `want`.
    pub fn remove(&self, want: impl Fn(&Item, &Live) -> bool) -> usize {
        let mut all = lock(&self.all);
        let before = all.len();
        all.retain(|item| {
            let mut live = item.lock();
            if live.state == State::Running || !want(item, &live) {
                return true;
            }
            self.counts[live.state as usize].fetch_sub(1, Ordering::Relaxed);
            live.state = State::Cancelled; // luồng vừa lấy file này ra sẽ thấy và bỏ qua
            false
        });
        let count = before - all.len();
        drop(all);
        if count > 0 {
            lock(&self.pending).retain(|i| i.lock().state == State::Queued);
            self.version.fetch_add(1, Ordering::Release);
        }
        count
    }

    // ── số liệu ──

    /// Cộng dồn theo từng lần kéo thả và toàn bộ. File chạy gần đúng thứ tự hàng chờ nên một file xong sau mọi việc đứng trước nó.
    #[must_use]
    #[expect(clippy::cast_precision_loss, reason = "ước lượng thời gian")]
    pub fn summary(&self, model: &EtaModel) -> Summary {
        let items: Vec<(Arc<Item>, Live)> = self.items().into_iter().map(|i| (Arc::clone(&i), i.live())).collect();
        let workers = self.target_workers();
        let left = |l: &Live| l.size.saturating_sub(l.transferred);
        let mut front: f64 = items.iter().filter(|(_, l)| l.state == State::Running).map(|(_, l)| model.cost(0.5, left(l), workers)).sum();
        let mut out = Summary::default();
        let mut index = HashMap::new();
        for (item, live) in &items {
            let at = *index.entry(Arc::as_ptr(&item.job)).or_insert_with(|| {
                out.jobs.push((Arc::clone(&item.job), Totals::default()));
                out.jobs.len() - 1
            });
            let mut eta = None;
            match live.state {
                State::Running if live.bytes_per_second > 1.0 => eta = Some(left(live) as f64 / live.bytes_per_second),
                State::Running => eta = Some(model.cost(0.5, left(live), workers)),
                State::Queued => {
                    front += model.cost(1.0, live.size, workers);
                    eta = Some(front);
                }
                _ => {}
            }
            for t in [&mut out.jobs[at].1, &mut out.total] {
                t.running += usize::from(live.state == State::Running);
                t.waiting += usize::from(live.state == State::Queued);
                if live.state == State::Running {
                    t.bytes_per_second += live.bytes_per_second;
                }
                t.eta = eta.filter(|_| model.ready()).map(|e| t.eta.map_or(e, |old| old.max(e))).or(t.eta);
                if item.is_dir {
                    continue;
                }
                t.files += 1;
                t.done += usize::from(matches!(live.state, State::Done | State::Skipped));
                t.failed += usize::from(live.state == State::Failed);
                if !matches!(live.state, State::Skipped | State::Cancelled) {
                    let done = live.transferred.min(live.size);
                    // File lỗi không chạy nữa: tính cả phần thiếu thì phần trăm không bao giờ đầy.
                    t.bytes += if live.state == State::Failed { done } else { live.size };
                    t.bytes_done += done;
                }
            }
        }
        out
    }

    // ── chạy ──

    /// Chạy tới khi hết việc hoặc bị huỷ. File đang dở lúc huỷ giữ nguyên phần đã chép.
    pub fn run(&self, options: &Options, hooks: Hooks<'_>, cancel: &CancelToken) {
        let run = Run { options, hooks, cancel };
        self.ceiling.store(MAX_WORKERS, Ordering::Relaxed);
        // Giữa hai lần chạy, người dùng có thể đã xoá thư mục trên PS5.
        lock(&self.made_dirs).clear();
        thread::scope(|scope| {
            let mut active = lock(&self.active);
            while !cancel.is_cancelled() {
                // Hỏi "còn ai thêm không" trước: người thêm chỉ rời đi sau khi file đã nằm trong hàng.
                let adding = self.adding.load(Ordering::SeqCst) > 0;
                let waiting = !lock(&self.pending).is_empty();
                if !waiting && !adding && *active == 0 {
                    break;
                }
                if waiting {
                    // Mỗi nhịp thêm tối đa 4 kết nối, không dội cả loạt vào ftpsrv.
                    let most = if *active == 0 { MAX_WORKERS } else { 4 };
                    let more = self.target_workers().saturating_sub(*active).min(most);
                    *active += more;
                    for _ in 0..more {
                        scope.spawn(|| {
                            let counted = self.work(&run);
                            *lock(&self.active) -= usize::from(counted);
                            self.wake.notify_all();
                        });
                    }
                }
                active = self.wake.wait_timeout(active, Duration::from_millis(250)).unwrap_or_else(PoisonError::into_inner).0;
            }
        });
    }

    /// Một luồng. Trả `false` nếu đã tự trừ mình khỏi `active`.
    fn work(&self, run: &Run<'_>) -> bool {
        let mut client = None;
        while !run.cancel.is_cancelled() {
            if self.leave_if_too_many() {
                return false;
            }
            let Some(item) = self.take() else { break };
            let mut refused = None;
            if client.is_none() {
                match self.connect(run.cancel) {
                    Ok(c) => client = Some(c),
                    Err(e) if is_refusal(&e) && self.hand_back(&item) => {
                        let kept = self.active_workers().max(1);
                        if self.ceiling.fetch_min(kept, Ordering::Relaxed) > kept {
                            (run.hooks.on_log)(&format!("PS5 không nhận thêm kết nối ({e}), giữ tối đa {kept} luồng"));
                        }
                        return false;
                    }
                    Err(e) => refused = Some(e),
                }
            }
            {
                let mut live = item.lock();
                if live.state != State::Queued {
                    continue; // người dùng vừa bỏ file này
                }
                self.shift(&mut live, State::Running);
                live.attempts += 1;
                live.error.clear();
            }
            let result = match (&mut client, refused) {
                (Some(c), _) => self.transfer(c, &item, run),
                (None, e) => Err(e.unwrap_or(Error::Internal("thiếu kết nối FTP"))),
            };
            if result.is_err() {
                client = None; // sau lỗi không biết kết nối còn lành không
            }
            if !self.settle(&item, result, run) {
                lock(&self.pending).push_back(item);
                if run.cancel.sleep(RETRY_PAUSE).is_err() {
                    break;
                }
            }
        }
        true
    }

    /// Ghi kết quả. `false` = phải thử lại.
    fn settle(&self, item: &Item, result: Result<State>, run: &Run<'_>) -> bool {
        let state = {
            let mut live = item.lock();
            live.bytes_per_second = 0.0;
            let state = match result {
                Ok(state) => {
                    live.transferred = live.size;
                    state
                }
                Err(e) if e.is_cancelled() || run.cancel.is_cancelled() => {
                    "Đã dừng, lần sau chép tiếp.".clone_into(&mut live.error);
                    State::Cancelled
                }
                Err(e) if !is_permanent(&e) && live.attempts < run.options.max_attempts => {
                    live.error = format!("Thử lại ({}/{}): {e}", live.attempts, run.options.max_attempts);
                    self.shift(&mut live, State::Queued);
                    return false;
                }
                Err(e) => {
                    live.error = e.to_string();
                    State::Failed
                }
            };
            self.shift(&mut live, state);
            state
        };
        if matches!(state, State::Done | State::Skipped) {
            self.finished.fetch_add(1, Ordering::Relaxed);
        }
        (run.hooks.on_finished)(item);
        true
    }

    fn leave_if_too_many(&self) -> bool {
        let mut active = lock(&self.active);
        let leave = *active > self.target_workers();
        *active -= usize::from(leave);
        leave
    }

    /// Trả file cho luồng khác rồi rời đi, trừ khi đây là luồng cuối. Hai việc làm dưới cùng một khoá:
    /// nếu không, hàng chờ có thể thấy "hết việc, hết luồng" đúng lúc file đang ở giữa hai nơi.
    fn hand_back(&self, item: &Arc<Item>) -> bool {
        let mut active = lock(&self.active);
        if *active <= 1 {
            return false;
        }
        lock(&self.pending).push_front(Arc::clone(item));
        *active -= 1;
        true
    }

    fn take(&self) -> Option<Arc<Item>> {
        let mut pending = lock(&self.pending);
        while let Some(item) = pending.pop_front() {
            if item.lock().state == State::Queued {
                return Some(item);
            }
        }
        None
    }

    fn connect(&self, cancel: &CancelToken) -> Result<Client> {
        let mut client = Client::connect(self.server.clone(), cancel, None)?;
        client.set_limits(self.limits.clone());
        Ok(client)
    }

    fn transfer(&self, client: &mut Client, item: &Item, run: &Run<'_>) -> Result<State> {
        if item.is_dir {
            return self.ensure_dir(client, &item.remote).map(|()| State::Done);
        }
        let ours = item.lock().claim != Claim::None;
        let wrote = match item.direction {
            Direction::Upload => self.upload(client, item, run)?,
            Direction::Download => self.download(client, item, run)?,
        };
        // Lần trước đã gửi đủ, chỉ mất câu trả lời cuối: vẫn là do ta chép.
        Ok(if wrote || ours { State::Done } else { State::Skipped })
    }

    fn plan(item: &Item, existing: Option<u64>, size: u64, run: &Run<'_>, target_is_newer: impl FnOnce() -> Result<bool>) -> Result<Plan> {
        let Some(existing) = existing else { return Ok(Plan::Write(0)) };
        let claim = item.lock().claim;
        let mut policy = match claim {
            Claim::Overwrite => OnExists::Overwrite,
            Claim::Resume => OnExists::Resume,
            Claim::None if item.force => OnExists::Overwrite,
            Claim::None => run.options.exists,
        };
        if policy == OnExists::Ask {
            policy = (run.hooks.ask)(item, existing);
        }
        Ok(match policy {
            OnExists::Skip => Plan::Skip,
            OnExists::Overwrite => Plan::Write(0),
            // Người dùng không trả lời (`Ask` lần nữa) thì chọn cách không mất gì.
            OnExists::Resume | OnExists::Ask if existing < size => Plan::Write(existing),
            OnExists::Resume | OnExists::Ask | OnExists::IfSizeDiffers if existing == size => Plan::Skip,
            OnExists::IfNewer if target_is_newer()? => Plan::Skip,
            _ => Plan::Write(0),
        })
    }

    // ── chiều lên ──

    fn ensure_dir(&self, client: &mut Client, dir: &str) -> Result<()> {
        let dir = ftp::normalize_dir(dir);
        if dir == "/" || lock(&self.made_dirs).contains(&dir) {
            return Ok(());
        }
        let command = format!("MKD {dir}");
        // 550 thường là "đã có"; không có thật thì thiếu thư mục cha.
        if !client.raw(&command)?.ok() && !client.dir_exists(&dir)? {
            self.ensure_dir(client, ftp::parent(&dir))?;
            let reply = client.raw(&command)?;
            if !reply.ok() && !client.dir_exists(&dir)? {
                return Err(Error::Ftp { code: reply.code, message: format!("Không tạo được thư mục {dir}: {}", reply.text.trim()) });
            }
        }
        lock(&self.made_dirs).insert(dir);
        Ok(())
    }

    fn upload(&self, client: &mut Client, item: &Item, run: &Run<'_>) -> Result<bool> {
        let mut source = fsutil::open_read(&item.local)?;
        let meta = source.metadata().at(&item.local)?;
        let modified = Timestamp::try_from(meta.modified().at(&item.local)?).ok();
        {
            let mut live = item.lock();
            live.size = meta.len();
            if live.claim != Claim::None && live.claimed_source != modified {
                live.claim = Claim::Overwrite;
            }
            live.claimed_source = modified;
        }
        self.ensure_dir(client, ftp::parent(&item.remote))?;
        let existing = client.size(&item.remote)?;
        let plan = Self::plan(item, existing, meta.len(), run, || Ok(is_newer(client.modified(&item.remote)?, modified)))?;
        let Plan::Write(from) = plan else { return Ok(false) };
        item.claim(from);
        let speed = Speed::new(self, item, from);
        client.upload(&mut source, &item.remote, from, |sent| {
            item.lock().claim = Claim::Resume; // máy chủ đã mở file mới, phần có sẵn là của ta
            speed.report(sent);
        })?;
        if let Some(when) = modified.filter(|_| run.options.keep_times && client.has("MFMT")) {
            client.set_modified(&item.remote, when)?;
        }
        Ok(true)
    }

    // ── chiều xuống ──

    fn download(&self, client: &mut Client, item: &Item, run: &Run<'_>) -> Result<bool> {
        let size = item.lock().size;
        create_parent(&item.local)?;
        let existing = match fs::metadata(&item.local) {
            Ok(meta) => Some(meta),
            Err(e) if e.kind() == io::ErrorKind::NotFound => None,
            Err(e) => return Err(e).at(&item.local),
        };
        let plan = Self::plan(item, existing.as_ref().map(fs::Metadata::len), size, run, || {
            let local = existing.as_ref().and_then(|m| m.modified().ok()).and_then(|t| Timestamp::try_from(t).ok());
            Ok(is_newer(local, item.remote_modified))
        })?;
        let Plan::Write(from) = plan else { return Ok(false) };
        item.claim(from);
        let segments = run.options.segments.clamp(1, MAX_SEGMENTS);
        if from == 0 && segments > 1 && size >= run.options.segment_threshold.max(segments) && client.has("REST") {
            self.download_segments(item, size, segments, run)?;
        } else {
            let mut file = OpenOptions::new().write(true).create(true).truncate(from == 0).open(&item.local).at(&item.local)?;
            file.set_len(from).at(&item.local)?;
            item.lock().claim = Claim::Resume;
            let speed = Speed::new(self, item, from);
            let got = client.download(&item.remote, &mut file, from, |n| speed.report(n))?;
            if got != size {
                // Khác bảng liệt kê: hoặc file trên PS5 vừa đổi cỡ, hoặc kênh dữ liệu đứt mà không báo.
                let now = client.size(&item.remote)?.unwrap_or(size);
                if got != now {
                    return Err(Error::Ftp { code: 0, message: format!("Tải về mới được {got} / {now} byte.") });
                }
                item.lock().size = now;
            }
        }
        if let Some(when) = item.remote_modified.filter(|_| run.options.keep_times) {
            OpenOptions::new().write(true).open(&item.local).and_then(|f| f.set_modified(SystemTime::from(when))).at(&item.local)?;
        }
        Ok(true)
    }

    /// Tải nhiều đoạn cùng lúc vào file tạm. Đứt giữa chừng thì cắt về phần liền mạch từ đầu rồi mới đặt tên thật,
    /// để lần sau chép tiếp đúng chỗ, không bao giờ còn file đủ cỡ mà rỗng ruột.
    fn download_segments(&self, item: &Item, size: u64, segments: u64, run: &Run<'_>) -> Result<()> {
        let mut temp = item.local.clone().into_os_string();
        temp.push(SEGMENT_SUFFIX);
        let temp = PathBuf::from(temp);
        let file = File::create(&temp).at(&temp)?;
        file.set_len(size).at(&temp)?;
        item.lock().segments = segments;
        let part = size / segments;
        let parts: Vec<(u64, u64, AtomicU64)> = (0..segments).map(|i| (part * i, if i == segments - 1 { size - part * i } else { part }, AtomicU64::new(0))).collect();
        let speed = Speed::new(self, item, 0);
        let stop = AtomicBool::new(false);
        let fetch = |(start, length, done): &(u64, u64, AtomicU64)| -> Result<()> {
            let mut attempt = 1;
            loop {
                let have = done.load(Ordering::Relaxed);
                let result = self.connect(run.cancel).and_then(|mut client| {
                    client.download_range(&item.remote, start + have, length - have, |block| {
                        if stop.load(Ordering::Relaxed) {
                            return Err(Error::Cancelled);
                        }
                        let at = done.load(Ordering::Relaxed);
                        write_all_at(&file, block, start + at).at(&temp)?;
                        done.store(at + block.len() as u64, Ordering::Relaxed);
                        speed.report(parts.iter().map(|p| p.2.load(Ordering::Relaxed)).sum());
                        Ok(())
                    })
                });
                match result {
                    Ok(_) => return Ok(()),
                    Err(e) if e.is_cancelled() || is_permanent(&e) || attempt >= run.options.max_attempts || stop.load(Ordering::Relaxed) => {
                        stop.store(true, Ordering::Relaxed);
                        return Err(e);
                    }
                    Err(_) => attempt += 1,
                }
                run.cancel.sleep(RETRY_PAUSE)?;
            }
        };
        let results: Vec<Result<()>> = thread::scope(|scope| {
            let threads: Vec<_> = parts.iter().map(|p| scope.spawn(|| fetch(p))).collect();
            threads.into_iter().map(|t| t.join().unwrap_or(Err(Error::Internal("luồng tải một đoạn bị chết")))).collect()
        });
        item.lock().segments = 1;
        // Các đoạn khác bị dừng theo nên báo "đã huỷ"; lỗi đáng nói là lỗi còn lại.
        let mut failure = None;
        for e in results.into_iter().filter_map(Result::err) {
            if failure.as_ref().is_none_or(Error::is_cancelled) {
                failure = Some(e);
            }
        }
        if failure.is_some() {
            let mut solid = 0;
            for (_, length, done) in &parts {
                let done = done.load(Ordering::Relaxed);
                solid += done;
                if done < *length {
                    break;
                }
            }
            file.set_len(solid).at(&temp)?;
            item.lock().transferred = solid;
        }
        drop(file);
        fs::rename(&temp, &item.local).at(&item.local)?;
        item.lock().claim = Claim::Resume;
        failure.map_or(Ok(()), Err)
    }
}

/// Báo tiến độ của một file, tối đa ~7 lần mỗi giây, tốc độ làm mượt.
struct Speed<'a> {
    queue: &'a Queue,
    item: &'a Item,
    state: Mutex<(Instant, u64, u64)>,
}

impl<'a> Speed<'a> {
    fn new(queue: &'a Queue, item: &'a Item, from: u64) -> Self {
        item.lock().transferred = from;
        Self { queue, item, state: Mutex::new((Instant::now(), from, from)) }
    }

    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện tốc độ")]
    fn report(&self, done: u64) {
        let mut state = lock(&self.state);
        let (since, shown, counted) = *state;
        if done > counted {
            self.queue.moved.fetch_add(done - counted, Ordering::Relaxed);
            state.2 = done;
        }
        let seconds = since.elapsed().as_secs_f64();
        if seconds < 0.15 {
            return;
        }
        (state.0, state.1) = (Instant::now(), done);
        let now = done.saturating_sub(shown) as f64 / seconds;
        let mut live = self.item.lock();
        live.bytes_per_second = if live.bytes_per_second <= 0.0 { now } else { live.bytes_per_second * 0.7 + now * 0.3 };
        live.transferred = done;
    }
}

fn is_newer(target: Option<Timestamp>, source: Option<Timestamp>) -> bool {
    matches!((target, source), (Some(t), Some(s)) if t.as_second() + CLOCK_SLACK >= s.as_second())
}

/// PS5 không nhận thêm kết nối, khác với việc máy này hết cổng mạng.
fn is_refusal(e: &Error) -> bool {
    const NO_BUFFERS: i32 = 10055;
    match e {
        Error::Ftp { code, .. } => matches!(code, 0 | 421),
        Error::Io { source, .. } => source.kind() != io::ErrorKind::AddrInUse && source.raw_os_error() != Some(NO_BUFFERS),
        _ => false,
    }
}

/// Thử lại cũng vô ích.
fn is_permanent(e: &Error) -> bool {
    use io::ErrorKind::{NotFound, PermissionDenied, ReadOnlyFilesystem, StorageFull};
    match e {
        Error::Ftp { code, .. } => *code >= 500,
        Error::Io { source, .. } => matches!(source.kind(), NotFound | PermissionDenied | ReadOnlyFilesystem | StorageFull),
        _ => true,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn newer_check_allows_for_coarse_clocks() {
        let at = |s: i64| Timestamp::from_second(s).ok();
        assert!(is_newer(at(100), at(101)));
        assert!(!is_newer(at(100), at(103)));
        assert!(!is_newer(None, at(1)));
    }
}
