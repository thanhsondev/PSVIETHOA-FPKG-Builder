//! Những thứ mọi trang dùng chung: hàng chờ, cấu hình, hộp chọn tệp, câu hỏi xác nhận, thông báo.

use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    process::Command,
    sync::{Arc, atomic::AtomicUsize},
    time::{Duration, Instant},
};

use eframe::egui::{Context, Id};
use studio_core::{Result, job::JobCtx, net::ftp::Server};

use crate::{
    jobs::{Done, Group, Job, Jobs, Lane},
    nav::Route,
    pending::Pending,
    place::Drives,
    settings::Settings,
};

const TOAST_TIME: Duration = Duration::from_secs(6);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Pick {
    Folder,
    /// Một tệp có một trong các đuôi này; rỗng = mọi tệp.
    File(&'static [&'static str]),
}

pub const PKG: Pick = Pick::File(&["pkg"]);

impl Pick {
    pub fn label(self) -> &'static str {
        match self {
            Self::Folder => "Thư mục…",
            Self::File(["pkg"]) => "Gói .pkg…",
            Self::File(_) => "Tệp…",
        }
    }
}

/// Hộp chọn tệp đang mở, theo ô đã gọi nó.
#[derive(Default)]
pub struct Picks(HashMap<Id, Pending<Vec<PathBuf>>>);

fn dialog(title: &str, start: &str, extensions: &[&str]) -> rfd::FileDialog {
    let mut dialog = rfd::FileDialog::new().set_title(title);
    let start = Path::new(start);
    if let Some(dir) = start.ancestors().find(|p| p.is_dir()) {
        dialog = dialog.set_directory(dir);
    }
    if !extensions.is_empty() {
        dialog = dialog.add_filter(extensions.iter().map(|e| format!("*.{e}")).collect::<Vec<_>>().join(", "), extensions).add_filter("Mọi tệp", &["*"]);
    }
    dialog
}

impl Picks {
    pub fn busy(&self, id: Id) -> bool {
        self.0.get(&id).is_some_and(Pending::busy)
    }

    pub fn open(&mut self, ctx: &Context, id: Id, title: &str, pick: Pick, start: &str) {
        let (title, start) = (title.to_owned(), start.to_owned());
        self.0.entry(id).or_default().start(ctx, move || {
            let picked = match pick {
                Pick::Folder => dialog(&title, &start, &[]).pick_folder(),
                Pick::File(extensions) => dialog(&title, &start, extensions).pick_file(),
            };
            picked.into_iter().collect()
        });
    }

    pub fn open_many(&mut self, ctx: &Context, id: Id, title: &str, pick: Pick, start: &str) {
        let (title, start) = (title.to_owned(), start.to_owned());
        self.0.entry(id).or_default().start(ctx, move || {
            let picked = match pick {
                Pick::Folder => dialog(&title, &start, &[]).pick_folders(),
                Pick::File(extensions) => dialog(&title, &start, extensions).pick_files(),
            };
            picked.unwrap_or_default()
        });
    }

    /// Chọn nơi ghi một tệp mới.
    pub fn save(&mut self, ctx: &Context, id: Id, title: &str, name: &str) {
        let (title, name) = (title.to_owned(), name.to_owned());
        self.0.entry(id).or_default().start(ctx, move || dialog(&title, "", &[]).set_file_name(name).save_file().into_iter().collect());
    }

    pub fn take(&mut self, id: Id) -> Option<PathBuf> {
        self.take_many(id).into_iter().next()
    }

    pub fn take_many(&mut self, id: Id) -> Vec<PathBuf> {
        self.0.get_mut(&id).and_then(Pending::take).unwrap_or_default()
    }
}

/// Việc cần người dùng đồng ý trước.
pub struct Ask {
    pub title: String,
    pub body: String,
    pub yes: String,
    pub danger: bool,
    pub run: Box<dyn FnOnce(&mut Shared)>,
}

pub struct Toast {
    pub text: String,
    pub bad: bool,
    until: Instant,
}

impl Toast {
    pub fn bad(text: String) -> Self {
        Self { text, bad: true, until: Instant::now() + TOAST_TIME * 2 }
    }
}

