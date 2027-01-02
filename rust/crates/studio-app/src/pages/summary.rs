//! Thẻ tóm tắt nguồn đã chọn: ảnh, tên, mã, phiên bản, cảnh báo. Đọc ngoài luồng vẽ.

use eframe::egui::{Align2, Color32, ColorImage, Context, CornerRadius, Image, Label, RichText, Sense, Stroke, StrokeKind, TextureHandle, TextureOptions, Ui, Vec2};
use studio_core::Result;

use crate::{
    kit::{self, glyph},
    pending::Pending,
    theme,
};

const ICON_PIXELS: usize = 256;

#[derive(Default)]
pub struct Summary {
    pub title: String,
    pub icon: Option<ColorImage>,
    pub facts: Vec<(&'static str, String)>,
    pub warnings: Vec<String>,
}

pub struct Loaded<T> {
    pub summary: Summary,
    texture: Option<TextureHandle>,
    pub data: T,
}

/// Nguồn đang xem. `T`: phần dữ liệu riêng của trang.
pub struct Source<T> {
    pending: Pending<Result<(Summary, T)>>,
    state: Option<std::result::Result<Loaded<T>, String>>,
}

impl<T> Default for Source<T> {
    fn default() -> Self {
        Self { pending: Pending::default(), state: None }
    }
}

impl<T: Send + 'static> Source<T> {
    pub fn load(&mut self, ctx: &Context, work: impl FnOnce() -> Result<(Summary, T)> + Send + 'static) {
        self.state = None;
        self.pending.start(ctx, work);
    }

    pub fn clear(&mut self) {
        self.pending.forget();
        self.state = None;
    }

    /// Gọi mỗi khung hình; `true` đúng một lần khi vừa đọc xong.
    pub fn poll(&mut self, ctx: &Context) -> bool {
        let Some(result) = self.pending.take() else { return false };
        self.state = Some(result.map_err(|e| e.to_string()).map(|(mut summary, data)| {
            let texture = summary.icon.take().map(|i| ctx.load_texture("icon0", i, TextureOptions::LINEAR));
            Loaded { summary, texture, data }
        }));
        true
    }

    pub fn busy(&self) -> bool {
        self.pending.busy()
    }

    pub fn get(&self) -> Option<&Loaded<T>> {
        self.state.as_ref()?.as_ref().ok()
    }

    pub fn get_mut(&mut self) -> Option<&mut Loaded<T>> {
        self.state.as_mut()?.as_mut().ok()
    }

    pub fn error(&self) -> Option<&str> {
        self.state.as_ref()?.as_ref().err().map(String::as_str)
    }

    /// Ảnh của nguồn; chưa đọc xong hoặc không có thì là ô trống có hình tay cầm.
    pub fn picture(&self, ui: &mut Ui, size: f32) {
        match self.get().filter(|l| l.texture.is_some()) {
            Some(loaded) => loaded.icon(ui, size),
            None => {
                let (rect, _) = ui.allocate_exact_size(Vec2::splat(size), Sense::hover());
                ui.painter().rect(rect, 8.0, theme::PANEL, Stroke::new(1.0, theme::LINE), StrokeKind::Inside);
                ui.painter().text(rect.center(), Align2::CENTER_CENTER, glyph::GAME, theme::icons(26.0), theme::MUTED);
            }
        }
    }

    /// Khối ngang đặt ngay dưới ô nguồn: ảnh, tên, mã, rồi các nhãn nhỏ.
    pub fn strip(&self, ui: &mut Ui, empty: &str) {
        if let Some(error) = self.error() {
            return kit::note(ui, glyph::WARN, theme::DANGER, error);
        }
        kit::inset(ui, |ui| {
            ui.horizontal_top(|ui| {
                let size = 64.0;
                self.picture(ui, size);
                let Some(loaded) = self.get() else {
                    ui.vertical(|ui| {
                        ui.add_space(8.0);
                        ui.label(RichText::new(if self.busy() { "Đang đọc nguồn…" } else { "Chưa chọn nguồn" }).font(theme::semi(14.0)));
                        kit::hint(ui, empty);
                    });
                    return;
                };
                ui.add_space(4.0);
                ui.vertical(|ui| loaded.details(ui));
            });
        });
        for warning in self.get().iter().flat_map(|l| &l.summary.warnings) {
            kit::note(ui, glyph::WARN, theme::WARN, warning);
        }
    }
}

