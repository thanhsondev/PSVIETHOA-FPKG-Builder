//! Thanh bên: tên chương trình, ô tìm, các công cụ theo nhóm, số đo của máy.

use std::{
    sync::{Arc, Mutex, PoisonError, Weak},
    thread,
    time::Duration,
};

use eframe::egui::{
    Align, Align2, Color32, Context, CursorIcon, Frame, Key, Label, Layout, Margin, Modifiers, Panel, Rect, RichText, Role, ScrollArea, Sense, Stroke, StrokeKind, Ui, Vec2,
    WidgetInfo, pos2, vec2,
};
use studio_core::{
    sys::{self, Disk, Monitor, Sample},
    text::format_size,
};

use crate::{
    app::App,
    badge::{self, Platform},
    cx::Shared,
    jobs::Group,
    kit::{self, Tone, glyph},
    nav::{Info, PAGES, Route},
    theme,
};

const WIDTH: f32 = 248.0;
const TILE: f32 = 30.0;
const GAP: f32 = 4.0;

/// Số đo của máy, một luồng riêng cập nhật mỗi giây.
pub struct Machine {
    cpu: String,
    latest: Arc<Mutex<Option<Sample>>>,
}

impl Machine {
    pub fn watch(ctx: &Context) -> Self {
        let latest = Arc::new(Mutex::new(None));
        let (weak, ctx) = (Arc::downgrade(&latest), ctx.clone());
        // Không mở được luồng thì bảng chỉ thiếu số.
        let _ = thread::Builder::new().name("so-do-may".into()).spawn(move || measure(&weak, &ctx));
        Self { cpu: sys::cpu_name().unwrap_or_else(|| "CPU".to_owned()), latest }
    }

    fn sample(&self) -> Option<Sample> {
        self.latest.lock().unwrap_or_else(PoisonError::into_inner).clone()
    }
}

/// Chạy tới khi cửa sổ đóng.
fn measure(latest: &Weak<Mutex<Option<Sample>>>, ctx: &Context) {
    let Some(mut monitor) = Monitor::open() else { return };
    loop {
        thread::sleep(Duration::from_secs(1));
        let Some(latest) = latest.upgrade() else { return };
        let sample = monitor.sample();
        *latest.lock().unwrap_or_else(PoisonError::into_inner) = sample;
        // Cửa sổ thu nhỏ thì khỏi vẽ.
        if !ctx.input(|i| i.viewport().minimized.unwrap_or(false)) {
            ctx.request_repaint();
        }
    }
}

fn pending(s: &Shared, group: Group) -> usize {
    s.jobs.of(group).filter(|j| !j.state().finished()).count()
}

impl App {
    pub(crate) fn sidebar(&mut self, ui: &mut Ui) {
        let frame = Frame::new().fill(theme::SIDEBAR).inner_margin(Margin { left: 14, right: 12, top: 14, bottom: 12 });
        Panel::left("nav").exact_size(WIDTH).resizable(false).show_separator_line(false).frame(frame).show(ui, |ui| {
            ui.spacing_mut().item_spacing = Vec2::splat(GAP);
            self.brand(ui);
            ui.add_space(4.0);
            self.search(ui);
            Panel::bottom("nav_end").resizable(false).show_separator_line(false).frame(Frame::new().inner_margin(Margin { top: 8, ..Margin::ZERO })).show(ui, |ui| {
                ui.spacing_mut().item_spacing = Vec2::splat(6.0);
                self.tile(ui, Route::Queue.info(), ui.available_width());
                system(ui, &self.machine);
                self.foot(ui);
            });
            ScrollArea::vertical().auto_shrink(false).show(ui, |ui| self.tools(ui));
        });
    }

