//! Mã hoá DXT1 (chế độ bốn màu) như chương trình của Sony: thuật toán "cluster fit" của libsquish với trọng số màu theo mắt người. Các phép làm tròn
//! theo bản 32-bit của chương trình đó (biến float, trung gian double, nghịch đảo xấp xỉ của SSE) để ảnh ra giống từng byte; đo trên ảnh thật chỉ lệch
//! vài khối trong hàng trăm nghìn, cùng chất lượng.
//!
//! Chuyển từ libsquish © 2006 Simon Brown, giấy phép MIT: được dùng, sửa, phân phối tự do với điều kiện giữ thông báo bản quyền này; phần mềm cung cấp
//! nguyên trạng, không bảo đảm. Tệp này là bản đã sửa (chỉ còn DXT1 bốn màu), chép từ lõi PS4 của nhóm PSVIETHOA.
#![expect(clippy::cast_possible_truncation, clippy::cast_sign_loss, reason = "làm tròn đúng như bản gốc; mọi giá trị đã kẹp trong khoảng")]
#![allow(clippy::needless_range_loop, reason = "vòng lặp chia cụm giữ như bản gốc")]

use std::{
    ops::{Add, Mul, Sub},
    sync::LazyLock,
};

const THIRD: f32 = 1.0 / 3.0;
const TWO_THIRDS: f32 = 2.0 / 3.0;
// Trọng số độ sáng Rec. 709.
const WEIGHT: [f32; 3] = [0.2126, 0.7152, 0.0722];

#[derive(Clone, Copy, Default)]
struct V4([f32; 4]);

impl V4 {
    fn zip(self, o: Self, f: impl Fn(f32, f32) -> f32) -> Self {
        Self(std::array::from_fn(|i| f(self.0[i], o.0[i])))
    }

    fn of(v: f32) -> Self {
        Self([v; 4])
    }
}

impl Add for V4 {
    type Output = Self;
    fn add(self, o: Self) -> Self {
        self.zip(o, |a, b| a + b)
    }
}

impl Sub for V4 {
    type Output = Self;
    fn sub(self, o: Self) -> Self {
        self.zip(o, |a, b| a - b)
    }
}

impl Mul for V4 {
    type Output = Self;
    fn mul(self, o: Self) -> Self {
        self.zip(o, |a, b| a * b)
    }
}

impl Mul<f32> for V4 {
    type Output = Self;
    fn mul(self, o: f32) -> Self {
        self * Self::of(o)
    }
}

#[derive(Clone, Copy, Default)]
struct Endpoints {
    start: u8,
    end: u8,
    error: u8,
}

struct Tables {
    /// Cặp đầu mút tốt nhất cho từng giá trị 8 bit: cột 0 dùng thẳng đầu mút, cột 1 dùng màu ở một phần ba.
    single5: Vec<[Endpoints; 2]>,
    single6: Vec<[Endpoints; 2]>,
    /// Lệnh rcpps: nghịch đảo của điểm giữa ô 2⁻¹¹, làm tròn 12 bit.
    reciprocal: Vec<f32>,
}

static TABLES: LazyLock<Tables> = LazyLock::new(|| Tables {
    single5: single_colour(5),
    single6: single_colour(6),
    reciprocal: (0..2048).map(|i| ((8192.0 / (1.0 + (f64::from(i) + 0.5) / 2048.0)).round_ties_even() / 8192.0) as f32).collect(),
});

fn single_colour(bits: u32) -> Vec<[Endpoints; 2]> {
    let expand = |v: usize| if bits == 5 { (v << 3) | (v >> 2) } else { (v << 2) | (v >> 4) };
    let levels = 1usize << bits;
    let (mut direct, mut between) = ([None; 256], [None; 256]);
    for start in 0..levels {
        direct[expand(start)].get_or_insert((start, 0));
        for end in 0..levels {
            between[(2 * expand(start) + expand(end)) / 3].get_or_insert((start, end));
        }
    }
    let find = |table: &[Option<(usize, usize)>; 256], value: usize, below_first: bool| {
        let at = |v: Option<usize>| v.and_then(|v| *table.get(v)?);
        let search = (0..256).find_map(|error| {
            let (below, above) = (at(value.checked_sub(error)), at(Some(value + error)));
            let found = if below_first { below.or(above) } else { above.or(below) };
            found.map(|(start, end)| Endpoints { start: start as u8, end: end as u8, error: error as u8 })
        });
        search.unwrap_or_default()
    };
    (0..256).map(|value| [find(&direct, value, true), find(&between, value, false)]).collect()
}

