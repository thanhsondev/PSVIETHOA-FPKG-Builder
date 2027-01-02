//! Kiểu lỗi chung. Câu báo lỗi viết cho người dùng đọc.

use std::{io, path::Path};

pub type Result<T, E = Error> = std::result::Result<T, E>;

#[derive(Debug, thiserror::Error)]
pub enum Error {
    /// Người dùng bấm huỷ; giao diện và CLI không coi là hỏng.
    #[error("Đã huỷ.")]
    Cancelled,
    /// Đầu vào hoặc lựa chọn không dùng được.
    #[error("{0}")]
    Invalid(String),
    /// Dữ liệu trên ổ hỏng hoặc sai định dạng.
    #[error("{0}")]
    Corrupt(String),
    #[error("{what}: {source}")]
    Io { what: String, source: io::Error },
    /// Máy chủ FTP từ chối (`code` 4xx/5xx) hoặc trả lời không hiểu được.
    #[error("{message}")]
    Ftp { code: u16, message: String },
    /// Một luồng làm việc chết giữa chừng: lỗi lập trình, không phải lỗi của người dùng.
    #[error("Lỗi nội bộ: {0}")]
    Internal(&'static str),
}

impl Error {
    pub fn invalid(message: impl Into<String>) -> Self {
        Self::Invalid(message.into())
    }

    pub fn corrupt(message: impl Into<String>) -> Self {
        Self::Corrupt(message.into())
    }

    #[must_use]
    pub fn is_cancelled(&self) -> bool {
        matches!(self, Self::Cancelled)
    }
}

/// Lỗi mạng: kèm việc đang làm thay vì tên file.
pub(crate) fn net(what: impl Into<String>) -> impl FnOnce(io::Error) -> Error {
    let what = what.into();
    move |source| Error::Io { what, source }
}

/// Gắn tên file vào lỗi đọc / ghi: "Access is denied" không kèm đường dẫn thì vô dụng.
pub trait IoContext<T> {
    fn at(self, path: &Path) -> Result<T>;
}

impl<T> IoContext<T> for io::Result<T> {
    fn at(self, path: &Path) -> Result<T> {
        self.map_err(|source| Error::Io { what: path.display().to_string(), source })
    }
}
