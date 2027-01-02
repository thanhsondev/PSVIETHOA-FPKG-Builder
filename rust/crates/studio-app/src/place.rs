//! Chọn nơi xuất: cạnh nguồn, một ổ đĩa, hoặc thư mục tuỳ ý; kèm chỗ trống và thư mục con tự tạo.

use std::{
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

use eframe::egui::{Align, Context, Id, Layout, RichText, Ui, Vec2};
use studio_core::{
    fsutil::{Volume, volumes},
    text::format_size,
};

use crate::{
    cx::{Pick, Shared},
    kit::{self, Tone, glyph},
    options::choice_card,
    pending::Pending,
    theme,
};

/// Thư mục Downloads của người dùng.
pub fn downloads() -> Option<PathBuf> {
    std::env::var_os("USERPROFILE").map(|home| PathBuf::from(home).join("Downloads"))
}

/// Chỗ trống thay đổi trong lúc đóng gói: hỏi lại chừng này một lần khi trang đang hiện.
const REFRESH: Duration = Duration::from_secs(5);

/// Các ổ của máy. Hỏi ở luồng khác: ổ USB đang ngủ có khi vài giây mới trả lời.
#[derive(Default)]
pub struct Drives {
    list: Vec<Volume>,
    pending: Pending<Vec<Volume>>,
    asked: Option<Instant>,
}

impl Drives {
    fn poll(&mut self, ctx: &Context) {
        if let Some(list) = self.pending.take() {
            self.list = list;
        }
        if !self.pending.busy() && self.asked.is_none_or(|t| t.elapsed() > REFRESH) {
            self.asked = Some(Instant::now());
            self.pending.start(ctx, volumes);
        }
    }

    /// Ổ chứa `path`.
    pub fn of(&self, path: &Path) -> Option<&Volume> {
        let text = path.to_string_lossy();
        self.list.iter().find(|v| text.get(..2).is_some_and(|head| head.eq_ignore_ascii_case(v.letter())))
    }
}

/// Thư mục con mà trang tự tạo trong nơi đã chọn.
pub struct Folder<'a> {
    /// Chữ của ô chọn.
    pub label: &'a str,
    pub hint: &'a str,
    /// `None` khi chưa mở nguồn nên chưa biết tên.
    pub name: Option<String>,
}

pub struct Place<'a> {
    /// Khoá để nhớ lựa chọn của trang.
    pub page: &'a str,
    pub name: &'a str,
    /// Chữ của thẻ "cạnh nguồn" và thư mục nó chỉ tới.
    pub near: &'a str,
    pub beside: Option<PathBuf>,
    pub folder: Option<Folder<'a>>,
    /// Dung lượng cần, để cảnh báo thiếu chỗ. 0: chưa biết.
    pub need: u64,
}

