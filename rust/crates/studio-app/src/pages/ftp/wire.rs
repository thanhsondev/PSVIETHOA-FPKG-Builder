//! Nhật ký lệnh FTP của một tab và ô gõ lệnh thô.

use std::{
    collections::VecDeque,
    sync::{Arc, Mutex, PoisonError},
};

use eframe::egui::{Align, Key, Label, Layout, RichText, ScrollArea, TextStyle, Ui};
use studio_core::net::ftp::LineLog;

use super::transfer::small_button;
use crate::{
    kit::{self, Tone, glyph},
    theme,
};

const MAX_LINES: usize = 2000;
/// Các lệnh này cần kênh dữ liệu, đổi trạng thái kết nối hoặc cắt nó: gõ tay thì hai khung phía trên hỏng theo.
const REFUSED: [&str; 18] = ["LIST", "NLST", "MLSD", "RETR", "STOR", "STOU", "APPE", "PASV", "EPSV", "PORT", "EPRT", "REST", "TYPE", "USER", "PASS", "QUIT", "REIN", "ABOR"];
/// Chạy xong thì thư mục đang mở có thể đã khác.
const CHANGING: [&str; 7] = ["MKD", "RMD", "DELE", "RNTO", "SITE", "MFMT", "XMKD"];

/// Các dòng đã đi qua dây, chia chung cho mọi kết nối của tab.
#[derive(Clone, Default)]
pub struct Lines(Arc<Mutex<VecDeque<(bool, String)>>>);

#[derive(Default)]
pub struct Wire {
    pub lines: Lines,
    typed: String,
}

fn verb(command: &str) -> String {
    command.split_whitespace().next().unwrap_or_default().to_ascii_uppercase()
}

/// Vì sao không gửi được lệnh này.
fn refusal(command: &str) -> Option<String> {
    let verb = verb(command);
    REFUSED.contains(&verb.as_str()).then(|| format!("{verb} không gõ tay được. Dùng hai khung phía trên để xem và chép tệp."))
}

pub fn changes(command: &str) -> bool {
    CHANGING.contains(&verb(command).as_str())
}

impl Lines {
    pub fn log(&self) -> LineLog {
        let lines = Arc::clone(&self.0);
        Box::new(move |sent, line| {
            let mut lines = lines.lock().unwrap_or_else(PoisonError::into_inner);
            if lines.len() >= MAX_LINES {
                lines.pop_front();
            }
            lines.push_back((sent, line.to_owned()));
        })
    }
}

impl Wire {
    /// Trả về lệnh người dùng vừa gửi.
    pub fn ui(&mut self, ui: &mut Ui, ready: bool, height: f32) -> Result<Option<String>, String> {
        let mut send = false;
        let row = ui.text_style_height(&TextStyle::Monospace);
        ui.allocate_ui(eframe::egui::Vec2::new(ui.available_width(), height - 40.0), |ui| {
            let lines = self.lines.0.lock().unwrap_or_else(PoisonError::into_inner);
            ui.spacing_mut().item_spacing.y = 2.0;
            ScrollArea::vertical().id_salt("wire").auto_shrink(false).stick_to_bottom(true).show_rows(ui, row, lines.len(), |ui, rows| {
                for (sent, line) in lines.range(rows) {
                    let (mark, color) = match (sent, line.as_bytes().first()) {
                        (true, _) => ("›", theme::INFO),
                        (false, Some(b'4' | b'5')) => (" ", theme::WARN),
                        (false, _) => (" ", theme::SOFT_INK),
                    };
                    ui.add(Label::new(RichText::new(format!("{mark} {line}")).font(theme::mono(12.0)).color(color)).truncate());
                }
            });
        });
        ui.horizontal(|ui| {
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                send = ui.add_enabled_ui(ready && !self.typed.trim().is_empty(), |ui| small_button(ui, Tone::Normal, glyph::SEND, "Gửi")).inner;
                let width = ui.available_width() - 8.0;
                let field = kit::bare_field(ui, "Lệnh FTP", "Gõ lệnh FTP, ví dụ: SITE CHMOD 777 /data/x", &mut self.typed, width);
                if field.lost_focus() && ui.input(|i| i.key_pressed(Key::Enter)) {
                    send = true;
                    field.request_focus();
                }
            });
        });
        let command = self.typed.trim();
        if !send || !ready || command.is_empty() {
            return Ok(None);
        }
        if let Some(why) = refusal(command) {
            return Err(why);
        }
        Ok(Some(std::mem::take(&mut self.typed).trim().to_owned()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commands_that_break_the_connection_are_refused() {
        assert!(refusal("  retr /data/x").is_some());
        assert!(refusal("Quit").is_some());
        assert!(refusal("SITE CHMOD 777 /data/x").is_none());
        assert!(changes("dele /data/x") && !changes("PWD"));
    }

    #[test]
    fn the_log_keeps_only_the_latest_lines() {
        let wire = Wire::default();
        let log = wire.lines.log();
        for i in 0..MAX_LINES + 5 {
            log(true, &i.to_string());
        }
        let lines = wire.lines.0.lock().expect("khoá");
        assert_eq!((lines.len(), lines[0].1.as_str()), (MAX_LINES, "5"));
    }
}
