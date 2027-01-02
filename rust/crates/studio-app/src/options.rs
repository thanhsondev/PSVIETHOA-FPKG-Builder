//! Các mảnh của trang đóng gói: thẻ mức nén, thẻ chọn, công tắc kèm giải thích, khung nâng cao.

use eframe::egui::{
    Align, Color32, CursorIcon, DragValue, Frame, Label, Layout, Margin, Rect, Response, RichText, Role, Sense, Stroke, StrokeKind, Ui, UiBuilder, Vec2, WidgetInfo, pos2,
};

use crate::{
    kit::{self, glyph},
    theme,
};

/// Nền của thẻ chọn khi chưa chọn, và viền khi rê chuột.
const CARD: Color32 = Color32::from_rgb(0x14, 0x1D, 0x2C);
const CARD_HOVER: Color32 = Color32::from_rgb(0x3E, 0x4E, 0x6A);
const RADIUS: f32 = 8.0;

fn card_look(ui: &Ui, rect: Rect, response: &Response, on: bool) {
    let (fill, line) = match (on, response.hovered() || response.has_focus()) {
        (true, _) => (theme::ACCENT_SOFT, theme::ACCENT),
        (false, true) => (CARD, CARD_HOVER),
        (false, false) => (CARD, theme::LINE),
    };
    ui.painter().rect(rect, RADIUS, fill, Stroke::new(1.0, line), StrokeKind::Inside);
}

fn as_radio(response: Response, on: bool, name: String) -> Response {
    let enabled = response.enabled();
    response.widget_info(move || WidgetInfo::selected(Role::RadioButton, enabled, on, name.clone()));
    response.on_hover_cursor(CursorIcon::PointingHand)
}

/// Thẻ nhỏ vừa khít chữ: biểu tượng bên trái, tên và dòng phụ bên phải.
pub fn choice_card(ui: &mut Ui, on: bool, icon: &str, title: &str, sub: &str) -> Response {
    const GAP: f32 = 7.0;
    let pad = Vec2::new(10.0, 6.0);
    let painter = ui.painter();
    let sign = painter.layout_no_wrap(icon.to_owned(), theme::icons(15.0), theme::SOFT_INK);
    let name = painter.layout_no_wrap(title.to_owned(), theme::semi(13.0), theme::INK);
    let more = (!sub.is_empty()).then(|| painter.layout_no_wrap(sub.to_owned(), theme::text(11.5), theme::MUTED));
    let words = name.size().x.max(more.as_ref().map_or(0.0, |m| m.size().x));
    let size = Vec2::new((pad.x * 2.0 + sign.size().x + GAP + words).max(88.0), 46.0);
    let (rect, response) = ui.allocate_exact_size(size, Sense::click());
    card_look(ui, rect, &response, on);
    let left = rect.left() + pad.x;
    ui.painter().galley(pos2(left, rect.center().y - sign.size().y / 2.0), sign.clone(), theme::SOFT_INK);
    let text = left + sign.size().x + GAP;
    let tall = name.size().y + more.as_ref().map_or(0.0, |m| m.size().y);
    let top = rect.center().y - tall / 2.0;
    let below = top + name.size().y;
    ui.painter().galley(pos2(text, top), name, theme::INK);
    if let Some(more) = more {
        ui.painter().galley(pos2(text, below), more, theme::MUTED);
    }
    as_radio(response, on, if sub.is_empty() { title.to_owned() } else { format!("{title} {sub}") })
}

/// Một mức nén dựng sẵn: giá trị, biểu tượng, tên, dòng giải thích.
pub type Preset<'a, T> = (T, &'a str, &'a str, &'a str);

/// Các mức nén thành một hàng thẻ bằng nhau; dòng giải thích tự xuống hàng trong thẻ.
pub fn presets<T: PartialEq + Copy>(ui: &mut Ui, value: &mut T, options: &[Preset<T>]) {
    const GAP: f32 = 8.0;
    let pad = Vec2::new(12.0, 9.0);
    #[expect(clippy::cast_precision_loss, reason = "vài thẻ")]
    let width = (ui.available_width() - GAP * (options.len() - 1) as f32) / options.len() as f32;
    let inner = width - pad.x * 2.0;
    let laid: Vec<_> = options
        .iter()
        .map(|(_, icon, name, about)| {
            let title = ui.painter().layout_job(kit::line(icon, name, 13.0, theme::INK));
            let about = ui.painter().layout((*about).to_owned(), theme::text(11.0), theme::MUTED, inner);
            (title, about)
        })
        .collect();
    let height = laid.iter().map(|(t, a)| t.size().y + 3.0 + a.size().y).fold(0.0, f32::max) + pad.y * 2.0;
    let (bar, _) = ui.allocate_exact_size(Vec2::new(ui.available_width(), height), Sense::hover());
    let bar_id = ui.scope_id().with("presets");
    let mut card = Rect::from_min_size(bar.min, Vec2::new(width, height));
    for (at, ((option, _, name, about), (title, more))) in options.iter().zip(laid).enumerate() {
        let on = *value == *option;
        let response = ui.interact(card, bar_id.with(at), Sense::click());
        card_look(ui, card, &response, on);
        let below = card.top() + pad.y + title.size().y + 3.0;
        ui.painter().galley(card.min + pad, title, theme::INK);
        ui.painter().galley(pos2(card.left() + pad.x, below), more, theme::MUTED);
        if as_radio(response, on, format!("{name}: {about}")).clicked() {
            *value = *option;
        }
        card = card.translate(Vec2::new(width + GAP, 0.0));
    }
}

