//! Đỡ cho SDK phần đổi ảnh bìa PNG sang DDS, vốn mất hơn hai giây mỗi ảnh 4K vì nó làm lần lượt từng ảnh.
//!
//! Bản giải nén của game đã có sẵn DDS. SDK giữ kho nhớ đệm `ps5pub\dds_cache` trong thư mục TEMP: tên tệp là SHA-256 của
//! PNG, bên cạnh là tệp `.sha` chứa SHA-256 của DDS. Đặt DDS sẵn có vào đó thì SDK dùng luôn. Chỉ đặt khi DDS đúng là hình
//! trong PNG: người dùng hay thay ảnh bìa mà quên DDS, lúc đó phải để SDK đổi lại từ PNG.

use std::{
    fs::{self, File},
    io::BufReader,
    path::{Path, PathBuf},
    sync::atomic::{AtomicUsize, Ordering},
};

use sha2::{Digest as _, Sha256};

use crate::{Result, job::CancelToken, pipeline};

/// Cạnh ô so sánh, tính bằng điểm ảnh.
const CELL: usize = 16;
/// Sai số bình phương tối đa của một ô, sau khi trừ phần nén BC7 gây ra (tỉ lệ với độ tương phản của ô).
/// Đo trên 26 ảnh của 9 game: ảnh nguyên bản cao nhất 4,0; thêm chữ nhỏ, làm mờ, tăng sáng 5 mức đều từ 9,6 trở lên.
const MAX_ERROR: f32 = 8.0;
const CONTRAST_SHARE: f32 = 0.05;
const MAX_SIDE: usize = 8192;
const HEADER: usize = 148;

/// Một ảnh PNG sẽ vào gói và DDS cùng tên trong thư mục game.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Cover {
    pub png: PathBuf,
    pub dds: PathBuf,
}

/// Đặt các DDS dùng lại được vào kho nhớ đệm của SDK, trả về số ảnh đã đặt. Ảnh nào không chắc thì bỏ qua, SDK tự đổi.
///
/// # Errors
/// Chỉ khi người dùng huỷ.
pub(super) fn reuse(covers: &[Cover], sdk_temp: &Path, cancel: &CancelToken) -> Result<usize> {
    let cache = sdk_temp.join(r"ps5pub\dds_cache");
    let reused = AtomicUsize::new(0);
    pipeline::for_each(
        covers,
        pipeline::thread_count(0).min(8),
        cancel,
        || Ok(()),
        |(), cover| {
            if store(cover, &cache).is_some() {
                reused.fetch_add(1, Ordering::Relaxed);
            }
            Ok(())
        },
    )?;
    Ok(reused.into_inner())
}