impl Place<'_> {
    fn automatic(&self, s: &Shared) -> bool {
        self.folder.is_some() && !s.settings.exact.contains(self.page)
    }

    /// Nơi đã chọn, chưa kể thư mục con; `None` khi chọn "cạnh nguồn" mà chưa có nguồn.
    fn root(&self, s: &Shared) -> Option<PathBuf> {
        let base = s.output(self.page);
        if base.trim().is_empty() { self.beside.clone() } else { Some(PathBuf::from(base.trim())) }
    }

    /// Thư mục xuất cuối cùng; rỗng khi chưa đủ thông tin.
    pub fn output(&self, s: &Shared) -> String {
        let Some(root) = self.root(s) else { return String::new() };
        let full = match self.folder.as_ref().filter(|_| self.automatic(s)) {
            Some(folder) => folder.name.as_ref().map(|name| root.join(name)),
            None => Some(root),
        };
        full.map(|p| p.display().to_string()).unwrap_or_default()
    }

    /// Vẽ và trả về thư mục xuất.
    pub fn ui(&self, ui: &mut Ui, s: &mut Shared) -> String {
        s.drives.poll(ui.ctx());
        self.head(ui, s);
        self.cards(ui, s);
        ui.add_space(2.0);
        self.field(ui, s);
        self.notes(ui, s);
        self.output(s)
    }

    fn head(&self, ui: &mut Ui, s: &mut Shared) {
        ui.add_space(6.0);
        ui.horizontal(|ui| {
            ui.label(RichText::new(self.name).font(theme::semi(12.0)).color(theme::SOFT_INK));
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if kit::row_button(ui, true, glyph::REFRESH, "Đọc lại danh sách ổ đĩa").clicked() {
                    s.drives.asked = None;
                }
                if let Some(folder) = &self.folder {
                    let mut on = self.automatic(s);
                    let label = folder.label;
                    let width = ui.painter().layout_no_wrap(label.to_owned(), theme::text(13.0), theme::INK).size().x + 30.0;
                    let changed = ui.allocate_ui(Vec2::new(width, 22.0), |ui| kit::check(ui, &mut on, label).on_hover_text(folder.hint).changed()).inner;
                    if changed && on {
                        s.settings.exact.remove(self.page);
                    } else if changed {
                        // Giữ nguyên nơi đang hiện để người dùng sửa tiếp từ đó.
                        let now = self.output(s);
                        s.remember_output(self.page, &now);
                        s.settings.exact.insert(self.page.to_owned());
                    }
                }
            });
        });
    }

    fn cards(&self, ui: &mut Ui, s: &mut Shared) {
        let base = s.output(self.page).trim().trim_end_matches('\\').to_owned();
        let mut picked = None;
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::splat(6.0);
            if choice_card(ui, base.is_empty(), glyph::FOLDER, self.near, "").clicked() {
                picked = Some(String::new());
            }
            for volume in &s.drives.list {
                let on = base.eq_ignore_ascii_case(volume.letter());
                let card = choice_card(ui, on, glyph::DRIVE, volume.letter(), &format!("{} trống", short(volume.free)));
                let tip = format!("{} · {} · {} / {}", volume.label, volume.format, format_size(volume.free), format_size(volume.total));
                if card.on_hover_text(tip).clicked() {
                    picked = Some(volume.root.clone());
                }
            }
        });
        if let Some(base) = picked {
            s.remember_output(self.page, &base);
            s.settings.exact.remove(self.page);
        }
    }

    fn field(&self, ui: &mut Ui, s: &mut Shared) {
        ui.horizontal(|ui| {
            let id = Id::unique(("place", self.page));
            let width = ui.available_width() - 106.0;
            let mut shown = self.output(s);
            let hint = if self.automatic(s) { "Tự đặt khi đã mở nguồn" } else { "Chọn hoặc gõ thư mục" };
            let free = !self.automatic(s);
            let edited = ui.add_enabled_ui(free, |ui| kit::bare_field(ui, self.name, hint, &mut shown, width).changed()).inner;
            if edited {
                let clean = shown.trim().trim_matches('"');
                // Xoá trắng ô thì về lại "cạnh nguồn".
                s.remember_output(self.page, clean);
            }
            if kit::button_if(ui, !s.picks.busy(id), Tone::Outline, glyph::OPEN, "Chọn…").clicked() {
                s.picks.open(ui.ctx(), id, self.name, Pick::Folder, &shown);
            }
            if let Some(path) = s.picks.take(id) {
                s.remember_output(self.page, &path.display().to_string());
            }
        });
    }

    fn notes(&self, ui: &mut Ui, s: &Shared) {
        ui.scope(|ui| {
            ui.spacing_mut().item_spacing.y = 3.0;
            ui.spacing_mut().interact_size.y = 16.0;
            if let Some(folder) = &self.folder {
                let place = if s.output(self.page).trim().is_empty() { self.near.to_lowercase() } else { format!("trong {}", s.output(self.page).trim()) };
                let plan = match (&folder.name, self.automatic(s)) {
                    (_, false) => "Ghi thẳng vào thư mục trên (không tự tạo thư mục con).".to_owned(),
                    (None, true) => format!("Mở nguồn xong sẽ tự tạo thư mục con {place}."),
                    (Some(name), true) => format!("Tự tạo thư mục \"{name}\" {place}."),
                };
                small(ui, glyph::NEW_FOLDER, theme::OK, &plan);
            }
            let Some(volume) = self.root(s).as_deref().and_then(|root| s.drives.of(root)) else { return };
            let free = format_size(volume.free);
            if self.need > volume.free {
                small(ui, glyph::WARN, theme::WARN, &format!("Ổ {} chỉ trống {free}, cần khoảng {}.", volume.letter(), format_size(self.need)));
            } else if self.need > 0 {
                small(ui, glyph::DRIVE, theme::MUTED, &format!("Ổ {} trống {free}, cần tối đa {}.", volume.letter(), format_size(self.need)));
            } else {
                small(ui, glyph::DRIVE, theme::MUTED, &format!("Dung lượng trống: {free} ({})", volume.root));
            }
            if self.need >= 4 << 30 && volume.format.starts_with("FAT") {
                small(ui, glyph::WARN, theme::DANGER, &format!("Ổ {} là {}, không chứa được tệp từ 4 GB.", volume.letter(), volume.format));
            }
        });
    }
}