/// Công tắc gạt; bấm vào chữ bên cạnh cũng được.
pub fn switch(ui: &mut Ui, value: &mut bool, name: &str) -> Response {
    let (rect, mut response) = ui.allocate_exact_size(Vec2::new(36.0, 20.0), Sense::click());
    if response.clicked() {
        *value = !*value;
        response.mark_changed();
    }
    let on = *value;
    let (track, line, knob) = if on {
        (theme::ACCENT, theme::ACCENT, theme::ACCENT_INK)
    } else {
        (Color32::from_rgb(0x26, 0x32, 0x4A), Color32::from_rgb(0x3A, 0x4A, 0x66), Color32::from_rgb(0xAF, 0xC0, 0xD8))
    };
    let line = if response.hovered() || response.has_focus() { theme::INFO } else { line };
    ui.painter().rect(rect, 10.0, track, Stroke::new(1.0, line), StrokeKind::Inside);
    let at = if on { rect.right() - 10.0 } else { rect.left() + 10.0 };
    ui.painter().circle_filled(pos2(at, rect.center().y), 7.0, knob);
    let name = name.to_owned();
    let enabled = response.enabled();
    response.widget_info(move || WidgetInfo::selected(Role::CheckBox, enabled, on, name.clone()));
    response.on_hover_cursor(CursorIcon::PointingHand)
}

/// Công tắc, tên, rồi đoạn giải thích bên dưới.
pub fn option(ui: &mut Ui, value: &mut bool, name: &str, about: &str) {
    ui.add_space(3.0);
    ui.horizontal_top(|ui| {
        ui.spacing_mut().item_spacing.x = 12.0;
        switch(ui, value, name);
        ui.vertical(|ui| {
            ui.spacing_mut().item_spacing.y = 2.0;
            let title = Label::new(RichText::new(name).font(theme::semi(12.5))).wrap().selectable(false).sense(Sense::click());
            if ui.add(title).clicked() {
                *value = !*value;
            }
            kit::hint(ui, about);
        });
    });
}

/// Khung xanh dương để nói thêm một điều.
pub fn info(ui: &mut Ui, text: &str) {
    let edge = Stroke::new(1.0, Color32::from_rgb(0x2B, 0x5A, 0x8A));
    Frame::new().fill(Color32::from_rgb(0x10, 0x23, 0x3A)).stroke(edge).corner_radius(8).inner_margin(Margin::symmetric(12, 10)).show(ui, |ui| {
        ui.set_width(ui.available_width());
        ui.horizontal_top(|ui| {
            ui.label(RichText::new(glyph::INFO).font(theme::icons(13.0)).color(theme::INFO));
            ui.add(Label::new(RichText::new(text).font(theme::text(12.5))).wrap());
        });
    });
}

