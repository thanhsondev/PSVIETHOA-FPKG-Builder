//! Hàng chờ chung cho mọi công cụ. Mỗi việc chạy trên luồng riêng, có tiến độ, nhật ký, huỷ và chạy lại.

use std::{
    panic::{AssertUnwindSafe, catch_unwind},
    path::PathBuf,
    sync::{Arc, Mutex, MutexGuard, PoisonError},
    thread,
    time::{Duration, Instant},
};

use eframe::egui::Context;
use studio_core::{
    Error, Result,
    job::{CancelToken, JobCtx, Progress, keep_awake},
};

const MAX_LOG: usize = 5000;

/// Việc cùng làn thì xếp hàng; khác làn thì chạy song song vì không giành nhau tài nguyên.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Lane {
    /// Nén, giải nén: ăn CPU và ổ đĩa.
    Disk,
    /// Nói chuyện với PS5.
    Console,
}

/// Việc bấm chạy ngay, hay nằm trong hàng chờ đợi người dùng bấm bắt đầu.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Group {
    Direct,
    Ps5,
    Zstd,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum State {
    Waiting,
    Running,
    Done,
    Failed,
    Cancelled,
}

impl State {
    pub fn finished(self) -> bool {
        matches!(self, Self::Done | Self::Failed | Self::Cancelled)
    }
}

pub type Facts = Vec<(&'static str, String)>;

/// Kết quả của một việc thành công.
pub struct Done {
    pub message: String,
    /// Tệp hoặc thư mục để mở xem.
    pub open: Option<PathBuf>,
    /// Chi tiết để hiện thành thẻ kết quả.
    pub facts: Facts,
}

impl Done {
    pub fn new(message: impl Into<String>) -> Self {
        Self { message: message.into(), open: None, facts: Vec::new() }
    }

    pub fn at(message: impl Into<String>, open: impl Into<PathBuf>) -> Self {
        Self { message: message.into(), open: Some(open.into()), facts: Vec::new() }
    }

    pub fn with(self, facts: Facts) -> Self {
        Self { facts, ..self }
    }
}

type Work = Arc<dyn Fn(JobCtx) -> Result<Done> + Send + Sync>;

pub struct Live {
    pub state: State,
    pub progress: Option<Progress>,
    pub log: Vec<String>,
    pub message: String,
    pub open: Option<PathBuf>,
    pub facts: Facts,
    started: Option<Instant>,
    took: Duration,
}

impl Live {
    fn waiting() -> Self {
        Self { state: State::Waiting, progress: None, log: Vec::new(), message: String::new(), open: None, facts: Vec::new(), started: None, took: Duration::ZERO }
    }

    pub fn elapsed(&self) -> Duration {
        self.started.map_or(self.took, |s| s.elapsed())
    }
}

pub struct Job {
    pub id: u64,
    /// Việc gì, ví dụ "Đóng gói PS5".
    pub title: String,
    /// Trên cái gì, thường là tên thư mục hoặc tệp.
    pub detail: String,
    pub lane: Lane,
    pub group: Group,
    work: Work,
    cancel: Mutex<CancelToken>,
    live: Mutex<Live>,
}

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

impl Job {
    pub fn live(&self) -> MutexGuard<'_, Live> {
        lock(&self.live)
    }

    pub fn state(&self) -> State {
        self.live().state
    }

    pub fn cancel(&self) {
        lock(&self.cancel).cancel();
        let mut live = self.live();
        if live.state == State::Waiting {
            live.state = State::Cancelled;
        }
    }

    fn run(self: &Arc<Self>, ctx: &Context) {
        let cancel = CancelToken::new();
        *lock(&self.cancel) = cancel.clone();
        *self.live() = Live { state: State::Running, started: Some(Instant::now()), ..Live::waiting() };
        let (job, ctx) = (Arc::clone(self), ctx.clone());
        thread::spawn(move || {
            let on_progress = |p: Progress| {
                job.live().progress = Some(p);
                ctx.request_repaint();
            };
            let on_log = |line: &str| {
                let now = jiff::Zoned::now().strftime("%H:%M:%S").to_string();
                let mut live = job.live();
                if live.log.len() >= MAX_LOG {
                    live.log.drain(..MAX_LOG / 5);
                }
                live.log.extend(line.lines().map(|l| format!("[{now}] {l}")));
                drop(live);
                ctx.request_repaint();
            };
            let context = JobCtx { cancel: &cancel, on_progress: &on_progress, on_log: &on_log };
            let result = catch_unwind(AssertUnwindSafe(|| (job.work)(context))).unwrap_or(Err(Error::Internal("việc này dừng bất thường")));
            match &result {
                Ok(done) => on_log(&done.message),
                Err(e) => on_log(&format!("[!] {e}")),
            }
            let mut live = job.live();
            live.took = live.elapsed();
            live.started = None;
            (live.state, live.message) = match &result {
                Ok(done) => (State::Done, done.message.clone()),
                Err(Error::Cancelled) => (State::Cancelled, "Đã huỷ".to_owned()),
                Err(e) => (State::Failed, e.to_string()),
            };
            if let Ok(done) = result {
                (live.open, live.facts) = (done.open, done.facts);
            }
            drop(live);
            ctx.request_repaint();
        });
    }
}

