//! Đọc / ghi số little-endian trong vùng đệm đã biết đủ dài.

pub(crate) fn u16_at(b: &[u8], at: usize) -> u16 {
    u16::from_le_bytes([b[at], b[at + 1]])
}

pub(crate) fn u32_at(b: &[u8], at: usize) -> u32 {
    u32::from_le_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]])
}

pub(crate) fn u64_at(b: &[u8], at: usize) -> u64 {
    u64::from(u32_at(b, at)) | u64::from(u32_at(b, at + 4)) << 32
}

pub(crate) fn be32_at(b: &[u8], at: usize) -> u32 {
    u32_at(b, at).swap_bytes()
}

pub(crate) fn be64_at(b: &[u8], at: usize) -> u64 {
    u64_at(b, at).swap_bytes()
}

pub(crate) fn put_u16(b: &mut [u8], at: usize, v: u16) {
    b[at..at + 2].copy_from_slice(&v.to_le_bytes());
}

pub(crate) fn put_u32(b: &mut [u8], at: usize, v: u32) {
    b[at..at + 4].copy_from_slice(&v.to_le_bytes());
}

pub(crate) fn put_u64(b: &mut [u8], at: usize, v: u64) {
    b[at..at + 8].copy_from_slice(&v.to_le_bytes());
}

pub(crate) fn put_be16(b: &mut [u8], at: usize, v: u16) {
    put_u16(b, at, v.swap_bytes());
}

pub(crate) fn put_be32(b: &mut [u8], at: usize, v: u32) {
    put_u32(b, at, v.swap_bytes());
}

pub(crate) fn put_be64(b: &mut [u8], at: usize, v: u64) {
    put_u64(b, at, v.swap_bytes());
}
