//! Lõi của PSVIETHOA STUDIO, không dính giao diện: mọi trang và mọi lệnh CLI đều gọi vào đây.

mod bytes;
pub mod error;
pub mod fsutil;
pub mod job;
pub mod net;
pub mod package;
pub mod pipeline;
pub mod ps4;
pub mod ps5;
pub mod save;
pub mod sys;
pub mod text;

pub use error::{Error, Result};
