//! Các mảnh giao diện dùng lại: nút, ô nhập, thẻ, thanh tiến độ.

use std::path::Path;

use eframe::egui::{
    self, Align, Align2, Color32, CursorIcon, Frame, Label, Layout, Margin, Response, RichText, Role, Sense, Stroke, TextEdit, Ui, UiBuilder, Vec2, WidgetInfo,
    text::{LayoutJob, TextFormat},
};

use crate::{
    cx::{Pick, Shared},
    theme,
};

/// Mã trong Segoe Fluent Icons / Segoe MDL2 Assets.
pub mod glyph {
    pub const OPEN: &str = "\u{E838}";
    pub const BOX: &str = "\u{E7B8}";
    pub const UPDATE: &str = "\u{E777}";
    pub const GIFT: &str = "\u{E719}";
    pub const LINK: &str = "\u{E71B}";
    pub const COMPRESS: &str = "\u{E73F}";
    pub const EXPAND: &str = "\u{E740}";
    pub const SEND: &str = "\u{E898}";
    pub const DOWNLOAD: &str = "\u{E896}";
    pub const FOLDER: &str = "\u{E8B7}";
    pub const FILE: &str = "\u{E8A5}";
    pub const GAME: &str = "\u{E7FC}";
    pub const SAVE: &str = "\u{E74E}";
    pub const LIST: &str = "\u{E8FD}";
    pub const PLAY: &str = "\u{E768}";
    pub const STOP: &str = "\u{E71A}";
    pub const CHECK: &str = "\u{E73E}";
    pub const CROSS: &str = "\u{E711}";
    pub const WARN: &str = "\u{E7BA}";
    pub const INFO: &str = "\u{E946}";
    pub const REFRESH: &str = "\u{E72C}";
    pub const UP: &str = "\u{E74A}";
    pub const TRASH: &str = "\u{E74D}";
    pub const EDIT: &str = "\u{E70F}";
    pub const ADD: &str = "\u{E710}";
    pub const COPY: &str = "\u{E8C8}";
    pub const CLOCK: &str = "\u{E823}";
    pub const CHEVRON_DOWN: &str = "\u{E70D}";
    pub const CHEVRON_RIGHT: &str = "\u{E76C}";
    pub const PLUG: &str = "\u{E839}";
    pub const SEARCH: &str = "\u{E721}";
    pub const USER: &str = "\u{E77B}";
    pub const DOWN: &str = "\u{E74B}";
    pub const PAUSE: &str = "\u{E769}";
    pub const KEY: &str = "\u{E8D7}";
    pub const MINUS: &str = "\u{E738}";
    pub const LOG: &str = "\u{E7C3}";
    pub const HELP: &str = "\u{E897}";
    pub const GLOBE: &str = "\u{E774}";
    pub const GEAR: &str = "\u{E713}";
    pub const EYE: &str = "\u{E7B3}";
    pub const DRIVE: &str = "\u{EDA2}";
    pub const NEW_FOLDER: &str = "\u{E8F4}";
    pub const CHEVRON_UP: &str = "\u{E70E}";
    pub const BOLT: &str = "\u{E945}";
    pub const TUNE: &str = "\u{E9E9}";
    pub const STAR: &str = "\u{E734}";
    pub const OUTSIDE: &str = "\u{E8A7}";
    pub const SHUFFLE: &str = "\u{E8B1}";
    pub const SELECT_ALL: &str = "\u{E8B3}";
    pub const SELECT_NONE: &str = "\u{E8E6}";
    pub const HISTORY: &str = "\u{E81C}";
    pub const PICTURE: &str = "\u{EB9F}";
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Tone {
    /// Việc chính của trang.
    Primary,
    /// Bước tiếp theo nên bấm: chọn nguồn, thêm mục.
    Outline,
    Normal,
    Danger,
}

fn colors(tone: Tone) -> (Color32, Color32, Color32) {
    match tone {
        Tone::Primary => (theme::ACCENT, theme::ACCENT_INK, theme::ACCENT),
        Tone::Outline => (Color32::from_rgb(0x0F, 0x2B, 0x1C), Color32::from_rgb(0x86, 0xEF, 0xAC), Color32::from_rgb(0x2E, 0x8A, 0x55)),
        Tone::Normal => (theme::RAISED, Color32::from_rgb(0xE2, 0xE8, 0xF0), theme::LINE_BUTTON),
        Tone::Danger => (Color32::from_rgb(0x3A, 0x18, 0x1C), Color32::from_rgb(0xFC, 0xA5, 0xA5), Color32::from_rgb(0x8A, 0x33, 0x3B)),
    }
}

/// Biểu tượng và chữ trên một dòng.
pub fn line(icon: &str, text: &str, size: f32, color: Color32) -> LayoutJob {
    let mut job = LayoutJob::default();
    if !icon.is_empty() {
        job.append(icon, 0.0, TextFormat { font_id: theme::icons(size + 1.0), color, valign: Align::Center, ..TextFormat::default() });
    }
    let gap = if icon.is_empty() || text.is_empty() { 0.0 } else { 7.0 };
    job.append(text, gap, TextFormat { font_id: theme::semi(size), color, valign: Align::Center, ..TextFormat::default() });
    job
}

fn styled<'a>(enabled: bool, tone: Tone, icon: &str, text: &str, size: f32) -> egui::Button<'a> {
    let (mut fill, mut ink, mut stroke) = colors(tone);
    // Nút xanh đặc mà khoá thì chữ đen chìm mất: nền sậm lại, chữ sáng lên.
    if tone == Tone::Primary && !enabled {
        (fill, ink, stroke) = (Color32::from_rgb(0x16, 0x5B, 0x35), Color32::from_rgb(0xD5, 0xF5, 0xE1), theme::ACCENT_LINE);
    }
    egui::Button::new(line(icon, text, size, ink)).fill(fill).stroke(Stroke::new(1.0, stroke)).corner_radius(theme::RADIUS)
}

pub fn button_if(ui: &mut Ui, enabled: bool, tone: Tone, icon: &str, text: &str) -> Response {
    let response = ui.add_enabled(enabled, styled(enabled, tone, icon, text, 13.0).min_size(Vec2::new(0.0, 32.0)));
    outline_hover(ui, &response);
    named_button(&response, enabled, text);
    response.on_hover_cursor(CursorIcon::PointingHand)
}

/// Tên của nút cho trình đọc màn hình, không kèm mã biểu tượng.
fn named_button(response: &Response, enabled: bool, name: &str) {
    let name = name.to_owned();
    response.widget_info(move || WidgetInfo::labeled(Role::Button, enabled, name.clone()));
}

pub fn button(ui: &mut Ui, tone: Tone, icon: &str, text: &str) -> Response {
    button_if(ui, true, tone, icon, text)
}

/// Nút rộng đúng `width`.
pub fn wide_button(ui: &mut Ui, tone: Tone, icon: &str, text: &str, width: f32) -> Response {
    let response = ui.add_sized(Vec2::new(width, 32.0), styled(true, tone, icon, text, 12.0));
    outline_hover(ui, &response);
    named_button(&response, true, text);
    response.on_hover_cursor(CursorIcon::PointingHand)
}

/// Nút biểu tượng nhỏ, không viền, cho từng dòng của danh sách.
pub fn row_button(ui: &mut Ui, enabled: bool, icon: &str, name: &str) -> Response {
    let sense = if enabled { Sense::click() } else { Sense::hover() };
    let (rect, response) = ui.allocate_exact_size(Vec2::splat(26.0), sense);
    let active = enabled && (response.hovered() || response.has_focus());
    if active {
        ui.painter().rect(rect, 6.0, theme::HOVER, Stroke::new(1.0, theme::LINE_BUTTON), egui::StrokeKind::Inside);
    }
    let ink = match (enabled, active) {
        (false, _) => Color32::from_rgb(0x3F, 0x4D, 0x66),
        (true, true) => theme::INK,
        (true, false) => theme::SOFT_INK,
    };
    ui.painter().text(rect.center(), Align2::CENTER_CENTER, icon, theme::icons(13.0), ink);
    named_button(&response, enabled, name);
    let response = response.on_hover_text(name);
    if enabled { response.on_hover_cursor(CursorIcon::PointingHand) } else { response }
}

/// Nút chỉ có biểu tượng; `name` là chữ gợi ý và tên cho trình đọc màn hình.
pub fn icon_button(ui: &mut Ui, enabled: bool, icon: &str, name: &str) -> Response {
    let response = ui.add_enabled(enabled, styled(enabled, Tone::Normal, icon, "", 13.0).min_size(Vec2::splat(32.0)));
    outline_hover(ui, &response);
    named_button(&response, enabled, name);
    response.on_hover_text(name).on_hover_cursor(CursorIcon::PointingHand)
}

fn outline_hover(ui: &Ui, response: &Response) {
    if response.enabled() && (response.hovered() || response.has_focus()) {
        let veil = Color32::from_white_alpha(if response.is_pointer_button_down_on() { 2 } else { 12 });
        ui.painter().rect(response.rect, theme::RADIUS, veil, Stroke::new(1.0, theme::ACCENT), egui::StrokeKind::Inside);
    }
}

/// Nút chạy lớn của trang. `problem`: vì sao chưa bấm được, hiện ngay bên dưới.
pub fn run_button(ui: &mut Ui, text: &str, problem: Option<&str>) -> bool {
    let size = Vec2::new(ui.available_width(), 42.0);
    let button = styled(problem.is_none(), Tone::Primary, glyph::PLAY, text, 14.0).min_size(size);
    let response = ui.vertical_centered_justified(|ui| ui.add_enabled(problem.is_none(), button)).inner.on_hover_cursor(CursorIcon::PointingHand);
    outline_hover(ui, &response);
    named_button(&response, problem.is_none(), text);
    let response = response.on_hover_text("F5 hoặc Ctrl+B");
    let key = ui.input_mut(|i| i.consume_key(egui::Modifiers::NONE, egui::Key::F5) || i.consume_key(egui::Modifiers::COMMAND, egui::Key::B));
    if let Some(problem) = problem {
        hint(ui, problem);
    }
    response.clicked() || key && problem.is_none()
}

pub fn card<R>(ui: &mut Ui, add: impl FnOnce(&mut Ui) -> R) -> R {
    Frame::new()
        .fill(theme::PANEL)
        .stroke(Stroke::new(1.0, theme::LINE))
        .corner_radius(theme::CARD_RADIUS)
        .inner_margin(Margin::symmetric(16, 14))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            add(ui)
        })
        .inner
}

