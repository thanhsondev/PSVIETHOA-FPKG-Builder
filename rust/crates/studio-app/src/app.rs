//! Khung cửa sổ: thanh bên, tiêu đề trang, nội dung, dải việc đang chạy.

use std::{
    collections::HashMap,
    path::PathBuf,
    sync::{Arc, atomic::Ordering},
    time::Duration,
};

use crate::{
    badge,
    cx::Shared,
    kit::{self, Tone, glyph},
    nav::Route,
    pages::{self, Page},
    settings::{self, Settings},
    sidebar::Machine,
    theme, work,
};
use eframe::{
    CreationContext, Frame as Window,
    egui::{
        self, Align, Align2, CentralPanel, Color32, Context, CornerRadius, Frame, Id, Key, Label, Layout, Margin, Modifiers, Panel, Rect, RichText, ScrollArea, Sense, Stroke,
        TextureHandle, Ui, Vec2, ViewportBuilder, ViewportCommand,
    },
};

/// Cửa sổ cỡ này thì giao diện đúng cỡ thật; to hoặc nhỏ hơn thì phóng, thu theo.
const DESIGN: Vec2 = Vec2::new(1280.0, 800.0);
const LOG_HEIGHT: f32 = 176.0;

const HELP: &[(&str, &[&str])] = &[
    (
        "ĐÓNG GÓI PS5",
        &[
            "1. Chọn hoặc thả thư mục app0 của game, có eboot.bin và sce_sys\\param.json.",
            "2. Chọn thư mục xuất ở ổ còn trống nhiều. Tệp tạm nằm cùng ổ đó.",
            "3. Chọn mức nén. Mức 4 là mặc định; mức cao hơn nhỏ hơn nhưng chậm hơn nhiều.",
            "4. Bấm TẠO GÓI, hoặc Thêm vào hàng chờ để đóng nhiều game.",
            "Thư mục game chỉ được đọc, không bị sửa.",
        ],
    ),
    (
        "FTP",
        &[
            "Bấm đúp tệp .dat để xem và sửa ổ download0, bấm đúp .pkg để xem gói.",
            "Gõ tên ở ô lọc rồi bấm Enter để tìm trong mọi thư mục con.",
            "Bấm chuột phải để sửa tệp chữ, đổi tên, phân quyền, tính dung lượng, xoá.",
            "Kéo tệp qua khung bên kia để chép, hoặc kéo từ khung PS5 ra thẳng Explorer.",
        ],
    ),
    (
        "PHÍM TẮT",
        &[
            "F5 hoặc Ctrl+B: chạy việc của trang. Ở trang FTP, F5 là đọc lại.",
            "Esc: huỷ việc đang chạy.   Ctrl+L: chép nhật ký.   Ctrl+K: tìm công cụ.   F1: trang này.",
            "FTP: F2 đổi tên, F4 xem và sửa, Delete xoá, Backspace lên thư mục cha, Ctrl+T thêm tab, Ctrl+W đóng tab.",
            "Ctrl + và Ctrl -: phóng to, thu nhỏ giao diện. Ctrl 0: về mặc định.",
        ],
    ),
];

pub struct App {
    pub(crate) shared: Shared,
    pub(crate) route: Route,
    pages: HashMap<Route, Box<dyn Page>>,
    pub(crate) logo: Option<TextureHandle>,
    pub(crate) search: String,
    pub(crate) machine: Machine,
    saved: Settings,
    closing: bool,
    pub(crate) help: bool,
    /// Kiểm thử không đọc, không ghi cấu hình thật.
    persistent: bool,
}

/// # Errors
/// Máy không mở được cửa sổ đồ hoạ.
pub fn run() -> eframe::Result {
    let icon = pages::summary::decode_png(include_bytes!("../assets/logo.png")).map(|i| {
        let rgba = i.pixels().iter().flat_map(|p| p.to_srgba_unmultiplied()).collect();
        let [width, height] = i.resolution().map(|n| u32::try_from(n).unwrap_or(0));
        egui::IconData { rgba, width, height }
    });
    let mut viewport = ViewportBuilder::default().with_title("PSVIETHOA STUDIO").with_inner_size([1280.0, 820.0]).with_min_inner_size([1040.0, 660.0]).with_drag_and_drop(true);
    if let Some(icon) = icon {
        viewport = viewport.with_icon(Arc::new(icon));
    }
    let options = eframe::NativeOptions { viewport, centered: true, ..Default::default() };
    eframe::run_native("PSVIETHOA STUDIO", options, Box::new(|cc: &CreationContext| Ok(Box::new(App::new(&cc.egui_ctx, Settings::load(), true)))))
}

