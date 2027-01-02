//! Việc ngắn chạy ngoài luồng vẽ: đọc thông tin gói, hỏi máy, mở hộp chọn tệp. Kết quả tới thì trang tự lấy.

use std::{
    sync::mpsc::{Receiver, TryRecvError, channel},
    thread,
};

use eframe::egui::Context;

pub struct Pending<T>(Option<Receiver<T>>);

impl<T> Default for Pending<T> {
    fn default() -> Self {
        Self(None)
    }
}

impl<T: Send + 'static> Pending<T> {
    /// Việc đang chờ trước đó (nếu có) bị bỏ, kết quả của nó không bao giờ tới nữa.
    pub fn start(&mut self, ctx: &Context, work: impl FnOnce() -> T + Send + 'static) {
        let (send, receive) = channel();
        let ctx = ctx.clone();
        thread::spawn(move || {
            let _ = send.send(work());
            ctx.request_repaint();
        });
        self.0 = Some(receive);
    }

    pub fn busy(&self) -> bool {
        self.0.is_some()
    }

    pub fn take(&mut self) -> Option<T> {
        match self.0.as_ref()?.try_recv() {
            Ok(value) => {
                self.0 = None;
                Some(value)
            }
            Err(TryRecvError::Empty) => None,
            // Luồng chết giữa chừng: coi như chưa bấm gì.
            Err(TryRecvError::Disconnected) => {
                self.0 = None;
                None
            }
        }
    }

    pub fn forget(&mut self) {
        self.0 = None;
    }
}
