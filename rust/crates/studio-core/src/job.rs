//! Những thứ mọi việc chạy lâu đều cần: huỷ, tiến độ, nhật ký.

use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::{Duration, Instant},
};

use crate::{Error, Result};

/// Cờ huỷ dùng chung giữa nơi bấm nút và các luồng làm việc.
#[derive(Debug, Clone, Default)]
pub struct CancelToken(Arc<AtomicBool>);

impl CancelToken {
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    pub fn cancel(&self) {
        self.0.store(true, Ordering::Relaxed);
    }

    #[must_use]
    pub fn is_cancelled(&self) -> bool {
        self.0.load(Ordering::Relaxed)
    }

    /// # Errors
    /// [`Error::Cancelled`] nếu đã bấm huỷ.
    pub fn check(&self) -> Result<()> {
        if self.is_cancelled() { Err(Error::Cancelled) } else { Ok(()) }
    }

    /// Ngủ nhưng dậy ngay khi bị huỷ.
    ///
    /// # Errors
    /// [`Error::Cancelled`] nếu đã bấm huỷ.
    pub fn sleep(&self, total: Duration) -> Result<()> {
        const STEP: Duration = Duration::from_millis(50);
        let end = Instant::now() + total;
        loop {
            self.check()?;
            let left = end.saturating_duration_since(Instant::now());
            if left.is_zero() {
                return Ok(());
            }
            std::thread::sleep(left.min(STEP));
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct Progress {
    pub percent: f64,
    pub bytes_per_second: f64,
    pub detail: String,
    pub done: u64,
    pub total: u64,
    /// Byte đã đưa vào nén và byte ghi ra: tỉ lệ nén hiện tại.
    pub packed_in: u64,
    pub packed_out: u64,
}

/// Bối cảnh của một việc. Mượn từ nơi gọi nên không cần khoá hay kênh riêng.
#[derive(Clone, Copy)]
pub struct JobCtx<'a> {
    pub cancel: &'a CancelToken,
    pub on_progress: &'a (dyn Fn(Progress) + Sync),
    pub on_log: &'a (dyn Fn(&str) + Sync),
}

impl JobCtx<'_> {
    pub fn log(&self, message: impl AsRef<str>) {
        (self.on_log)(message.as_ref());
    }
}

/// Chạy `work`, trong lúc đó gọi `tick` mỗi giây với số giây đã qua.
pub fn with_ticks<T>(work: impl FnOnce() -> T, mut tick: impl FnMut(f64) + Send) -> T {
    let done = AtomicBool::new(false);
    std::thread::scope(|scope| {
        scope.spawn(|| {
            let mut last = Instant::now();
            while !done.load(Ordering::Relaxed) {
                std::thread::sleep(Duration::from_millis(50));
                if last.elapsed() >= Duration::from_secs(1) {
                    tick(last.elapsed().as_secs_f64());
                    last = Instant::now();
                }
            }
        });
        let result = work();
        done.store(true, Ordering::Relaxed);
        result
    })
}

/// Giữ máy không tự ngủ khi đang có việc dài. Gọi lại với `false` trên cùng luồng để trả như cũ.
pub fn keep_awake(on: bool) {
    #[cfg(windows)]
    {
        use windows_sys::Win32::System::Power::{ES_CONTINUOUS, ES_SYSTEM_REQUIRED, SetThreadExecutionState};

        #[expect(unsafe_code, reason = "thư viện chuẩn không có hàm này")]
        // SAFETY: hàm chỉ nhận cờ, không đụng bộ nhớ của ta.
        unsafe {
            SetThreadExecutionState(if on { ES_CONTINUOUS | ES_SYSTEM_REQUIRED } else { ES_CONTINUOUS });
        }
    }
    #[cfg(not(windows))]
    let _ = on;
}

const REPORT_EVERY: Duration = Duration::from_millis(200);

/// Đếm tiến độ từ nhiều luồng, báo ra ngoài tối đa 5 lần mỗi giây.
pub struct Meter<'a> {
    ctx: JobCtx<'a>,
    started: Instant,
    last: Mutex<Instant>,
    total: u64,
    done: AtomicU64,
    packed_in: AtomicU64,
    packed_out: AtomicU64,
}

impl<'a> Meter<'a> {
    #[must_use]
    pub fn new(ctx: JobCtx<'a>, total: u64) -> Self {
        let now = Instant::now();
        Self { ctx, started: now, last: Mutex::new(now), total, done: AtomicU64::new(0), packed_in: AtomicU64::new(0), packed_out: AtomicU64::new(0) }
    }

    pub fn add_packed(&self, input: u64, output: u64) {
        self.packed_in.fetch_add(input, Ordering::Relaxed);
        self.packed_out.fetch_add(output, Ordering::Relaxed);
    }

    /// Cộng `bytes`; `detail` chỉ được dựng khi thật sự đến lượt báo.
    pub fn add(&self, bytes: u64, detail: impl FnOnce() -> String) {
        self.done.fetch_add(bytes, Ordering::Relaxed);
        // Luồng khác đang báo thì bỏ qua, không xếp hàng chờ khoá.
        let Ok(mut last) = self.last.try_lock() else { return };
        if last.elapsed() < REPORT_EVERY {
            return;
        }
        *last = Instant::now();
        self.send(self.done.load(Ordering::Relaxed), detail());
    }

    pub fn finish(&self) {
        self.send(self.total, "Xong".to_owned());
    }

    #[must_use]
    pub fn elapsed(&self) -> Duration {
        self.started.elapsed()
    }

    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm và tốc độ")]
    fn send(&self, done: u64, detail: String) {
        (self.ctx.on_progress)(Progress {
            percent: (done as f64 * 100.0 / self.total.max(1) as f64).min(100.0),
            bytes_per_second: done as f64 / self.started.elapsed().as_secs_f64().max(0.001),
            detail,
            done,
            total: self.total,
            packed_in: self.packed_in.load(Ordering::Relaxed),
            packed_out: self.packed_out.load(Ordering::Relaxed),
        });
    }
}