    fn brand(&self, ui: &mut Ui) {
        ui.horizontal(|ui| {
            if let Some(logo) = &self.logo {
                let size = logo.resolution_vec2();
                ui.image((logo.id(), vec2(60.0, 60.0 * size.y / size.x)));
            }
            ui.add_space(3.0);
            ui.vertical(|ui| {
                ui.spacing_mut().item_spacing.y = 1.0;
                ui.label(RichText::new("PSVIETHOA STUDIO").font(theme::bold(14.5)));
                ui.label(RichText::new("PS4 · PS5 · Save · FTP").font(theme::text(11.0)).color(theme::MUTED));
            });
        });
    }

    fn tools(&mut self, ui: &mut Ui) {
        ui.spacing_mut().item_spacing = Vec2::splat(GAP);
        let found: Vec<&Info> = PAGES.iter().filter(|p| p.route != Route::Queue && p.matches(&self.search)).collect();
        if found.is_empty() {
            kit::hint(ui, "Không có công cụ nào khớp.");
        }
        for group in found.chunk_by(|a, b| a.group == b.group) {
            heading(ui, group);
            let half = (ui.available_width() - GAP) / 2.0;
            for pair in group.chunks(2) {
                ui.horizontal(|ui| {
                    for page in pair {
                        let long = pair.len() == 1 && page.name.chars().count() > 14;
                        self.tile(ui, page, if long { half * 2.0 + GAP } else { half });
                    }
                });
            }
            ui.add_space(2.0);
        }
    }

    /// Ô tìm công cụ: Ctrl+K để nhảy tới, Enter mở mục đầu tiên, Esc xoá.
    fn search(&mut self, ui: &mut Ui) {
        let width = ui.available_width();
        let response = kit::search_field(ui, "Tìm công cụ", "Tìm công cụ…", &mut self.search, width, "Ctrl K");
        if ui.input_mut(|i| i.consume_key(Modifiers::COMMAND, Key::K)) {
            response.request_focus();
        }
        if response.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter)) && !self.search.trim().is_empty() {
            if let Some(page) = PAGES.iter().find(|p| p.matches(&self.search)) {
                self.open(page.route);
            }
            self.search.clear();
        } else if response.lost_focus() && ui.input(|i| i.key_pressed(Key::Escape)) {
            self.search.clear();
        }
    }

    fn tile(&mut self, ui: &mut Ui, page: &Info, width: f32) {
        let on = self.route == page.route;
        let (rect, response) = ui.allocate_exact_size(vec2(width, TILE), Sense::click());
        let response = response.on_hover_cursor(CursorIcon::PointingHand);
        let name = format!("{} · {}", page.group, page.name);
        response.widget_info(move || WidgetInfo::selected(Role::Button, true, on, name.clone()));
        let (fill, line, icon, ink) = if on {
            (theme::ACCENT_SOFT, theme::ACCENT_LINE, theme::ACCENT, Color32::WHITE)
        } else if response.hovered() || response.has_focus() {
            (Color32::from_rgb(0x1A, 0x27, 0x40), Color32::from_rgb(0x2E, 0x42, 0x66), theme::SOFT_INK, theme::INK)
        } else {
            (Color32::from_rgb(0x11, 0x1A, 0x2B), Color32::from_rgb(0x1B, 0x28, 0x40), Color32::from_rgb(0x8E, 0xA2, 0xC0), Color32::from_rgb(0xBE, 0xCB, 0xDD))
        };
        let painter = ui.painter();
        painter.rect(rect, 8.0, fill, Stroke::new(1.0, line), StrokeKind::Inside);
        if on {
            painter.rect_filled(Rect::from_center_size(pos2(rect.left() + 2.5, rect.center().y), vec2(3.0, 16.0)), 1.5, theme::ACCENT);
        }
        painter.text(rect.left_center() + vec2(16.0, 0.0), Align2::CENTER_CENTER, page.icon, theme::icons(13.5), icon);
        let active = match page.route {
            Route::Queue => self.shared.jobs.active(),
            Route::Ps5Queue => pending(&self.shared, Group::Ps5),
            Route::ZstdQueue => pending(&self.shared, Group::Zstd),
            _ => 0,
        };
        // Tên dài thì chữ nhỏ lại cho vừa, không cắt.
        let room = width - if active > 0 { 47.0 } else { 31.0 };
        let mut size = 11.75;
        let galley = loop {
            let galley = painter.layout_no_wrap(page.name.to_owned(), theme::semi(size), ink);
            if galley.size().x <= room || size <= 9.5 {
                break galley;
            }
            size -= 0.25;
        };
        painter.galley(pos2(rect.left() + 28.0, rect.center().y - galley.size().y / 2.0), galley, ink);
        if active > 0 {
            let at = rect.right_center() - vec2(11.0, 0.0);
            painter.circle_filled(at, 7.5, theme::ACCENT);
            painter.text(at, Align2::CENTER_CENTER, active.to_string(), theme::bold(10.0), theme::ACCENT_INK);
            if page.route == Route::Queue
                && let Some(percent) = self.shared.jobs.current().and_then(|j| j.live().progress.as_ref().map(|p| p.percent))
            {
                painter.text(at - vec2(14.0, 0.0), Align2::RIGHT_CENTER, format!("{percent:.0}%"), theme::semi(11.0), theme::OK);
            }
        }
        if response.clicked() {
            self.open(page.route);
        }
    }

    fn foot(&mut self, ui: &mut Ui) {
        let half = (ui.available_width() - 6.0) / 2.0;
        ui.horizontal(|ui| {
            if kit::wide_button(ui, Tone::Normal, glyph::HELP, "Hướng dẫn", half).on_hover_text("F1").clicked() {
                self.help = true;
            }
            if kit::wide_button(ui, Tone::Normal, glyph::INFO, concat!("v", env!("CARGO_PKG_VERSION")), half).on_hover_text("PSVIETHOA.COM").clicked() {
                self.help = true;
            }
        });
    }
}

