//! Ước lượng hàng chờ còn bao lâu.
//!
//! Mỗi file tốn một khoản cố định (mở kết nối, SIZE, PASV, STOR…) mà nhiều luồng gánh cùng lúc được, cộng phần dữ liệu đi
//! qua đường truyền chung. Mỗi giây nạp một mẫu, tìm hai hệ số bằng bình phương tối thiểu đệ quy có quên dần (~15 giây).

const FORGET: f64 = 0.93;
const SHRINK: f64 = 0.04;
const PRIOR_PER_FILE: f64 = 0.05;
const PRIOR_PER_MB: f64 = 0.01;
const MB: f64 = 1_048_576.0;

#[derive(Debug, Clone)]
pub struct EtaModel {
    ff: f64,
    fm: f64,
    mm: f64,
    ft: f64,
    mt: f64,
    samples: u32,
    pub seconds_per_file: f64,
    pub seconds_per_mb: f64,
}

impl Default for EtaModel {
    fn default() -> Self {
        Self { ff: 0.0, fm: 0.0, mm: 0.0, ft: 0.0, mt: 0.0, samples: 0, seconds_per_file: PRIOR_PER_FILE, seconds_per_mb: PRIOR_PER_MB }
    }
}

#[expect(clippy::cast_precision_loss, reason = "ước lượng thời gian")]
impl EtaModel {
    #[must_use]
    pub fn ready(&self) -> bool {
        self.samples >= 3
    }

    /// Một mẫu: trong `seconds` giây xong `files` file và `bytes` byte, trung bình `workers` luồng bận.
    #[expect(clippy::many_single_char_names, reason = "hệ phương trình hai ẩn")]
    pub fn add(&mut self, seconds: f64, files: u64, bytes: u64, workers: f64) {
        if seconds <= 0.0 || (files == 0 && bytes == 0) {
            return;
        }
        let (f, m) = (files as f64 / workers.max(1.0), bytes as f64 / MB);
        self.ff = self.ff * FORGET + f * f;
        self.fm = self.fm * FORGET + f * m;
        self.mm = self.mm * FORGET + m * m;
        self.ft = self.ft * FORGET + f * seconds;
        self.mt = self.mt * FORGET + m * seconds;
        self.samples += 1;

        // Kéo nhẹ về giá trị trước đó, để vài giây đầu hoặc hàng toàn file nhỏ vẫn cho số ổn định.
        let (l1, l2) = (SHRINK * self.ff + 1e-3, SHRINK * self.mm + 1e-3);
        let (a, b, d) = (self.ff + l1, self.fm, self.mm + l2);
        let (r1, r2) = (self.ft + l1 * self.seconds_per_file, self.mt + l2 * self.seconds_per_mb);
        let det = a * d - b * b;
        if det <= 1e-12 {
            return;
        }
        let (mut u, mut v) = ((r1 * d - b * r2) / det, (a * r2 - b * r1) / det);
        // Hệ số âm là do các mẫu gần thẳng hàng: bỏ nó, tính lại riêng hệ số kia.
        if u < 0.0 {
            u = 0.0;
            v = if self.mm > 0.0 { self.mt / self.mm } else { self.seconds_per_mb };
        }
        if v < 0.0 {
            v = 0.0;
            u = if self.ff > 0.0 { self.ft / self.ff } else { self.seconds_per_file };
        }
        self.seconds_per_file = u.clamp(0.0, 10.0);
        self.seconds_per_mb = v.clamp(1.0 / 1500.0, 120.0);
    }

    /// Số giây cho `files` file nữa, tổng cộng `bytes` byte.
    #[must_use]
    pub fn cost(&self, files: f64, bytes: u64, workers: usize) -> f64 {
        files / workers.max(1) as f64 * self.seconds_per_file + bytes as f64 / MB * self.seconds_per_mb
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn learns_both_costs_from_mixed_samples() {
        // Thật: 20 ms mỗi file mỗi luồng, 100 MB/giây, 4 luồng.
        let mut model = EtaModel::default();
        for i in 0..200u64 {
            let (files, mb) = (20 + i % 7 * 20, 10 + i % 5 * 15);
            let seconds = files as f64 / 4.0 * 0.02 + mb as f64 / 100.0;
            model.add(seconds, files, mb << 20, 4.0);
        }
        assert!((model.seconds_per_file - 0.02).abs() < 0.003, "{model:?}");
        assert!((model.seconds_per_mb - 0.01).abs() < 0.002, "{model:?}");
        let expect = 1000.0 / 4.0 * 0.02 + 5.0;
        assert!((model.cost(1000.0, 500 << 20, 4) - expect).abs() < expect * 0.15);
    }

    #[test]
    fn one_sided_work_stays_finite() {
        let mut model = EtaModel::default();
        assert!(!model.ready());
        for _ in 0..50 {
            model.add(1.0, 0, 110 << 20, 1.0);
        }
        assert!(model.ready() && (model.seconds_per_mb - 1.0 / 110.0).abs() < 0.001, "{model:?}");
        model.add(0.0, 5, 5, 1.0);
        model.add(1.0, 0, 0, 1.0);
        assert!(model.cost(1.0, 0, 0).is_finite());
    }
}