/// Một số lẻ là đủ cho thẻ nhỏ.
fn short(bytes: u64) -> String {
    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện")]
    let gb = bytes as f64 / f64::from(1 << 30);
    if gb >= 1000.0 {
        format!("{:.1} TB", gb / 1024.0)
    } else if gb >= 1.0 {
        format!("{gb:.1} GB")
    } else {
        format_size(bytes)
    }
}

fn small(ui: &mut Ui, icon: &str, color: eframe::egui::Color32, text: &str) {
    ui.horizontal_top(|ui| {
        ui.label(RichText::new(icon).font(theme::icons(12.0)).color(color));
        let ink = if color == theme::OK { theme::MUTED } else { color };
        ui.add(eframe::egui::Label::new(RichText::new(text).font(theme::text(12.0)).color(ink)).wrap());
    });
}

/// "Tên game PPSA00000", bỏ ký tự Windows không cho đặt tên.
pub fn game_folder(title: &str, title_id: &str) -> String {
    const LONGEST: usize = 90;
    let plain: String = title
        .chars()
        .filter(|c| !matches!(c, '™' | '®' | '©'))
        .map(|c| if c.is_control() || matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') { ' ' } else { c })
        .collect();
    let words = plain.split_whitespace().collect::<Vec<_>>().join(" ");
    let name: String = words.chars().take(LONGEST).collect();
    let name = name.trim_end_matches(['.', ' ']);
    let known = name.to_uppercase().contains(&title_id.to_uppercase());
    match (name.is_empty(), title_id.is_empty() || known) {
        (true, _) => title_id.to_owned(),
        (false, true) => name.to_owned(),
        (false, false) => format!("{name} {title_id}"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::settings::Settings;

    #[test]
    fn game_folder_is_a_valid_windows_name() {
        assert_eq!(game_folder("Crimson Desert™: Enhanced", "PPSA25286"), "Crimson Desert Enhanced PPSA25286");
        assert_eq!(game_folder("A?/B  \t C...", "PPSA00001"), "A B C PPSA00001");
        assert_eq!(game_folder("", "PPSA00001"), "PPSA00001");
        assert_eq!(game_folder("Game PPSA00001", "ppsa00001"), "Game PPSA00001");
        assert_eq!(game_folder(&"x".repeat(200), "").len(), 90);
    }

    #[test]
    fn place_follows_the_choice() {
        let mut s = Shared::new(Settings::default());
        let place = |name: Option<&str>, beside: Option<&str>| Place {
            page: "p",
            name: "Thư mục xuất",
            near: "Cạnh gói",
            beside: beside.map(PathBuf::from),
            folder: Some(Folder { label: "", hint: "", name: name.map(str::to_owned) }),
            need: 0,
        };
        assert_eq!(place(None, None).output(&s), "");
        assert_eq!(place(Some("Game 1"), Some(r"D:\goi")).output(&s), r"D:\goi\Game 1");
        s.remember_output("p", r"E:\");
        assert_eq!(place(Some("Game 1"), Some(r"D:\goi")).output(&s), r"E:\Game 1");
        assert_eq!(place(None, None).output(&s), "");
        s.settings.exact.insert("p".into());
        assert_eq!(place(Some("Game 1"), None).output(&s), r"E:\");
    }
}
