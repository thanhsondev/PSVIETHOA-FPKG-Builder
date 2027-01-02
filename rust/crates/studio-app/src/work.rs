//! Thẻ tiến độ và thẻ nhật ký của việc đang chạy.

use std::{sync::Arc, time::Duration};

use eframe::egui::{
    Align, Color32, CornerRadius, Frame, Id, Label, Layout, Margin, RichText, ScrollArea, Sense, Stroke, TextStyle, TextWrapMode, Ui, Vec2,
    text::{LayoutJob, TextFormat},
};
use studio_core::{job::Progress, text::format_size};

use crate::{
    badge,
    cx::{Shared, Toast, reveal},
    jobs::{Job, State},
    kit::{self, Tone, glyph},
    theme,
};

pub fn look(state: State) -> (&'static str, Color32, &'static str) {
    match state {
        State::Waiting => (glyph::CLOCK, theme::MUTED, "Đang chờ"),
        State::Running => (glyph::PLAY, theme::INFO, "Đang chạy"),
        State::Done => (glyph::CHECK, theme::OK, "Xong"),
        State::Failed => (glyph::WARN, theme::DANGER, "Lỗi"),
        State::Cancelled => (glyph::STOP, theme::WARN, "Đã huỷ"),
    }
}

/// Những gì thẻ tiến độ cần, chép ra để không giữ khoá lúc vẽ.
struct View {
    color: Color32,
    title: String,
    line: String,
    failed: bool,
    /// Đã xong: câu kết quả phải đọc được hết.
    finished: bool,
    percent: f32,
    speed: Option<String>,
    elapsed: Option<String>,
    left: Option<String>,
}

impl View {
    fn idle(title: &str, line: &str) -> Self {
        Self { color: theme::MUTED, title: title.to_owned(), line: line.to_owned(), failed: false, finished: false, percent: 0.0, speed: None, elapsed: None, left: None }
    }

    fn of(job: &Job) -> Self {
        let live = job.live();
        let (state, elapsed) = (live.state, live.elapsed());
        let progress = live.progress.as_ref().filter(|_| state == State::Running);
        let (_, color, word) = look(state);
        #[expect(clippy::cast_possible_truncation, reason = "phần trăm")]
        let percent = progress.map_or(if state == State::Done { 100.0 } else { 0.0 }, |p| p.percent as f32);
        let line = match progress {
            Some(p) if !p.detail.is_empty() => p.detail.clone(),
            _ if live.message.is_empty() => word.to_owned(),
            _ => live.message.clone(),
        };
        #[expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "tốc độ luôn dương")]
        let speed = progress.filter(|p| p.bytes_per_second > 0.0).map(|p| format!("{}/s", format_size(p.bytes_per_second as u64)));
        Self {
            color,
            title: format!("{} · {}", job.title, job.detail),
            line,
            failed: state == State::Failed,
            finished: state.finished(),
            percent,
            speed,
            elapsed: Some(kit::duration(elapsed)),
            left: progress.and_then(|p| remaining(p, elapsed)).map(kit::duration),
        }
    }

    fn metrics(&self) -> [(&'static str, &str); 3] {
        [("TỐC ĐỘ", self.speed.as_deref().unwrap_or("—")), ("ĐÃ CHẠY", self.elapsed.as_deref().unwrap_or("00:00")), ("CÒN LẠI", self.left.as_deref().unwrap_or("—"))]
    }
}

/// Tên việc và các nút của nó.
fn title(ui: &mut Ui, view: &View, job: Option<&Arc<Job>>, log_open: Option<&mut bool>) {
    ui.horizontal(|ui| {
        ui.set_min_height(28.0);
        let (rect, _) = ui.allocate_exact_size(Vec2::splat(14.0), Sense::hover());
        badge::dot(ui.painter(), rect.center(), view.color);
        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            if let Some(job) = job {
                if let Some(open) = log_open
                    && kit::button(ui, Tone::Normal, glyph::LOG, if *open { "Ẩn nhật ký" } else { "Nhật ký" }).clicked()
                {
                    *open = !*open;
                }
                let live = job.live();
                let (finished, open) = (live.state.finished(), live.open.clone());
                drop(live);
                if !finished && kit::button(ui, Tone::Danger, glyph::STOP, "Huỷ").clicked() {
                    job.cancel();
                }
                if let Some(open) = open
                    && kit::button(ui, Tone::Outline, glyph::FOLDER, "Mở").clicked()
                {
                    reveal(&open);
                }
            }
            ui.with_layout(Layout::left_to_right(Align::Center), |ui| {
                ui.add(Label::new(RichText::new(&view.title).font(theme::semi(14.5))).truncate());
            });
        });
    });
}

