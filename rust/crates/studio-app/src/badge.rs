//! Huy hiệu màu của từng nền tảng.

use std::sync::Arc;

use eframe::egui::{
    Align2, Color32, FontId, Mesh, Painter, Rect, Shape, Stroke, StrokeKind, Vec2,
    epaint::{RoundedRect, tessellator::path::rounded_rectangle},
    lerp, pos2,
    text::{LayoutJob, TextFormat},
};

use crate::{kit::glyph, theme};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Platform {
    Ps4,
    Ps5,
    Link,
    Save,
}

impl Platform {
    /// Màu trên, màu dưới, màu chữ.
    fn colors(self) -> (Color32, Color32, Color32) {
        match self {
            Self::Ps4 => (Color32::from_rgb(0x3B, 0x82, 0xF6), Color32::from_rgb(0x1E, 0x3A, 0x8A), Color32::WHITE),
            Self::Ps5 => (Color32::WHITE, Color32::from_rgb(0xC7, 0xD2, 0xE5), Color32::from_rgb(0x1D, 0x3F, 0x8F)),
            Self::Link => (Color32::from_rgb(0x2D, 0xD4, 0xBF), Color32::from_rgb(0x0E, 0x74, 0x90), Color32::WHITE),
            Self::Save => (Color32::from_rgb(0xFB, 0xBF, 0x24), Color32::from_rgb(0xB4, 0x53, 0x09), Color32::from_rgb(0x1F, 0x13, 0x00)),
        }
    }

    /// Màu chữ trên nền tối, dùng cho tên nhóm ở đầu trang.
    pub fn ink(self) -> Color32 {
        match self {
            Self::Ps4 => Color32::from_rgb(0x60, 0xA5, 0xFA),
            Self::Ps5 => Color32::from_rgb(0xE2, 0xE8, 0xF0),
            Self::Link => Color32::from_rgb(0x5E, 0xEA, 0xD4),
            Self::Save => theme::WARN,
        }
    }

    pub fn paint(self, painter: &Painter, rect: Rect) {
        let (top, bottom, ink) = self.colors();
        let size = rect.width();
        let radius = size * 0.28;
        gradient(painter, rect, radius, top, bottom);
        painter.rect_stroke(rect, radius, Stroke::new(1.0, Color32::from_white_alpha(70)), StrokeKind::Inside);
        let name = match self {
            Self::Ps4 => "PS4",
            Self::Ps5 => "PS5",
            Self::Link | Self::Save => {
                let icon = if self == Self::Link { glyph::GLOBE } else { glyph::SAVE };
                painter.text(rect.center(), Align2::CENTER_CENTER, icon, theme::icons(size * 0.52), ink);
                return;
            }
        };
        italic(painter, rect, name, theme::bold(size * 0.38), ink);
    }
}

fn italic(painter: &Painter, rect: Rect, text: &str, font_id: FontId, color: Color32) {
    let job = LayoutJob::single_section(text.to_owned(), TextFormat { font_id, color, italics: true, ..TextFormat::default() });
    let galley = painter.layout_job(job);
    painter.galley(rect.center() - galley.size() / 2.0, galley, color);
}

/// Hình chữ nhật bo góc, đổi màu dần từ trên xuống.
fn gradient(painter: &Painter, rect: Rect, radius: f32, top: Color32, bottom: Color32) {
    let mut edge = Vec::new();
    rounded_rectangle(&mut edge, RoundedRect::new(rect.shrink(0.5), radius));
    let color = |y: f32| {
        let t = ((y - rect.top()) / rect.height()).clamp(0.0, 1.0);
        let mix = |i: usize| lerp(f32::from(top[i])..=f32::from(bottom[i]), t);
        #[expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "nằm giữa hai trị 0–255")]
        let part = |i: usize| mix(i).round() as u8;
        Color32::from_rgb(part(0), part(1), part(2))
    };
    let mut mesh = Mesh::default();
    let center = rect.center();
    mesh.colored_vertex(center, color(center.y));
    for at in &edge {
        mesh.colored_vertex(pos2(at.x, at.y), color(at.y));
    }
    let count = u32::try_from(edge.len()).unwrap_or(0);
    for i in 0..count {
        mesh.add_triangle(0, i + 1, (i + 1) % count + 1);
    }
    painter.add(Shape::Mesh(Arc::new(mesh)));
}

/// Chấm tròn báo trạng thái.
pub fn dot(painter: &Painter, at: eframe::egui::Pos2, color: Color32) {
    painter.circle_filled(at, 7.0, color.gamma_multiply(0.18));
    painter.circle_filled(at, 4.0, color);
}

/// Vuông cỡ `size`, giữa theo chiều dọc của `rect`, sát trái.
pub fn at_left(rect: Rect, size: f32) -> Rect {
    Rect::from_min_size(pos2(rect.left(), rect.center().y - size / 2.0), Vec2::splat(size))
}