impl<T> Loaded<T> {
    /// Tên, mã, rồi các nhãn nhỏ.
    pub fn details(&self, ui: &mut Ui) {
        ui.spacing_mut().item_spacing.y = 4.0;
        // Hàng nhãn thấp hơn hàng nút.
        ui.spacing_mut().interact_size.y = 20.0;
        ui.add(Label::new(RichText::new(&self.summary.title).font(theme::semi(14.5))).wrap());
        let facts = &self.summary.facts;
        if let Some((_, id)) = facts.iter().find(|f| f.0 == "Content ID") {
            ui.add(Label::new(RichText::new(id).font(theme::mono(11.5)).color(theme::MUTED)).truncate());
        }
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = Vec2::new(6.0, 5.0);
            for (name, value) in facts.iter().filter(|f| f.0 != "Content ID") {
                kit::fact_chip(ui, name, value);
            }
        });
    }

    pub fn icon(&self, ui: &mut Ui, size: f32) {
        if let Some(texture) = &self.texture {
            ui.add(Image::new((texture.id(), Vec2::splat(size))).corner_radius(CornerRadius::same(10)).alt_text("Ảnh bìa"));
        }
    }
}

/// Các dòng tên và giá trị.
pub fn facts(ui: &mut Ui, facts: &[(&'static str, String)]) {
    for (name, value) in facts {
        ui.horizontal_top(|ui| {
            ui.allocate_ui(Vec2::new(92.0, 18.0), |ui| {
                ui.set_min_width(92.0);
                ui.label(RichText::new(name.to_uppercase()).font(theme::semi(11.0)).color(theme::MUTED));
            });
            ui.add(Label::new(RichText::new(value).font(theme::text(12.5))).wrap());
        });
    }
}

/// Ảnh PNG 8 bit, thu nhỏ còn tối đa 256 điểm mỗi cạnh. `None` nếu tệp hỏng: thiếu ảnh không cản việc gì.
pub fn decode_png(raw: &[u8]) -> Option<ColorImage> {
    let mut decoder = png::Decoder::new(std::io::Cursor::new(raw));
    decoder.set_transformations(png::Transformations::normalize_to_color8());
    let mut reader = decoder.read_info().ok()?;
    let mut data = vec![0; reader.output_buffer_size()?];
    let info = reader.next_frame(&mut data).ok()?;
    let step = info.color_type.samples();
    let pixels = data[..info.buffer_size()].chunks_exact(step).map(|p| match *p {
        [g] => Color32::from_gray(g),
        [g, a] => Color32::from_rgba_unmultiplied(g, g, g, a),
        [r, g, b] => Color32::from_rgb(r, g, b),
        [r, g, b, a] => Color32::from_rgba_unmultiplied(r, g, b, a),
        _ => Color32::TRANSPARENT,
    });
    let mut image = ColorImage::new([info.width as usize, info.height as usize], pixels.collect());
    while image.resolution()[0].min(image.resolution()[1]) >= ICON_PIXELS * 2 {
        image = halve(&image);
    }
    Some(image)
}

fn halve(image: &ColorImage) -> ColorImage {
    let [w, h] = [image.resolution()[0] / 2, image.resolution()[1] / 2];
    let at = |x: usize, y: usize| image.pixels()[y * image.resolution()[0] + x].to_array();
    let pixels = (0..w * h).map(|i| {
        let (x, y) = (i % w * 2, i / w * 2);
        let four = [at(x, y), at(x + 1, y), at(x, y + 1), at(x + 1, y + 1)];
        let mean = |c: usize| u8::try_from(four.iter().map(|p| u32::from(p[c])).sum::<u32>() / 4).unwrap_or(u8::MAX);
        Color32::from_rgba_premultiplied(mean(0), mean(1), mean(2), mean(3))
    });
    ColorImage::new([w, h], pixels.collect())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn big_picture_is_shrunk_and_bad_file_is_ignored() {
        let mut raw = Vec::new();
        let mut encoder = png::Encoder::new(&mut raw, 1024, 1024);
        encoder.set_color(png::ColorType::Rgb);
        let mut writer = encoder.write_header().expect("ghi");
        writer.write_image_data(&[200, 100, 50].repeat(1024 * 1024)).expect("ghi");
        writer.finish().expect("ghi");
        let image = decode_png(&raw).expect("đọc");
        assert_eq!(image.resolution(), [256, 256]);
        assert_eq!(image.pixels()[77], Color32::from_rgb(200, 100, 50));
        assert!(decode_png(&raw[..40]).is_none());
    }
}
