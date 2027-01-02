//! Hàng chờ chép tệp của một máy: chạy, giữ qua lần tắt chương trình, và bảng từng tệp.

use std::{
    collections::{HashMap, HashSet},
    fs,
    path::PathBuf,
    sync::{
        Arc, Mutex, PoisonError,
        atomic::{AtomicU64, Ordering},
    },
    thread,
    time::{Duration, Instant},
};

use eframe::egui::{Align, Color32, Context, Label, Layout, RichText, Sense, Ui};
use egui_extras::{Column, TableBuilder};
use studio_core::{
    Error, Result,
    error::IoContext as _,
    fsutil::{windows_name, write_atomic},
    job::{CancelToken, JobCtx, Progress, with_ticks},
    net::{
        eta::EtaModel,
        ftp::{Limits, Server},
        queue::{self, Direction, Hooks, Item, Live, OnExists, Queue, State},
    },
    text::{format_size, group_digits},
};

use crate::{
    cx::Shared,
    jobs::{Done, Job, Lane},
    kit::{self, Tone, glyph},
    pending::Pending,
    theme,
};

/// Bảng đọc lại hàng chờ nhiều nhất bốn lần mỗi giây.
const REFRESH: Duration = Duration::from_millis(250);
const SAVE_EVERY: Duration = Duration::from_secs(15);

pub fn key(server: &Server) -> String {
    format!("{}:{}", server.host, server.port)
}

/// Tệp giữ phần chưa chép xong của một máy.
struct Store {
    /// `None`: không giữ (kiểm thử).
    path: Option<PathBuf>,
    /// Bản của hàng chờ đã ghi ra.
    saved: Mutex<u64>,
}

impl Store {
    fn new(folder: Option<&PathBuf>, server: &Server) -> Self {
        let name = windows_name(&format!("{}_{}.json", server.host, server.port));
        Self { path: folder.map(|f| f.join("ftp_queue").join(name)), saved: Mutex::new(0) }
    }

    fn load(&self) -> queue::Saved {
        self.path.as_ref().and_then(|p| fs::read(p).ok()).and_then(|raw| serde_json::from_slice(&raw).ok()).unwrap_or_default()
    }