/// Huy hiệu, tên nhóm và đường kẻ mảnh tới mép phải.
fn heading(ui: &mut Ui, group: &[&Info]) {
    let mut platforms: Vec<Platform> = Vec::new();
    for page in group {
        let platform = page.route.platform();
        if !platforms.contains(&platform) {
            platforms.push(platform);
        }
    }
    let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 20.0), Sense::hover());
    let mut at = badge::at_left(rect, 17.0);
    for platform in platforms {
        platform.paint(ui.painter(), at);
        at = at.translate(vec2(21.0, 0.0));
    }
    let text = ui.painter().text(pos2(at.left() + 2.0, rect.center().y), Align2::LEFT_CENTER, group[0].group, theme::bold(10.5), Color32::from_rgb(0x8D, 0x9C, 0xB4));
    ui.painter().hline(text.right() + 8.0..=rect.right(), rect.center().y, Stroke::new(1.0, theme::LINE_SOFT));
}

fn heat(degrees: f64) -> Color32 {
    match degrees {
        d if d >= 90.0 => theme::DANGER,
        d if d >= 80.0 => theme::WARN,
        _ => theme::INK,
    }
}

fn thin_bar(ui: &Ui, left: f32, right: f32, y: f32, percent: f64) {
    let rail = Rect::from_min_max(pos2(left, y), pos2(right, y + 3.0));
    ui.painter().rect_filled(rail, 1.5, theme::LINE_SOFT);
    let mut done = rail;
    #[expect(clippy::cast_possible_truncation, reason = "phần trăm")]
    done.set_width(rail.width() * (percent as f32 / 100.0).clamp(0.0, 1.0));
    let color = if percent >= 90.0 { theme::WARN } else { theme::OK };
    ui.painter().rect_filled(done, 1.5, color);
}