/// Thẻ con nằm trong một thẻ.
pub fn inset<R>(ui: &mut Ui, add: impl FnOnce(&mut Ui) -> R) -> R {
    Frame::new()
        .fill(theme::INSET)
        .stroke(Stroke::new(1.0, theme::LINE_SOFT))
        .corner_radius(8)
        .inner_margin(Margin::symmetric(12, 10))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            add(ui)
        })
        .inner
}

/// Khoảng cách giữa hai thẻ xếp dọc.
pub fn gap(ui: &mut Ui) {
    ui.add_space(4.0);
}

pub fn section(ui: &mut Ui, text: &str) -> Response {
    ui.label(RichText::new(text).font(theme::semi(15.0)))
}

pub fn label(ui: &mut Ui, text: &str) {
    ui.add_space(5.0);
    ui.label(RichText::new(text).font(theme::semi(12.0)).color(theme::SOFT_INK));
}

pub fn hint(ui: &mut Ui, text: &str) {
    ui.add(Label::new(RichText::new(text).font(theme::text(12.0)).color(theme::MUTED)).wrap());
}

/// Dòng thông báo có màu theo mức độ.
pub fn note(ui: &mut Ui, icon: &str, color: Color32, text: &str) {
    let edge = Stroke::new(1.0, color.gamma_multiply(0.4));
    Frame::new().fill(color.gamma_multiply(0.12)).stroke(edge).corner_radius(8).inner_margin(Margin::symmetric(12, 9)).show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.horizontal_top(|ui| {
            ui.label(RichText::new(icon).font(theme::icons(14.0)).color(color));
            ui.add(Label::new(RichText::new(text).color(theme::INK)).wrap());
        });
    });
}