/// `rgb`: 16 điểm, 3 byte mỗi điểm, theo hàng.
pub(super) fn encode_block(rgb: &[[u8; 3]; 16]) -> [u8; 8] {
    let mut points = [[0f32; 3]; 16];
    let mut weights = [0f32; 16];
    let mut map = [0usize; 16];
    let mut count = 0;
    for i in 0..16 {
        if let Some(same) = rgb[..i].iter().position(|c| *c == rgb[i]) {
            map[i] = map[same];
            weights[map[i]] += 1.0;
            continue;
        }
        points[count] = rgb[i].map(|v| f32::from(v) / 255.0);
        weights[count] = 1.0;
        map[i] = count;
        count += 1;
    }
    if count == 1 {
        return encode_single(rgb[0]);
    }
    weights[..count].iter_mut().for_each(|w| *w = w.sqrt());
    encode_clusters(&points[..count], &weights[..count], &map)
}

fn encode_single([red, green, blue]: [u8; 3]) -> [u8; 8] {
    let t = &*TABLES;
    let pick = |source: usize| [t.single5[usize::from(red)][source], t.single6[usize::from(green)][source], t.single5[usize::from(blue)][source]];
    let error = |source: usize| pick(source).iter().map(|e| u32::from(e.error) * u32::from(e.error)).sum::<u32>();
    let best = usize::from(error(1) < error(0));
    let pack = |v: [u8; 3]| u16::from(v[0]) << 11 | u16::from(v[1]) << 5 | u16::from(v[2]);
    write(pack(pick(best).map(|e| e.start)), pack(pick(best).map(|e| e.end)), &[2 * best as u32; 16])
}

fn encode_clusters(points: &[[f32; 3]], weights: &[f32], map: &[usize; 16]) -> [u8; 8] {
    let count = points.len();
    let axis = principal_axis(points, weights).map(f64::from);

    // Xếp các màu theo trục chính (sắp xếp ổn định) rồi thử mọi cách chia dãy thành bốn cụm.
    let mut projections = [0f32; 16];
    let mut order = [0usize; 16];
    for i in 0..count {
        let p = points[i].map(f64::from);
        projections[i] = (p[0] * axis[0] + p[1] * axis[1] + p[2] * axis[2]) as f32;
        order[i] = i;
        let mut j = i;
        while j > 0 && projections[j] < projections[j - 1] {
            projections.swap(j, j - 1);
            order.swap(j, j - 1);
            j -= 1;
        }
    }
    let mut weighted = [V4::default(); 16];
    let mut total = V4::default();
    for i in 0..count {
        let [x, y, z] = points[order[i]];
        weighted[i] = V4([x, y, z, 1.0]) * weights[order[i]];
        total = total + weighted[i];
    }

    let mut best = (f32::MAX, V4::default(), V4::default(), 0, 0, 0);
    let one_third = V4([THIRD, THIRD, THIRD, 1.0 / 9.0]);
    let two_thirds = V4([TWO_THIRDS, TWO_THIRDS, TWO_THIRDS, 4.0 / 9.0]);
    let mut part0 = V4::default();
    for i in 0..count {
        let mut part1 = V4::default();
        for j in i..=count {
            let mut part2 = if j == 0 { weighted[0] } else { V4::default() };
            for k in j.max(1)..=count {
                let part3 = total - part2 - part1 - part0;
                let alpha_x = part2 * one_third + (part1 * two_thirds + part0);
                let beta_x = part1 * one_third + (part2 * two_thirds + part3);
                let (alpha2, beta2, alpha_beta) = (alpha_x.0[3], beta_x.0[3], 2.0 / 9.0 * (part1.0[3] + part2.0[3]));
                let factor = reciprocal(alpha2 * beta2 - alpha_beta * alpha_beta);
                let start = snap((alpha_x * beta2 - beta_x * alpha_beta) * factor);
                let end = snap((beta_x * alpha2 - alpha_x * alpha_beta) * factor);
                let error1 = start * start * alpha2 + end * end * beta2;
                let error2 = start * end * alpha_beta - start * alpha_x;
                let error3 = error2 - end * beta_x;
                let errors = error3 * 2.0 + error1;
                let error = errors.0[0] * WEIGHT[0] + errors.0[1] * WEIGHT[1] + errors.0[2] * WEIGHT[2];
                if error < best.0 {
                    best = (error, start, end, i, j, k);
                }
                if k < count {
                    part2 = part2 + weighted[k];
                }
            }
            if j < count {
                part1 = part1 + weighted[j];
            }
        }
        part0 = part0 + weighted[i];
    }
    let (_, start, end, i, j, k) = best;
    let mut clusters = [0u32; 16];
    for (m, at) in order[..count].iter().enumerate() {
        clusters[*at] = match m {
            _ if m < i => 0,
            _ if m < j => 2,
            _ if m < k => 3,
            _ => 1,
        };
    }
    write(to565(start), to565(end), &map.map(|m| clusters[m]))
}

