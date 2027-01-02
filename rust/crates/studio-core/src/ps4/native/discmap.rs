//! `sce_discmap.plt` / `sce_discmap_patch.plt`: MD5 của đường dẫn → khoảng khối 64 KiB trong PKG, mỗi 32 MiB của tệp một bản ghi, xếp theo MD5 (tệp
//! rỗng không có), phần còn lại toàn 0. Bản update mang theo bảng của base để biết tệp nào nằm ở đâu.
#![expect(clippy::cast_possible_truncation, reason = "số khối đã chặn dưới 2^31")]

use md5::{Digest as _, Md5};

use super::{inner::ImageFile, params::DDS_VERSION};
use crate::bytes::{put_be32, put_be64};

pub(super) const BASE: &str = "sce_discmap.plt";
pub(super) const PATCH: &str = "sce_discmap_patch.plt";
pub(super) const HEADER: usize = 24;
const RECORD: usize = 24;
const BLOCKS_PER_RECORD: u64 = 512;
const OLD_SIZE: usize = 857_976;
const NEW_SIZE: usize = 3_288_792;

/// Số byte bảng chiếm khi ghi bản ghi cho các tệp này.
pub(super) fn record_bytes<'a>(files: impl Iterator<Item = &'a ImageFile>) -> usize {
    HEADER + RECORD * files.filter(|f| f.content.len() > 0).map(|f| f.blocks().div_ceil(BLOCKS_PER_RECORD) as usize).sum::<usize>()
}

/// Bảng cũ sắp đầy thì gói cần hệ thống 1.70 (bảng lớn), như orbis-pub-cmd đặt. Đo được: 28.000 bản ghi còn dùng bảng cũ, 35.748 (vừa khít bảng cũ) đã
/// chuyển sang bảng lớn; ranh giới đúng giữa hai số đó chưa đo.
pub(super) fn required_version(record_bytes: usize) -> u32 {
    if record_bytes + RECORD >= OLD_SIZE { DDS_VERSION } else { 0 }
}

/// Kích thước tệp: cố định theo phiên bản hệ thống, chỉ lớn hơn khi số bản ghi không vừa (khi đó chừa thêm chỗ cho bản ghi của chính tệp này).
pub(super) fn file_size(system: u32, record_bytes: usize) -> u64 {
    if system < DDS_VERSION { OLD_SIZE as u64 } else { NEW_SIZE.max(record_bytes + RECORD * 4) as u64 }
}

/// `offsets`: vị trí từng khối trong `pfs_image.dat`; `image_start`: vị trí tệp đó trong PKG.
pub(super) fn build(files: &[ImageFile], offsets: &[u64], image_start: u64, package_blocks: u64, system: u32) -> Vec<u8> {
    let mut records: Vec<[u8; RECORD]> = Vec::new();
    for file in files.iter().filter(|f| f.content.len() > 0) {
        let hash = Md5::digest(&file.path);
        for part in 0..file.blocks().div_ceil(BLOCKS_PER_RECORD) {
            let first = file.start + part * BLOCKS_PER_RECORD;
            let last = (file.start + file.blocks()).min(first + BLOCKS_PER_RECORD);
            let from = (image_start + offsets[first as usize]) >> 16;
            // Byte cuối nằm đúng đầu một khối thì orbis-pub-cmd không tính khối đó.
            let to = (image_start + offsets[last as usize] - 2) >> 16;
            let mut record = [0; RECORD];
            record[..16].copy_from_slice(&hash);
            put_be64(&mut record, 16, (part << 40) | (from << 16) | (to - from + 1));
            records.push(record);
        }
    }
    records.sort_unstable();
    let mut data = vec![0u8; HEADER];
    data[..4].copy_from_slice(b"PLT ");
    data[4] = 2;
    put_be32(&mut data, 8, records.len() as u32);
    if system >= DDS_VERSION {
        data[13] = 1;
        put_be32(&mut data, 14, package_blocks as u32);
    }
    data.extend(records.iter().flatten());
    data
}
