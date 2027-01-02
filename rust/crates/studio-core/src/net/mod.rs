//! Kết nối mạng dùng chung.

pub mod edit;
pub mod eta;
pub mod ftp;
pub(crate) mod http;
mod limit;
mod link;
pub mod pull;
pub mod queue;
pub mod remote_file;
pub(crate) mod web;
pub mod wipe;

pub use limit::RateLimiter;
pub(crate) use link::Link;