/// Khung màu có tiêu đề và nút bên trong.
pub fn callout(ui: &mut Ui, icon: &str, color: Color32, title: &str, add: impl FnOnce(&mut Ui)) {
    let edge = Stroke::new(1.0, color.gamma_multiply(0.45));
    Frame::new().fill(color.gamma_multiply(0.11)).stroke(edge).corner_radius(8).inner_margin(Margin::symmetric(12, 10)).show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.horizontal(|ui| {
            ui.label(RichText::new(icon).font(theme::icons(14.0)).color(color));
            ui.label(RichText::new(title).font(theme::semi(13.0)));
        });
        add(ui);
    });
}

/// Số đếm có biểu tượng trong viên bo tròn; bằng 0 thì mờ đi.
pub fn count(ui: &mut Ui, icon: &str, n: usize, color: Color32, word: &str) {
    let color = if n == 0 { theme::MUTED } else { color };
    tag(ui, line(icon, &n.to_string(), 11.5, color), color.gamma_multiply(0.13), color.gamma_multiply(0.45), 11.0).on_hover_text(word);
}

/// Nhãn nhỏ bấm được.
pub fn mini(ui: &mut Ui, text: &str, on: bool) -> Response {
    let (fill, ink, edge) = if on { (theme::ACCENT_SOFT, theme::OK, theme::ACCENT_LINE) } else { (theme::RAISED, theme::SOFT_INK, theme::LINE) };
    let response = ui
        .scope(|ui| {
            ui.spacing_mut().button_padding = Vec2::new(8.0, 3.0);
            ui.spacing_mut().interact_size.y = 22.0;
            ui.add(egui::Button::new(RichText::new(text).font(theme::text(11.5)).color(ink)).fill(fill).stroke(Stroke::new(1.0, edge)).corner_radius(6))
        })
        .inner;
    outline_hover(ui, &response);
    response.on_hover_cursor(CursorIcon::PointingHand)
}

