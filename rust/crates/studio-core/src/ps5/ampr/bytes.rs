//! Đọc / ghi số little-endian trong bảng nhị phân. Vị trí sai là lỗi lập trình (đã kiểm cỡ trước) nên để panic.

pub(super) fn le16(b: &[u8], at: usize) -> u16 {
    u16::from_le_bytes(array(b, at))
}

pub(super) fn le32(b: &[u8], at: usize) -> u32 {
    u32::from_le_bytes(array(b, at))
}

pub(super) fn le64(b: &[u8], at: usize) -> u64 {
    u64::from_le_bytes(array(b, at))
}

pub(super) fn put(b: &mut [u8], at: usize, value: &[u8]) {
    b[at..at + value.len()].copy_from_slice(value);
}

fn array<const N: usize>(b: &[u8], at: usize) -> [u8; N] {
    let mut a = [0; N];
    a.copy_from_slice(&b[at..at + N]);
    a
}

/// CRC-32 của `header`, coi `len` byte tại `at` là 0 (chỗ chứa chính CRC).
pub(super) fn crc_with_hole(header: &[u8], at: usize, len: usize) -> u32 {
    let mut h = crc32fast::Hasher::new();
    h.update(&header[..at]);
    h.update(&[0; 16][..len]);
    h.update(&header[at + len..]);
    h.finalize()
}

const FNV_PRIME: u64 = 0x100_0000_01B3;

pub(super) fn fnv1a(basis: u64, bytes: impl IntoIterator<Item = u8>) -> u64 {
    bytes.into_iter().fold(basis, |h, b| (h ^ u64::from(b)).wrapping_mul(FNV_PRIME))
}