impl App {
    #[must_use]
    pub fn new(ctx: &Context, settings: Settings, persistent: bool) -> Self {
        theme::apply(ctx);
        let route = Route::from_key(&settings.page).unwrap_or(Route::Ps5Build);
        let mut shared = Shared::new(settings.clone());
        shared.store = persistent.then(settings::folder);
        let logo = pages::summary::decode_png(include_bytes!("../assets/logo.png")).map(|i| ctx.load_texture("logo", i, egui::TextureOptions::LINEAR));
        Self { saved: settings, shared, route, pages: HashMap::new(), logo, search: String::new(), machine: Machine::watch(ctx), closing: false, help: false, persistent }
    }

    /// Dùng cho kiểm thử: cấu hình mặc định, không đụng tới ổ đĩa.
    #[must_use]
    pub fn for_test(ctx: &Context) -> Self {
        Self::new(ctx, Settings::default(), false)
    }

    /// Dùng cho kiểm thử: trang FTP trỏ tới máy chủ giả, hàng chờ giữ ở `store`.
    pub fn set_ftp(&mut self, host: &str, port: u16, local: &str, store: PathBuf) {
        let settings = &mut self.shared.settings;
        (settings.host, settings.ftp_port, settings.ftp_local) = (host.to_owned(), port, local.to_owned());
        self.shared.store = Some(store);
    }

    /// Dùng cho kiểm thử: như tắt chương trình rồi mở lại.
    #[must_use]
    pub fn reopened(&self, ctx: &Context) -> Self {
        let mut app = Self::new(ctx, self.shared.settings.clone(), false);
        app.shared.store.clone_from(&self.shared.store);
        app
    }

    /// Đặt sẵn lựa chọn, dùng cho kiểm thử.
    pub fn set_output(&mut self, page: &str, folder: &str, parallel: usize) {
        self.shared.remember_output(page, folder);
        self.shared.settings.parallel = parallel;
    }

    /// Kết quả của mọi việc: tên, xong hay chưa, lời nhắn.
    #[must_use]
    pub fn results(&self) -> Vec<(String, bool, String)> {
        self.shared.jobs.list.iter().map(|j| (j.detail.clone(), j.state().finished(), j.live().message.clone())).collect()
    }

    pub fn open(&mut self, route: Route) {
        self.route = route;
        self.shared.settings.page = route.key();
    }

    /// Như khi người dùng thả tệp vào cửa sổ.
    pub fn drop_paths(&mut self, ctx: &Context, paths: Vec<PathBuf>) {
        let page = self.pages.entry(self.route).or_insert_with(|| pages::create(self.route));
        page.dropped(paths, ctx, &mut self.shared);
    }

    pub fn open_file(&mut self, ctx: &Context, path: PathBuf) {
        self.pages.entry(self.route).or_insert_with(|| pages::create(self.route)).open_file(path, ctx);
    }

    /// Phím tắt chung: Esc huỷ việc đang chạy, Ctrl+L chép nhật ký, F1 trợ giúp.
    fn shortcuts(&mut self, ctx: &Context) {
        if ctx.input_mut(|i| i.consume_key(Modifiers::NONE, Key::F1)) {
            self.help = !self.help;
        }
        if ctx.input_mut(|i| i.consume_key(Modifiers::COMMAND, Key::L))
            && let Some(job) = self.shared.jobs.current()
        {
            ctx.copy_text(job.live().log.join("\n"));
            self.shared.say("Đã chép nhật ký.");
        }
        let free = !ctx.egui_wants_keyboard_input() && self.shared.ask.is_none() && !self.help;
        if free
            && ctx.input(|i| i.key_pressed(Key::Escape))
            && let Some(job) = self.shared.jobs.current().filter(|j| !j.state().finished()).cloned()
        {
            self.shared
                .ask("Huỷ việc đang chạy?", format!("{} · {}\n\nTệp dở sẽ được dọn.", job.title, job.detail), "Huỷ việc", true, move |_| job.cancel());
        }
    }