fn edit<'a>(value: &'a mut String, hint: &str, width: f32) -> TextEdit<'a> {
    TextEdit::singleline(value)
        .hint_text(RichText::new(hint).color(theme::MUTED.gamma_multiply(0.75)))
        .desired_width(width)
        .font(theme::text(13.0))
        .margin(Margin::symmetric(11, 8))
        .align(Align2::LEFT_CENTER)
}

/// Ô nhập một dòng, có nhãn phía trên và là tên của ô cho trình đọc màn hình.
pub fn field(ui: &mut Ui, name: &str, hint: &str, value: &mut String) -> Response {
    label(ui, name);
    let width = ui.available_width();
    named(ui.add(edit(value, hint, width)), name, value)
}

/// Như [`bare_field`]; `hidden` thì hiện dấu chấm thay chữ.
pub fn secret_field(ui: &mut Ui, name: &str, value: &mut String, width: f32, hidden: bool) -> Response {
    let field = edit(value, "", width).password(hidden).font(theme::mono(13.0));
    let response = ui.add(field);
    let name = name.to_owned();
    let enabled = response.enabled();
    response.widget_info(move || WidgetInfo::labeled(Role::TextInput, enabled, name.clone()));
    response
}

pub fn bare_field(ui: &mut Ui, name: &str, hint: &str, value: &mut String, width: f32) -> Response {
    named(ui.add(edit(value, hint, width)), name, value)
}

/// Ô tìm: kính lúp bên trái, phím tắt bên phải.
pub fn search_field(ui: &mut Ui, name: &str, hint: &str, value: &mut String, width: f32, key: &str) -> Response {
    let margin = Margin { left: 32, right: 10, top: 8, bottom: 8 };
    let response = named(ui.add(edit(value, hint, width).margin(margin)), name, value);
    let rect = response.rect;
    let faint = Color32::from_rgb(0x7C, 0x8F, 0xAE);
    ui.painter().text(rect.left_center() + Vec2::new(16.0, 0.0), Align2::CENTER_CENTER, glyph::SEARCH, theme::icons(12.0), faint);
    if value.is_empty() && !key.is_empty() && !response.has_focus() {
        let galley = ui.painter().layout_no_wrap(key.to_owned(), theme::semi(10.0), faint);
        let size = galley.size() + Vec2::new(10.0, 5.0);
        let at = egui::Rect::from_min_size(egui::pos2(rect.right() - 7.0 - size.x, rect.center().y - size.y / 2.0), size);
        ui.painter().rect(at, 4.0, theme::PANEL, Stroke::new(1.0, theme::LINE), egui::StrokeKind::Inside);
        ui.painter().galley(at.min + Vec2::new(5.0, 2.5), galley, faint);
    }
    response
}

fn named(response: Response, name: &str, value: &str) -> Response {
    let (name, value, enabled) = (name.to_owned(), value.to_owned(), response.enabled());
    response.widget_info(move || {
        let mut info = WidgetInfo::labeled(Role::TextInput, enabled, name.clone());
        info.current_text_value = Some(value.clone());
        info
    });
    response
}