#[derive(Default)]
pub struct Jobs {
    pub list: Vec<Arc<Job>>,
    last: u64,
    /// Các hàng chờ đang được phép chạy.
    started: Vec<Group>,
    awake: bool,
}

impl Jobs {
    #[cfg(test)]
    pub fn add(&mut self, title: &str, detail: impl Into<String>, lane: Lane, work: impl Fn(JobCtx) -> Result<Done> + Send + Sync + 'static) -> Arc<Job> {
        self.push(Group::Direct, title, detail, lane, work)
    }

    pub fn push(
        &mut self,
        group: Group,
        title: impl Into<String>,
        detail: impl Into<String>,
        lane: Lane,
        work: impl Fn(JobCtx) -> Result<Done> + Send + Sync + 'static,
    ) -> Arc<Job> {
        self.last += 1;
        let job = Arc::new(Job {
            id: self.last,
            title: title.into(),
            detail: detail.into(),
            lane,
            group,
            work: Arc::new(work),
            cancel: Mutex::default(),
            live: Mutex::new(Live::waiting()),
        });
        self.list.push(Arc::clone(&job));
        job
    }

    pub fn is_started(&self, group: Group) -> bool {
        group == Group::Direct || self.started.contains(&group)
    }

    pub fn begin(&mut self, group: Group) {
        if !self.is_started(group) {
            self.started.push(group);
        }
    }

    /// Việc đang chạy chạy nốt, việc đang chờ thì đứng lại.
    pub fn pause(&mut self, group: Group) {
        self.started.retain(|g| *g != group);
    }

    pub fn of(&self, group: Group) -> impl Iterator<Item = &Arc<Job>> {
        self.list.iter().filter(move |j| j.group == group)
    }

    /// Đổi chỗ với việc đứng trước hoặc sau trong cùng hàng chờ.
    pub fn shift(&mut self, id: u64, up: bool) {
        let Some(at) = self.list.iter().position(|j| j.id == id) else { return };
        let group = self.list[at].group;
        let same = |(i, j): (usize, &Arc<Job>)| (j.group == group).then_some(i);
        let to = if up { self.list.iter().enumerate().take(at).filter_map(same).next_back() } else { self.list.iter().enumerate().skip(at + 1).find_map(same) };
        if let Some(to) = to {
            self.list.swap(at, to);
        }
    }

    fn can_run(&self, job: &Job) -> bool {
        job.state() == State::Waiting && self.is_started(job.group)
    }

    /// Bắt đầu việc đang chờ khi làn của nó còn chỗ. `disk`: số việc nặng chạy cùng lúc; `stay_awake`: giữ máy thức khi có việc.
    pub fn poll(&mut self, ctx: &Context, disk: usize, stay_awake: bool) {
        for lane in [Lane::Disk, Lane::Console] {
            let room = if lane == Lane::Disk { disk.max(1) } else { 1 };
            let running = self.list.iter().filter(|j| j.lane == lane && j.state() == State::Running).count();
            let waiting: Vec<_> = self.list.iter().filter(|j| j.lane == lane && self.can_run(j)).take(room.saturating_sub(running)).cloned().collect();
            waiting.iter().for_each(|j| j.run(ctx));
        }
        // Hàng chờ chạy hết thì dừng: mục thêm sau phải bấm bắt đầu lại.
        let busy: Vec<Group> = self.list.iter().filter(|j| !j.state().finished()).map(|j| j.group).collect();
        self.started.retain(|g| busy.contains(g));
        let awake = stay_awake && self.active() > 0;
        if awake != self.awake {
            self.awake = awake;
            keep_awake(awake);
        }
    }