pub struct Shared {
    pub jobs: Jobs,
    pub settings: Settings,
    pub picks: Picks,
    pub ask: Option<Ask>,
    pub toasts: Vec<Toast>,
    pub goto: Option<Route>,
    /// Thư mục game chuyển từ trang khác sang hàng chờ.
    pub batch: Vec<PathBuf>,
    /// Người dùng đã đồng ý đóng khi còn việc.
    pub quit: bool,
    /// Việc người dùng chọn xem nhật ký; rỗng = việc đang chạy.
    pub log_of: Option<u64>,
    pub log_filter: String,
    /// Nhật ký tự cuộn theo dòng mới.
    pub log_follow: bool,
    /// Nơi giữ dữ liệu của từng trang giữa các lần mở; `None` khi kiểm thử.
    pub store: Option<PathBuf>,
    pub drives: Drives,
    /// Số nhân cho SDK Sony, 0 là tất cả; việc đang chạy cũng đọc số này.
    pub cores: Arc<AtomicUsize>,
}

impl Shared {
    pub fn new(settings: Settings) -> Self {
        Self {
            jobs: Jobs::default(),
            settings,
            picks: Picks::default(),
            ask: None,
            toasts: Vec::new(),
            goto: None,
            batch: Vec::new(),
            quit: false,
            log_of: None,
            log_filter: String::new(),
            log_follow: true,
            store: None,
            drives: Drives::default(),
            cores: Arc::default(),
        }
    }

    /// Việc hiện ở thẻ tiến độ: việc đang chạy, không có thì việc vừa xong. `chosen`: ưu tiên việc người dùng bấm chọn.
    pub fn shown(&self, chosen: bool) -> Option<Arc<Job>> {
        let picked = self.log_of.filter(|_| chosen).and_then(|id| self.jobs.list.iter().find(|j| j.id == id));
        picked.or_else(|| self.jobs.current()).cloned()
    }

    pub fn say(&mut self, text: impl Into<String>) {
        self.toasts.push(Toast { text: text.into(), bad: false, until: Instant::now() + TOAST_TIME });
    }

    pub fn fail(&mut self, text: impl Into<String>) {
        self.toasts.push(Toast::bad(text.into()));
    }

    /// Bỏ thông báo đã hết giờ; trả về lúc cần vẽ lại để bỏ cái kế tiếp.
    pub fn expire_toasts(&mut self) -> Option<Duration> {
        let now = Instant::now();
        self.toasts.retain(|t| t.until > now);
        self.toasts.iter().map(|t| t.until - now).min()
    }

    pub fn start(&mut self, title: &str, detail: impl Into<String>, lane: Lane, work: impl Fn(JobCtx) -> Result<Done> + Send + Sync + 'static) -> Arc<Job> {
        let waiting = self.must_wait(lane);
        let job = self.jobs.push(Group::Direct, title, detail, lane, work);
        if waiting {
            self.say(format!("{title}: đã thêm vào hàng chờ."));
        }
        job
    }

    /// Việc mới ở làn này có phải đợi không.
    pub fn must_wait(&self, lane: Lane) -> bool {
        let room = if lane == Lane::Disk { self.settings.parallel.max(1) } else { 1 };
        self.jobs.list.iter().filter(|j| j.lane == lane && !j.state().finished() && self.jobs.is_started(j.group)).count() >= room
    }

    pub fn ask(&mut self, title: &str, body: impl Into<String>, yes: &str, danger: bool, run: impl FnOnce(&mut Self) + 'static) {
        self.ask = Some(Ask { title: title.to_owned(), body: body.into(), yes: yes.to_owned(), danger, run: Box::new(run) });
    }

    /// Thư mục xuất đã dùng lần trước ở `page`.
    pub fn output(&self, page: &str) -> String {
        self.settings.outputs.get(page).cloned().unwrap_or_default()
    }

    pub fn remember_output(&mut self, page: &str, folder: &str) {
        self.settings.outputs.insert(page.to_owned(), folder.to_owned());
    }

    pub fn server(&self) -> Server {
        Server::anonymous(self.settings.host.trim(), self.settings.ftp_port)
    }
}

/// Mở thư mục, hoặc chỉ ra tệp trong Explorer.
pub fn reveal(path: &Path) {
    use std::os::windows::process::CommandExt as _;

    let mut command = Command::new("explorer.exe");
    if path.is_dir() {
        command.arg(path);
    } else {
        // Explorer tự tách tham số, không theo quy tắc ngoặc kép thông thường.
        command.raw_arg(format!("/select,\"{}\"", path.display()));
    }
    let _ = command.spawn();
}

/// Theo dõi một việc để làm gì đó đúng một lần khi nó xong.
#[derive(Default)]
pub struct Watch(Option<Arc<Job>>);

impl Watch {
    pub fn on(&mut self, job: Arc<Job>) {
        self.0 = Some(job);
    }

    pub fn finished(&mut self) -> bool {
        self.0.take_if(|j| j.state().finished()).is_some()
    }

    pub fn busy(&self) -> bool {
        self.0.as_ref().is_some_and(|j| !j.state().finished())
    }
}
