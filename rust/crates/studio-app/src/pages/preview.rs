//! Khung xem trước một tệp trong gói: chữ, ảnh PNG/JPEG, hoặc 4 KiB đầu dạng hex. Chỉ đọc đúng phần cần.

use std::{fmt::Write as _, path::Path};

use eframe::egui::{Align, Color32, ColorImage, Context, Frame, Image, Label, Layout, Margin, RichText, ScrollArea, Stroke, TextureHandle, TextureOptions, Ui, Vec2};
use studio_core::{Result, text::format_size};
use zune_jpeg::{
    JpegDecoder,
    zune_core::{bytestream::ZCursor, colorspace::ColorSpace, options::DecoderOptions},
};

use super::{pack::Opened, summary::decode_png};
use crate::{
    kit::{self, glyph},
    pending::Pending,
    theme,
};

const TEXT: usize = 256 << 10;
const HEX: usize = 4 << 10;
const PICTURE: u64 = 32 << 20;
/// Nền tối của danh sách tệp và khung xem.
pub const WELL: Color32 = Color32::from_rgb(0x0F, 0x15, 0x20);

enum Raw {
    Text(String),
    Hex(String),
    Picture(ColorImage),
    Empty,
}

enum Shown {
    Text(String),
    Hex(String),
    Picture(TextureHandle),
    Note(String),
}

#[derive(Default)]
pub struct Preview {
    path: String,
    size: u64,
    pending: Pending<Result<(Raw, String)>>,
    shown: Option<(Shown, String)>,
}

/// Bấm ở khung xem trước.
pub enum Click {
    Extract,
    Open,
}

fn has_ext(path: &str, list: &[&str]) -> bool {
    Path::new(path).extension().is_some_and(|e| list.iter().any(|k| e.eq_ignore_ascii_case(k)))
}

fn jpeg(raw: &[u8]) -> Option<ColorImage> {
    let options = DecoderOptions::default().jpeg_set_out_colorspace(ColorSpace::RGB);
    let mut decoder = JpegDecoder::new_with_options(ZCursor::new(raw), options);
    let data = decoder.decode().ok()?;
    let (w, h) = decoder.dimensions()?;
    (data.len() == w * h * 3).then(|| ColorImage::from_rgb([w, h], &data))
}

/// Chữ UTF-8, có thể bị cắt giữa một ký tự ở cuối.
fn as_text(raw: &[u8]) -> Option<&str> {
    let text = match std::str::from_utf8(raw) {
        Ok(text) => text,
        Err(e) if e.error_len().is_none() && raw.len() == TEXT => std::str::from_utf8(&raw[..e.valid_up_to()]).ok()?,
        Err(_) => return None,
    };
    let strange = |c: char| c.is_control() && !matches!(c, '\n' | '\r' | '\t');
    (!text.contains(strange)).then_some(text)
}

fn hex(raw: &[u8]) -> String {
    let mut out = String::with_capacity(raw.len() * 5);
    for (i, row) in raw.chunks(16).enumerate() {
        let _ = write!(out, "{:06X}  ", i * 16);
        for at in 0..16 {
            match row.get(at) {
                Some(b) => _ = write!(out, "{b:02X} "),
                None => out.push_str("   "),
            }
            if at == 7 {
                out.push(' ');
            }
        }
        out.push(' ');
        out.extend(row.iter().map(|b| if (0x20..0x7F).contains(b) { char::from(*b) } else { '.' }));
        out.push('\n');
    }
    out
}

fn decode(path: &str, size: u64, raw: &[u8]) -> (Raw, String) {
    let total = format_size(size);
    if raw.is_empty() {
        return (Raw::Empty, total);
    }
    let picture = if has_ext(path, &["png"]) {
        decode_png(raw)
    } else if has_ext(path, &["jpg", "jpeg"]) {
        jpeg(raw)
    } else {
        None
    };
    if let Some(picture) = picture {
        return (Raw::Picture(picture), format!("{total} · ảnh"));
    }
    let start = &raw[..raw.len().min(TEXT)];
    if let Some(text) = as_text(start) {
        let more = if size > start.len() as u64 { format!(" · hiện {} đầu", format_size(start.len() as u64)) } else { String::new() };
        return (Raw::Text(text.trim_start_matches('\u{feff}').to_owned()), format!("{total} · văn bản UTF-8{more}"));
    }
    let start = &raw[..raw.len().min(HEX)];
    let more = if size > start.len() as u64 { format!(" · hiện {} đầu", format_size(start.len() as u64)) } else { String::new() };
    (Raw::Hex(hex(start)), format!("{total} · hex dump{more}"))
}

