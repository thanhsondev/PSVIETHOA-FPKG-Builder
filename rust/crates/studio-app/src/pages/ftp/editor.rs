//! Xem và sửa một tệp chữ trên PS5. Tệp nhị phân hoặc quá lớn thì chỉ xem.

use std::{cell::Cell, fmt::Write as _, rc::Rc, sync::Arc};

use eframe::egui::{Align, Context, Key, Label, Layout, Modifiers, RichText, ScrollArea, TextEdit, TextStyle, Ui, WidgetInfo};
use studio_core::{
    Result,
    net::{
        edit::{self, LIMIT, Loaded, Saving, Stamp, Text},
        ftp::{self, Client},
    },
    text::{format_size, group_digits},
};

use crate::{
    cx::Shared,
    kit::{self, Tone, glyph},
    pending::Pending,
    theme,
};

/// Mở kết nối mới tới đúng máy của tab, có ghi nhật ký lệnh.
pub type Connect = Arc<dyn Fn() -> Result<Client> + Send + Sync>;

enum Content {
    Loading,
    Failed(String),
    Text {
        file: Text,
        edited: String,
        dirty: bool,
    },
    /// Chỉ xem: chữ của phần đầu tệp lớn.
    Head(String),
    Hex(Vec<u8>),
}

pub struct Editor {
    path: String,
    connect: Connect,
    content: Content,
    size: u64,
    stamp: Option<Stamp>,
    reading: Pending<Result<Loaded>>,
    /// Kết quả lưu, kèm chữ đã gửi đi: người dùng có thể gõ tiếp trong lúc chờ.
    saving: Pending<(Result<Saving>, String, Vec<u8>)>,
    /// Người dùng đã đồng ý ghi đè dù tệp trên PS5 bị đổi.
    force: Rc<Cell<bool>>,
    reload: Rc<Cell<bool>>,
    close: Rc<Cell<bool>>,
    said: String,
    caret: (usize, usize),
}

pub enum After {
    Nothing,
    /// Vừa ghi lên PS5: khung nên đọc lại.
    Saved,
    Close,
}

/// Một dòng hex: vị trí, 16 byte, rồi chữ đọc được.
fn hex_line(at: usize, bytes: &[u8]) -> String {
    let mut line = format!("{at:08X}  ");
    for i in 0..16 {
        let _ = match bytes.get(i) {
            Some(b) => write!(line, "{b:02X} "),
            None => write!(line, "   "),
        };
        if i == 7 {
            line.push(' ');
        }
    }
    line.push(' ');
    line.extend(bytes.iter().map(|b| if (0x20..0x7F).contains(b) { char::from(*b) } else { '.' }));
    line
}

/// Phần đầu của tệp lớn có thể bị cắt giữa một chữ: bỏ vài byte cuối cho tới khi đọc được.
fn head_text(raw: &[u8]) -> Option<String> {
    let head = (0..4).filter_map(|cut| Text::decode(&raw[..raw.len().checked_sub(cut)?])).min_by_key(|t| t.encoding == edit::Encoding::Latin1)?;
    Some(head.text)
}

impl Editor {
    pub fn open(ctx: &Context, path: String, connect: Connect) -> Self {
        let mut editor = Self {
            path,
            connect,
            content: Content::Loading,
            size: 0,
            stamp: None,
            reading: Pending::default(),
            saving: Pending::default(),
            force: Rc::default(),
            reload: Rc::default(),
            close: Rc::default(),
            said: String::new(),
            caret: (1, 1),
        };
        editor.read(ctx);
        editor
    }

    fn read(&mut self, ctx: &Context) {
        let (path, connect) = (self.path.clone(), Arc::clone(&self.connect));
        self.reading.start(ctx, move || connect().and_then(|mut client| edit::load(&mut client, &path)));
        self.content = Content::Loading;
        self.said.clear();
    }

    pub fn dirty(&self) -> bool {
        matches!(self.content, Content::Text { dirty: true, .. })
    }

