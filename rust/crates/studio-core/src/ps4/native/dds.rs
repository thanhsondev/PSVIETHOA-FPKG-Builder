//! Ảnh DDS (DXT1, không mipmap) mà PS4 dùng thay PNG của icon và nền. Chương trình của Sony luôn tạo lại chúng từ PNG.
#![expect(clippy::cast_possible_truncation, reason = "ảnh icon và nền tối đa 1920×1080")]

use super::dxt1;
use crate::{
    Error, Result,
    bytes::{be32_at, put_u32},
    pipeline::thread_count,
};

/// Mục DDS ứng với một mục PNG (icon0, pic0, pic1 và các bản theo ngôn ngữ).
pub(super) fn target_id(id: u32) -> Option<u32> {
    match id {
        0x1200..=0x121F | 0x1241..=0x125F => Some(id + 0x80),
        0x1220 => Some(0x12A0),
        0x1006 => Some(0x12C0),
        _ => None,
    }
}

/// icon0, pic0, pic1 (và bản theo ngôn ngữ) phải là PNG 24 bit đúng kích thước, không thì máy không hiện.
pub(super) fn check(id: u32, name: &str, png: &[u8]) -> Result<()> {
    let wanted = if matches!(id, 0x1200..=0x121F) { (512, 512) } else { (1920, 1080) };
    let need = format!("cần PNG 24-bit (không có kênh trong suốt) cỡ {}x{}", wanted.0, wanted.1);
    if png.len() < 33 || !png.starts_with(b"\x89PNG\r\n\x1a\n") || &png[12..16] != b"IHDR" {
        return Err(Error::invalid(format!("sce_sys\\{name} không phải ảnh PNG: {need}.")));
    }
    let size = (be32_at(png, 16), be32_at(png, 20));
    if size != wanted {
        return Err(Error::invalid(format!("sce_sys\\{name} có cỡ {}x{}: {need}.", size.0, size.1)));
    }
    if (png[24], png[25]) != (8, 2) {
        let kind = match png[25] {
            0 => "ảnh xám",
            3 => "ảnh bảng màu",
            4 => "ảnh xám có kênh trong suốt",
            6 => "ảnh có kênh trong suốt (32-bit)",
            _ => "ảnh 48-bit",
        };
        return Err(Error::invalid(format!("sce_sys\\{name} là {kind}: {need}.")));
    }
    Ok(())
}

pub(super) fn encode(name: &str, png: &[u8]) -> Result<Vec<u8>> {
    let broken = |e: png::DecodingError| Error::corrupt(format!("sce_sys\\{name} bị hỏng: {e}."));
    let mut decoder = png::Decoder::new(std::io::Cursor::new(png));
    decoder.set_transformations(png::Transformations::IDENTITY);
    let mut reader = decoder.read_info().map_err(broken)?;
    let (width, height) = (reader.info().width as usize, reader.info().height as usize);
    let mut rgb = vec![0u8; reader.output_buffer_size().filter(|size| *size == width * height * 3).ok_or_else(|| Error::corrupt(format!("sce_sys\\{name} bị hỏng.")))?];
    reader.next_frame(&mut rgb).map_err(broken)?;
    Ok(encode_rgb(&rgb, width, height))
}

fn encode_rgb(rgb: &[u8], width: usize, height: usize) -> Vec<u8> {
    let (columns, rows) = (width.div_ceil(4), height.div_ceil(4));
    let mut data = vec![0u8; 128 + columns * rows * 8];
    data[..4].copy_from_slice(b"DDS ");
    for (at, value) in [(4, 124), (8, 0x000A_1007), (12, height as u32), (16, width as u32), (20, (columns * rows * 8) as u32), (28, 1), (76, 32), (80, 4), (108, 0x0040_1008)] {
        put_u32(&mut data, at, value);
    }
    data[84..88].copy_from_slice(b"DXT1");
    let pixels = rgb.as_chunks::<3>().0;
    let band = rows.div_ceil(thread_count(0)).max(1);
    std::thread::scope(|scope| {
        for (first, out) in data[128..].chunks_mut(band * columns * 8).enumerate() {
            scope.spawn(move || {
                for (i, out) in out.as_chunks_mut::<8>().0.iter_mut().enumerate() {
                    let (row, column) = (first * band + i / columns, i % columns);
                    let pixel = |i: usize| pixels[(row * 4 + i / 4).min(height - 1) * width + (column * 4 + i % 4).min(width - 1)];
                    *out = dxt1::encode_block(&std::array::from_fn(pixel));
                }
            });
        }
    });
    data
}