    pub fn retry(&mut self, id: u64) {
        if let Some(job) = self.list.iter().find(|j| j.id == id && j.state().finished()) {
            *job.live() = Live::waiting();
        }
    }

    pub fn remove(&mut self, id: u64) {
        self.list.retain(|j| j.id != id || j.state() == State::Running);
    }

    /// Việc đang chạy hoặc sắp tới lượt; không tính mục nằm trong hàng chờ chưa bấm bắt đầu.
    pub fn active(&self) -> usize {
        self.list.iter().filter(|j| j.state() == State::Running || self.can_run(j)).count()
    }

    /// Việc đáng nhìn nhất lúc này: đang chạy, không thì việc vừa xong gần nhất.
    pub fn current(&self) -> Option<&Arc<Job>> {
        self.list.iter().find(|j| j.state() == State::Running).or_else(|| self.list.iter().rev().find(|j| j.state().finished()))
    }

    pub fn cancel_all(&self) {
        self.list.iter().filter(|j| !j.state().finished()).for_each(|j| j.cancel());
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn wait(jobs: &mut Jobs, disk: usize) {
        let ctx = Context::default();
        let since = Instant::now();
        while jobs.active() > 0 {
            jobs.poll(&ctx, disk, false);
            assert!(since.elapsed() < Duration::from_secs(10), "kẹt");
            thread::sleep(Duration::from_millis(5));
        }
    }

    #[test]
    fn heavy_jobs_run_one_at_a_time() {
        let mut jobs = Jobs::default();
        let running = Arc::new(Mutex::new((0, 0)));
        for i in 0..4 {
            let running = Arc::clone(&running);
            jobs.add("x", i.to_string(), Lane::Disk, move |_| {
                {
                    let mut r = lock(&running);
                    r.0 += 1;
                    r.1 = r.1.max(r.0);
                }
                thread::sleep(Duration::from_millis(20));
                lock(&running).0 -= 1;
                Ok(Done::new("xong"))
            });
        }
        wait(&mut jobs, 1);
        assert_eq!(*lock(&running), (0, 1));
        assert!(jobs.list.iter().all(|j| j.state() == State::Done));
    }

    #[test]
    fn a_crashing_job_fails_and_can_be_retried() {
        let mut jobs = Jobs::default();
        let tries = Arc::new(Mutex::new(0));
        let job = jobs.add("x", "", Lane::Disk, {
            let tries = Arc::clone(&tries);
            move |_| {
                *lock(&tries) += 1;
                assert!(*lock(&tries) > 1, "lần đầu hỏng");
                Ok(Done::new("xong"))
            }
        });
        wait(&mut jobs, 1);
        assert_eq!(jobs.list[0].state(), State::Failed);
        jobs.retry(job.id);
        wait(&mut jobs, 1);
        assert_eq!(jobs.list[0].state(), State::Done);
    }

    #[test]
    fn queue_waits_for_start_and_keeps_its_order() {
        let mut jobs = Jobs::default();
        let order = Arc::new(Mutex::new(Vec::new()));
        let ids: Vec<u64> = (0..3)
            .map(|i| {
                let order = Arc::clone(&order);
                jobs.push(Group::Ps5, "x", "", Lane::Disk, move |_| {
                    lock(&order).push(i);
                    Ok(Done::new("xong"))
                })
                .id
            })
            .collect();
        jobs.shift(ids[2], true);
        jobs.shift(ids[0], true);
        jobs.poll(&Context::default(), 1, false);
        assert_eq!(jobs.active(), 0);
        assert!(jobs.list.iter().all(|j| j.state() == State::Waiting));
        jobs.begin(Group::Ps5);
        wait(&mut jobs, 1);
        assert_eq!(*lock(&order), [0, 2, 1]);
        jobs.poll(&Context::default(), 1, false);
        assert!(!jobs.is_started(Group::Ps5));
    }

    #[test]
    fn waiting_job_can_be_cancelled_before_it_starts() {
        let mut jobs = Jobs::default();
        jobs.add("x", "", Lane::Console, |_| panic!("không được chạy"));
        jobs.cancel_all();
        wait(&mut jobs, 1);
        assert_eq!(jobs.list[0].state(), State::Cancelled);
    }
}
