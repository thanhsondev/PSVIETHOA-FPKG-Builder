//! Hàng chờ PS5 và hàng chờ ZSTD: xếp nhiều game, chạy lần lượt hoặc tối đa 4 game cùng lúc.

use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    sync::Arc,
};

use eframe::egui::{Align, Context, Frame, Id, Label, Layout, Margin, RichText, ScrollArea, Sense, Stroke, Ui, Vec2};
use studio_core::{
    Result,
    ps5::{ampr, fpkg::Kind, image},
};

use super::{
    Page, ps5,
    queue::parallel,
    summary::{Source, Summary},
    zstd,
};
use crate::{
    components::Components,
    cx::{Pick, Shared, reveal},
    jobs::{Group, Job, Lane, State},
    kit::{self, Tone, glyph},
    place::{Folder, Place},
    theme,
    work::{self, look},
};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Action {
    /// Chưa đóng thì đóng, đã đóng thì giải.
    Auto,
    Pack,
    Unpack,
}

pub struct Batch {
    group: Group,
    action: Action,
    /// Ảnh và thông tin của từng mục, theo số của việc.
    cards: HashMap<u64, Source<()>>,
    components: Components,
}

enum Click {
    Up,
    Down,
    Retry,
    Open,
    Cancel,
    Remove,
    Select,
}

fn describe(group: Group, source: &Path) -> Result<(Summary, ())> {
    match group {
        Group::Zstd => zstd::summarize(source).map(|(s, _)| (s, ())),
        _ => ps5::summarize(source, ps5::Mode::Game).map(|(s, _)| (s, ())),
    }
}

impl Batch {
    pub fn new(group: Group) -> Self {
        Self { group, action: Action::Auto, cards: HashMap::new(), components: Components::default() }
    }

