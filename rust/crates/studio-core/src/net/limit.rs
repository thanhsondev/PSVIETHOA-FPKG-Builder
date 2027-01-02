//! Giới hạn tốc độ dùng chung cho mọi kết nối cùng một chiều.

use std::{
    sync::{
        Mutex, PoisonError,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use crate::{Result, job::CancelToken};

/// Cho dồn tối đa chừng này giây rồi mới phải chờ.
const BURST: f64 = 0.25;

/// 0 byte/giây = không giới hạn. Đổi được trong lúc đang truyền.
#[derive(Debug)]
pub struct RateLimiter {
    per_second: AtomicU64,
    bucket: Mutex<(f64, Instant)>,
}

impl Default for RateLimiter {
    fn default() -> Self {
        Self { per_second: AtomicU64::new(0), bucket: Mutex::new((0.0, Instant::now())) }
    }
}

impl RateLimiter {
    pub fn set(&self, bytes_per_second: u64) {
        self.per_second.store(bytes_per_second, Ordering::Relaxed);
    }

    #[must_use]
    pub fn get(&self) -> u64 {
        self.per_second.load(Ordering::Relaxed)
    }

    /// Chờ tới lượt của `bytes`. Khối lớn hơn phần dồn vẫn qua được, rồi lượt sau phải chờ bù.
    ///
    /// # Errors
    /// [`crate::Error::Cancelled`] nếu bị huỷ trong lúc chờ.
    #[expect(clippy::cast_precision_loss, reason = "tính giờ chờ, sai một phần tỉ không sao")]
    pub fn wait(&self, bytes: usize, cancel: &CancelToken) -> Result<()> {
        loop {
            let rate = self.get() as f64;
            if rate <= 0.0 {
                return Ok(());
            }
            let missing = {
                let mut bucket = self.bucket.lock().unwrap_or_else(PoisonError::into_inner);
                let now = Instant::now();
                let have = (bucket.0 + (now - bucket.1).as_secs_f64() * rate).min(rate * BURST);
                *bucket = (have, now);
                let need = (bytes as f64).min(rate * BURST);
                if have >= need {
                    bucket.0 -= bytes as f64;
                    return Ok(());
                }
                need - have
            };
            cancel.sleep(Duration::from_secs_f64((missing / rate).clamp(0.002, 0.25)))?;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unlimited_never_waits_and_limited_keeps_the_pace() {
        let (limit, cancel) = (RateLimiter::default(), CancelToken::new());
        let start = Instant::now();
        for _ in 0..1000 {
            limit.wait(1 << 20, &cancel).expect("không huỷ");
        }
        assert!(start.elapsed() < Duration::from_millis(200));

        limit.set(1_000_000);
        let start = Instant::now();
        for _ in 0..10 {
            limit.wait(50_000, &cancel).expect("không huỷ"); // 0,5 giây dữ liệu
        }
        let took = start.elapsed().as_secs_f64();
        assert!((0.2..1.5).contains(&took), "{took}");
    }

    #[test]
    fn a_block_larger_than_the_burst_still_passes() {
        let limit = RateLimiter::default();
        limit.set(1_000_000);
        limit.wait(400_000, &CancelToken::new()).expect("qua được");
    }

    #[test]
    fn cancel_ends_the_wait() {
        let (limit, cancel) = (RateLimiter::default(), CancelToken::new());
        limit.set(1);
        cancel.cancel();
        assert!(limit.wait(1000, &cancel).is_err());
    }
}