/// Ô đường dẫn kèm nút chọn. `true` khi đường dẫn vừa đổi xong (chọn, hoặc gõ rồi rời ô).
pub fn path_field(ui: &mut Ui, s: &mut Shared, name: &str, hint: &str, value: &mut String, picks: &[Pick]) -> bool {
    label(ui, name);
    let mut changed = false;
    ui.horizontal(|ui| {
        #[expect(clippy::cast_precision_loss, reason = "một hoặc hai nút")]
        let width = ui.available_width() - 120.0 * picks.len() as f32;
        let response = named(ui.add(edit(value, hint, width)), name, value);
        changed |= response.lost_focus();
        for pick in picks {
            let id = response.id.with(pick.label());
            let icon = if *pick == Pick::Folder { glyph::FOLDER } else { glyph::FILE };
            let button = styled(true, Tone::Outline, icon, pick.label(), 13.0).min_size(Vec2::new(112.0, 32.0));
            let button = ui.add_enabled(!s.picks.busy(id), button).on_hover_cursor(CursorIcon::PointingHand);
            outline_hover(ui, &button);
            named_button(&button, true, &format!("{name}: {}", pick.label()));
            if button.clicked() {
                s.picks.open(ui.ctx(), id, name, *pick, value);
            }
            if let Some(path) = s.picks.take(id) {
                *value = path.display().to_string();
                changed = true;
            }
        }
    });
    if changed {
        // Dán đường dẫn từ Explorer thường kèm dấu ngoặc kép.
        *value = value.trim().trim_matches('"').to_owned();
    }
    changed
}

/// Địa chỉ PS5, dùng chung cho mọi trang nói chuyện với máy.
/// Các máy đã kết nối được, bấm để chọn lại.
pub fn hosts(ui: &mut Ui, s: &mut Shared) {
    let mut chosen = None;
    let button = ui.add_enabled_ui(!s.settings.hosts.is_empty(), |ui| {
        ui.menu_button(RichText::new(glyph::CHEVRON_DOWN).font(theme::icons(12.0)), |ui| {
            for host in &s.settings.hosts {
                if ui.button(host).clicked() {
                    chosen = Some(host.clone());
                    ui.close();
                }
            }
        })
        .response
    });
    named_button(&button.inner, true, "Máy đã dùng");
    if let Some(host) = chosen {
        s.settings.host = host;
    }
}

pub fn host_field(ui: &mut Ui, s: &mut Shared) {
    field(ui, "IP của PS5", "192.168.1.2", &mut s.settings.host);
}

fn chevron(ui: &Ui, rect: egui::Rect, _: &egui::style::WidgetVisuals, _: bool) {
    ui.painter().text(rect.center(), Align2::CENTER_CENTER, glyph::CHEVRON_DOWN, theme::icons(10.0), theme::MUTED);
}

pub fn drop_down<T: PartialEq + Copy>(ui: &mut Ui, name: &str, value: &mut T, options: &[(T, &str)], width: f32) {
    let current = options.iter().find(|(o, _)| o == value).map_or("", |(_, text)| *text);
    let combo = ui.scope(|ui| {
        // Nhìn như ô nhập, không như nút.
        let widgets = &mut ui.visuals_mut().widgets;
        for w in [&mut widgets.inactive, &mut widgets.hovered, &mut widgets.active, &mut widgets.open] {
            w.weak_bg_fill = theme::FIELD;
        }
        widgets.inactive.bg_stroke.color = theme::LINE;
        egui::ComboBox::from_id_salt(name).width(width).selected_text(current).icon(chevron).show_ui(ui, |ui| {
            for (option, text) in options {
                ui.selectable_value(value, *option, *text);
            }
        })
    });
    let name = name.to_owned();
    let enabled = combo.inner.response.enabled();
    combo.inner.response.widget_info(move || WidgetInfo::labeled(Role::ComboBox, enabled, name.clone()));
}