    fn page(&self) -> &'static str {
        if self.group == Group::Zstd { "zstd-queue" } else { "ps5-queue" }
    }

    /// Nơi xuất của một game; `None` là phần chung của cả hàng chờ.
    fn place(&self, source: Option<&Path>) -> Place<'static> {
        Place {
            page: self.page(),
            name: "Thư mục xuất",
            near: "Cạnh từng game",
            beside: source.and_then(Path::parent).map(Path::to_owned),
            // ZSTD tự đặt tên thư mục mới theo game.
            folder: (self.group != Group::Zstd).then(|| Folder {
                label: "Tự đặt theo nguồn",
                hint: "Bật: mỗi gói nằm trong thư mục \"<nguồn>-pkg\" ở nơi đã chọn.\nTắt: mọi gói ghi thẳng vào thư mục bạn chọn.",
                name: Some(source.map_or_else(|| "<nguồn>-pkg".to_owned(), |p| format!("{}-pkg", ps5::source_name(p)))),
            }),
            need: 0,
        }
    }

    fn add(&mut self, ctx: &Context, s: &mut Shared, paths: Vec<PathBuf>) {
        let (mut added, mut wrong) = (0, Vec::new());
        for source in paths {
            let name = kit::file_name(&source);
            let image = self.group != Group::Zstd && image::detect(&source).is_some_and(|k| k != image::Kind::Folder);
            if !image && !ampr::looks_like_game(&source) {
                wrong.push(name);
                continue;
            }
            let out = PathBuf::from(self.place(Some(&source)).output(s));
            let job = if self.group == Group::Zstd { self.add_zstd(s, &source, &out, name) } else { add_ps5(s, &source, out, name) };
            let (group, mut card) = (self.group, Source::default());
            card.load(ctx, move || describe(group, &source));
            self.cards.insert(job.id, card);
            added += 1;
        }
        if added > 0 {
            s.say(format!("Đã thêm {added} game."));
        }
        if !wrong.is_empty() {
            s.fail(format!("Không phải game PS5 (thư mục có eboot.bin và sce_sys\\param.json, ảnh .exfat / .ffpfsc / .ffpkg hoặc dự án .gp5): {}", wrong.join(", ")));
        }
    }

    fn add_zstd(&self, s: &mut Shared, source: &Path, out: &Path, name: String) -> Arc<Job> {
        let pack = match self.action {
            Action::Auto => !source.join(ampr::INDEX_NAME).is_file(),
            Action::Pack => true,
            Action::Unpack => false,
        };
        let (tuning, to, game) = (s.settings.zstd.clone(), out.join(zstd::new_name(source, pack)), source.to_owned());
        s.jobs.push(Group::Zstd, if pack { zstd::PACK } else { zstd::UNPACK }, name, Lane::Disk, move |ctx| zstd::run(pack, &game, &to, &tuning, None, ctx))
    }

    fn row(&mut self, ui: &mut Ui, s: &Shared, job: &Arc<Job>, first: bool, last: bool) -> Option<Click> {
        let mut click = None;
        let live = job.live();
        let (state, message, elapsed, has_result) = (live.state, live.message.clone(), live.elapsed(), live.open.is_some());
        let progress = live.progress.clone().filter(|_| state == State::Running);
        drop(live);
        let (icon, color, word) = look(state);
        let selected = s.log_of == Some(job.id);
        let line = if state == State::Running || selected { theme::ACCENT } else { theme::LINE };
        let card = self.cards.get(&job.id).and_then(Source::get);
        let error = self.cards.get(&job.id).and_then(Source::error);
        let frame = Frame::new().fill(theme::INSET).stroke(Stroke::new(1.0, line)).corner_radius(8).inner_margin(Margin::symmetric(12, 10)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal(|ui| {
                match card {
                    Some(card) => card.icon(ui, 52.0),
                    None => {
                        ui.allocate_space(Vec2::splat(52.0));
                    }
                }
                ui.vertical(|ui| {
                    ui.spacing_mut().item_spacing.y = 3.0;
                    ui.spacing_mut().interact_size.y = 22.0;
                    ui.horizontal(|ui| {
                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                            ui.spacing_mut().item_spacing.x = 2.0;
                            for (enabled, icon, name, action) in [
                                (state != State::Running, glyph::TRASH, "Bỏ khỏi hàng chờ", Click::Remove),
                                (!state.finished(), glyph::STOP, "Dừng mục này", Click::Cancel),
                                (has_result, glyph::FOLDER, "Mở kết quả", Click::Open),
                                (state.finished() && state != State::Done, glyph::REFRESH, "Thử lại", Click::Retry),
                                (!last, glyph::DOWN, "Xuống", Click::Down),
                                (!first, glyph::UP, "Lên", Click::Up),
                            ] {
                                if kit::row_button(ui, enabled, icon, name).clicked() {
                                    click = Some(action);
                                }
                            }
                            ui.with_layout(Layout::left_to_right(Align::Center), |ui| {
                                let title = card.map_or(job.detail.as_str(), |c| c.summary.title.as_str());
                                ui.add(Label::new(RichText::new(title).font(theme::semi(14.0))).selectable(false).truncate());
                            });
                        });
                    });
                    ui.horizontal_wrapped(|ui| {
                        ui.spacing_mut().item_spacing = Vec2::new(6.0, 4.0);
                        kit::chip(ui, icon, word, color);
                        if self.group == Group::Zstd {
                            kit::chip(ui, "", &job.title, theme::WARN);
                        }
                        for name in ["Title ID", "Phiên bản", "Dung lượng", "Trên ổ"] {
                            if let Some((_, value)) = card.and_then(|c| c.summary.facts.iter().find(|f| f.0 == name)) {
                                kit::fact_chip(ui, "", value);
                            }
                        }
                    });
                });
            });
            if let Some(p) = &progress {
                #[expect(clippy::cast_possible_truncation, reason = "phần trăm")]
                kit::progress(ui, p.percent as f32 / 100.0, ui.available_width(), theme::ACCENT);
                kit::hint(ui, &format!("{:.0}%  ·  {}  ·  {}", p.percent, kit::duration(elapsed), p.detail));
            } else if state == State::Failed {
                ui.add(Label::new(RichText::new(&message).font(theme::text(12.5)).color(theme::DANGER)).wrap());
            } else if !message.is_empty() {
                kit::hint(ui, &message);
            } else if let Some(error) = error {
                ui.add(Label::new(RichText::new(error).font(theme::text(12.5)).color(theme::DANGER)).wrap());
            }
        });
        // Bấm vào khoảng trống của mục: xem nhật ký của nó ở dải dưới.
        let row = ui.interact(frame.response.rect, Id::unique(("batch_row", job.id)), Sense::click());
        if row.clicked() && click.is_none() {
            click = Some(Click::Select);
        }
        click
    }

    fn list(&mut self, ui: &mut Ui, s: &mut Shared) {
        let jobs: Vec<Arc<Job>> = s.jobs.of(self.group).cloned().collect();
        if jobs.is_empty() {
            return kit::empty(ui, glyph::LIST, "Hàng chờ trống", "Thêm hoặc thả nhiều thư mục game vào đây. Kéo thư mục cha chứa nhiều game cũng được.");
        }
        let mut clicked = None;
        for (i, job) in jobs.iter().enumerate() {
            if let Some(click) = self.row(ui, s, job, i == 0, i + 1 == jobs.len()) {
                clicked = Some((Arc::clone(job), click));
            }
        }
        let Some((job, click)) = clicked else { return };
        match click {
            Click::Up => s.jobs.shift(job.id, true),
            Click::Down => s.jobs.shift(job.id, false),
            Click::Retry => s.jobs.retry(job.id),
            Click::Cancel => job.cancel(),
            Click::Remove => {
                s.jobs.remove(job.id);
                self.cards.remove(&job.id);
            }
            Click::Open => {
                if let Some(path) = job.live().open.as_deref() {
                    reveal(path);
                }
            }
            Click::Select => s.log_of = if s.log_of == Some(job.id) { None } else { Some(job.id) },
        }
    }

    fn header(&mut self, ui: &mut Ui, s: &mut Shared) {
        let count = |state: State| s.jobs.of(self.group).filter(|j| j.state() == state).count();
        let counts = [State::Waiting, State::Running, State::Done, State::Failed].map(|state| (state, count(state)));
        ui.horizontal(|ui| {
            ui.label(RichText::new(glyph::LIST).font(theme::icons(16.0)).color(theme::ACCENT));
            kit::section(ui, "Danh sách game");
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                ui.spacing_mut().item_spacing.x = 5.0;
                for (state, n) in counts.into_iter().rev() {
                    let (icon, color, word) = look(state);
                    kit::count(ui, icon, n, color, word);
                }
            });
        });
        ui.horizontal(|ui| {
            let id = Id::unique(("batch_add", self.page()));
            if kit::button_if(ui, !s.picks.busy(id), Tone::Outline, glyph::ADD, "Thêm thư mục game…").on_hover_text("Giữ Ctrl để chọn nhiều thư mục một lượt").clicked()
            {
                s.picks.open_many(ui.ctx(), id, "Chọn các thư mục game (giữ Ctrl để chọn nhiều)", Pick::Folder, s.settings.recent.first().map_or("", String::as_str));
            }
            let picked = s.picks.take_many(id);
            if !picked.is_empty() {
                self.add(ui.ctx(), s, expand(picked));
            }
            let finished = s.jobs.of(self.group).any(|j| j.state().finished());
            if kit::button_if(ui, finished, Tone::Normal, glyph::TRASH, "Dọn mục đã xong").clicked() {
                let group = self.group;
                s.jobs.list.retain(|j| j.group != group || !j.state().finished());
            }
        });
        ui.add_space(2.0);
    }

    fn setup(&mut self, ui: &mut Ui, s: &mut Shared) {
        kit::section(ui, "Thiết lập cho cả hàng chờ");
        if self.group == Group::Zstd {
            kit::label(ui, "Việc cho cả hàng chờ");
            let width = ui.available_width();
            kit::drop_down(
                ui,
                "Việc cho cả hàng chờ",
                &mut self.action,
                &[(Action::Auto, "Tự động: chưa đóng thì đóng, đã đóng thì giải"), (Action::Pack, "Chỉ đóng ZSTD"), (Action::Unpack, "Chỉ giải ZSTD")],
                width,
            );
        }
        self.place(None).ui(ui, s);
        kit::label(ui, "Số game chạy cùng lúc");
        let width = ui.available_width();
        parallel(ui, s, width);
        kit::label(ui, "Mức nén");
        if self.group == Group::Zstd {
            zstd::tuning(ui, &mut s.settings.zstd, self.action != Action::Unpack, self.action != Action::Pack);
        } else {
            ps5::tuning(ui, s, &mut self.components, None);
            kit::check(ui, &mut s.settings.ps5.overwrite, "Ghi đè gói trùng tên");
        }
        kit::hint(ui, "Thiết lập áp cho mục thêm từ lúc này. Chạy nhiều game cùng lúc thì chúng chia nhau CPU và ổ đĩa.");
    }

    fn controls(&self, ui: &mut Ui, s: &mut Shared, output: &str) {
        let waiting = s.jobs.of(self.group).filter(|j| j.state() == State::Waiting).count();
        let running = s.jobs.of(self.group).any(|j| j.state() == State::Running);
        let started = s.jobs.is_started(self.group);
        let problem = match (waiting, started) {
            (0, _) if running => Some("Đang chạy mục cuối."),
            (0, _) => Some("Thêm game vào hàng chờ trước."),
            (_, true) => Some("Hàng chờ đang chạy."),
            _ => None,
        };
        if kit::run_row(ui, "Bắt đầu hàng chờ", problem, output) {
            s.jobs.begin(self.group);
        }
        ui.horizontal_wrapped(|ui| {
            if kit::button_if(ui, started && waiting > 0, Tone::Normal, glyph::PAUSE, "Tạm dừng").on_hover_text("Mục đang chạy chạy nốt, các mục sau đứng lại").clicked()
            {
                s.jobs.pause(self.group);
            }
            if kit::button_if(ui, running || waiting > 0, Tone::Danger, glyph::STOP, "Dừng tất cả").clicked() {
                let group = self.group;
                s.ask(
                    "Dừng cả hàng chờ?",
                    "Mục đang chạy sẽ bị huỷ và dọn tệp dở. Các mục chưa chạy cũng dừng.",
                    "Dừng tất cả",
                    true,
                    move |s| {
                        s.jobs.of(group).filter(|j| !j.state().finished()).for_each(|j| j.cancel());
                    },
                );
            }
            let failed: Vec<u64> = s.jobs.of(self.group).filter(|j| matches!(j.state(), State::Failed | State::Cancelled)).map(|j| j.id).collect();
            if kit::button_if(ui, !failed.is_empty(), Tone::Normal, glyph::REFRESH, "Thử lại mục lỗi").clicked() {
                failed.into_iter().for_each(|id| s.jobs.retry(id));
            }
        });
    }
}