/// Thẻ bấm để mở phần nâng cao; mở hay đóng được nhớ theo `id`.
pub fn expander(ui: &mut Ui, id: &str, title: &str, about: &str, add: impl FnOnce(&mut Ui)) {
    let id = ui.make_persistent_id(id);
    let mut open = ui.data_mut(|d| d.get_persisted::<bool>(id)).unwrap_or(false);
    let inside = ui.available_width() - 92.0;
    let about = ui.painter().layout(about.to_owned(), theme::text(12.0), theme::MUTED, inside);
    let (rect, response) = ui.allocate_exact_size(Vec2::new(ui.available_width(), 40.0 + about.size().y), Sense::click());
    let line = if response.hovered() || response.has_focus() { theme::ACCENT } else { theme::LINE_SOFT };
    ui.painter().rect(rect, RADIUS, theme::INSET, Stroke::new(1.0, line), StrokeKind::Inside);
    let middle = eframe::egui::Align2::CENTER_CENTER;
    ui.painter().text(rect.left_center() + Vec2::new(22.0, 0.0), middle, glyph::GEAR, theme::icons(16.0), theme::SOFT_INK);
    ui.painter().text(rect.left_top() + Vec2::new(44.0, 10.0), eframe::egui::Align2::LEFT_TOP, title, theme::semi(13.0), theme::INK);
    ui.painter().galley(rect.left_top() + Vec2::new(44.0, 30.0), about, theme::MUTED);
    let arrow = if open { glyph::CHEVRON_UP } else { glyph::CHEVRON_DOWN };
    ui.painter().text(rect.right_center() - Vec2::new(20.0, 0.0), middle, arrow, theme::icons(12.0), theme::MUTED);
    let title = title.to_owned();
    let enabled = response.enabled();
    response.widget_info(move || WidgetInfo::labeled(Role::Button, enabled, title.clone()));
    if response.on_hover_cursor(CursorIcon::PointingHand).clicked() {
        open = !open;
        ui.data_mut(|d| d.insert_persisted(id, open));
    }
    if open {
        add(ui);
    }
}

/// Tiêu đề nhỏ trong thẻ con.
pub fn heading(ui: &mut Ui, title: &str, about: &str) {
    ui.label(RichText::new(title).font(theme::semi(12.5)));
    if !about.is_empty() {
        kit::hint(ui, about);
    }
}

/// Giữ nút chừng này giây thì số chạy liên tục, mỗi nhịp một bước.
const HOLD: f64 = 0.4;
const BEAT: f64 = 0.06;

/// Nút trừ hoặc cộng ở đầu ô số. Trả về số bước vừa bấm; giữ thì mỗi nhịp `fast` bước.
fn step_button(ui: &Ui, rect: Rect, icon: &str, name: String, enabled: bool, fast: usize) -> usize {
    let id = ui.scope_id().with(&name);
    // Chỉ nhận bấm thì egui thôi theo dõi sau 0,8 giây giữ.
    let response = ui.interact(rect, id, if enabled { Sense::click_and_drag() } else { Sense::hover() });
    let ink = match (enabled, response.hovered() || response.has_focus()) {
        (false, _) => theme::MUTED.gamma_multiply(0.45),
        (true, false) => theme::SOFT_INK,
        (true, true) => {
            let fill = if response.is_pointer_button_down_on() { theme::ACCENT_SOFT } else { theme::HOVER };
            ui.painter().rect_filled(rect.shrink(2.0), RADIUS - 2.0, fill);
            theme::INK
        }
    };
    ui.painter().text(rect.center(), eframe::egui::Align2::CENTER_CENTER, icon, theme::icons(12.0), ink);
    let label = name.clone();
    response.widget_info(move || WidgetInfo::labeled(Role::Button, enabled, label.clone()));

    let (now, held) = (ui.input(|i| i.time), enabled && response.is_pointer_button_down_on());
    // Lúc chạy bước kế tiếp, và lần giữ này đã chạy bước nào chưa.
    let timer = ui.data(|d| d.get_temp::<(f64, bool)>(id));
    let steps = match (held, timer) {
        (true, None) => {
            ui.data_mut(|d| d.insert_temp(id, (now + HOLD, false)));
            0
        }
        (true, Some((next, _))) if now >= next => {
            ui.data_mut(|d| d.insert_temp(id, (now + BEAT, true)));
            fast
        }
        (true, Some(_)) => 0,
        (false, _) => {
            ui.data_mut(|d| d.remove::<(f64, bool)>(id));
            usize::from(response.clicked() && !timer.is_some_and(|t| t.1))
        }
    };
    if held {
        ui.ctx().request_repaint_after(std::time::Duration::from_secs_f64(BEAT / 2.0));
    }
    response.on_hover_text(name).on_hover_cursor(CursorIcon::PointingHand);
    steps
}

