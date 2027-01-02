//! Gói ZSTD AMPR của PS5 (định dạng của ps5-dump-forge, runtime ampr-emu-ng đọc trên máy).
//!
//! `ampr_zstd.index` (AMPRZPK1) ở gốc game + các volume `ampr_zstd-000.pak`… (AMPRZDT1, mỗi file < 4 GiB). Mỗi file
//! game được cắt thành khối 256 KiB; mỗi khối là một frame zstd riêng, hoặc để thô khi zstd không làm nhỏ được.
//! File hệ thống luôn để rời; `ampr_emu.index` (AMPRIDX3) liệt kê mọi file cho runtime.

mod bytes;
mod emu_index;
mod frame;
mod index;
mod info;
mod pack;
mod rules;
mod runtime;
mod unpack;
mod volumes;

pub use emu_index::{EmuEntry, EmuReport, build as build_emu_index, read as read_emu_index, repair as repair_emu_index};
pub use index::{Chunk, FileRec, Index};
pub use info::{Entry, EntryKind, Info, looks_like_game};
pub use pack::{PackOptions, PackSummary, pack};
pub use rules::{always_loose, is_pack_name, is_root_launcher, volume_name};
pub use runtime::RuntimeKind;
pub use unpack::{UnpackOptions, UnpackSummary, unpack};

pub const INDEX_NAME: &str = "ampr_zstd.index";
pub const EMU_INDEX_NAME: &str = "ampr_emu.index";
pub const RUNTIME_PATH: &str = "fakelib/libSceAmpr.sprx";
pub const DEFAULT_LEVEL: u8 = 5;

const JOURNAL_NAME: &str = "ampr_commands.bin";
const LOG_NAMES: [&str; 2] = ["ampr_emu.log", "apr_emu.log"];

const CHUNK_SHIFT: u32 = 18;
const CHUNK_SIZE: usize = 1 << CHUNK_SHIFT;
const INDEX_HEADER: usize = 128;
const VOLUME_HEADER: usize = 64;
const MAX_VOLUMES: usize = 1 << 12;
const VOLUME_LIMIT: u64 = (1 << 32) - (1 << 16);

/// Số byte thật của khối thứ `k` trong file dài `size`.
fn chunk_len(size: u64, k: u64) -> usize {
    let left = size.saturating_sub(k << CHUNK_SHIFT);
    // Không quá CHUNK_SIZE nên luôn vừa usize.
    usize::try_from(left).map_or(CHUNK_SIZE, |n| n.min(CHUNK_SIZE))
}

fn chunk_count(size: u64) -> u64 {
    size.div_ceil(CHUNK_SIZE as u64)
}

fn bad(what: impl std::fmt::Display) -> crate::Error {
    crate::Error::corrupt(format!("Gói ZSTD hỏng: {what}"))
}

/// Giờ hiện tại tính bằng giây Unix.
fn now_unix() -> i64 {
    jiff::Timestamp::now().as_second()
}

/// `20261231_093000`, dùng trong tên thư mục hoàn tác và bản sao lưu.
fn local_stamp() -> String {
    jiff::Zoned::now().strftime("%Y%m%d_%H%M%S").to_string()
}