impl Preview {
    pub fn show(&mut self, ctx: &Context, opened: &Opened, path: &str, size: u64) {
        if self.path == path {
            return;
        }
        path.clone_into(&mut self.path);
        (self.size, self.shown) = (size, None);
        let whole = has_ext(path, &["png", "jpg", "jpeg"]) && size <= PICTURE;
        let read = opened.reader(path.to_owned(), if whole { usize::MAX } else { TEXT });
        let path = path.to_owned();
        self.pending.start(ctx, move || Ok(decode(&path, size, &read()?)));
    }

    fn poll(&mut self, ctx: &Context) {
        let Some(result) = self.pending.take() else { return };
        self.shown = Some(match result {
            Err(e) => (Shown::Note(e.to_string()), format_size(self.size)),
            Ok((raw, info)) => match raw {
                Raw::Empty => (Shown::Note("Tệp rỗng".into()), info),
                Raw::Text(text) => (Shown::Text(text), info),
                Raw::Hex(text) => (Shown::Hex(text), info),
                Raw::Picture(image) => {
                    let [w, h] = image.resolution();
                    (Shown::Picture(ctx.load_texture("preview", image, TextureOptions::LINEAR)), format!("{info} {w}×{h}"))
                }
            },
        });
    }

    pub fn ui(&mut self, ui: &mut Ui, height: f32) -> Option<Click> {
        self.poll(ui.ctx());
        let mut click = None;
        Frame::new().fill(WELL).stroke(Stroke::new(1.0, theme::LINE_SOFT)).corner_radius(6).inner_margin(Margin::symmetric(10, 8)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.set_height(height - 18.0);
            if self.path.is_empty() {
                ui.vertical_centered(|ui| {
                    ui.label(RichText::new("Chọn một tệp để xem trước").color(theme::MUTED));
                    kit::hint(ui, "Nhấn vào một hàng: văn bản, ảnh PNG/JPEG hoặc hex dump 4 KiB đầu.");
                });
                return;
            }
            ui.horizontal(|ui| {
                ui.spacing_mut().interact_size.y = 26.0;
                ui.label(RichText::new(glyph::PICTURE).font(theme::icons(13.0)).color(theme::SOFT_INK));
                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                    if kit::link(ui, glyph::OUTSIDE, "Mở bằng ứng dụng ngoài", theme::INFO).clicked() {
                        click = Some(Click::Open);
                    }
                    if kit::link(ui, glyph::DOWNLOAD, "Trích tệp này…", theme::INFO).clicked() {
                        click = Some(Click::Extract);
                    }
                    ui.with_layout(Layout::left_to_right(Align::Center), |ui| {
                        ui.add(Label::new(RichText::new(&self.path).font(theme::semi(12.5))).truncate()).on_hover_text(&self.path);
                    });
                });
            });
            let Some((shown, info)) = &self.shown else {
                kit::hint(ui, "Đang đọc…");
                return;
            };
            kit::hint(ui, info);
            let area = |ui: &mut Ui, text: &str, color| {
                ScrollArea::both().id_salt(&self.path).auto_shrink(false).show(ui, |ui| {
                    ui.add(Label::new(RichText::new(text).font(theme::mono(11.5)).color(color)).extend());
                });
            };
            match shown {
                Shown::Text(text) => area(ui, text, theme::INK),
                Shown::Hex(text) => area(ui, text, Color32::from_rgb(0xAF, 0xC0, 0xD8)),
                Shown::Note(text) => kit::hint(ui, text),
                Shown::Picture(texture) => {
                    let room = Vec2::new(ui.available_width(), ui.available_height());
                    ui.vertical_centered(|ui| ui.add(Image::new(texture).max_size(room).fit_to_original_size(1.0).alt_text("Ảnh xem trước")));
                }
            }
        });
        click
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn content_decides_how_it_is_shown() {
        let kind = |path: &str, raw: &[u8]| match decode(path, raw.len() as u64, raw).0 {
            Raw::Text(t) => t,
            Raw::Hex(t) => t,
            Raw::Picture(_) => "ảnh".into(),
            Raw::Empty => "rỗng".into(),
        };
        assert_eq!(kind("a.json", "{\"tên\": 1}".as_bytes()), "{\"tên\": 1}");
        assert_eq!(kind("a.bin", b""), "rỗng");
        assert_eq!(kind("a.png", b"khong phai anh"), "khong phai anh");
        let dump = kind("a.bin", b"\x00\x01AB");
        assert!(dump.starts_with("000000  00 01 41 42 ") && dump.ends_with("..AB\n"), "{dump}");
    }

    #[test]
    fn text_cut_inside_a_letter_is_still_text() {
        let long = "ệ".repeat(TEXT);
        assert!(as_text(&long.as_bytes()[..TEXT]).is_some());
        assert!(as_text(&long.as_bytes()[..10]).is_none());
    }
}
