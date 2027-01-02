//! `download0.dat` của game PS5: một ổ UFS2 trần, không mã hoá, little-endian.
//!
//! [`Image`] đọc và kiểm (từ file trên máy hoặc thẳng trên PS5 qua FTP), [`edit::write`] áp thay đổi ra một file mới.

mod check;
pub mod edit;
mod editor;
mod image;
mod layout;

pub use check::Report;
pub use image::{Extracted, Image, Node, NodeKind, is_ufs2, split_path};