    fn help(&mut self, ctx: &Context) {
        if !self.help {
            return;
        }
        let modal = kit::modal("help").show(ctx, |ui| {
            ui.set_width(560.0);
            ui.label(RichText::new("Hướng dẫn nhanh").font(theme::semi(18.0)));
            ScrollArea::vertical().max_height(440.0).show(ui, |ui| {
                for (title, lines) in HELP {
                    ui.add_space(8.0);
                    ui.label(RichText::new(*title).font(theme::semi(11.5)).color(theme::INFO));
                    for text in *lines {
                        ui.add(Label::new(*text).wrap());
                    }
                }
            });
            ui.add_space(10.0);
            kit::button(ui, Tone::Primary, "", "Đóng").clicked()
        });
        if modal.inner || modal.should_close() {
            self.help = false;
        }
    }

    /// Phóng, thu cả giao diện theo cỡ cửa sổ, nhân với mức người dùng tự chỉnh.
    fn fit(&mut self, ctx: &Context) {
        let own = &mut self.shared.settings.zoom;
        for (keys, by) in [([Key::Plus, Key::Equals], 5), ([Key::Minus, Key::Minus], -5)] {
            if keys.into_iter().any(|key| ctx.input_mut(|i| i.consume_key(Modifiers::COMMAND, key))) {
                *own = own.saturating_add_signed(by).clamp(80, 150);
            }
        }
        if ctx.input_mut(|i| i.consume_key(Modifiers::COMMAND, Key::Num0)) {
            *own = 100;
        }
        let zoom = ctx.zoom_factor();
        let native = ctx.native_pixels_per_point().unwrap_or(1.0);
        let wanted = scale(ctx.viewport_rect().size() * zoom, native) * f32::from(*own) / 100.0;
        if (wanted - zoom).abs() > 0.01 {
            ctx.set_zoom_factor(wanted);
        }
    }

    /// Vẽ một khung hình.
    pub fn show(&mut self, ui: &mut Ui) {
        let ctx = ui.ctx().clone();
        // Kiểm thử tự đặt cỡ khung, không qua cửa sổ thật.
        if self.persistent {
            self.fit(&ctx);
        }
        let ps5 = &self.shared.settings.ps5;
        self.shared.cores.store(ps5.cores, Ordering::Relaxed);
        self.shared.jobs.poll(&ctx, self.shared.settings.parallel, ps5.keep_awake);
        if self.shared.jobs.active() > 0 {
            // Đồng hồ thời gian chạy phải nhích cả khi việc không báo tiến độ.
            ctx.request_repaint_after(Duration::from_millis(500));
        }
        self.shortcuts(&ctx);
        self.sidebar(ui);
        self.dock(ui);
        CentralPanel::default().frame(Frame::new().fill(theme::BG).inner_margin(Margin { left: 22, right: 20, top: 18, bottom: 12 })).show(ui, |ui| self.content(ui));
        self.overlays(&ctx);
        self.help(&ctx);
        let dropped: Vec<PathBuf> = ctx.input(|i| i.raw.dropped_files.iter().map(|f| f.path().to_owned()).collect());
        if !dropped.is_empty() {
            self.drop_paths(&ctx, dropped);
        }
        if let Some(route) = self.shared.goto.take() {
            self.open(route);
        }
        self.on_close(&ctx);
        if self.persistent && self.saved != self.shared.settings && !ctx.egui_wants_keyboard_input() {
            self.saved = self.shared.settings.clone();
            self.saved.save();
        }
    }

    fn content(&mut self, ui: &mut Ui) {
        self.header(ui);
        let page = self.pages.entry(self.route).or_insert_with(|| pages::create(self.route));
        if page.fills() {
            page.ui(ui, &mut self.shared);
        } else {
            ScrollArea::vertical().id_salt(self.route).auto_shrink(false).show(ui, |ui| page.ui(ui, &mut self.shared));
        }
    }