fn add_ps5(s: &mut Shared, source: &Path, out: PathBuf, name: String) -> Arc<Job> {
    let (options, after) = (ps5::options(Kind::Game, source.to_owned(), out, s), ps5::After::new(&s.settings.ps5));
    s.jobs.push(Group::Ps5, ps5::TITLE, name, Lane::Disk, move |ctx| ps5::run(&options, after, ctx))
}

/// Thả thư mục cha chứa nhiều game thì lấy các game bên trong.
fn expand(paths: Vec<PathBuf>) -> Vec<PathBuf> {
    let inside = |dir: &Path| -> Vec<PathBuf> { std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).filter(|p| ampr::looks_like_game(p)).collect() };
    paths
        .into_iter()
        .flat_map(|path| {
            let mut games = if ampr::looks_like_game(&path) { Vec::new() } else { inside(&path) };
            if games.is_empty() {
                games.push(path);
            }
            games.sort();
            games
        })
        .collect()
}

impl Page for Batch {
    fn ui(&mut self, ui: &mut Ui, s: &mut Shared) {
        for card in self.cards.values_mut() {
            card.poll(ui.ctx());
        }
        let handed = std::mem::take(&mut s.batch);
        if !handed.is_empty() {
            self.add(ui.ctx(), s, expand(handed));
        }
        let output = s.output(self.page());
        let (mut left, mut right) = kit::workbench(ui);
        ScrollArea::vertical().id_salt("form").auto_shrink(false).show(&mut left, |ui| {
            kit::card(ui, |ui| {
                self.header(ui, s);
                self.list(ui, s);
            });
            kit::gap(ui);
            kit::card(ui, |ui| self.setup(ui, s));
        });

        let job = s.shown(true).filter(|j| j.group == self.group);
        work::status_card(&mut right, s, job.as_ref(), "Hàng chờ sẵn sàng", |ui, s| self.controls(ui, s, &output));
        kit::gap(&mut right);
        let height = right.available_height();
        work::log_card(&mut right, s, job.as_ref(), height);
        kit::join(ui, &left, &right);
    }

    fn fills(&self) -> bool {
        true
    }

    fn docks(&self) -> bool {
        false
    }

    fn dropped(&mut self, paths: Vec<PathBuf>, ctx: &Context, s: &mut Shared) {
        self.add(ctx, s, expand(paths));
    }
}