    fn receive(&mut self, s: &mut Shared) -> After {
        if let Some(loaded) = self.reading.take() {
            self.content = match loaded {
                Err(e) => Content::Failed(e.to_string()),
                Ok(l) => {
                    (self.size, self.stamp) = (l.size, Some(l.stamp));
                    if l.size > LIMIT {
                        head_text(&l.data).map_or(Content::Hex(l.data), Content::Head)
                    } else {
                        match Text::decode(&l.data) {
                            Some(file) => Content::Text { edited: file.text.clone(), file, dirty: false },
                            None => Content::Hex(l.data),
                        }
                    }
                }
            };
        }
        let Some((result, sent, raw)) = self.saving.take() else { return After::Nothing };
        match result {
            Ok(Saving::Done(stamp)) => {
                (self.stamp, self.size) = (Some(stamp), raw.len() as u64);
                if let (Content::Text { file, edited, dirty }, Some(now)) = (&mut self.content, Text::decode(&raw)) {
                    *dirty = *edited != sent;
                    *file = now;
                }
                self.said = format!("Đã lưu lúc {}", jiff::Zoned::now().strftime("%H:%M:%S"));
                After::Saved
            }
            Ok(Saving::Changed) => {
                let force = Rc::clone(&self.force);
                let body = format!("{} đã khác lúc bạn mở. Ghi đè thì phần sửa của bên kia sẽ mất.", self.path);
                s.ask("Tệp trên PS5 vừa bị đổi", body, "Ghi đè", true, move |_| force.set(true));
                After::Nothing
            }
            Err(e) => {
                s.fail(e.to_string());
                After::Nothing
            }
        }
    }

    fn save(&mut self, ctx: &Context, s: &mut Shared, stamp: Option<Stamp>) {
        let Content::Text { file, edited, .. } = &self.content else { return };
        let raw = match file.encode(edited) {
            Ok(raw) => raw,
            Err(e) => return s.fail(e.to_string()),
        };
        let (path, connect, sent) = (self.path.clone(), Arc::clone(&self.connect), edited.clone());
        self.saving.start(ctx, move || {
            let result = edit::save(&*connect, &path, &raw, stamp);
            (result, sent, raw)
        });
    }

    fn ask_first(&self, s: &mut Shared, title: &str, yes: &str, flag: &Rc<Cell<bool>>) {
        if self.dirty() {
            let flag = Rc::clone(flag);
            s.ask(title, format!("{} còn phần chưa lưu lên PS5.", self.path), yes, true, move |_| flag.set(true));
        } else {
            flag.set(true);
        }
    }