/// Ô vuông có dấu tích, kèm chữ. Dài quá thì chữ xuống dòng.
pub fn check(ui: &mut Ui, value: &mut bool, text: &str) -> Response {
    const BOX: f32 = 17.0;
    let space = if text.is_empty() { 0.0 } else { 9.0 };
    let wrap = (ui.available_width() - BOX - space).max(40.0);
    let galley = ui.painter().layout(text.to_owned(), theme::text(13.0), Color32::PLACEHOLDER, wrap);
    let size = Vec2::new(BOX + space + galley.size().x, galley.size().y.max(22.0));
    let (rect, mut response) = ui.allocate_exact_size(size, Sense::click());
    if response.clicked() {
        *value = !*value;
        response.mark_changed();
    }
    let on = *value;
    let first_line = rect.top() + if galley.rows.len() > 1 { 9.0 } else { rect.height() / 2.0 };
    let square = egui::Rect::from_center_size(egui::pos2(rect.left() + BOX / 2.0, first_line), Vec2::splat(BOX));
    let active = response.hovered() || response.has_focus();
    let (fill, line) = match (on, active) {
        (true, _) => (theme::ACCENT, theme::ACCENT),
        (false, true) => (theme::FIELD, theme::ACCENT),
        (false, false) => (theme::FIELD, Color32::from_rgb(0x43, 0x57, 0x7C)),
    };
    ui.painter().rect(square, 4.0, fill, Stroke::new(1.0, line), egui::StrokeKind::Inside);
    if on {
        ui.painter().text(square.center(), Align2::CENTER_CENTER, glyph::CHECK, theme::icons(11.0), theme::ACCENT_INK);
    }
    let ink = if response.enabled() { theme::SOFT_INK } else { theme::MUTED };
    ui.painter().galley(egui::pos2(square.right() + space, rect.center().y - galley.size().y / 2.0), galley, ink);
    let name = text.to_owned();
    let enabled = response.enabled();
    response.widget_info(move || WidgetInfo::selected(Role::CheckBox, enabled, on, name.clone()));
    response.on_hover_cursor(CursorIcon::PointingHand)
}

/// Ô chọn không có chữ bên cạnh, dùng trong bảng; `name` cho trình đọc màn hình.
pub fn bare_check(ui: &mut Ui, on: bool, name: &str) -> bool {
    let mut value = on;
    let response = check(ui, &mut value, "");
    let name = name.to_owned();
    let enabled = response.enabled();
    response.widget_info(move || WidgetInfo::selected(Role::CheckBox, enabled, on, name.clone()));
    response.changed()
}

/// Chọn một trong vài mục, các mục nằm cạnh nhau.
pub fn choice<T: PartialEq + Copy>(ui: &mut Ui, value: &mut T, options: &[(T, &str)]) -> bool {
    let before = *value;
    ui.horizontal_wrapped(|ui| {
        for (option, text) in options {
            let on = *value == *option;
            let (fill, ink, stroke) = if on { (theme::ACCENT_SOFT, theme::ACCENT, theme::ACCENT) } else { (theme::RAISED, theme::SOFT_INK, Color32::from_rgb(0x33, 0x47, 0x6A)) };
            let button = egui::Button::new(line("", text, 13.0, ink))
                .fill(fill)
                .stroke(Stroke::new(1.0, stroke))
                .selected(false)
                .corner_radius(theme::RADIUS)
                .min_size(Vec2::new(0.0, 30.0));
            let response = ui.add(button).on_hover_cursor(CursorIcon::PointingHand);
            outline_hover(ui, &response);
            let text = (*text).to_owned();
            let enabled = response.enabled();
            response.widget_info(move || WidgetInfo::selected(Role::RadioButton, enabled, on, text.clone()));
            if response.clicked() {
                *value = *option;
            }
        }
    });
    *value != before
}

pub fn progress(ui: &mut Ui, fraction: f32, width: f32, color: Color32) {
    let (rect, response) = ui.allocate_exact_size(Vec2::new(width, 6.0), Sense::hover());
    let fraction = fraction.clamp(0.0, 1.0);
    response.widget_info(move || {
        let mut info = WidgetInfo::new(Role::ProgressIndicator);
        info.value = Some(f64::from(fraction) * 100.0);
        info
    });
    ui.painter().rect_filled(rect, 3.0, theme::LINE_SOFT);
    let mut done = rect;
    done.set_width(rect.width() * fraction);
    ui.painter().rect_filled(done, 3.0, color);
}

/// Khung trống khi chưa có gì, nói người dùng nên làm gì.
pub fn empty(ui: &mut Ui, icon: &str, title: &str, text: &str) {
    let (rect, _) = ui.allocate_exact_size(Vec2::new(ui.available_width(), ui.available_height().clamp(150.0, 240.0)), Sense::hover());
    ui.painter().rect(rect, 12.0, theme::INSET.gamma_multiply(0.45), Stroke::new(1.5, theme::LINE), egui::StrokeKind::Inside);
    let mut job = LayoutJob::simple(text.to_owned(), theme::text(12.0), theme::MUTED, (rect.width() - 48.0).clamp(100.0, 520.0));
    job.halign = Align::Center;
    let galley = ui.painter().layout_job(job);
    // Cả cụm biểu tượng, tên và lời dẫn nằm giữa khung.
    let top = rect.center() - Vec2::new(0.0, (74.0 + galley.size().y) / 2.0);
    ui.painter().text(top + Vec2::new(0.0, 16.0), Align2::CENTER_CENTER, icon, theme::icons(30.0), Color32::from_rgb(0x7C, 0x8F, 0xAE));
    ui.painter().text(top + Vec2::new(0.0, 54.0), Align2::CENTER_CENTER, title, theme::display(16.0), theme::INK);
    ui.painter().galley(top + Vec2::new(0.0, 74.0), galley, theme::MUTED);
}

