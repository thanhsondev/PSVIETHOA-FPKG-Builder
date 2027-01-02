//! Bảng tệp có lọc và chọn nhiều, dùng cho nội dung gói và nội dung bản ZSTD.

use std::{collections::HashMap, ops::Range};

use eframe::egui::{Align, Color32, Label, Layout, RichText, Sense, Ui};
use egui_extras::{Column, TableBuilder};
use studio_core::text::{format_size, group_digits};

use crate::{
    kit::{self, glyph},
    theme,
};

const FOLDER: Color32 = Color32::from_rgb(0xF2, 0xC2, 0x4B);
const FILE: Color32 = Color32::from_rgb(0x8F, 0xA3, 0xBF);

pub struct FileRow {
    pub path: String,
    pub size: u64,
    pub dir: bool,
    /// Ghi chú nhỏ bên phải tên, ví dụ nơi chứa tệp.
    pub detail: &'static str,
}

/// Các dòng phải xếp theo đường dẫn.
#[derive(Default)]
pub struct FileTable {
    rows: Vec<FileRow>,
    filter: String,
    /// Kết quả lọc hiện tại, là chỉ số trong `rows`.
    shown: Vec<usize>,
    /// Song song với `rows`; thư mục không bao giờ được đánh dấu.
    picked: Vec<bool>,
    count: usize,
    bytes: u64,
    last: Option<usize>,
    /// Bấm vào một dòng là xem tệp đó; tích vào ô vuông mới là chọn.
    preview: bool,
    focus: Option<usize>,
}

impl FileTable {
    pub fn for_preview() -> Self {
        Self { preview: true, ..Self::default() }
    }

    pub fn set(&mut self, rows: Vec<FileRow>) {
        *self = Self { picked: vec![false; rows.len()], rows, preview: self.preview, ..Self::default() };
        self.refilter();
    }

    pub fn is_empty(&self) -> bool {
        self.rows.is_empty()
    }

    fn refilter(&mut self) {
        let needle = self.filter.trim().to_lowercase();
        self.shown = (0..self.rows.len()).filter(|i| needle.is_empty() || self.rows[*i].path.to_lowercase().contains(&needle)).collect();
        self.last = None;
    }

    fn mark(&mut self, row: usize, on: bool) {
        let file = &self.rows[row];
        if file.dir || self.picked[row] == on {
            return;
        }
        self.picked[row] = on;
        if on {
            (self.count, self.bytes) = (self.count + 1, self.bytes + file.size);
        } else {
            (self.count, self.bytes) = (self.count - 1, self.bytes - file.size);
        }
    }

    /// Mọi dòng nằm trong thư mục ở dòng `row`.
    fn inside(&self, row: usize) -> Range<usize> {
        let prefix = format!("{}/", self.rows[row].path);
        let start = self.rows.partition_point(|r| r.path.as_str() < prefix.as_str());
        let len = self.rows[start..].partition_point(|r| r.path.starts_with(&prefix));
        start..start + len
    }

    fn is_on(&self, row: usize) -> bool {
        if !self.rows[row].dir {
            return self.picked[row];
        }
        let inside = self.inside(row);
        let mut files = inside.filter(|i| !self.rows[*i].dir).peekable();
        files.peek().is_some() && files.all(|i| self.picked[i])
    }

    fn toggle(&mut self, row: usize) {
        let on = !self.is_on(row);
        if self.rows[row].dir {
            self.inside(row).for_each(|i| self.mark(i, on));
        } else {
            self.mark(row, on);
        }
    }

    /// Đường dẫn và cỡ của các tệp đang chọn.
    pub fn picked(&self) -> HashMap<&str, u64> {
        self.rows.iter().zip(&self.picked).filter(|(_, on)| **on).map(|(r, _)| (r.path.as_str(), r.size)).collect()
    }

    pub fn picked_bytes(&self) -> u64 {
        self.bytes
    }

    /// Dòng tóm tắt phần đang chọn, `None` khi chưa chọn gì.
    pub fn picked_text(&self) -> Option<String> {
        (self.count > 0).then(|| format!("{} tệp đã chọn ({})", group_digits(self.count as u64), format_size(self.bytes)))
    }

    /// "Đã chọn 2 / 40 tệp (đang hiển thị 40) · 1 MB".
    pub fn summary(&self) -> String {
        let files = |rows: &mut dyn Iterator<Item = usize>| group_digits(rows.filter(|i| !self.rows[*i].dir).count() as u64);
        let (all, shown) = (files(&mut (0..self.rows.len())), files(&mut self.shown.iter().copied()));
        format!("Đã chọn {} / {all} tệp (đang hiển thị {shown}) · {}", group_digits(self.count as u64), format_size(self.bytes))
    }

    /// Tệp đang xem.
    pub fn focus(&self) -> Option<(&str, u64)> {
        self.focus.map(|i| (self.rows[i].path.as_str(), self.rows[i].size))
    }

