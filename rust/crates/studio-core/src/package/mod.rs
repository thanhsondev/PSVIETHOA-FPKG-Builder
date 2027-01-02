//! Phần dùng chung của gói PS4 và PS5.

pub(crate) mod alias;
pub(crate) mod crypto;
pub(crate) mod pfs;
pub(crate) mod pfsc;
pub(crate) mod process;
pub mod unpack;
pub mod work;

use crate::{Error, Result};

pub(crate) fn bad(why: impl std::fmt::Display) -> Error {
    Error::corrupt(format!("Gói hỏng: {why}."))
}

/// Nguồn byte đọc được ở vị trí bất kỳ.
pub(crate) trait ReadAt {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()>;
}