fn bar(ui: &mut Ui, view: &View) {
    let color = if view.failed { theme::DANGER } else { theme::ACCENT };
    kit::progress(ui, view.percent / 100.0, ui.available_width(), color);
}

fn percent(view: &View) -> RichText {
    RichText::new(format!("{:.0}%", view.percent)).font(theme::display(22.0)).color(if view.failed { theme::DANGER } else { theme::ACCENT })
}

fn detail(ui: &mut Ui, view: &View) {
    let ink = if view.failed { theme::DANGER } else { theme::SOFT_INK };
    let label = Label::new(RichText::new(&view.line).font(theme::text(12.5)).color(ink));
    ui.add(if view.finished { label.wrap() } else { label.truncate() });
}

fn metric(ui: &mut Ui, name: &str, value: &str) {
    ui.vertical(|ui| {
        ui.spacing_mut().item_spacing.y = 2.0;
        ui.label(RichText::new(name).font(theme::semi(10.5)).color(theme::MUTED));
        ui.label(RichText::new(value).font(theme::semi(14.5)));
    });
}

/// Thẻ tiến độ cho cột bên của trang: phần trăm lớn, ba số đo, rồi tới các nút của trang.
pub fn status_card(ui: &mut Ui, s: &mut Shared, job: Option<&Arc<Job>>, idle: &str, below: impl FnOnce(&mut Ui, &mut Shared)) {
    let view = job.map_or_else(|| View::idle(idle, "Chưa bắt đầu"), |j| View::of(j));
    kit::card(ui, |ui| {
        title(ui, &view, job, None);
        bar(ui, &view);
        ui.horizontal(|ui| {
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                ui.label(percent(&view));
                ui.with_layout(Layout::left_to_right(Align::Center), |ui| detail(ui, &view));
            });
        });
        ui.columns(3, |c| {
            for (ui, (name, value)) in c.iter_mut().zip(view.metrics()) {
                metric(ui, name, value);
            }
        });
        ui.add_space(4.0);
        below(ui, s);
    });
}

/// Chưa có việc nào thì chỉ cần một dòng mỏng, nhường chỗ cho trang.
pub fn idle_strip(ui: &mut Ui) {
    let view = View::idle("Sẵn sàng", "Tiến độ, tốc độ và nhật ký hiện ở đây khi có việc chạy.");
    Frame::new().fill(theme::PANEL).stroke(Stroke::new(1.0, theme::LINE)).corner_radius(theme::CARD_RADIUS).inner_margin(Margin::symmetric(16, 9)).show(ui, |ui| {
        ui.spacing_mut().interact_size.y = 20.0;
        ui.horizontal(|ui| {
            let (rect, _) = ui.allocate_exact_size(Vec2::splat(14.0), Sense::hover());
            badge::dot(ui.painter(), rect.center(), view.color);
            ui.label(RichText::new(&view.title).font(theme::semi(13.5)));
            ui.add_space(6.0);
            ui.label(RichText::new(&view.line).font(theme::text(12.0)).color(theme::MUTED));
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| ui.label(RichText::new("0%").font(theme::display(16.0)).color(theme::ACCENT)));
        });
        bar(ui, &view);
    });
}

/// Tiến độ gói trong một dòng, cho trang cần nhường chỗ cho bảng.
pub fn slim(ui: &mut Ui, job: &Arc<Job>) {
    let view = View::of(job);
    title(ui, &View { title: format!("{}  ·  {}", job.title, view.line), ..View::of(job) }, Some(job), None);
    bar(ui, &view);
}

/// Thẻ tiến độ trải ngang dưới đáy trang.
pub fn status_strip(ui: &mut Ui, job: Option<&Arc<Job>>, log_open: &mut bool) {
    let view = job.map_or_else(|| View::idle("Sẵn sàng", "Tiến độ, tốc độ và thời gian hiện ở đây khi có việc chạy."), |j| View::of(j));
    kit::card(ui, |ui| {
        ui.spacing_mut().item_spacing.y = 6.0;
        title(ui, &view, job, Some(log_open));
        bar(ui, &view);
        ui.horizontal(|ui| {
            let numbers = 420.0;
            let width = (ui.available_width() - numbers).max(120.0);
            ui.allocate_ui_with_layout(Vec2::new(width, 34.0), Layout::left_to_right(Align::Center), |ui| {
                ui.set_min_width(width);
                detail(ui, &view);
            });
            for (name, value) in view.metrics() {
                ui.allocate_ui(Vec2::new(104.0, 34.0), |ui| {
                    ui.set_min_width(104.0);
                    metric(ui, name, value);
                });
            }
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| ui.label(percent(&view)));
        });
    });
}