    /// Huy hiệu, số trang, tên trang; góc phải là nhãn của trang hoặc số việc đang chạy.
    fn header(&self, ui: &mut Ui) {
        let info = self.route.info();
        let platform = self.route.platform();
        let area = ui.available_rect_before_wrap();
        ui.horizontal(|ui| {
            let (rect, _) = ui.allocate_exact_size(Vec2::splat(24.0), Sense::hover());
            platform.paint(ui.painter(), rect);
            let text = format!("{}  ·  {:02}", info.group, self.route.number());
            ui.label(RichText::new(text).font(theme::bold(11.5)).color(platform.ink()));
        });
        ui.add_space(-7.0);
        ui.label(RichText::new(info.title).font(theme::display(26.0)));
        ui.add_space(-6.0);
        ui.add(Label::new(RichText::new(info.about).font(theme::text(12.5)).color(theme::MUTED)).wrap());
        ui.add_space(6.0);
        let active = self.shared.jobs.active();
        let running = format!("ĐANG CHẠY · {active} VIỆC");
        pill(ui, area, if active > 0 { &running } else { self.route.tag() });
    }

    /// Dưới đáy các trang không có cột tiến độ riêng: thẻ tiến độ, rồi thẻ nhật ký.
    fn dock(&mut self, ui: &mut Ui) {
        let page = self.pages.entry(self.route).or_insert_with(|| pages::create(self.route));
        if !page.docks() {
            return;
        }
        let tall = ui.available_height() > 900.0 && !page.fills();
        let job = self.shared.shown(false);
        let frame = Frame::new().fill(theme::BG).inner_margin(Margin { left: 22, right: 20, top: 4, bottom: 12 });
        // Hai tên khác nhau để khung không giữ chiều cao cũ khi đổi giữa mỏng và dày.
        Panel::bottom(if job.is_none() { "dock_idle" } else { "dock" }).resizable(false).show_separator_line(false).frame(frame).show(ui, |ui| {
            if job.is_none() && !tall {
                return work::idle_strip(ui);
            }
            let mut open = self.shared.settings.log_open;
            work::status_strip(ui, job.as_ref(), &mut open);
            self.shared.settings.log_open = open;
            if open {
                work::log_card(ui, &mut self.shared, job.as_ref(), LOG_HEIGHT);
            }
        });
    }