const COLUMN_GAP: f32 = 16.0;

/// Cột bên không lấn quá nửa trang khi cửa sổ hẹp.
fn side_width(ui: &Ui, wanted: f32) -> f32 {
    wanted.min(ui.available_width() * 0.47)
}

fn columns(ui: &mut Ui, left_width: f32) -> (Ui, Ui) {
    let all = ui.available_rect_before_wrap();
    let (mut left, mut right) = (all, all);
    left.set_width(left_width);
    right.min.x = left.max.x + COLUMN_GAP;
    let child = |ui: &mut Ui, rect, id: &str| ui.new_child(UiBuilder::new().id_salt(id).max_rect(rect).layout(Layout::top_down(Align::Min)));
    (child(ui, left, "main"), child(ui, right, "side"))
}

/// Chia thành cột chính bên trái và cột bên rộng `side`. Vẽ xong phải gọi [`join`].
pub fn split(ui: &mut Ui, side: f32) -> (Ui, Ui) {
    let left = ui.available_width() - side_width(ui, side) - COLUMN_GAP;
    columns(ui, left)
}

pub fn join(ui: &mut Ui, left: &Ui, right: &Ui) {
    ui.advance_cursor_after_rect(left.min_rect().union(right.min_rect()));
}

/// Trang chạy việc: thiết lập cuộn riêng bên trái, tiến độ và nhật ký đứng yên bên phải.
pub fn workbench(ui: &mut Ui) -> (Ui, Ui) {
    let left = (ui.available_width() - COLUMN_GAP) * 0.52;
    columns(ui, left)
}

/// Như [`split`] nhưng cột phụ ở bên trái.
pub fn split_left(ui: &mut Ui, side: f32) -> (Ui, Ui) {
    let left = side_width(ui, side);
    columns(ui, left)
}

/// Viên nhãn vừa khít chữ. Tự đo và tự vẽ để không bị bẻ dòng khi xếp cạnh nhau; dài quá chỗ thì cắt bằng dấu ba chấm.
fn tag(ui: &mut Ui, mut job: LayoutJob, fill: Color32, edge: Color32, radius: f32) -> Response {
    let pad = Vec2::new(9.0, 3.5);
    job.wrap = egui::text::TextWrapping::truncate_at_width((ui.max_rect().width() - pad.x * 2.0).max(30.0));
    let name = job.text.clone();
    let galley = ui.painter().layout_job(job);
    let (rect, response) = ui.allocate_exact_size(galley.size() + pad * 2.0, Sense::hover());
    ui.painter().rect(rect, radius, fill, Stroke::new(1.0, edge), egui::StrokeKind::Inside);
    ui.painter().galley(rect.min + pad, galley, theme::INK);
    response.widget_info(move || WidgetInfo::labeled(Role::Label, true, name.clone()));
    response
}

/// Nhãn nhỏ có biểu tượng.
pub fn chip(ui: &mut Ui, icon: &str, text: &str, color: Color32) {
    tag(ui, line(icon, text, 11.5, color), color.gamma_multiply(0.14), color.gamma_multiply(0.45), 6.0);
}

/// Nhãn nhỏ gồm tên mờ và giá trị rõ.
pub fn fact_chip(ui: &mut Ui, name: &str, value: &str) {
    let mut job = LayoutJob::default();
    let format = |font_id, color| TextFormat { font_id, color, valign: Align::Center, ..TextFormat::default() };
    if !name.is_empty() {
        job.append(name, 0.0, format(theme::text(11.5), theme::MUTED));
        job.append(" ", 0.0, format(theme::text(11.5), theme::MUTED));
    }
    job.append(value, if name.is_empty() { 0.0 } else { 3.0 }, format(theme::semi(11.5), theme::SOFT_INK));
    tag(ui, job, theme::RAISED, Color32::from_rgb(0x2C, 0x3D, 0x5C), 6.0);
}