fn snap(colour: V4) -> V4 {
    const GRID: [f32; 3] = [31.0, 63.0, 31.0];
    const INVERSE: [f32; 3] = [1.0 / 31.0, 1.0 / 63.0, 1.0 / 31.0];
    let mut out = V4::default();
    for i in 0..3 {
        // Không số (mẫu số 0) phải đi xuyên qua để lần chia cụm đó bị loại ở phép so sánh sai số; `clamp` giữ nguyên NaN.
        out.0[i] = (GRID[i] * colour.0[i].clamp(0.0, 1.0) + 0.5).trunc() * INVERSE[i];
    }
    out
}

/// rcpps rồi một bước Newton.
fn reciprocal(value: f32) -> f32 {
    if !value.is_normal() {
        return f32::NAN;
    }
    let bits = value.to_bits();
    let exponent = ((bits >> 23) & 0xFF).wrapping_sub(127);
    let estimate = f32::from_bits(TABLES.reciprocal[(bits >> 12 & 0x7FF) as usize].to_bits().wrapping_sub(exponent << 23));
    let estimate = if value < 0.0 { -estimate } else { estimate };
    let difference = 1.0 - estimate * value;
    difference * estimate + estimate
}

/// Vectơ riêng ứng với trị riêng lớn nhất của ma trận hiệp phương sai có trọng số.
fn principal_axis(points: &[[f32; 3]], weights: &[f32]) -> [f32; 3] {
    let mut total = 0f32;
    let mut centroid = [0f32; 3];
    for (p, w) in points.iter().zip(weights) {
        total += w;
        centroid = std::array::from_fn(|i| centroid[i] + w * p[i]);
    }
    let inverse = 1.0 / total;
    centroid = centroid.map(|c| c * inverse);
    let mut m = [0f32; 6];
    for (p, w) in points.iter().zip(weights) {
        let a: [f32; 3] = std::array::from_fn(|i| p[i] - centroid[i]);
        let b = a.map(|v| w * v);
        for (to, (i, j)) in m.iter_mut().zip([(0, 0), (0, 1), (0, 2), (1, 1), (1, 2), (2, 2)]) {
            *to = (f64::from(*to) + f64::from(a[i]) * f64::from(b[j])) as f32;
        }
    }
    largest_eigenvector(m.map(f64::from))
}