    pub fn ui(&mut self, ui: &mut Ui, s: &mut Shared) -> After {
        let after = self.receive(s);
        let can_save = self.dirty() && !self.saving.busy();
        ui.horizontal(|ui| {
            if kit::button(ui, Tone::Normal, glyph::UP, "Về FTP").clicked() {
                self.ask_first(s, "Bỏ phần chưa lưu?", "Bỏ và đóng", &self.close.clone());
            }
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                let key = can_save && ui.input_mut(|i| i.consume_key(Modifiers::COMMAND, Key::S));
                if matches!(self.content, Content::Text { .. }) && kit::button_if(ui, can_save, Tone::Primary, glyph::SAVE, "Lưu lên PS5").on_hover_text("Ctrl+S").clicked() || key
                {
                    self.save(ui.ctx(), s, self.stamp);
                }
                if kit::icon_button(ui, !self.reading.busy() && !self.saving.busy(), glyph::REFRESH, "Đọc lại từ PS5").clicked() {
                    self.ask_first(s, "Đọc lại từ PS5?", "Bỏ và đọc lại", &self.reload.clone());
                }
                if self.reading.busy() || self.saving.busy() {
                    ui.spinner();
                }
                ui.with_layout(Layout::left_to_right(Align::Center), |ui| {
                    ui.add(Label::new(RichText::new(&self.path).font(theme::semi(14.0))).truncate());
                });
            });
        });
        if self.force.take() {
            self.save(ui.ctx(), s, None);
        }
        if self.reload.take() {
            self.read(ui.ctx());
        }
        kit::card(ui, |ui| {
            let height = (ui.available_height() - 22.0).max(80.0);
            ui.allocate_ui(eframe::egui::Vec2::new(ui.available_width(), height), |ui| {
                ui.set_min_height(height);
                self.body(ui);
            });
            kit::hint(ui, &self.status());
        });
        if self.close.take() { After::Close } else { after }
    }

    fn body(&mut self, ui: &mut Ui) {
        match &mut self.content {
            Content::Loading => {
                ui.centered_and_justified(Ui::spinner);
            }
            Content::Failed(e) => kit::note(ui, glyph::WARN, theme::DANGER, e),
            Content::Text { file, edited, dirty } => {
                let size = ui.available_size() - eframe::egui::Vec2::new(8.0, 4.0);
                let output = ScrollArea::both().id_salt("edit").auto_shrink(false).show(ui, |ui| {
                    let edit = TextEdit::multiline(edited).code_editor().font(theme::mono(12.5)).desired_width(f32::INFINITY).min_size(size);
                    edit.show(ui)
                });
                let output = output.inner;
                let name = self.path.clone();
                output.response.widget_info(move || WidgetInfo::labeled(eframe::egui::Role::TextInput, true, format!("Nội dung {name}")));
                if output.response.changed() {
                    *dirty = *edited != file.text;
                }
                if let Some(range) = output.cursor_range {
                    let place = output.galley.layout_from_cursor(range.primary);
                    self.caret = (place.row + 1, place.column.0 + 1);
                }
            }
            Content::Head(text) => {
                let lines: Vec<&str> = text.split('\n').collect();
                let row = ui.text_style_height(&TextStyle::Monospace);
                ScrollArea::both().id_salt("head").auto_shrink(false).show_rows(ui, row, lines.len(), |ui, rows| {
                    for line in &lines[rows] {
                        ui.add(Label::new(RichText::new(*line).font(theme::mono(12.0))).extend());
                    }
                });
            }
            Content::Hex(data) => {
                let row = ui.text_style_height(&TextStyle::Monospace);
                ui.spacing_mut().item_spacing.y = 2.0;
                ScrollArea::both().id_salt("hex").auto_shrink(false).show_rows(ui, row, data.len().div_ceil(16), |ui, rows| {
                    for at in rows {
                        let bytes = &data[at * 16..data.len().min(at * 16 + 16)];
                        ui.add(Label::new(RichText::new(hex_line(at * 16, bytes)).font(theme::mono(12.0)).color(theme::SOFT_INK)).extend());
                    }
                });
            }
        }
    }

    fn status(&self) -> String {
        let part = if self.size > LIMIT { format!("  ·  chỉ xem {} đầu", format_size(LIMIT)) } else { String::new() };
        match &self.content {
            Content::Loading => format!("Đang đọc {}", ftp::file_name(&self.path)),
            Content::Failed(_) => String::new(),
            Content::Hex(_) => format!("Tệp nhị phân, chỉ xem  ·  {}{part}", format_size(self.size)),
            Content::Head(_) => format!("Tệp quá lớn để sửa ở đây, chỉ xem  ·  {}{part}", format_size(self.size)),
            Content::Text { file, dirty, .. } => {
                let (line, column) = self.caret;
                let note = if *dirty {
                    "  ·  chưa lưu".to_owned()
                } else if self.said.is_empty() {
                    String::new()
                } else {
                    format!("  ·  {}", self.said)
                };
                format!("Dòng {}, cột {column}  ·  {}  ·  {}{note}", group_digits(line as u64), file.encoding.name(), file.ending_name())
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hex_lines_line_up() {
        let full = hex_line(16, b"PS5 \x7F\0abcdefghij");
        assert_eq!(full, "00000010  50 53 35 20 7F 00 61 62  63 64 65 66 67 68 69 6A  PS5 ..abcdefghij");
        let short = hex_line(0, b"ab");
        assert_eq!(short.find("ab"), full.find("PS5"));
    }

    #[test]
    fn a_cut_letter_does_not_turn_the_file_into_latin1() {
        let raw = "chữ Việt".as_bytes();
        assert_eq!(head_text(&raw[..4]).as_deref(), Some("ch"));
        assert_eq!(head_text(raw).as_deref(), Some("chữ Việt"));
        assert!(head_text(b"\x7FELF\0\0\0\0").is_none());
    }
}