    fn overlays(&mut self, ctx: &Context) {
        if let Some(ask) = self.shared.ask.take() {
            let mut answer = None;
            let modal = kit::modal("ask").show(ctx, |ui| {
                ui.set_width(440.0);
                ui.label(RichText::new(&ask.title).font(theme::semi(17.0)));
                ui.add_space(4.0);
                ScrollArea::vertical().max_height(300.0).show(ui, |ui| ui.add(Label::new(&ask.body).wrap()));
                ui.add_space(12.0);
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                    if kit::button(ui, if ask.danger { Tone::Danger } else { Tone::Primary }, "", &ask.yes).clicked() {
                        answer = Some(true);
                    }
                    if kit::button(ui, Tone::Normal, "", "Không").clicked() {
                        answer = Some(false);
                    }
                });
            });
            match answer {
                Some(true) => (ask.run)(&mut self.shared),
                Some(false) => {}
                None if modal.should_close() => {}
                None => self.shared.ask = Some(ask),
            }
        }
        if let Some(next) = self.shared.expire_toasts() {
            ctx.request_repaint_after(next);
        }
        egui::Area::new(Id::unique("toasts")).anchor(Align2::RIGHT_TOP, Vec2::new(-20.0, 54.0)).order(egui::Order::Foreground).interactable(false).show(ctx, |ui| {
            for toast in &self.shared.toasts {
                let (icon, color) = if toast.bad { (glyph::WARN, theme::DANGER) } else { (glyph::INFO, theme::INFO) };
                Frame::new().fill(theme::RAISED).stroke(Stroke::new(1.0, color)).corner_radius(CornerRadius::same(10)).inner_margin(Margin::symmetric(14, 11)).show(ui, |ui| {
                    ui.set_max_width(400.0);
                    ui.horizontal_top(|ui| {
                        ui.label(RichText::new(icon).font(theme::icons(15.0)).color(color));
                        ui.add(Label::new(&toast.text).wrap());
                    });
                });
            }
        });
        if ctx.input(|i| !i.raw.hovered_files.is_empty()) {
            let screen = ctx.content_rect();
            let painter = ctx.layer_painter(egui::LayerId::new(egui::Order::Foreground, Id::unique("drop")));
            painter.rect_filled(screen, 0.0, Color32::from_black_alpha(150));
            painter.text(screen.center(), Align2::CENTER_CENTER, "Thả vào đây", theme::semi(26.0), theme::OK);
        }
    }

    /// Đang có việc thì hỏi trước khi đóng, rồi huỷ việc để không để lại tệp dở.
    fn on_close(&mut self, ctx: &Context) {
        if self.closing {
            if self.shared.jobs.active() == 0 {
                ctx.send_viewport_cmd(ViewportCommand::Close);
            }
            return;
        }
        let active = self.shared.jobs.active();
        let closing = ctx.input(|i| i.viewport().close_requested());
        if closing && active == 0 && self.pages.values().any(|p| p.unsaved()) {
            ctx.send_viewport_cmd(ViewportCommand::CancelClose);
            self.shared.ask("Đóng chương trình?", "Tệp đang sửa còn phần chưa lưu lên PS5.", "Bỏ và đóng", true, |s| s.quit = true);
        } else if closing && active > 0 {
            ctx.send_viewport_cmd(ViewportCommand::CancelClose);
            self.shared.ask(
                "Đóng chương trình?",
                format!("Còn {active} việc chưa xong. Đóng bây giờ sẽ huỷ các việc đó và dọn tệp dở."),
                "Huỷ việc và đóng",
                true,
                |s| {
                    s.jobs.cancel_all();
                    s.quit = true;
                },
            );
        }
        self.closing = self.shared.quit;
    }
}

/// Mức phóng cho cửa sổ cỡ `window`, màn hình đang phóng `native` lần (Windows 125% là 1.25). Nhảy từng 5% để không vẽ lại chữ liên tục khi kéo mép cửa sổ.
fn scale(window: Vec2, native: f32) -> f32 {
    let fit = (window.x / DESIGN.x).min(window.y / DESIGN.y);
    ((fit * 20.0 + 0.01).floor() / 20.0).clamp((0.9 / native).min(0.9), 1.4)
}

/// Nhãn bo tròn ở góc trên bên phải của `area`.
fn pill(ui: &Ui, area: Rect, text: &str) {
    let galley = ui.painter().layout_no_wrap(text.to_owned(), theme::bold(11.0), theme::OK);
    let size = galley.size() + Vec2::new(40.0, 13.0);
    let rect = Rect::from_min_size(area.right_top() - Vec2::new(size.x, 0.0), size);
    ui.painter().rect(rect, size.y / 2.0, theme::ACCENT_SOFT, Stroke::new(1.0, theme::ACCENT_LINE), egui::StrokeKind::Inside);
    badge::dot(ui.painter(), rect.left_center() + Vec2::new(17.0, 0.0), theme::ACCENT);
    ui.painter().galley(rect.min + Vec2::new(28.0, 6.5), galley, theme::OK);
}

impl eframe::App for App {
    fn ui(&mut self, ui: &mut Ui, _: &mut Window) {
        self.show(ui);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn interface_follows_the_window() {
        let at = |x, y| (scale(Vec2::new(x, y), 1.0) * 100.0).round();
        assert_eq!(at(1280.0, 800.0), 100.0);
        assert_eq!(at(1366.0, 768.0), 95.0);
        assert_eq!(at(1040.0, 660.0), 90.0);
        assert_eq!(at(1920.0, 1040.0), 130.0);
        assert_eq!(at(3840.0, 2100.0), 140.0);
        // Màn hình phóng 125%: chữ vốn đã to, được thu nhỏ hơn nữa để đủ chỗ.
        assert_eq!((scale(Vec2::new(832.0, 500.0), 1.25) * 100.0).round(), 72.0);
    }
}