/// Thời gian còn lại của giai đoạn đang chạy; `None` khi chưa đủ số liệu.
fn remaining(p: &Progress, elapsed: Duration) -> Option<Duration> {
    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện")]
    let seconds = if p.bytes_per_second > 0.0 && p.total > p.done {
        (p.total - p.done) as f64 / p.bytes_per_second
    } else if p.percent >= 3.0 {
        elapsed.as_secs_f64() * (100.0 - p.percent) / p.percent
    } else {
        return None;
    };
    Duration::try_from_secs_f64(seconds).ok()
}

const LOG_BG: Color32 = Color32::from_rgb(0x0A, 0x10, 0x1C);

/// Thẻ nhật ký: đầu thẻ có số dòng, ô lọc, tự cuộn, chép, lưu. `height` tính cả đầu thẻ.
pub fn log_card(ui: &mut Ui, s: &mut Shared, job: Option<&Arc<Job>>, height: f32) {
    let height = height.max(110.0);
    Frame::new().fill(LOG_BG).stroke(Stroke::new(1.0, theme::LINE)).corner_radius(theme::CARD_RADIUS).show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing.y = 0.0;
        let top = CornerRadius { nw: 9, ne: 9, sw: 0, se: 0 };
        Frame::new().fill(theme::PANEL).corner_radius(top).inner_margin(Margin::symmetric(14, 6)).show(ui, |ui| log_head(ui, s, job));
        Frame::new().inner_margin(Margin::symmetric(14, 8)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.set_height(height - 61.0);
            match job {
                Some(job) => lines(ui, job, &s.log_filter, s.log_follow),
                None => kit::hint(ui, "Nhật ký của việc đang chạy hiện ở đây."),
            }
        });
    });
}

fn log_head(ui: &mut Ui, s: &mut Shared, job: Option<&Arc<Job>>) {
    let count = job.map_or(0, |j| j.live().log.len());
    ui.horizontal(|ui| {
        ui.label(RichText::new(glyph::LOG).font(theme::icons(14.0)).color(theme::SOFT_INK));
        ui.label(RichText::new("NHẬT KÝ").font(theme::bold(12.0)));
        kit::fact_chip(ui, "", &count.to_string());
        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
            ui.spacing_mut().item_spacing.x = 6.0;
            let id = Id::unique("log_save");
            if let Some(job) = job {
                if kit::icon_button(ui, count > 0, glyph::SAVE, "Lưu nhật ký ra tệp").clicked() {
                    s.picks.save(ui.ctx(), id, "Lưu nhật ký", &format!("nhat-ky-{}.txt", job.id));
                }
                if let Some(path) = s.picks.take(id)
                    && let Err(e) = std::fs::write(&path, job.live().log.join("\r\n"))
                {
                    s.toasts.push(Toast::bad(format!("{}: {e}", path.display())));
                }
                if kit::icon_button(ui, count > 0, glyph::COPY, "Chép nhật ký (Ctrl+L)").clicked() {
                    ui.ctx().copy_text(job.live().log.join("\n"));
                }
            }
            kit::check(ui, &mut s.log_follow, "Tự cuộn");
            let width = (ui.available_width() - 8.0).min(180.0);
            if width > 90.0 {
                kit::bare_field(ui, "Lọc nhật ký", "Lọc, ví dụ: lỗi", &mut s.log_filter, width);
            }
        });
    });
}

/// Các dòng chọn và chép được. Giờ ghi mờ hơn phần chữ.
fn lines(ui: &mut Ui, job: &Arc<Job>, filter: &str, follow: bool) {
    let live = job.live();
    if live.log.is_empty() {
        return kit::hint(ui, "Chưa có dòng nào.");
    }
    let filter = filter.trim().to_lowercase();
    let shown: Vec<&String> = live.log.iter().filter(|l| filter.is_empty() || l.to_lowercase().contains(&filter)).collect();
    let row = ui.text_style_height(&TextStyle::Monospace);
    ui.spacing_mut().item_spacing.y = 3.0;
    ScrollArea::both().id_salt(job.id).auto_shrink(false).stick_to_bottom(follow).show_rows(ui, row, shown.len(), |ui, rows| {
        ui.style_mut().wrap_mode = Some(TextWrapMode::Extend);
        for line in &shown[rows] {
            let (time, text) = line.strip_prefix('[').and_then(|l| l.split_once("] ")).unwrap_or(("", line));
            let color = if text.starts_with("[!]") || text.starts_with('!') { theme::WARN } else { Color32::from_rgb(0xD3, 0xDC, 0xE8) };
            let mut job = LayoutJob::default();
            let format = |color| TextFormat { font_id: theme::mono(12.0), color, ..TextFormat::default() };
            if !time.is_empty() {
                job.append(time, 0.0, format(Color32::from_rgb(0x64, 0x74, 0x8B)));
                job.append("  ", 0.0, format(color));
            }
            job.append(text, 0.0, format(color));
            ui.add(Label::new(job));
        }
    });
}