    pub fn toolbar(&mut self, ui: &mut Ui) {
        ui.horizontal(|ui| {
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                ui.spacing_mut().item_spacing.x = 12.0;
                let any = !self.shown.is_empty();
                if ui.add_enabled_ui(any, |ui| kit::link(ui, glyph::SHUFFLE, "Đảo chọn", theme::SOFT_INK)).inner.clicked() {
                    for at in 0..self.shown.len() {
                        let row = self.shown[at];
                        self.mark(row, !self.picked[row]);
                    }
                }
                if ui.add_enabled_ui(self.count > 0, |ui| kit::link(ui, glyph::SELECT_NONE, "Bỏ chọn", theme::SOFT_INK)).inner.clicked() {
                    self.picked.fill(false);
                    (self.count, self.bytes) = (0, 0);
                }
                let every = ui.add_enabled_ui(any, |ui| kit::link(ui, glyph::SELECT_ALL, "Chọn tất cả", theme::SOFT_INK)).inner;
                if every.on_hover_text("Chọn mọi tệp đang hiện trong danh sách").clicked() {
                    for at in 0..self.shown.len() {
                        self.mark(self.shown[at], true);
                    }
                }
                let width = ui.available_width();
                if kit::bare_field(ui, "Lọc tệp", "Lọc theo tên hoặc đường dẫn…", &mut self.filter, width).changed() {
                    self.refilter();
                }
            });
        });
    }

    /// Trả về tệp vừa được bấm đúp.
    pub fn ui(&mut self, ui: &mut Ui, height: f32) -> Option<String> {
        let mut opened = None;
        let mut toggled = None;
        ui.scope(|ui| {
            ui.spacing_mut().item_spacing.y = 0.0;
            ui.spacing_mut().interact_size.y = 20.0;
            TableBuilder::new(ui)
                .id_salt("files")
                .striped(true)
                .sense(Sense::click())
                .cell_layout(Layout::left_to_right(Align::Center))
                .column(Column::exact(26.0))
                .column(Column::remainder().clip(true))
                .column(Column::exact(96.0))
                .auto_shrink(false)
                .min_scrolled_height(60.0)
                .max_scroll_height(height.max(60.0))
                .header(24.0, |mut row| {
                    for name in ["", "TỆP", "DUNG LƯỢNG"] {
                        row.col(|ui| {
                            ui.label(RichText::new(name).font(theme::semi(11.0)).color(theme::MUTED));
                        });
                    }
                })
                .body(|body| {
                    body.rows(24.0, self.shown.len(), |mut row| {
                        let at = row.index();
                        let index = self.shown[at];
                        let on = self.is_on(index);
                        let file = &self.rows[index];
                        row.set_selected(if self.preview { self.focus == Some(index) } else { on });
                        row.col(|ui| {
                            if kit::bare_check(ui, on, &file.path) {
                                toggled = Some((at, index));
                            }
                        });
                        row.col(|ui| {
                            ui.spacing_mut().item_spacing.x = 8.0;
                            let (icon, color) = if file.dir { (glyph::FOLDER, FOLDER) } else { (glyph::FILE, FILE) };
                            ui.label(RichText::new(icon).font(theme::icons(13.0)).color(color));
                            if !file.detail.is_empty() {
                                ui.label(RichText::new(file.detail).font(theme::text(10.5)).color(theme::MUTED));
                            }
                            ui.add(Label::new(RichText::new(&file.path).font(theme::text(12.5))).selectable(false).truncate());
                        });
                        row.col(|ui| {
                            let size = if file.dir { "thư mục".to_owned() } else { format_size(file.size) };
                            ui.label(RichText::new(size).font(theme::mono(11.0)).color(theme::MUTED));
                        });
                        let response = row.response();
                        if response.double_clicked() && !file.dir {
                            opened = Some(file.path.clone());
                        } else if response.clicked() {
                            if self.preview && !response.ctx.input(|i| i.modifiers.shift) {
                                self.focus = (!file.dir).then_some(index);
                                self.last = Some(at);
                            } else {
                                toggled = Some((at, index));
                            }
                        }
                    });
                });
            if let Some((at, index)) = toggled {
                // Giữ Shift thì chọn cả đoạn từ dòng bấm lần trước.
                match self.last.filter(|_| ui.input(|i| i.modifiers.shift)) {
                    Some(from) => (from.min(at)..=from.max(at)).for_each(|at| self.mark(self.shown[at], true)),
                    None => self.toggle(index),
                }
                self.last = Some(at);
            }
        });
        opened
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn table(paths: &[&str]) -> FileTable {
        let mut t = FileTable::default();
        t.set(paths.iter().map(|p| FileRow { path: p.trim_end_matches('/').to_owned(), size: 10, dir: p.ends_with('/'), detail: "" }).collect());
        t
    }

    fn names(t: &FileTable) -> Vec<&str> {
        let mut names: Vec<_> = t.picked().into_keys().collect();
        names.sort_unstable();
        names
    }

    #[test]
    fn picking_filtered_files_keeps_the_right_ones() {
        let mut t = table(&["a.pak", "b.bin", "c/D.PAK"]);
        assert_eq!(t.picked_text(), None);
        t.filter = ".pak".into();
        t.refilter();
        for row in t.shown.clone() {
            t.toggle(row);
        }
        t.filter.clear();
        t.refilter();
        assert_eq!(names(&t), ["a.pak", "c/D.PAK"]);
        assert_eq!(t.picked_text().as_deref(), Some("2 tệp đã chọn (20 B)"));
        assert_eq!(t.summary(), "Đã chọn 2 / 3 tệp (đang hiển thị 3) · 20 B");
    }

    #[test]
    fn a_folder_picks_everything_inside_and_nothing_else() {
        let mut t = table(&["a/", "a.txt", "a/b/", "a/b/1", "a/c", "ab"]);
        t.toggle(0);
        assert_eq!(names(&t), ["a/b/1", "a/c"]);
        assert!(t.is_on(0) && t.is_on(2) && !t.is_on(5));
        t.toggle(2);
        assert_eq!(names(&t), ["a/c"]);
        assert!(!t.is_on(0));
        t.toggle(0);
        t.toggle(0);
        assert_eq!((t.count, t.bytes), (0, 0));
    }
}