fn store(cover: &Cover, cache: &Path) -> Option<()> {
    let dds = fs::read(&cover.dds).ok()?;
    let (width, height, pixels) = read_png(&cover.png)?;
    if !dds.starts_with(&header(width, height)?) || !same_picture(&pixels, &decode(&dds[HEADER..], width, height)?, width) {
        return None;
    }
    let key = hex(&Sha256::digest(fs::read(&cover.png).ok()?));
    let dir = cache.join(&key[..2]);
    fs::create_dir_all(&dir).ok()?;
    let path = dir.join(&key[2..]);
    fs::write(&path, &dds).ok()?;
    fs::write(path.with_extension("sha"), Sha256::digest(&dds)).ok()
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// PNG 8 bit RGB hoặc RGBA, trả về RGBA.
fn read_png(path: &Path) -> Option<(usize, usize, Vec<u8>)> {
    let mut decoder = png::Decoder::new(BufReader::new(File::open(path).ok()?));
    decoder.set_transformations(png::Transformations::ALPHA);
    let mut reader = decoder.read_info().ok()?;
    let info = reader.info();
    let (width, height) = (usize::try_from(info.width).ok()?, usize::try_from(info.height).ok()?);
    let plain = info.bit_depth == png::BitDepth::Eight && matches!(info.color_type, png::ColorType::Rgb | png::ColorType::Rgba);
    if !plain || width > MAX_SIDE || height > MAX_SIDE {
        return None;
    }
    let mut pixels = vec![0; reader.output_buffer_size()?];
    reader.next_frame(&mut pixels).ok()?;
    (pixels.len() == width * height * 4).then_some((width, height, pixels))
}

/// Phần đầu DDS đúng như SDK ghi: BC7_UNORM, một mip.
fn header(width: usize, height: usize) -> Option<[u8; HEADER]> {
    let size = width.div_ceil(4) * height.div_ceil(4) * 16;
    let mut h = [0u8; HEADER];
    h[..4].copy_from_slice(b"DDS ");
    let fields = [(4, 124), (8, 0x000A_1007), (12, height), (16, width), (20, size), (28, 1), (76, 32), (80, 4), (108, 0x1000), (128, 98), (132, 3), (140, 1)];
    for (at, value) in fields {
        h[at..at + 4].copy_from_slice(&u32::try_from(value).ok()?.to_le_bytes());
    }
    h[84..88].copy_from_slice(b"DX10");
    Some(h)
}

/// Khối BC7 thành RGBA. `None` khi thiếu hoặc thừa dữ liệu.
fn decode(blocks: &[u8], width: usize, height: usize) -> Option<Vec<u8>> {
    let columns = width.div_ceil(4);
    if width == 0 || blocks.len() != columns * height.div_ceil(4) * 16 {
        return None;
    }
    let mut pixels = vec![0u8; width * height * 4];
    let mut texels = [0u8; 64];
    for (row, line) in blocks.chunks_exact(columns * 16).zip(pixels.chunks_mut(width * 4 * 4)) {
        for (x, block) in row.as_chunks::<16>().0.iter().enumerate() {
            bcdec_rs::bc7(block, &mut texels, 16);
            let from = x * 16;
            let wide = (width * 4 - from).min(16);
            for (out, texel) in line.chunks_exact_mut(width * 4).zip(texels.as_chunks::<16>().0) {
                out[from..from + wide].copy_from_slice(&texel[..wide]);
            }
        }
    }
    Some(pixels)
}

/// So theo từng ô nhỏ chứ không theo trung bình cả ảnh: một dòng chữ thêm vào góc cũng phải thấy.
fn same_picture(png: &[u8], dds: &[u8], width: usize) -> bool {
    let band = width * 4 * CELL;
    png.chunks(band).zip(dds.chunks(band)).all(|(a, b)| {
        (0..width).step_by(CELL).all(|x| {
            let mut cell = Cell::default();
            let columns = x * 4..(x + CELL).min(width) * 4;
            for (a, b) in a.chunks_exact(width * 4).zip(b.chunks_exact(width * 4)) {
                cell.add(&a[columns.clone()], &b[columns.clone()]);
            }
            cell.matches()
        })
    })
}

#[derive(Default)]
struct Cell {
    count: f32,
    error: f32,
    sum: [f32; 4],
    squares: f32,
}

impl Cell {
    fn add(&mut self, a: &[u8], b: &[u8]) {
        for (a, b) in a.as_chunks::<4>().0.iter().zip(b.as_chunks::<4>().0) {
            self.count += 1.0;
            for channel in 0..4 {
                let (p, q) = (visible(a, channel), visible(b, channel));
                self.error += (p - q) * (p - q);
                self.sum[channel] += p;
                self.squares += p * p;
            }
        }
    }

    fn matches(&self) -> bool {
        let mean: f32 = self.sum.iter().map(|s| (s / self.count) * (s / self.count)).sum();
        let contrast = (self.squares / self.count - mean).max(0.0) / 4.0;
        self.error / (self.count * 4.0) <= MAX_ERROR + CONTRAST_SHARE * contrast
    }
}

/// Màu sau khi nhân độ trong suốt: màu của điểm trong suốt không ai thấy.
fn visible(pixel: &[u8], channel: usize) -> f32 {
    let (value, alpha) = (f32::from(pixel[channel]), f32::from(pixel[3]));
    if channel == 3 { alpha } else { value * alpha / 255.0 }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Khối BC7 mode 5 một màu: R, G, B 7 bit, A 8 bit, chỉ số toàn 0.
    fn solid(rgb: [u8; 3], alpha: u8) -> [u8; 16] {
        let mut bits = 1u128 << 5;
        let mut at = 8;
        for v in rgb {
            for _ in 0..2 {
                bits |= u128::from(v >> 1) << at;
                at += 7;
            }
        }
        for _ in 0..2 {
            bits |= u128::from(alpha) << at;
            at += 8;
        }
        bits.to_le_bytes()
    }

    struct Sample {
        dir: tempfile::TempDir,
        cover: Cover,
    }

    impl Sample {
        const SIDE: (usize, usize) = (70, 34);

        /// Ảnh xám đều, cỡ không chia hết cho 4 lẫn 16; `edit` sửa điểm ảnh của PNG.
        fn new(edit: impl Fn(&mut [u8])) -> Self {
            let dir = tempfile::tempdir().expect("tạm");
            let (w, h) = Self::SIDE;
            let cover = Cover { png: dir.path().join("pic0.png"), dds: dir.path().join("pic0.dds") };
            let mut dds = header(w, h).expect("header").to_vec();
            (0..w.div_ceil(4) * h.div_ceil(4)).for_each(|_| dds.extend(solid([100, 60, 200], 255)));
            fs::write(&cover.dds, dds).expect("ghi");
            let mut rgb = [100u8, 60, 200].repeat(w * h);
            edit(&mut rgb);
            let file = File::create(&cover.png).expect("tạo");
            let mut encoder = png::Encoder::new(file, 70, 34);
            encoder.set_color(png::ColorType::Rgb);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.write_header().and_then(|mut w| w.write_image_data(&rgb)).expect("png");
            Self { dir, cover }
        }

        fn reuse(&self) -> usize {
            reuse(std::slice::from_ref(&self.cover), self.dir.path(), &CancelToken::new()).expect("đặt")
        }
    }

    #[test]
    fn matching_dds_is_stored_under_the_hash_of_the_png() {
        let s = Sample::new(|_| {});
        assert_eq!(s.reuse(), 1);
        let key = hex(&Sha256::digest(fs::read(&s.cover.png).expect("đọc")));
        let path = s.dir.path().join(r"ps5pub\dds_cache").join(&key[..2]).join(&key[2..]);
        let dds = fs::read(&s.cover.dds).expect("đọc");
        assert_eq!(fs::read(&path).expect("dds"), dds);
        assert_eq!(fs::read(path.with_extension("sha")).expect("sha"), Sha256::digest(&dds).to_vec());
    }

    #[test]
    fn edited_png_is_left_to_the_sdk() {
        // Một nét chữ 3x8 điểm ở góc dưới phải, rồi cả ảnh sáng thêm vài mức.
        let mark = |rgb: &mut [u8]| (26..34).for_each(|y| rgb[(y * 70 + 67) * 3..(y * 70 + 70) * 3].fill(255));
        let brighter = |rgb: &mut [u8]| rgb.iter_mut().for_each(|v| *v += 5);
        assert_eq!(Sample::new(mark).reuse(), 0);
        assert_eq!(Sample::new(brighter).reuse(), 0);
    }

    #[test]
    fn unusual_or_damaged_dds_is_left_to_the_sdk() {
        let s = Sample::new(|_| {});
        let good = fs::read(&s.cover.dds).expect("đọc");
        let mut srgb = good.clone();
        srgb[128] = 99;
        for bad in [&srgb[..], &good[..good.len() - 1], &good[..40], &[]] {
            fs::write(&s.cover.dds, bad).expect("ghi");
            assert_eq!(s.reuse(), 0);
        }
        fs::remove_file(&s.cover.dds).expect("xoá");
        assert_eq!(s.reuse(), 0);
        assert!(!s.dir.path().join("ps5pub").exists());
    }

    #[test]
    fn colour_under_transparent_pixels_does_not_matter() {
        assert!(same_picture(&[255, 0, 0, 0].repeat(256), &[0, 0, 0, 0].repeat(256), 16));
        assert!(!same_picture(&[255, 0, 0, 255].repeat(256), &[0, 0, 0, 255].repeat(256), 16));
    }
}