fn system(ui: &mut Ui, machine: &Machine) {
    let sample = machine.sample();
    let frame = Frame::new().fill(Color32::from_rgb(0x14, 0x1D, 0x2F)).stroke(Stroke::new(1.0, theme::LINE_SOFT)).corner_radius(9).inner_margin(Margin::symmetric(10, 8));
    frame.show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.spacing_mut().item_spacing.y = 5.0;
        ui.spacing_mut().interact_size.y = 14.0;
        ui.horizontal(|ui| {
            ui.label(RichText::new("HỆ THỐNG").font(theme::bold(10.5)).color(Color32::from_rgb(0x8D, 0x9C, 0xB4)));
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                ui.add(Label::new(RichText::new(&machine.cpu).font(theme::text(10.0)).color(theme::MUTED)).truncate());
            });
        });
        let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 20.0), Sense::hover());
        let middle = rect.center().x;
        let cpu = sample.as_ref().map(|s| s.cpu);
        let temperature = sample.as_ref().and_then(|s| s.cpu_temperature).map(f64::from);
        for (left, right, name, value, percent) in [
            (rect.left(), middle - 6.0, "CPU", cpu.map(|c| format!("{c:.0} %")), cpu),
            (middle + 6.0, rect.right(), "NHIỆT", temperature.map(|t| format!("{t:.0} °C")), temperature),
        ] {
            let color = if name == "CPU" { theme::INK } else { heat(percent.unwrap_or(0.0)) };
            ui.painter().text(pos2(left, rect.top()), Align2::LEFT_TOP, name, theme::semi(10.0), theme::MUTED);
            ui.painter().text(pos2(right, rect.top() - 1.0), Align2::RIGHT_TOP, value.as_deref().unwrap_or("—"), theme::bold(12.0), color);
            thin_bar(ui, left, right, rect.bottom() - 3.0, percent.unwrap_or(0.0));
        }
        for disk in sample.iter().flat_map(|s| &s.disks).take(4) {
            drive(ui, disk);
        }
    });
}

fn speed(bytes: f64) -> String {
    #[expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "luôn dương")]
    let bytes = bytes as u64;
    // Dưới 0,1 MB/s là việc vặt của Windows.
    if bytes < 100_000 { "0".to_owned() } else { format_size(bytes) }
}

fn drive(ui: &mut Ui, disk: &Disk) {
    let (rect, response) = ui.allocate_exact_size(vec2(ui.available_width(), 27.0), Sense::hover());
    response.on_hover_text(format!("{}\nĐọc {}/s, ghi {}/s, bận {:.0}%", disk.model, speed(disk.read), speed(disk.write), disk.busy));
    let painter = ui.painter();
    let active = disk.busy >= 5.0;
    let ink = if active { theme::OK } else { theme::INK };
    let letters = if disk.letters.is_empty() { format!("Ổ {}", disk.number) } else { disk.letters.clone() };
    let name = painter.text(rect.left_top(), Align2::LEFT_TOP, letters, theme::bold(11.0), ink);
    let heat = disk.temperature.map_or(theme::MUTED, |t| heat(f64::from(t) + 15.0));
    let degrees = disk.temperature.map_or_else(|| "—".to_owned(), |t| format!("{t} °C"));
    let degrees = painter.text(rect.right_top(), Align2::RIGHT_TOP, degrees, theme::bold(11.0), heat);
    let model = [disk.kind, disk.model.as_str()].into_iter().filter(|t| !t.is_empty()).collect::<Vec<_>>().join(" · ");
    let room = Rect::from_min_max(pos2(name.right() + 7.0, rect.top()), pos2(degrees.left() - 6.0, rect.bottom()));
    painter.with_clip_rect(room).text(room.left_top() + vec2(0.0, 1.0), Align2::LEFT_TOP, model, theme::text(10.0), theme::MUTED);
    let numbers = format!("{:.0}%   ↓{}  ↑{}", disk.busy, speed(disk.read), speed(disk.write));
    let numbers = painter.text(rect.right_bottom() + vec2(0.0, 1.0), Align2::RIGHT_BOTTOM, numbers, theme::text(10.0), if active { theme::OK } else { theme::MUTED });
    thin_bar(ui, rect.left(), numbers.left() - 8.0, rect.bottom() - 8.0, disk.busy);
}