/// Tiêu đề của một bước, đánh số như các bước phải làm.
pub fn step(ui: &mut Ui, number: u8, title: &str) {
    ui.horizontal(|ui| {
        let (rect, _) = ui.allocate_exact_size(Vec2::splat(24.0), Sense::hover());
        ui.painter().rect(rect, 7.0, theme::ACCENT_SOFT, Stroke::new(1.0, theme::ACCENT_LINE), egui::StrokeKind::Inside);
        ui.painter().text(rect.center(), Align2::CENTER_CENTER, number.to_string(), theme::bold(12.0), theme::ACCENT);
        section(ui, title);
    });
    ui.add_space(2.0);
}

pub fn modal(id: &str) -> egui::Modal {
    let frame = Frame::new().fill(theme::PANEL).stroke(Stroke::new(1.0, theme::LINE)).corner_radius(14).inner_margin(Margin::same(22));
    egui::Modal::new(egui::Id::unique(id)).frame(frame)
}

/// Thẻ kết quả của một việc đã xong, chép được.
pub fn result_card(ui: &mut Ui, title: &str, job: &crate::jobs::Job) {
    let live = job.live();
    let (facts, open) = (live.facts.clone(), live.open.clone());
    drop(live);
    card(ui, |ui| {
        ui.label(line(glyph::CHECK, title, 12.0, theme::OK));
        crate::pages::summary::facts(ui, &facts);
        ui.horizontal(|ui| {
            if let Some(open) = open
                && button(ui, Tone::Outline, glyph::FOLDER, "Mở vị trí gói").clicked()
            {
                crate::cx::reveal(&open);
            }
            if button(ui, Tone::Normal, glyph::COPY, "Chép chi tiết").clicked() {
                ui.ctx().copy_text(facts.iter().map(|(k, v)| format!("{k}: {v}")).collect::<Vec<_>>().join("\n"));
            }
        });
    });
}

/// Nút chạy lớn, bên phải là nút mở thư mục kết quả.
pub fn run_row(ui: &mut Ui, text: &str, problem: Option<&str>, folder: &str) -> bool {
    let mut run = false;
    let wide = ui.available_width() > 380.0;
    if !wide {
        run = run_button(ui, text, problem);
        open_output(ui, folder);
        return run;
    }
    ui.horizontal_top(|ui| {
        let width = ui.available_width() - 180.0;
        ui.allocate_ui(Vec2::new(width, 42.0), |ui| {
            ui.vertical(|ui| run = run_button(ui, text, problem));
        });
        let path = Path::new(folder.trim());
        let ready = !path.as_os_str().is_empty() && path.is_dir();
        let button = ui.add_enabled(ready, styled(ready, Tone::Normal, glyph::OUTSIDE, "Mở thư mục kết quả", 12.5).min_size(Vec2::new(ui.available_width(), 42.0)));
        outline_hover(ui, &button);
        named_button(&button, ready, "Mở thư mục kết quả");
        if button.on_hover_cursor(CursorIcon::PointingHand).clicked() {
            crate::cx::reveal(path);
        }
    });
    run
}

/// Chữ xanh bấm được, có biểu tượng.
pub fn link(ui: &mut Ui, icon: &str, text: &str, color: Color32) -> Response {
    let mut job = line(icon, text, 12.0, color);
    job.sections.iter_mut().skip(usize::from(!icon.is_empty())).for_each(|s| s.format.font_id = theme::text(12.0));
    let response = ui.add(egui::Button::new(job).frame(false));
    if response.hovered() || response.has_focus() {
        let y = response.rect.bottom() - 2.0;
        ui.painter().hline(response.rect.x_range(), y, Stroke::new(1.0, color));
    }
    named_button(&response, true, text);
    response.on_hover_cursor(CursorIcon::PointingHand)
}

/// Mở thư mục kết quả của trang.
pub fn open_output(ui: &mut Ui, folder: &str) {
    let folder = Path::new(folder.trim());
    if button_if(ui, !folder.as_os_str().is_empty() && folder.is_dir(), Tone::Normal, glyph::FOLDER, "Mở thư mục kết quả").clicked() {
        crate::cx::reveal(folder);
    }
}

pub fn badge(ui: &mut Ui, text: &str, color: Color32) {
    chip(ui, "", text, color);
}

pub fn duration(d: std::time::Duration) -> String {
    let s = d.as_secs();
    if s >= 3600 { format!("{}:{:02}:{:02}", s / 3600, s / 60 % 60, s % 60) } else { format!("{:02}:{:02}", s / 60, s % 60) }
}

pub fn file_name(path: &Path) -> String {
    path.file_name().map_or_else(|| path.display().to_string(), |n| n.to_string_lossy().into_owned())
}