/// Ô số có nút trừ và cộng: bấm, giữ, gõ thẳng, hoặc kéo ngang trên con số. `true` khi số vừa đổi.
pub fn number(ui: &mut Ui, name: &str, value: &mut usize, range: std::ops::RangeInclusive<usize>) -> bool {
    const BUTTON: f32 = 34.0;
    let (low, high) = (*range.start(), *range.end());
    let before = *value;
    let (rect, _) = ui.allocate_exact_size(Vec2::new(136.0, 34.0), Sense::hover());
    ui.painter().rect(rect, RADIUS, theme::FIELD, Stroke::new(1.0, theme::LINE), StrokeKind::Inside);
    let (less, rest) = rect.split_left_right_at_x(rect.left() + BUTTON);
    let (middle, more) = rest.split_left_right_at_x(rect.right() - BUTTON);
    for x in [less.right(), more.left()] {
        ui.painter().vline(x, rect.shrink(1.0).y_range(), Stroke::new(1.0, theme::LINE));
    }
    let fast = ((high - low) / 80).max(1);
    let down = step_button(ui, less, glyph::MINUS, format!("Giảm {name}"), *value > low, fast);
    let up = step_button(ui, more, glyph::ADD, format!("Tăng {name}"), *value < high, fast);
    *value = value.saturating_add(up).saturating_sub(down).clamp(low, high);

    let mut inner = ui.new_child(UiBuilder::new().id_salt(name).max_rect(middle.shrink(1.0)).layout(Layout::centered_and_justified(eframe::egui::Direction::LeftToRight)));
    let look = inner.visuals_mut();
    for w in [&mut look.widgets.inactive, &mut look.widgets.hovered, &mut look.widgets.active] {
        w.weak_bg_fill = Color32::TRANSPARENT;
        w.bg_fill = Color32::TRANSPARENT;
        w.bg_stroke = Stroke::NONE;
    }
    look.text_edit_bg_color = Some(Color32::TRANSPARENT);
    inner.style_mut().override_font_id = Some(theme::semi(14.0));
    let response = inner.add(DragValue::new(value).range(range).speed(0.1));
    let (name, enabled) = (name.to_owned(), response.enabled());
    response.widget_info(move || WidgetInfo::labeled(Role::SpinButton, enabled, name.clone()));
    response.on_hover_text("Bấm để gõ số, hoặc kéo ngang");
    *value != before
}

/// Ô mật khẩu có nút hiện chữ.
pub fn secret(ui: &mut Ui, name: &str, value: &mut String) -> Response {
    kit::label(ui, name);
    let id = ui.make_persistent_id(name);
    let mut shown = ui.data(|d| d.get_temp::<bool>(id)).unwrap_or(false);
    ui.horizontal(|ui| {
        let response = kit::secret_field(ui, name, value, ui.available_width() - 46.0, !shown);
        if kit::icon_button(ui, true, glyph::EYE, if shown { "Ẩn passcode" } else { "Hiện passcode" }).clicked() {
            shown = !shown;
            ui.data_mut(|d| d.insert_temp(id, shown));
        }
        response
    })
    .inner
}

/// Hai cột bằng nhau, cột nào cao thì kéo theo.
pub fn pair(ui: &mut Ui, left: impl FnOnce(&mut Ui), right: impl FnOnce(&mut Ui)) {
    let all = ui.available_rect_before_wrap();
    let width = (all.width() - 16.0) / 2.0;
    let mut child = |at: f32, id: &str, add: Box<dyn FnOnce(&mut Ui) + '_>| {
        let rect = Rect::from_min_size(pos2(at, all.top()), Vec2::new(width, all.height()));
        let mut ui = ui.new_child(UiBuilder::new().id_salt(id).max_rect(rect).layout(Layout::top_down(Align::Min)));
        add(&mut ui);
        ui.min_rect()
    };
    let used = child(all.left(), "left", Box::new(left)).union(child(all.left() + width + 16.0, "right", Box::new(right)));
    ui.advance_cursor_after_rect(used);
}

#[cfg(test)]
mod tests {
    use egui_kittest::{Harness, kittest::Queryable as _};

    use super::*;

    #[test]
    fn number_steps_by_click_and_runs_while_held() {
        let mut w = Harness::builder().with_step_dt(1.0 / 60.0).with_max_steps(200).build_ui_state(
            |ui, (value, ready): &mut (usize, bool)| {
                // Phông chỉ có từ khung hình sau.
                if std::mem::replace(ready, true) {
                    number(ui, "nhân", value, 1..=32);
                } else {
                    theme::apply(ui.ctx());
                }
            },
            (8, false),
        );
        w.run_steps(2);
        w.get_by_label("Giảm nhân").click();
        w.run_steps(3);
        assert_eq!(w.state().0, 7);
        w.get_by_label("Tăng nhân").click();
        w.run_steps(3);
        assert_eq!(w.state().0, 8);

        let at = w.get_by_label("Tăng nhân").rect().center();
        w.drag_at(at);
        w.run_steps(12);
        assert_eq!(w.state().0, 8, "mới nhấn chưa chạy");
        w.run_steps(60);
        assert!((14..=26).contains(&w.state().0), "giữ 1,2 giây: {}", w.state().0);
        w.run_steps(120);
        assert_eq!(w.state().0, 32, "dừng ở mức cao nhất");
        w.drop_at(at);
        w.run_steps(3);
        assert_eq!(w.state().0, 32);
    }
}