    fn save(&self, queue: &Queue) -> Result<()> {
        let Some(path) = &self.path else { return Ok(()) };
        let mut saved = self.saved.lock().unwrap_or_else(PoisonError::into_inner);
        let version = queue.version();
        if *saved == version {
            return Ok(());
        }
        let left = queue.save();
        if left.is_empty() {
            match fs::remove_file(path) {
                Err(e) if e.kind() != std::io::ErrorKind::NotFound => return Err(e).at(path),
                _ => {}
            }
        } else {
            studio_core::fsutil::create_parent(path)?;
            write_atomic(path, &serde_json::to_vec(&left).map_err(|_| Error::Internal("không ghi được hàng chờ thành JSON"))?)?;
        }
        *saved = version;
        Ok(())
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Filter {
    Running,
    Waiting,
    Failed,
    Done,
}

impl Filter {
    /// Thứ tự xếp trong bảng khi xem tất cả.
    const ALL: [Self; 4] = [Self::Running, Self::Failed, Self::Waiting, Self::Done];

    fn holds(self, state: State) -> bool {
        self == match state {
            State::Running => Self::Running,
            State::Queued | State::Cancelled => Self::Waiting,
            State::Failed => Self::Failed,
            State::Done | State::Skipped => Self::Done,
        }
    }
}

enum Act {
    Retry,
    Remove,
    PickAll,
}

pub struct Transfer {
    server: Server,
    queue: Arc<Queue>,
    store: Arc<Store>,
    job: Option<Arc<Job>>,
    /// Các lượt đang đọc danh sách tệp để thêm vào hàng.
    scans: Vec<Pending<Result<usize>>>,
    stop_scan: CancelToken,
    /// Người dùng muốn hàng chờ chạy.
    go: bool,
    detail: String,
    /// Đọc lúc gặp tệp trùng tên, nên đổi được cả khi đang chép.
    exists: Arc<Mutex<OnExists>>,
    shown: Vec<Arc<Item>>,
    shown_for: Option<(Option<Filter>, u64)>,
    shown_at: Option<Instant>,
    picked: HashSet<usize>,
    last: Option<usize>,
}

fn id(item: &Arc<Item>) -> usize {
    Arc::as_ptr(item).addr()
}

impl Transfer {
    fn new(server: Server, limits: Limits, folder: Option<&PathBuf>) -> Self {
        let store = Store::new(folder, &server);
        let queue = Arc::new(Queue::new(server.clone(), 1, limits));
        queue.restore(store.load());
        *store.saved.lock().unwrap_or_else(PoisonError::into_inner) = queue.version();
        Self {
            server,
            queue,
            store: Arc::new(store),
            job: None,
            scans: Vec::new(),
            stop_scan: CancelToken::new(),
            go: false,
            detail: String::new(),
            exists: Arc::default(),
            shown: Vec::new(),
            shown_for: None,
            shown_at: None,
            picked: HashSet::new(),
            last: None,
        }
    }

    pub fn count(&self, filter: Filter) -> usize {
        let n = |s| self.queue.count(s);
        match filter {
            Filter::Running => n(State::Running),
            Filter::Waiting => n(State::Queued) + n(State::Cancelled),
            Filter::Failed => n(State::Failed),
            Filter::Done => n(State::Done) + n(State::Skipped),
        }
    }

    fn busy(&self) -> bool {
        self.job.as_ref().is_some_and(|j| !j.state().finished())
    }

    fn add(&mut self, ctx: &Context, detail: String, scan: impl FnOnce(&Queue, &CancelToken) -> Result<usize> + Send + 'static) {
        let (queue, store, cancel) = (Arc::clone(&self.queue), Arc::clone(&self.store), self.stop_scan.clone());
        let adding = self.queue.adding();
        let mut pending = Pending::default();
        pending.start(ctx, move || {
            let result = scan(&queue, &cancel);
            let saved = store.save(&queue);
            drop(adding);
            result.and_then(|n| saved.map(|()| n))
        });
        self.scans.push(pending);
        self.detail = detail;
        self.go = true;
    }

    fn start(&mut self, s: &mut Shared) {
        let (queue, store, exists) = (Arc::clone(&self.queue), Arc::clone(&self.store), Arc::clone(&self.exists));
        let segments = s.settings.ftp_segments;
        let detail = if self.detail.is_empty() { self.server.host.clone() } else { self.detail.clone() };
        self.job = Some(s.start("Chép tệp qua FTP", detail, Lane::Console, move |ctx| run(&queue, &store, &exists, segments, ctx).map(Done::new)));
    }

    /// Gọi mỗi khung hình. `true` khi một lượt chép vừa xong: hai khung nên đọc lại.
    fn tick(&mut self, s: &mut Shared, exists: OnExists) -> bool {
        self.queue.set_workers(s.settings.ftp_workers);
        *self.exists.lock().unwrap_or_else(PoisonError::into_inner) = exists;
        self.scans.retain_mut(|scan| {
            match scan.take() {
                Some(Err(e)) if !e.is_cancelled() => s.fail(e.to_string()),
                _ => {}
            }
            scan.busy()
        });
        let finished = self.job.take_if(|j| j.state().finished());
        if let Some(job) = &finished
            && job.state() == crate::jobs::State::Cancelled
        {
            self.go = false;
            self.stop_scan.cancel();
            self.stop_scan = CancelToken::new();
        }
        if self.go && self.job.is_none() {
            if self.queue.count(State::Queued) > 0 || !self.scans.is_empty() {
                self.start(s);
            } else {
                self.go = false;
            }
        }
        finished.is_some()
    }

    /// Ghi lại hàng chờ sau khi người dùng sửa nó.
    fn save_soon(&self) {
        let (queue, store) = (Arc::clone(&self.queue), Arc::clone(&self.store));
        // Ghi hỏng thì lượt sau ghi lại; không đáng để cắt ngang người dùng.
        thread::spawn(move || drop(store.save(&queue)));
    }

    fn refresh(&mut self, ctx: &Context, filter: Option<Filter>) {
        let now = (filter, self.queue.version());
        if self.shown_for == Some(now) {
            return;
        }
        let since = self.shown_at.map_or(REFRESH, |t| t.elapsed());
        if self.shown_for.is_some_and(|(f, _)| f == filter) && since < REFRESH {
            return ctx.request_repaint_after(REFRESH - since);
        }
        self.shown = filter.map_or_else(|| Filter::ALL.into_iter().flat_map(|f| self.queue.matching(|s| f.holds(s))).collect(), |f| self.queue.matching(|s| f.holds(s)));
        (self.shown_for, self.shown_at) = (Some(now), Some(Instant::now()));
        if !self.picked.is_empty() {
            let here: HashSet<usize> = self.shown.iter().map(id).collect();
            self.picked.retain(|i| here.contains(i));
        }
        self.last = None;
    }

    /// Các nút của hàng chờ, xếp từ phải sang.
    pub fn buttons(&mut self, ui: &mut Ui) {
        let (waiting, failed) = (self.count(Filter::Waiting), self.count(Filter::Failed));
        if !self.busy() && waiting > 0 && small_button(ui, Tone::Primary, glyph::PLAY, &format!("Chạy {} tệp", group_digits(waiting as u64))) {
            self.queue.retry(|_, live| live.state == State::Cancelled);
            self.go = true;
        }
        if failed > 0 && small_button(ui, Tone::Outline, glyph::REFRESH, &format!("Thử lại {} tệp lỗi", group_digits(failed as u64))) {
            self.queue.retry(|_, live| live.state == State::Failed);
            self.go = true;
        }
        if !self.scans.is_empty() {
            ui.spinner();
            kit::hint(ui, "Đang đọc danh sách tệp…");
        }
    }

    fn apply(&mut self, act: &Act) {
        let picked = std::mem::take(&mut self.picked);
        // Khoá theo địa chỉ: `shown` còn giữ các mục nên địa chỉ không bị dùng lại.
        let mine = |item: &Item| picked.contains(&std::ptr::from_ref(item).addr());
        match act {
            Act::Retry => self.go |= self.queue.retry(|i, _| mine(i)) > 0,
            Act::Remove => {
                self.queue.remove(|i, _| mine(i));
                self.save_soon();
            }
            Act::PickAll => self.picked = self.shown.iter().map(id).collect(),
        }
    }

    fn click(&mut self, at: usize, ctrl: bool, shift: bool) {
        match self.last.filter(|_| shift) {
            Some(from) => self.picked = self.shown[from.min(at)..=from.max(at)].iter().map(id).collect(),
            None => {
                let id = id(&self.shown[at]);
                if !ctrl {
                    self.picked = [id].into();
                } else if !self.picked.remove(&id) {
                    self.picked.insert(id);
                }
                self.last = Some(at);
            }
        }
    }

    pub fn table(&mut self, ui: &mut Ui, filter: Option<Filter>, height: f32) {
        self.refresh(ui.ctx(), filter);
        if self.shown.is_empty() {
            return kit::hint(ui, "Không có tệp nào.");
        }
        if self.count(Filter::Running) > 0 {
            ui.ctx().request_repaint_after(REFRESH);
        }
        let mut act = None;
        ui.push_id("queue", |ui| {
            ui.spacing_mut().item_spacing.y = 0.0;
            TableBuilder::new(ui)
                .striped(true)
                .sense(Sense::click())
                .cell_layout(Layout::left_to_right(Align::Center))
                .column(Column::exact(24.0))
                .column(Column::remainder().clip(true))
                .column(Column::exact(76.0))
                .column(Column::exact(250.0).clip(true))
                .auto_shrink(false)
                .min_scrolled_height(40.0)
                .max_scroll_height(height)
                .body(|body| {
                    body.rows(22.0, self.shown.len(), |mut row| {
                        let at = row.index();
                        let item = Arc::clone(&self.shown[at]);
                        let live = item.live();
                        row.set_selected(self.picked.contains(&id(&item)));
                        let (text, color) = say(&live);
                        row.col(|ui| {
                            let icon = match (item.is_dir, item.direction) {
                                (true, _) => glyph::FOLDER,
                                (false, Direction::Upload) => glyph::UP,
                                (false, Direction::Download) => glyph::DOWN,
                            };
                            ui.label(RichText::new(icon).font(theme::icons(11.0)).color(color));
                        });
                        row.col(|ui| {
                            ui.add(Label::new(RichText::new(&item.remote).font(theme::text(12.0))).selectable(false).truncate());
                        });
                        row.col(|ui| {
                            if !item.is_dir {
                                ui.add(Label::new(RichText::new(format_size(live.size)).font(theme::text(11.5)).color(theme::MUTED)).selectable(false));
                            }
                        });
                        row.col(|ui| {
                            if live.state == State::Running {
                                kit::progress(ui, fraction(&live), 64.0, theme::ACCENT);
                            }
                            ui.add(Label::new(RichText::new(&text).font(theme::text(11.5)).color(color)).selectable(false).truncate());
                        });
                        let response = row.response().on_hover_ui(|ui| {
                            let arrow = if item.direction == Direction::Upload { "→" } else { "←" };
                            ui.label(format!("{}\n{arrow} {}", item.local.display(), item.remote));
                            if !live.error.is_empty() {
                                ui.label(RichText::new(&live.error).color(color));
                            }
                        });
                        if response.secondary_clicked() && !self.picked.contains(&id(&item)) {
                            self.click(at, false, false);
                        }
                        response.context_menu(|ui| {
                            for (name, choice) in [("Thử lại", Act::Retry), ("Bỏ khỏi hàng", Act::Remove), ("Chọn tất cả", Act::PickAll)] {
                                if ui.add(eframe::egui::Button::new(name).frame(false)).clicked() {
                                    act = Some(choice);
                                    ui.close();
                                }
                            }
                        });
                        if response.clicked() {
                            let m = response.ctx.input(|i| i.modifiers);
                            self.click(at, m.command, m.shift);
                        }
                    });
                });
        });
        if let Some(act) = act {
            self.apply(&act);
        }
    }

    /// Nút cho những tệp đang chọn trong bảng.
    pub fn picked_buttons(&mut self, ui: &mut Ui) {
        if !self.picked.is_empty() && small_button(ui, Tone::Normal, glyph::CROSS, &format!("Bỏ {} tệp khỏi hàng", group_digits(self.picked.len() as u64))) {
            self.apply(&Act::Remove);
        }
    }
}

/// Nút thấp hơn nút thường, cho thanh công cụ của bảng.
pub fn small_button(ui: &mut Ui, tone: Tone, icon: &str, text: &str) -> bool {
    ui.scope(|ui| {
        ui.spacing_mut().button_padding.y = 2.0;
        ui.spacing_mut().interact_size.y = 24.0;
        kit::button(ui, tone, icon, text).clicked()
    })
    .inner
}

#[expect(clippy::cast_precision_loss, clippy::cast_possible_truncation, reason = "chỉ để hiện")]
fn fraction(live: &Live) -> f32 {
    (live.transferred as f64 / live.size.max(1) as f64) as f32
}

fn say(live: &Live) -> (String, Color32) {
    let or = |text: &str| if live.error.is_empty() { text.to_owned() } else { live.error.clone() };
    match live.state {
        #[expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "tốc độ luôn dương")]
        State::Running => (format!("{:.0}% · {}/s", fraction(live) * 100.0, format_size(live.bytes_per_second as u64)), theme::INFO),
        State::Queued => (or("Đang chờ"), theme::MUTED),
        State::Cancelled => ("Đã dừng, chạy lại sẽ chép tiếp".to_owned(), theme::WARN),
        State::Failed => (or("Lỗi"), theme::DANGER),
        State::Done => ("Xong".to_owned(), theme::OK),
        State::Skipped => ("Có sẵn, bỏ qua".to_owned(), theme::MUTED),
    }
}

#[expect(clippy::cast_precision_loss, reason = "chỉ để hiện")]
fn run(queue: &Queue, store: &Store, exists: &Mutex<OnExists>, segments: u64, ctx: JobCtx) -> Result<String> {
    queue.clear_finished();
    queue.retry(|_, live| live.state == State::Cancelled);
    if queue.count(State::Queued) == 0 {
        queue.retry_failed(); // chạy lại từ trang Tất cả việc
    }
    let options = queue::Options { exists: OnExists::Ask, segments: segments.max(1), ..queue::Options::default() };
    let failed = AtomicU64::new(0);
    let on_finished = |item: &Item| {
        let live = item.live();
        if live.state == State::Failed {
            failed.fetch_add(1, Ordering::Relaxed);
            ctx.log(format!("[!] {}: {}", item.remote, live.error));
        }
    };
    let ask = |_: &Item, _| *exists.lock().unwrap_or_else(PoisonError::into_inner);
    let hooks = Hooks { ask: &ask, on_finished: &on_finished, on_log: ctx.on_log };
    let before = queue.bytes_moved();
    let (mut model, mut files, mut moved, mut saved) = (EtaModel::default(), queue.finished_count(), before, Instant::now());
    with_ticks(
        || queue.run(&options, hooks, ctx.cancel),
        |seconds| {
            let (f, m) = (queue.finished_count(), queue.bytes_moved());
            model.add(seconds, f - files, m - moved, queue.active_workers() as f64);
            let bytes_per_second = (m - moved) as f64 / seconds;
            (files, moved) = (f, m);
            let t = queue.summary(&model).total;
            let left = t.eta.map_or_else(String::new, |e| format!(" · còn khoảng {}", kit::duration(Duration::from_secs_f64(e.max(0.0)))));
            let part = if t.bytes > 0 { t.bytes_done as f64 / t.bytes as f64 } else { t.done as f64 / t.files.max(1) as f64 };
            let detail = format!("{} / {} tệp, {} / {}{left}", group_digits(t.done as u64), group_digits(t.files as u64), format_size(t.bytes_done), format_size(t.bytes));
            (ctx.on_progress)(Progress { percent: part * 100.0, bytes_per_second, detail, done: t.bytes_done, total: t.bytes, packed_in: 0, packed_out: 0 });
            // Máy treo hay mất điện thì cũng chỉ mất vài giây cuối của danh sách.
            if saved.elapsed() >= SAVE_EVERY {
                saved = Instant::now();
                let _ = store.save(queue);
            }
        },
    );
    if let Err(e) = store.save(queue) {
        ctx.log(format!("[!] Không giữ được hàng chờ cho lần mở sau: {e}"));
    }
    ctx.cancel.check()?;
    let failed = failed.load(Ordering::Relaxed);
    if failed > 0 {
        return Err(Error::invalid(format!("{} tệp không chép được. Bấm Thử lại để chép tiếp phần thiếu.", group_digits(failed))));
    }
    let skipped = queue.count(State::Skipped);
    let skipped = if skipped > 0 { format!(", {} tệp có sẵn nên bỏ qua", group_digits(skipped as u64)) } else { String::new() };
    Ok(format!("Đã chép {} tệp, {}{skipped}", group_digits(queue.summary(&model).total.done as u64), format_size(queue.bytes_moved() - before)))
}

/// Hàng chờ của mọi máy đã kết nối. Các tab cùng máy dùng chung một hàng, để số tệp chép cùng lúc không bị nhân lên.
#[derive(Default)]
pub struct Transfers {
    all: HashMap<String, Transfer>,
    /// Giới hạn tốc độ chung của trang, cả cho tệp kéo ra Explorer.
    pub limits: Limits,
    pub exists: OnExists,
    /// Có tệp mới hoặc tệp còn lại từ lần trước: trang nên mở bảng ra.
    pub news: bool,
}

impl Transfers {
    fn of(&mut self, server: &Server, s: &Shared) -> &mut Transfer {
        self.all.entry(key(server)).or_insert_with(|| Transfer::new(server.clone(), self.limits.clone(), s.store.as_ref()))
    }

    /// Nạp hàng chờ của máy vừa kết nối. Trả về số tệp còn lại từ lần trước.
    pub fn open(&mut self, server: &Server, s: &Shared) -> usize {
        let t = self.of(server, s);
        let left = t.count(Filter::Waiting) + t.count(Filter::Failed);
        self.news |= left > 0;
        left
    }

    /// Thêm tệp vào hàng chờ của `server` rồi chạy. `scan` chạy ở luồng khác vì đọc cây thư mục có thể lâu.
    pub fn add(&mut self, server: &Server, s: &Shared, ctx: &Context, detail: String, scan: impl FnOnce(&Queue, &CancelToken) -> Result<usize> + Send + 'static) {
        self.of(server, s).add(ctx, detail, scan);
        self.news = true;
    }

    pub fn known(&mut self, server: &Server) -> Option<&mut Transfer> {
        self.all.get_mut(&key(server))
    }

    pub fn has(&self, server: &Server) -> bool {
        self.all.contains_key(&key(server))
    }

    /// Các máy vừa chép xong một lượt.
    pub fn tick(&mut self, s: &mut Shared) -> Vec<String> {
        let limit = (s.settings.ftp_limit as u64) << 20;
        self.limits.download.set(limit);
        self.limits.upload.set(limit);
        let exists = self.exists;
        self.all.iter_mut().filter_map(|(key, t)| t.tick(s, exists).then(|| key.clone())).collect()
    }
}