fn largest_eigenvector(m: [f64; 6]) -> [f32; 3] {
    let single = |v: f64| f64::from(v as f32);
    let third = f64::from(THIRD);
    let [xx, xy, xz, yy, yz, zz] = m;
    let c0 = single(xx * yy * zz + 2.0 * xy * xz * yz - xx * yz * yz - yy * xz * xz - zz * xy * xy);
    let c1 = single(xx * yy + xx * zz + yy * zz - xy * xy - xz * xz - yz * yz);
    let c2 = single(xx + yy + zz);
    let a = single(c1 - third * c2 * c2);
    let b = single(f64::from(-2f32 / 27.0) * c2 * c2 * c2 + third * c1 * c2 - c0);
    let q = single(0.25 * b * b + f64::from(1f32 / 27.0) * a * a * a);
    if q > f64::from(f32::EPSILON) {
        return [1.0; 3]; // chỉ một nghiệm: bội của ma trận đơn vị
    }
    let larger = |a: f64, b: f64| if b.abs() > a.abs() { b } else { a };
    if q < -f64::from(f32::EPSILON) {
        let theta = single(f64::atan2(single((-q).sqrt()), single(-0.5 * b)));
        let rho = single(single(0.25 * b * b - q).sqrt());
        let root = single(rho.powf(third));
        let (cosine, sine) = (single(single(theta / 3.0).cos()), single(single(theta / 3.0).sin()));
        let sqrt3 = single(3f64.sqrt());
        let first = single(third * c2 + 2.0 * root * cosine);
        let second = single(third * c2 - root * (cosine + sqrt3 * sine));
        let last = single(third * c2 - root * (cosine - sqrt3 * sine));
        return eigenvector(m, larger(larger(first, second), last));
    }
    let half = single(if b < 0.0 { -single(-0.5 * b).powf(third) } else { single(0.5 * b).powf(third) });
    let (repeated, alone) = (single(third * c2 + half), single(third * c2 - 2.0 * half));
    if repeated.abs() > alone.abs() { repeated_eigenvector(m, repeated) } else { eigenvector(m, alone) }
}

fn largest_index(values: &[f32; 6]) -> usize {
    (1..6).fold(0, |best, i| if values[i].abs() > values[best].abs() { i } else { best })
}

fn eigenvector([xx, xy, xz, yy, yz, zz]: [f64; 6], value: f64) -> [f32; 3] {
    let single = |v: f64| f64::from(v as f32);
    let (m0, m3, m5) = (single(xx - value), single(yy - value), single(zz - value));
    let u = [m3 * m5 - yz * yz, xz * yz - xy * m5, xy * yz - xz * m3, m0 * m5 - xz * xz, xy * xz - yz * m0, m0 * m3 - xy * xy].map(|v| v as f32);
    match largest_index(&u) {
        0 => [u[0], u[1], u[2]],
        1 | 3 => [u[1], u[3], u[4]],
        _ => [u[2], u[4], u[5]],
    }
}

fn repeated_eigenvector([xx, xy, xz, yy, yz, zz]: [f64; 6], value: f64) -> [f32; 3] {
    let m = [xx - value, xy, xz, yy - value, yz, zz - value].map(|v| v as f32);
    match largest_index(&m) {
        0 | 1 => [-m[1], m[0], 0.0],
        2 => [m[2], 0.0, -m[0]],
        3 | 4 => [0.0, -m[4], m[3]],
        _ => [0.0, -m[5], m[4]],
    }
}

fn to565(colour: V4) -> u16 {
    let level = |v: f32, limit: f32| (limit * v + 0.5).clamp(0.0, limit) as u16;
    level(colour.0[0], 31.0) << 11 | level(colour.0[1], 63.0) << 5 | level(colour.0[2], 31.0)
}

/// Chế độ bốn màu cần đầu mút thứ nhất lớn hơn: đổi chỗ thì mọi chỉ số đảo bit thấp.
fn write(start: u16, end: u16, indices: &[u32; 16]) -> [u8; 8] {
    let swap = u32::from(start < end);
    let packed = if start == end { 0 } else { indices.iter().enumerate().fold(0, |packed, (i, index)| packed | (index ^ swap) << (2 * i)) };
    let (high, low, packed) = (start.max(end).to_le_bytes(), start.min(end).to_le_bytes(), packed.to_le_bytes());
    [high[0], high[1], low[0], low[1], packed[0], packed[1], packed[2], packed[3]]
}
